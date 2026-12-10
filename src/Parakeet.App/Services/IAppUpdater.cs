namespace Parakeet.App.Services;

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

    /// <summary>What this build calls itself. Shown whether or not an update exists.</summary>
    string CurrentVersion { get; }

    /// <summary>
    /// One HTTPS request. Returns the newer version's number, or null when this build is current.
    /// </summary>
    Task<string?> CheckAsync(CancellationToken ct);

    /// <summary>Downloads what <see cref="CheckAsync"/> last found. Progress is 0 to 100.</summary>
    Task DownloadAsync(IProgress<int>? progress, CancellationToken ct);

    /// <summary>
    /// Starts the verified installer and exits the app. Setup restarts the app after installing.
    /// </summary>
    void ApplyAndRestart();
}
