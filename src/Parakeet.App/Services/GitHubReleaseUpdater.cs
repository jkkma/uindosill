using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Parakeet.App.Services;

/// <summary>Finds and installs the GitHub release asset for the current desktop flavour.</summary>
internal sealed class GitHubReleaseUpdater : IAppUpdater, IDisposable
{
    private const string Repository = "jkkma/uindosill";
    private const int MaxReleasePages = 10;
    private const int DefaultMaxDownloadAttempts = 4;
    private const int RestartRequiredExitCode = 3010;
    private static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DefaultRetryBaseDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultStaleDownloadAge = TimeSpan.FromHours(1);
    private static readonly Uri Releases = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 16 * 1024 * 1024,
    };
    private static readonly string DownloadPrefix = $"{PackagingIdentity.PackageId}-update-";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly DesktopInstallation? _installation;
    private readonly ReleaseVersion? _currentVersion;
    private readonly HttpClient _http;
    private readonly Action<ProcessStartInfo> _startInstaller;
    private readonly TimeSpan _readTimeout;
    private readonly TimeSpan _retryBaseDelay;
    private readonly int _maxDownloadAttempts;
    private readonly UpdateAttemptStore _attemptStore;
    private readonly Func<bool> _isSetupRunning;
    private readonly string _tempRoot;
    private string? _repairReason;
    private Update? _pending;
    private Update? _verifiedUpdate;
    private string? _downloadPath;
    private FileStream? _verifiedInstaller;
    private bool _outcomeConsumed;
    private int _disposed;

    internal GitHubReleaseUpdater(
        DesktopInstallation? installation,
        string version,
        HttpClient? http = null,
        Action<ProcessStartInfo>? startInstaller = null,
        TimeSpan? readTimeout = null,
        int maxDownloadAttempts = DefaultMaxDownloadAttempts,
        UpdateAttemptStore? attemptStore = null,
        Func<bool>? isSetupRunning = null,
        TimeSpan? retryBaseDelay = null,
        string? tempRoot = null)
    {
        if (maxDownloadAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDownloadAttempts));
        }

        _installation = installation;
        _currentVersion = ReleaseVersion.Parse(version);
        _http = http ?? Http;
        _startInstaller = startInstaller ?? StartInstallerAndExit;
        _readTimeout = readTimeout ?? DefaultReadTimeout;
        _retryBaseDelay = retryBaseDelay ?? (_readTimeout < TimeSpan.FromSeconds(1) ? TimeSpan.Zero : DefaultRetryBaseDelay);
        _maxDownloadAttempts = maxDownloadAttempts;
        _attemptStore = attemptStore ?? new UpdateAttemptStore();
        _isSetupRunning = isSetupRunning ?? PackagingIdentity.IsSetupRunning;
        _tempRoot = tempRoot ?? Path.GetTempPath();
        _repairReason = _installation is not null && _currentVersion is not null
            ? _installation.RepairReason
            : null;
    }

    public bool IsInstalled => _installation is not null && _currentVersion is not null;

    public string? Channel => IsInstalled ? _installation!.Channel : null;

    public string CurrentVersion => IsInstalled ? _currentVersion!.Text : "not installed";

    public bool NeedsRepair => _repairReason is not null;

    public string? RepairReason => _repairReason;

    public bool HasVerifiedInstaller =>
        Volatile.Read(ref _disposed) == 0
        && _verifiedInstaller is not null
        && _downloadPath is not null
        && _pending is not null
        && _verifiedUpdate == _pending;

    public UpdateAttemptOutcome? ConsumePreviousOutcome()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _gate.Wait();
        try
        {
            if (_outcomeConsumed || _installation is null || _currentVersion is null)
            {
                return null;
            }

            _outcomeConsumed = true;
            _repairReason = RefreshRepairReason();
            var outcome = _attemptStore.Reconcile(
                _installation,
                _currentVersion,
                _isSetupRunning,
                out var completedDownloadDirectory);
            if (!string.IsNullOrWhiteSpace(completedDownloadDirectory) && !_isSetupRunning())
            {
                RemoveCompletedDownloadDirectory(completedDownloadDirectory, _tempRoot);
            }

            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> CheckAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_installation is null || _currentVersion is null)
        {
            return null;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _repairReason = RefreshRepairReason();
            var needsRepair = _repairReason is not null;
            var assetName = $"{PackagingIdentity.PackageId}-{_installation.Channel}-Setup.exe";
            Update? candidate = null;
            var nextUri = Releases;
            var visited = new HashSet<string>(StringComparer.Ordinal) { Releases.AbsoluteUri };

            for (var page = 0; page < MaxReleasePages && nextUri is not null; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, nextUri);
                request.Headers.UserAgent.ParseAdd($"Uindosill/{_currentVersion.Text}");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                RequireOk(response);
                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var releases = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                if (releases.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException("GitHub returned an unexpected release response.");
                }

                foreach (var release in releases.RootElement.EnumerateArray())
                {
                    if (release.ValueKind != JsonValueKind.Object
                        || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                        || !release.TryGetProperty("prerelease", out var prerelease)
                        || prerelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                        || ReadString(release, "tag_name") is not { } tag
                        || ReleaseVersion.Parse(tag.StartsWith('v') ? tag[1..] : tag) is not { } version
                        || version.IsPrerelease != prerelease.GetBoolean()
                        || (version.IsPrerelease && !_currentVersion.IsPrerelease)
                        || !IsCandidateVersion(version, _currentVersion, candidate?.Version, needsRepair)
                        || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array
                        || assets.EnumerateArray().Any(IsLegacyPackage))
                    {
                        continue;
                    }

                    foreach (var asset in assets.EnumerateArray())
                    {
                        if (ReadUpdate(asset, assetName, tag, version, needsRepair) is { } update)
                        {
                            candidate = update;
                            break;
                        }
                    }
                }

                nextUri = TryGetNextReleasesPage(response, visited);
            }

            if (candidate is null || _verifiedUpdate != candidate)
            {
                ResetDownload();
            }

            _pending = candidate;
            return _pending?.Version.Text;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsCandidateVersion(
        ReleaseVersion candidate,
        ReleaseVersion current,
        ReleaseVersion? bestSoFar,
        bool needsRepair)
    {
        if (needsRepair)
        {
            if (candidate.CompareTo(current) < 0)
            {
                return false;
            }

            return bestSoFar is null || candidate.CompareTo(bestSoFar) > 0;
        }

        return candidate.CompareTo(bestSoFar ?? current) > 0;
    }

    private static Uri? TryGetNextReleasesPage(HttpResponseMessage response, HashSet<string> visited)
    {
        if (!response.Headers.TryGetValues("Link", out var headers))
        {
            return null;
        }

        foreach (var header in headers)
        {
            foreach (var entry in header.Split(','))
            {
                var segments = entry.Split(';');
                if (segments.Length < 2)
                {
                    continue;
                }

                var isNext = false;
                for (var i = 1; i < segments.Length; i++)
                {
                    var parameter = segments[i].Trim();
                    if (string.Equals(parameter, "rel=\"next\"", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(parameter, "rel=next", StringComparison.OrdinalIgnoreCase))
                    {
                        isNext = true;
                        break;
                    }
                }

                if (!isNext)
                {
                    continue;
                }

                var target = segments[0].Trim();
                if (target.Length < 3 || target[0] != '<' || target[^1] != '>')
                {
                    continue;
                }

                if (Uri.TryCreate(target[1..^1], UriKind.Absolute, out var next)
                    && IsHttps(next)
                    && string.Equals(next.Host, Releases.Host, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(next.AbsolutePath, Releases.AbsolutePath, StringComparison.Ordinal)
                    && visited.Add(next.AbsoluteUri))
                {
                    return next;
                }
            }
        }

        return null;
    }

    private static Update? ReadUpdate(
        JsonElement asset,
        string assetName,
        string tag,
        ReleaseVersion version,
        bool isRepair)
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

        return new Update(version, uri, length, Convert.FromHexString(digest[7..]), isRepair);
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
            || (name.StartsWith(PackagingIdentity.PackageId + "-", StringComparison.Ordinal)
                && name.EndsWith(".nupkg", StringComparison.Ordinal)));

    private static bool IsHttps(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0;

    public async Task DownloadAsync(IProgress<int>? progress, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var update = _pending ?? throw new InvalidOperationException("Check for an update before downloading.");

            if (_verifiedInstaller is not null && _downloadPath is not null && _verifiedUpdate == update)
            {
                progress?.Report(100);
                return;
            }

            ResetDownload();
            var directory = Directory.CreateTempSubdirectory(DownloadPrefix);
            _downloadPath = Path.Combine(directory.FullName, "Setup.exe");
            try
            {
                await using (var file = new FileStream(
                                 _downloadPath,
                                 FileMode.CreateNew,
                                 FileAccess.ReadWrite,
                                 FileShare.None,
                                 64 * 1024,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await DownloadWithResumeAsync(update, file, progress, ct).ConfigureAwait(false);
                }

                // Verify the file on disk, and keep it open without write or delete sharing from
                // verification until launch.
                _verifiedInstaller = new FileStream(
                    _downloadPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (_verifiedInstaller.Length != update.Size
                    || !CryptographicOperations.FixedTimeEquals(
                        await SHA256.HashDataAsync(_verifiedInstaller, ct).ConfigureAwait(false), update.Digest))
                {
                    throw new InvalidDataException("The installer failed its SHA-256 verification.");
                }

                _verifiedUpdate = update;
                progress?.Report(100);
            }
            catch
            {
                ResetDownload();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DownloadWithResumeAsync(
        Update update,
        FileStream file,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        var received = 0L;
        var lastProgress = 0;

        for (var attempt = 1; attempt <= _maxDownloadAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await OpenDownloadAsync(
                    update.Uri,
                    received > 0 ? received : null,
                    ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && received > 0)
                {
                    file.SetLength(0);
                    file.Position = 0;
                    received = 0;
                    lastProgress = 0;
                    if (attempt == _maxDownloadAttempts)
                    {
                        throw new InvalidDataException("The installer download could not resume from its partial file.");
                    }

                    await DelayRetryAsync(attempt, ct).ConfigureAwait(false);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    if (received <= 0 || !IsMatchingContentRange(response.Content.Headers.ContentRange, received, update.Size))
                    {
                        throw new InvalidDataException("The resumed installer range differs from the release metadata.");
                    }

                    if (response.Content.Headers.ContentLength is { } partLength
                        && partLength != update.Size - received)
                    {
                        throw new InvalidDataException("The installer size differs from the release metadata.");
                    }
                }
                else
                {
                    if (response.Content.Headers.ContentLength is { } contentLength
                        && contentLength != update.Size)
                    {
                        throw new InvalidDataException("The installer size differs from the release metadata.");
                    }

                    if (received > 0)
                    {
                        // Server ignored Range and restarted from byte 0.
                        file.SetLength(0);
                        file.Position = 0;
                        received = 0;
                        lastProgress = 0;
                    }
                }

                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                received = await CopyChunkAsync(
                    body,
                    file,
                    update.Size,
                    received,
                    progress,
                    lastProgress,
                    reported => lastProgress = reported,
                    ct).ConfigureAwait(false);

                if (received == update.Size)
                {
                    return;
                }

                if (attempt == _maxDownloadAttempts)
                {
                    throw new InvalidDataException("The installer download ended before all bytes arrived.");
                }
            }
            catch (DownloadReadException ex) when (attempt < _maxDownloadAttempts)
            {
                _ = ex;
                received = file.Position;
            }
            catch (DownloadReadException ex)
            {
                throw ex.InnerException!;
            }
            catch (TimeoutException) when (attempt < _maxDownloadAttempts)
            {
                received = file.Position;
            }
            catch (HttpRequestException ex) when (attempt < _maxDownloadAttempts && IsTransientStatus(ex.StatusCode))
            {
                received = file.Position;
            }

            await DelayRetryAsync(attempt, ct).ConfigureAwait(false);
        }

        throw new InvalidDataException("The installer download ended before all bytes arrived.");
    }

    private async Task<long> CopyChunkAsync(
        Stream source,
        Stream destination,
        long expectedBytes,
        long received,
        IProgress<int>? progress,
        int lastProgress,
        Action<int> updateProgress,
        CancellationToken ct)
    {
        var buffer = new byte[128 * 1024];
        while (true)
        {
            int count;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(_readTimeout);
                try
                {
                    count = await source.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("The installer download stalled.");
                }
                catch (IOException ex)
                {
                    throw new DownloadReadException(ex);
                }
            }

            if (count == 0)
            {
                return received;
            }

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
                updateProgress(percentage);
            }
        }
    }

    private async Task DelayRetryAsync(int attempt, CancellationToken ct)
    {
        if (_retryBaseDelay <= TimeSpan.Zero)
        {
            return;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(_retryBaseDelay.TotalMilliseconds * attempt), ct)
            .ConfigureAwait(false);
    }

    private static bool IsMatchingContentRange(ContentRangeHeaderValue? header, long expectedFrom, long expectedTotal) =>
        header is { HasRange: true, HasLength: true }
        && string.Equals(header.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
        && header.From == expectedFrom
        && header.Length == expectedTotal
        && header.To == expectedTotal - 1;

    private static bool IsTransientStatus(HttpStatusCode? status) =>
        status is null
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    private async Task<HttpResponseMessage> OpenDownloadAsync(Uri uri, long? rangeStart, CancellationToken ct)
    {
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Uindosill");
            if (rangeStart is > 0)
            {
                request.Headers.Range = new RangeHeaderValue(rangeStart, null);
            }

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK
                || (rangeStart is > 0
                    && response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable))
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
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests
            || (response.StatusCode == HttpStatusCode.Forbidden && HasExhaustedRateLimit(response)))
        {
            throw new HttpRequestException("GitHub API rate limit reached. Try again later.", null,
                response.StatusCode);
        }

        throw new HttpRequestException($"GitHub returned HTTP {(int)response.StatusCode}.", null,
            response.StatusCode);
    }

    private static bool HasExhaustedRateLimit(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
        && values.Any(value => string.Equals(value.Trim(), "0", StringComparison.Ordinal));

    public void ApplyAndRestart()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_installation is null || _currentVersion is null || _pending is null
                || _downloadPath is null || _verifiedInstaller is null || _verifiedUpdate != _pending)
            {
                throw new InvalidOperationException("Download and verify the installer before applying the update.");
            }

            if (_isSetupRunning())
            {
                throw new InvalidOperationException(
                    "Another Uindosill installer is already running. Wait for it to finish and try again.");
            }

            var logPath = _attemptStore.CreateLogPath(_pending.Version.Text);
            var setup = new ProcessStartInfo(_downloadPath) { UseShellExecute = false };
            setup.ArgumentList.Add("/VERYSILENT");
            setup.ArgumentList.Add("/SUPPRESSMSGBOXES");
            setup.ArgumentList.Add("/NORESTART");
            setup.ArgumentList.Add("/RESTARTAPP");
            setup.ArgumentList.Add($"/RESTARTEXITCODE={RestartRequiredExitCode}");
            setup.ArgumentList.Add($"/DIR={_installation.RootDirectory}");
            setup.ArgumentList.Add($"/LOG={logPath}");

            _attemptStore.Save(new UpdateAttempt(
                _pending.Version.Text,
                _currentVersion.Text,
                _installation.Channel,
                _pending.IsRepair,
                _installation.RootDirectory,
                logPath,
                DateTimeOffset.UtcNow,
                Path.GetDirectoryName(_downloadPath)));

            try
            {
                _startInstaller(setup);
            }
            catch
            {
                // Keep the verified installer on disk so the user can retry without re-downloading,
                // but remove the attempt record because Setup never started.
                _attemptStore.Clear();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void StartInstallerAndExit(ProcessStartInfo setup)
    {
        using var process = Process.Start(setup)
            ?? throw new InvalidOperationException("Windows did not start the installer.");
        Environment.Exit(0);
    }

    private string? RefreshRepairReason()
    {
        if (_installation is null || _currentVersion is null)
        {
            return null;
        }

        return _installation.CheckDiskHealth
            ? PackagingIdentity.CheckInstallationHealth(_installation.RootDirectory, _isSetupRunning)
            : _installation.RepairReason;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gate.Wait();
        try
        {
            ResetDownload();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private void ResetDownload()
    {
        _verifiedInstaller?.Dispose();
        _verifiedInstaller = null;
        _verifiedUpdate = null;
        if (_downloadPath is { } path)
        {
            RemoveDownload(Path.GetDirectoryName(path)!);
            _downloadPath = null;
        }
    }

    internal static void RemoveStaleDownloads() => RemoveStaleDownloads(DefaultStaleDownloadAge, null);

    internal static void RemoveStaleDownloads(TimeSpan maxAge, string? tempRoot = null)
    {
        try
        {
            var cutoff = DateTime.UtcNow - maxAge;
            var root = tempRoot ?? Path.GetTempPath();
            foreach (var directory in new DirectoryInfo(root).EnumerateDirectories(DownloadPrefix + "*"))
            {
                if (directory.LastWriteTimeUtc <= cutoff
                    && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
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

    private static void RemoveCompletedDownloadDirectory(string directory, string tempRoot)
    {
        try
        {
            if (!UpdateAttemptStore.IsDirectChildPath(tempRoot, directory))
            {
                return;
            }

            var info = new DirectoryInfo(directory);
            if (info.Exists
                && info.Name.StartsWith(DownloadPrefix, StringComparison.Ordinal)
                && (info.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                RemoveDownload(info.FullName);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void RemoveDownload(string directory)
    {
        try
        {
            var setupPath = Path.Combine(directory, "Setup.exe");
            if (File.Exists(setupPath) && (File.GetAttributes(setupPath) & FileAttributes.ReparsePoint) == 0)
            {
                File.Delete(setupPath);
            }

            Directory.Delete(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Setup may still have the file open during a restart.
        }
    }

    private sealed class DownloadReadException(IOException inner) : Exception(inner.Message, inner);

    private sealed record Update(ReleaseVersion Version, Uri Uri, long Size, byte[] Digest, bool IsRepair)
    {
        public bool Equals(Update? other) =>
            other is not null
            && Version.CompareTo(other.Version) == 0
            && string.Equals(Version.Text, other.Version.Text, StringComparison.Ordinal)
            && Uri == other.Uri
            && Size == other.Size
            && IsRepair == other.IsRepair
            && Digest.AsSpan().SequenceEqual(other.Digest);

        public override int GetHashCode() => HashCode.Combine(Version.Text, Uri, Size, IsRepair);
    }
}
