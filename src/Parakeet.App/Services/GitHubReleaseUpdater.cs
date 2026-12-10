using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Parakeet.App.Services;

/// <summary>Finds and installs the GitHub release asset for the current desktop flavour.</summary>
internal sealed class GitHubReleaseUpdater : IAppUpdater, IDisposable
{
    private const string Repository = "jkkma/uindosill";
    private static readonly Uri Releases = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 16 * 1024 * 1024,
    };
    private static readonly string DownloadPrefix = $"{PackagingIdentity.PackageId}-update-";

    private readonly DesktopInstallation? _installation;
    private readonly ReleaseVersion? _currentVersion;
    private readonly HttpClient _http;
    private readonly Action<ProcessStartInfo> _startInstaller;
    private Update? _pending;
    private string? _downloadPath;
    private FileStream? _verifiedInstaller;

    internal GitHubReleaseUpdater(
        DesktopInstallation? installation, string version, HttpClient? http = null,
        Action<ProcessStartInfo>? startInstaller = null)
    {
        _installation = installation;
        _currentVersion = ReleaseVersion.Parse(version);
        _http = http ?? Http;
        _startInstaller = startInstaller ?? StartInstallerAndExit;
    }

    public bool IsInstalled => _installation is not null && _currentVersion is not null;
    public string CurrentVersion => IsInstalled ? _currentVersion!.Text : "not installed";

    public async Task<string?> CheckAsync(CancellationToken ct)
    {
        if (_installation is null || _currentVersion is null)
        {
            return null;
        }

        _pending = null;
        ResetDownload();
        using var request = new HttpRequestMessage(HttpMethod.Get, Releases);
        request.Headers.UserAgent.ParseAdd($"Uindosill/{_currentVersion.Text}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        RequireOk(response);
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var releases = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);

        var assetName = $"{PackagingIdentity.PackageId}-{_installation.Channel}-Setup.exe";
        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object
                || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                || !release.TryGetProperty("prerelease", out var prerelease)
                || prerelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || ReadString(release, "tag_name") is not { } tag
                || ReleaseVersion.Parse(tag.StartsWith('v') ? tag[1..] : tag) is not { } version
                || version.IsPrerelease != prerelease.GetBoolean()
                || version.IsPrerelease && !_currentVersion.IsPrerelease
                || version.CompareTo(_pending?.Version ?? _currentVersion) <= 0
                || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array
                || assets.EnumerateArray().Any(IsLegacyPackage))
            {
                continue;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                if (ReadUpdate(asset, assetName, tag, version) is { } update)
                {
                    _pending = update;
                    break;
                }
            }
        }

        return _pending?.Version.Text;
    }

    private static Update? ReadUpdate(JsonElement asset, string assetName, string tag, ReleaseVersion version)
    {
        // The release API supplies the expected size and the digest; a digest downloaded from
        // the asset host would prove only that both responses came from that same host.
        if (ReadString(asset, "name") != assetName || ReadString(asset, "state") != "uploaded"
            || !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number
            || !size.TryGetInt64(out var length) || length is <= 0 or >= 2L * 1024 * 1024 * 1024
            || ReadString(asset, "digest") is not { Length: 71 } digest
            || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || !digest[7..].All(char.IsAsciiHexDigit)
            || !Uri.TryCreate(ReadString(asset, "browser_download_url"), UriKind.Absolute, out var uri)
            || !IsHttps(uri) || uri.Host != "github.com" || uri.Query.Length != 0
            || Uri.UnescapeDataString(uri.AbsolutePath) != $"/{Repository}/releases/download/{tag}/{assetName}")
        {
            return null;
        }

        return new Update(version, uri, length, Convert.FromHexString(digest[7..]));
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // The older installer used the same Setup.exe name and shipped package feeds alongside it.
    private static bool IsLegacyPackage(JsonElement asset) =>
        ReadString(asset, "name") is { } name
        && (name is "releases.win.json" or "releases.win-cuda.json"
            || name.StartsWith(PackagingIdentity.PackageId + "-", StringComparison.Ordinal)
            && name.EndsWith(".nupkg", StringComparison.Ordinal));

    private static bool IsHttps(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0;

    public async Task DownloadAsync(IProgress<int>? progress, CancellationToken ct)
    {
        var update = _pending ?? throw new InvalidOperationException("Check for an update before downloading.");
        ResetDownload();
        using var response = await OpenDownloadAsync(update.Uri, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength != update.Size)
        {
            throw new InvalidDataException("The installer size differs from the release metadata.");
        }

        var directory = Directory.CreateTempSubdirectory(DownloadPrefix);
        _downloadPath = Path.Combine(directory.FullName, "Setup.exe");
        try
        {
            await using (var file = new FileStream(_downloadPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                await CopyDownloadAsync(body, file, update.Size, progress, ct).ConfigureAwait(false);
            }

            // Verify the file on disk, and keep it open without write or delete sharing from
            // verification until launch.
            _verifiedInstaller = new FileStream(_downloadPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (_verifiedInstaller.Length != update.Size
                || !CryptographicOperations.FixedTimeEquals(
                    await SHA256.HashDataAsync(_verifiedInstaller, ct).ConfigureAwait(false), update.Digest))
            {
                throw new InvalidDataException("The installer failed its SHA-256 verification.");
            }

            progress?.Report(100);
        }
        catch
        {
            ResetDownload();
            throw;
        }
    }

    private static async Task CopyDownloadAsync(
        Stream source, Stream destination, long expectedBytes, IProgress<int>? progress, CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        var received = 0L;
        var lastProgress = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            received += count;
            if (received > expectedBytes)
            {
                throw new InvalidDataException("The installer is larger than expected.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            var percentage = (int)(received * 99 / expectedBytes);
            if (percentage > lastProgress)
            {
                progress?.Report(percentage);
                lastProgress = percentage;
            }
        }

        if (received != expectedBytes)
        {
            throw new InvalidDataException("The installer download ended before all bytes arrived.");
        }
    }

    private async Task<HttpResponseMessage> OpenDownloadAsync(Uri uri, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Uindosill");
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return response;
            }

            using (response)
            {
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is { } location
                        && Uri.TryCreate(uri, location, out var next) && IsHttps(next)
                        && next.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
                    {
                        uri = next;
                        continue;
                    }

                    throw new InvalidDataException("GitHub redirected the installer outside its release asset hosts.");
                }

                RequireOk(response);
            }
        }

        throw new InvalidDataException("GitHub redirected the installer too many times.");
    }

    private static void RequireOk(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException($"GitHub returned HTTP {(int)response.StatusCode}.", null,
                response.StatusCode);
        }
    }

    public void ApplyAndRestart()
    {
        if (_installation is null || _downloadPath is null || _verifiedInstaller is null)
        {
            throw new InvalidOperationException("Download and verify the installer before applying the update.");
        }

        var setup = new ProcessStartInfo(_downloadPath) { UseShellExecute = false };
        setup.ArgumentList.Add("/VERYSILENT");
        setup.ArgumentList.Add("/SUPPRESSMSGBOXES");
        setup.ArgumentList.Add("/NORESTART");
        setup.ArgumentList.Add("/RESTARTAPP");
        setup.ArgumentList.Add($"/DIR={_installation.RootDirectory}");
        _startInstaller(setup);
    }

    private static void StartInstallerAndExit(ProcessStartInfo setup)
    {
        using var process = Process.Start(setup)
            ?? throw new InvalidOperationException("Windows did not start the installer.");
        Environment.Exit(0);
    }

    public void Dispose() => ResetDownload();

    private void ResetDownload()
    {
        _verifiedInstaller?.Dispose();
        _verifiedInstaller = null;
        if (_downloadPath is { } path)
        {
            RemoveDownload(Path.GetDirectoryName(path)!);
            _downloadPath = null;
        }
    }

    internal static void RemoveStaleDownloads()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var directory in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(DownloadPrefix + "*"))
            {
                if (directory.LastWriteTimeUtc < cutoff && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    RemoveDownload(directory.FullName);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unavailable temp directory affects the next download, not app startup.
        }
    }

    private static void RemoveDownload(string directory)
    {
        try
        {
            File.Delete(Path.Combine(directory, "Setup.exe"));
            Directory.Delete(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Setup may still have the file open during a restart.
        }
    }

    private sealed record Update(ReleaseVersion Version, Uri Uri, long Size, byte[] Digest);
}
