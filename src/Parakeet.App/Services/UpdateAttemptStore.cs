using System.Globalization;
using System.Text;
using System.Text.Json;
using Parakeet.Core.Models;

namespace Parakeet.App.Services;

/// <summary>
/// Persists in-progress update attempts and reconciles their outcome on the next launch using the
/// installed version, installation health, and Inno Setup's log file.
/// </summary>
internal sealed class UpdateAttemptStore
{
    private const string AttemptFileName = "update-attempt.json";
    private const string LogFolderName = "update-logs";
    private const int MaxRetainedLogs = 5;
    private const int MaxLogTailBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _dataRoot;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<DateTimeOffset> _bootTimeUtc;

    internal UpdateAttemptStore(
        string? dataRoot = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<DateTimeOffset>? bootTimeUtc = null)
    {
        _dataRoot = dataRoot ?? UserDataPaths.RootDirectory();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _bootTimeUtc = bootTimeUtc ?? DefaultBootTimeUtc;
    }

    internal string AttemptPath => Path.Combine(_dataRoot, AttemptFileName);

    internal string LogDirectory => Path.Combine(_dataRoot, LogFolderName);

    internal string CreateLogPath(string targetVersion)
    {
        Directory.CreateDirectory(LogDirectory);
        PruneOldLogs();

        var safeVersion = SanitizeFileToken(targetVersion);
        var stamp = _utcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return Path.Combine(LogDirectory, $"update-{safeVersion}-{stamp}-{suffix}.log");
    }

    internal void Save(UpdateAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        try
        {
            Directory.CreateDirectory(_dataRoot);
            var tempPath = $"{AttemptPath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(attempt, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, AttemptPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Persisting the attempt improves post-exit diagnostics; a read-only data root must not
            // prevent applying a verified update.
        }
    }

    internal UpdateAttempt? Load()
    {
        try
        {
            if (!File.Exists(AttemptPath))
            {
                return null;
            }

            var json = File.ReadAllText(AttemptPath, Encoding.UTF8);
            var attempt = JsonSerializer.Deserialize<UpdateAttempt>(json, JsonOptions);
            if (attempt is null || string.IsNullOrWhiteSpace(attempt.TargetVersion)
                || string.IsNullOrWhiteSpace(attempt.InstallRoot))
            {
                Clear();
                return null;
            }

            return attempt;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Clear();
            return null;
        }
    }

