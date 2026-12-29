using System.Security.Cryptography;
using System.Text.Json;
using Parakeet.Core.Models;
using Parakeet.Engine.Python;

namespace Parakeet.App.Services;

/// <summary>Offers to remove independently selected data from the default profile during uninstall.</summary>
internal static class UninstallCleanup
{
    private const string SettingsFile = "settings.json";
    private const string TokenProperty = "huggingFaceToken";
    private const long MaximumSettingsBytes = 64L * 1024 * 1024;
    private const FileAttributes PathTypeMask = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [Flags]
    internal enum Choice
    {
        Keep = 0,
        Downloads = 1,
        Preferences = 2,
        Token = 4,
    }

    internal sealed record DownloadPin(string RelativePath, long Bytes, string Sha256);

    internal sealed record FileEntry(string Path, long Bytes, DateTime LastWriteTimeUtc)
    {
        internal bool IsUnchanged() => ReadFile(Path) == this;
    }

    internal sealed record Download(FileEntry File, string Sha256);

    internal sealed record Settings(FileEntry File, bool HasPreferences, bool HasToken);

    internal sealed record Plan(string Root, IReadOnlyList<Download> Downloads, IReadOnlyList<Settings> Settings)
    {
        internal Choice Ask(Func<string, string, bool> confirm)
        {
            var choices = Choice.Keep;
            if (Downloads.Count > 0 && Confirm(UninstallPrompt.Downloads(Downloads.Sum(item => item.File.Bytes), Root)))
            {
                choices |= Choice.Downloads;
            }

            if (Settings.Any(item => item.HasPreferences) && Confirm(UninstallPrompt.Preferences(Root)))
            {
                choices |= Choice.Preferences;
            }

            if (Settings.Any(item => item.HasToken) && Confirm(UninstallPrompt.Token(Root)))
            {
                choices |= Choice.Token;
            }

            return choices;

            bool Confirm((string Caption, string Message) question) => confirm(question.Caption, question.Message);
        }

        /// <summary>Removes selected files, returning false if any selected operation could not finish.</summary>
        internal bool Apply(Choice choices)
        {
            var complete = true;
            if (choices.HasFlag(Choice.Downloads))
            {
                foreach (var download in Downloads)
                {
                    complete &= TryApply(() => RemoveDownload(download));
                }
            }

            foreach (var settings in Settings)
            {
                var preferences = settings.HasPreferences && choices.HasFlag(Choice.Preferences);
                var token = settings.HasToken && choices.HasFlag(Choice.Token);
                if (preferences || token)
                {
                    complete &= TryApply(() => RemoveSettings(settings.File, preferences, token));
                }
            }

            return complete;
        }
    }

