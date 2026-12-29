namespace Parakeet.App.Services;

/// <summary>The reconciled outcome of an update that ran before the current launch.</summary>
public enum UpdateOutcomeKind
{
    Failed,
    RebootRequired,
}

/// <summary>A user-facing summary of a previous update attempt that needs attention.</summary>
public sealed record UpdateAttemptOutcome(
    UpdateOutcomeKind Kind,
    string TargetVersion,
    string Message,
    string? LogPath);

/// <summary>
/// Whether a newer build of this application exists, and the two steps that install one.
/// </summary>
/// <remarks><see cref="CheckAsync"/> remembers the release selected for the subsequent
/// download and restart. The window can exercise that sequence without network access.</remarks>
public interface IAppUpdater
{
    /// <summary>
    /// False when this build did not arrive through the installer — a developer's <c>dotnet run</c>,
    /// or the CLI zip unpacked by hand. Nothing below may be called then; there is no install for
    /// an update to replace.
    /// </summary>
    bool IsInstalled { get; }

    /// <summary>The installed channel (<c>win</c> or <c>win-cuda</c>), or null when not installed.</summary>
    string? Channel { get; }

    /// <summary>What this build calls itself. Shown whether or not an update exists.</summary>
    string CurrentVersion { get; }

    /// <summary>True when the installed copy appears incomplete or interrupted and should be repaired.</summary>
    bool NeedsRepair { get; }

    /// <summary>Why <see cref="NeedsRepair"/> is true, or null when the install looks intact.</summary>
    string? RepairReason { get; }

    /// <summary>True when a verified installer for the pending version is already on disk and ready to run.</summary>
    bool HasVerifiedInstaller { get; }

    /// <summary>
    /// Reconciles any previously launched update attempt once and returns an outcome if the user
    /// needs to know about a failure or required Windows restart.
    /// </summary>
    UpdateAttemptOutcome? ConsumePreviousOutcome();

    /// <summary>
    /// Checks GitHub Releases. Returns the version to install or repair, or null when current and intact.
    /// </summary>
    Task<string?> CheckAsync(CancellationToken ct);

    /// <summary>Downloads what <see cref="CheckAsync"/> last found. Progress is 0 to 100.</summary>
    Task DownloadAsync(IProgress<int>? progress, CancellationToken ct);

    /// <summary>
    /// Starts the verified installer and exits the app. Setup restarts the app after installing.
    /// </summary>
    void ApplyAndRestart();
}