    internal void Clear()
    {
        try
        {
            if (File.Exists(AttemptPath))
            {
                File.Delete(AttemptPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Reconciles a previously launched update attempt against the current running installation.
    /// Returns null when no attempt was recorded, when Setup is still running without a failure
    /// signal, or when the update succeeded cleanly.
    /// </summary>
    internal UpdateAttemptOutcome? Reconcile(
        DesktopInstallation installation,
        ReleaseVersion currentVersion,
        Func<bool>? isSetupRunning,
        out string? completedDownloadDirectory)
    {
        completedDownloadDirectory = null;
        var attempt = Load();
        if (attempt is null)
        {
            return null;
        }

        if (!PathsEqual(attempt.InstallRoot, installation.RootDirectory))
        {
            return null;
        }

        var setupRunning = (isSetupRunning ?? PackagingIdentity.IsSetupRunning)();
        var repairReason = installation.CheckDiskHealth
            ? PackagingIdentity.CheckInstallationHealth(installation.RootDirectory, isSetupRunning)
            : installation.RepairReason;
        var pendingStillPresent = installation.CheckDiskHealth
            && (Path.Exists(Path.Combine(installation.RootDirectory, PackagingIdentity.PendingInventoryFile))
                || Path.Exists(Path.Combine(installation.RootDirectory, PackagingIdentity.PendingInventoryTempFile)));
        var logPath = ResolveSafeLogPath(attempt.LogPath);
        var logState = InspectLog(logPath);
        var target = ReleaseVersion.Parse(attempt.TargetVersion);
        var reachedTarget = target is not null && currentVersion.CompareTo(target) >= 0;
        var rebootedSinceAttempt = _bootTimeUtc() > attempt.StartedUtc + TimeSpan.FromSeconds(5);
        var existingLogPath = logPath is not null && File.Exists(logPath)
            ? logPath
            : null;

        if (logState.RebootRequired && !rebootedSinceAttempt)
        {
            // Keep the attempt until Windows restarts so a reopen before reboot keeps the notice.
            var rebootMessage = attempt.IsRepair
                ? $"Repairing version {attempt.TargetVersion} requires restarting Windows to finish. "
                  + "Restart Windows, then open Uindosill."
                : $"Updating to version {attempt.TargetVersion} requires restarting Windows to finish. "
                  + "Restart Windows, then open Uindosill.";
            if (existingLogPath is not null)
            {
                rebootMessage += $" Setup log: {existingLogPath}";
            }

            return new UpdateAttemptOutcome(
                UpdateOutcomeKind.RebootRequired,
                attempt.TargetVersion,
                rebootMessage,
                existingLogPath);
        }

        if (logState.Failed || (logState.Unchanged && (!reachedTarget || attempt.IsRepair)))
        {
            Clear();
            return new UpdateAttemptOutcome(
                UpdateOutcomeKind.Failed,
                attempt.TargetVersion,
                BuildFailureMessage(attempt, repairReason, logState.Unchanged, existingLogPath),
                existingLogPath);
        }

        // A healthy installation at or above the target version with no pending marker and no
        // failure/reboot signal succeeded — even if Setup's mutex is still closing after /RESTARTAPP
        // or the Inno log is missing or localized.
        if (repairReason is null && !pendingStillPresent && reachedTarget)
        {
            Clear();
            completedDownloadDirectory = attempt.DownloadDirectory;
            return null;
        }

        if (setupRunning && !logState.Closed)
        {
            return null;
        }

        Clear();
        return new UpdateAttemptOutcome(
            UpdateOutcomeKind.Failed,
            attempt.TargetVersion,
            BuildFailureMessage(attempt, repairReason, logState.Unchanged, existingLogPath),
            existingLogPath);
    }

    private static string BuildFailureMessage(
        UpdateAttempt attempt,
        string? repairReason,
        bool unchanged,
        string? logPath)
    {
        var action = attempt.IsRepair
            ? $"The repair for version {attempt.TargetVersion} did not finish."
            : $"The update to version {attempt.TargetVersion} did not finish.";

        var detail = repairReason is not null
            ? $"{repairReason} Check for updates to repair this installation."
            : unchanged
                ? "Your previous installation is unchanged."
                : "Try installing the update again.";

        return logPath is null
            ? $"{action} {detail}"
            : $"{action} {detail} Setup log: {logPath}";
    }

    private string? ResolveSafeLogPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !IsDirectChildPath(LogDirectory, candidate))
        {
            return null;
        }

        try
        {
            if (File.Exists(candidate)
                && (File.GetAttributes(candidate) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                return null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return Path.GetFullPath(candidate);
    }

    internal static bool IsDirectChildPath(string parentDirectory, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
            var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var actualParent = Path.GetDirectoryName(candidate);
            if (actualParent is null)
            {
                return false;
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(
                Path.TrimEndingDirectorySeparator(actualParent),
                parent,
                comparison);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static LogInspection InspectLog(string? logPath)
    {
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
        {
            return default;
        }

        try
        {
            using var stream = new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxLogTailBytes)
            {
                stream.Seek(-MaxLogTailBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();

            var succeeded = text.Contains("Installation process succeeded.", StringComparison.OrdinalIgnoreCase);
            var rebootRequired = text.Contains("Need to restart Windows? Yes", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Restarting the computer", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Setup needs to restart", StringComparison.OrdinalIgnoreCase);
            var failed = text.Contains("was not updated.", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Rolling back changes.", StringComparison.OrdinalIgnoreCase)
                || text.Contains("could not be fully restored", StringComparison.OrdinalIgnoreCase)
                || text.Contains("PrepareToInstall failed", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Exception message:", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Got EAbort", StringComparison.OrdinalIgnoreCase);
            var closed = text.Contains("Log closed.", StringComparison.OrdinalIgnoreCase);
            var unchanged = text.Contains("previous application files are unchanged.", StringComparison.OrdinalIgnoreCase)
                || text.Contains("installed version is unchanged.", StringComparison.OrdinalIgnoreCase);

            return new LogInspection(succeeded, rebootRequired, failed, closed, unchanged);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private void PruneOldLogs()
    {
        try
        {
            var logs = new DirectoryInfo(LogDirectory)
                .EnumerateFiles("update-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaxRetainedLogs - 1)
                .ToList();
            foreach (var file in logs)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string SanitizeFileToken(string value)
    {
        var chars = value.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' ? ch : '_').ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }

    private static DateTimeOffset DefaultBootTimeUtc() =>
        DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    private readonly record struct LogInspection(
        bool Succeeded,
        bool RebootRequired,
        bool Failed,
        bool Closed,
        bool Unchanged);
}

internal sealed record UpdateAttempt(
    string TargetVersion,
    string PreviousVersion,
    string Channel,
    bool IsRepair,
    string InstallRoot,
    string LogPath,
    DateTimeOffset StartedUtc,
    string? DownloadDirectory = null);