    internal static void Run(string installRoot)
    {
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (profile.Length == 0)
            {
                return;
            }

            var root = Path.Combine(profile, UserDataPaths.DirectoryName);
            var plan = Inspect(root, installRoot, DownloadPins());
            if (plan is not null && !plan.Apply(plan.Ask(UninstallPrompt.Ask)))
            {
                UninstallPrompt.Warn("Uindosill — cleanup incomplete", UninstallPrompt.Incomplete(plan.Root));
            }
        }
        catch
        {
            // An unavailable dialog or profile must leave uninstall usable.
        }
    }

    internal static Plan? Inspect(string userDataRoot, string installRoot, IEnumerable<DownloadPin> pins)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDataRoot));
        var install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        if (!string.Equals(Path.GetFileName(root), UserDataPaths.DirectoryName, PathComparison)
            || IsUnderOrEqual(root, install) || IsUnderOrEqual(install, root)
            || !HasSafePath(root, FileAttributes.Directory))
        {
            return null;
        }

        var downloads = new List<Download>();
        var models = Path.Combine(root, "models");
        foreach (var pin in pins)
        {
            if (Path.IsPathRooted(pin.RelativePath) || HasUnsafeComponent(pin.RelativePath))
            {
                continue;
            }

            var path = Path.GetFullPath(Path.Combine(root, pin.RelativePath));
            if (IsUnderOrEqual(path, models)
                && ReadFile(path) is { } file && file.Bytes == pin.Bytes)
            {
                downloads.Add(new Download(file, pin.Sha256));
            }
        }

        var settings = new List<Settings>();
        foreach (var name in new[] { SettingsFile, SettingsFile + ".tmp" })
        {
            if (ReadFile(Path.Combine(root, name)) is { } file)
            {
                settings.Add(ReadSettings(file));
            }
        }

        return new Plan(root, downloads, settings);
    }

    internal static IEnumerable<DownloadPin> DownloadPins(Func<CudaPackManifest>? readCudaManifest = null)
    {
        var catalogue = ModelCatalog.Default.Models;
        foreach (var model in catalogue)
        {
            foreach (var pin in ModelPins(Path.Combine("models", model.DirectoryName ?? string.Empty), model))
            {
                yield return pin;
            }
        }

        yield return new DownloadPin(Path.Combine("models", RetiredSpeechModels.Parakeet), 1_441_046_400,
            "8ba47343e1e919895aca90e099150a01ed203ee0942d8ed31e27295efc5abb22");
        yield return new DownloadPin(Path.Combine("models", RetiredSpeechModels.ParakeetJapanese), 927_021_280,
            "e4de4f3e7d7f255edb8606d954fbe83e0df61b0f88839e8af7e53b0ea52dec8b");

        if (TryReadCudaManifest(readCudaManifest) is { } cuda)
        {
            var directory = Path.Combine("models", CudaPackInstaller.PartsDirectoryName);
            foreach (var part in cuda.Parts)
            {
                yield return new DownloadPin(Path.Combine(directory, part.FileName), part.SizeBytes, part.Sha256);
                yield return new DownloadPin(Path.Combine(directory + ".part", part.FileName), part.SizeBytes, part.Sha256);
            }

            yield return new DownloadPin(Path.Combine(directory, cuda.ArchiveName), cuda.ArchiveBytes, cuda.ArchiveSha256);
        }
    }

    private static CudaPackManifest? TryReadCudaManifest(Func<CudaPackManifest>? readManifest)
    {
        try
        {
            return readManifest is null ? CudaPackManifest.Shipped : readManifest();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or JsonException or PythonSidecarException)
        {
            return null;
        }
    }

    private static IEnumerable<DownloadPin> ModelPins(string directory, ModelDescriptor model)
    {
        foreach (var file in model.Files)
        {
            if (file is { SizeBytes: { } bytes, Sha256: { } hash })
            {
                yield return new DownloadPin(Path.Combine(directory, file.FileName), bytes, hash);
            }
        }
    }

    private static Settings ReadSettings(FileEntry file)
    {
        try
        {
            using var document = ReadSettingsDocument(file);
            var properties = document.RootElement.EnumerateObject().ToArray();
            return new Settings(file, properties.Length == 0 || properties.Any(property => !property.NameEquals(TokenProperty)),
                properties.Any(property => property.NameEquals(TokenProperty)));
        }
        catch (Exception exception) when (IsSettingsAccessError(exception))
        {
            // Ask both questions about an unreadable file. Independent removal still requires
            // readable JSON, so a failure cannot discard the other choice's data.
            return new Settings(file, HasPreferences: true, HasToken: true);
        }
    }

    private static bool RemoveDownload(Download download)
    {
        var file = download.File;
        if (!file.IsUnchanged())
        {
            return false;
        }

        using (var stream = File.OpenRead(file.Path))
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), download.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return RemoveFile(file);
    }

    private static bool RemoveSettings(FileEntry file, bool preferences, bool token)
    {
        if (preferences && token)
        {
            return RemoveFile(file);
        }

        if (!file.IsUnchanged())
        {
            return false;
        }

        using var document = ReadSettingsDocument(file);
        var retained = document.RootElement.EnumerateObject()
            .Where(property => property.NameEquals(TokenProperty) ? !token : !preferences)
            .ToArray();
        if (retained.Length == 0)
        {
            return RemoveFile(file);
        }

        var temporary = Path.Combine(Path.GetDirectoryName(file.Path)!, Path.GetRandomFileName());
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new Utf8JsonWriter(stream);
                writer.WriteStartObject();
                foreach (var property in retained)
                {
                    property.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            if (!file.IsUnchanged() || !HasSafePath(temporary, 0))
            {
                return false;
            }

            File.Move(temporary, file.Path, overwrite: true);
            return true;
        }
        finally
        {
            if (created && HasSafePath(temporary, 0))
            {
                File.Delete(temporary);
            }
        }
    }

    private static JsonDocument ReadSettingsDocument(FileEntry file)
    {
        using var stream = File.OpenRead(file.Path);
        if (stream.Length > MaximumSettingsBytes)
        {
            throw new IOException("The settings file is too large to inspect safely.");
        }

        using var reader = new StreamReader(stream);
        return JsonDocument.Parse(reader.ReadToEnd());
    }

    private static bool RemoveFile(FileEntry file)
    {
        if (!file.IsUnchanged())
        {
            return false;
        }

        File.Delete(file.Path);
        return true;
    }

    private static bool TryApply(Func<bool> action)
    {
        try
        {
            return action();
        }
        catch (Exception exception) when (IsSettingsAccessError(exception))
        {
            return false;
        }
    }

    private static bool IsSettingsAccessError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException;

    private static FileEntry? ReadFile(string path)
    {
        if (!HasSafePath(path, 0))
        {
            return null;
        }

        try
        {
            var file = new FileInfo(path);
            return new FileEntry(path, file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool HasSafePath(string path, FileAttributes expectedType)
    {
        var root = Path.GetPathRoot(path)!;
        var components = path[root.Length..].Split(Path.DirectorySeparatorChar);
        if (HasUnsafeComponent(path[root.Length..]))
        {
            return false;
        }

        try
        {
            var current = root;
            for (var index = 0; index < components.Length; index++)
            {
                current = Path.Combine(current, components[index]);
                var type = index == components.Length - 1 ? expectedType : FileAttributes.Directory;
                if ((File.GetAttributes(current) & PathTypeMask) != type)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasUnsafeComponent(string relativePath) => relativePath.Split('/', '\\').Any(component =>
        component.Length == 0 || component.EndsWith(' ') || component.EndsWith('.')
        || component.Contains(':') || component.Contains('\0'));

    private static bool IsUnderOrEqual(string candidate, string ancestor) =>
        string.Equals(candidate, ancestor, PathComparison)
        || candidate.StartsWith(Path.EndsInDirectorySeparator(ancestor) ? ancestor : ancestor + Path.DirectorySeparatorChar,
            PathComparison);
}
