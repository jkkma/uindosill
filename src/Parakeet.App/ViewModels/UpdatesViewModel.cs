using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Parakeet.App.Services;

namespace Parakeet.App.ViewModels;

/// <summary>
/// The update check, the notice it produces, and the one setting that switches it off.
/// </summary>
/// <remarks>
/// <para>
/// The shape is fixed by a decision rather than by taste (<c>docs/PHASES.md</c>, *Decisions taken
/// 2026-08-16*, item 4): one HTTPS request to GitHub Releases at launch, a visible notice when
/// there is something newer, download and restart <b>only</b> on a click, and a setting that turns
/// the check off.
/// </para>
/// <para>
/// That launch request is the only thing this application does on the network without being asked,
/// and the README and the notice below both say so.
/// </para>
/// </remarks>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly IAppUpdater _updater;
    private readonly AppSettingsStore _settings;
    private readonly Func<Task>? _shutdown;
    private CancellationTokenSource? _activeOperationCts;
    private Task? _launchCheck;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(CanCheck))]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(CanCheck))]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(ShowBanner))]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private bool _isDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(CanCheck))]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(ShowBanner))]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private bool _isApplying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private int _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateAvailable))]
    [NotifyPropertyChangedFor(nameof(IsRepairAvailable))]
    [NotifyPropertyChangedFor(nameof(CanInstall))]
    [NotifyPropertyChangedFor(nameof(Notice))]
    [NotifyPropertyChangedFor(nameof(InstallActionLabel))]
    [NotifyPropertyChangedFor(nameof(ShowBanner))]
    [NotifyPropertyChangedFor(nameof(BannerText))]
    private string? _availableVersion;

    private bool _checkOnLaunch;
    private bool _closing;
    private bool _showErrorBanner;
    private string? _bannerError;
    private bool _rebootRequired;
    private string? _pendingPreviousFailure;

    /// <summary>
    /// <see cref="_shutdownAttempted"/> is set before awaiting shutdown so a partial failure never
    /// falsely claims nothing changed and disables further checks; <see cref="_shutdownSucceeded"/>
    /// is set only after shutdown completes cleanly so a failed shutdown can never be bypassed on
    /// retry.
    /// </summary>
    private bool _shutdownAttempted;
    private bool _shutdownSucceeded;

    public UpdatesViewModel(IAppUpdater updater, AppSettingsStore? settings = null, Func<Task>? shutdown = null)
    {
        ArgumentNullException.ThrowIfNull(updater);

        _updater = updater;
        _settings = settings ?? new AppSettingsStore();
        _shutdown = shutdown;
        _checkOnLaunch = _settings.Load().CheckForUpdatesOnLaunch;

        if (!updater.IsInstalled)
        {
            _status = "Automatic updates require an installed copy. Download a newer version from the project's releases page.";
            return;
        }

        var previousOutcome = _updater.ConsumePreviousOutcome();
        if (previousOutcome is not null)
        {
            _status = previousOutcome.Message;
            _bannerError = previousOutcome.Message;
            _showErrorBanner = true;
            _rebootRequired = previousOutcome.Kind == UpdateOutcomeKind.RebootRequired;
            _pendingPreviousFailure = previousOutcome.Kind == UpdateOutcomeKind.Failed
                ? previousOutcome.Message
                : null;
        }
        else if (_updater.NeedsRepair)
        {
            var reason = _updater.RepairReason ?? "This installation is incomplete.";
            _status = $"{reason} Check for updates to repair this installation.";
            _bannerError = _status;
            _showErrorBanner = true;
        }
        else
        {
            _status = "No check has run yet.";
        }
    }

    /// <summary>What this build calls itself, shown whether or not anything newer exists.</summary>
    public string CurrentVersion => _updater.CurrentVersion;

    /// <summary>The installed release channel (<c>win</c> or <c>win-cuda</c>), or null when not installed.</summary>
    public string? Channel => _updater.Channel;

    /// <summary>
    /// The version line at the top of the tab, or empty for a build that has no version to state.
    /// </summary>
    public string VersionLine => IsSupported ? $"This is version {CurrentVersion}." : string.Empty;

    /// <summary>Whether <see cref="VersionLine"/> has anything to say.</summary>
    public bool HasVersionLine => VersionLine.Length > 0;

    /// <summary>False for a build that did not arrive through the installer.</summary>
    public bool IsSupported => _updater.IsInstalled;

    /// <summary>True when the installed copy looks interrupted or incomplete and should be repaired.</summary>
    public bool NeedsRepair => IsSupported && _updater.NeedsRepair;

    public bool IsBusy => IsChecking || IsDownloading || IsApplying;

    public bool IsUpdateAvailable => AvailableVersion is not null;

    public bool IsRepairAvailable => IsUpdateAvailable && NeedsRepair;

    public bool CanCheck => IsSupported && !IsBusy && !_closing && !_shutdownAttempted;

    public bool CanInstall =>
        IsSupported
        && !IsBusy
        && !_closing
        && IsUpdateAvailable
        && (!_shutdownAttempted || (_shutdownSucceeded && _updater.HasVerifiedInstaller));

    public bool CanCancel => (IsChecking || IsDownloading) && !IsApplying && !_closing;

    public bool ShowBanner =>
        IsSupported
        && (IsUpdateAvailable || IsDownloading || IsApplying || NeedsRepair || _showErrorBanner);

    public string InstallActionLabel
    {
        get
        {
            var isSameVersionRepair = IsRepairAvailable
                && string.Equals(AvailableVersion, CurrentVersion, StringComparison.Ordinal);
            if (_updater.HasVerifiedInstaller && IsUpdateAvailable)
            {
                return isSameVersionRepair ? "Restart and repair" : "Restart and install";
            }

            return isSameVersionRepair ? "Repair and restart" : "Download and restart";
        }
    }

    /// <summary>The update-availability text. Empty when no release is currently offered.</summary>
    public string Notice
    {
        get
        {
            if (AvailableVersion is not { } version)
            {
                return string.Empty;
            }

            if (NeedsRepair)
            {
                return string.Equals(version, CurrentVersion, StringComparison.Ordinal)
                    ? $"This installation is incomplete. Reinstall version {version} to repair it."
                    : $"This installation is incomplete. Update to version {version} to repair it.";
            }

            return $"Version {version} is available. This is {CurrentVersion}.";
        }
    }

    /// <summary>What the window-level update banner shows across every tab.</summary>
    public string BannerText
    {
        get
        {
            if (IsApplying)
            {
                return "Installing the update. Uindosill will reopen when setup finishes.";
            }

            if (IsDownloading)
            {
                return Progress > 0
                    ? $"Downloading and verifying version {AvailableVersion}… {Progress}%"
                    : $"Downloading and verifying version {AvailableVersion}…";
            }

            if (_showErrorBanner)
            {
                return _bannerError ?? Status;
            }

            if (IsUpdateAvailable)
            {
                return Notice;
            }

            return NeedsRepair ? Status : string.Empty;
        }
    }

    /// <summary>
    /// Whether the one unprompted network request happens at all. Written through on every change,
    /// because a setting that is only saved on a clean exit is a setting that does not hold.
    /// </summary>
    public bool CheckOnLaunch
    {
        get => _checkOnLaunch;
        set
        {
            if (!SetProperty(ref _checkOnLaunch, value))
            {
                return;
            }

            if (!_settings.Update(current => current with { CheckForUpdatesOnLaunch = value }))
            {
                Status = $"That setting could not be saved to {_settings.Path}, so it will go back to "
                    + "its previous value the next time Uindosill starts.";
            }
        }
    }

    /// <summary>
    /// The launch check. Does nothing at all when the setting is off, this is not an installed
    /// copy, or a Windows restart is already pending from a previous update.
    /// </summary>
    public async Task CheckOnLaunchAsync(CancellationToken ct = default)
    {
        if (!CheckOnLaunch || !IsSupported || _closing || _shutdownAttempted || _rebootRequired
            || _launchCheck is { IsCompleted: false })
        {
            return;
        }

        // Publish the wait handle before the check can raise binding notifications.
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launchCheck = finished.Task;
        try
        {
            await CheckInternalAsync(ct, isLaunchCheck: true).ConfigureAwait(true);
        }
        finally
        {
            finished.SetResult();
        }
    }

    /// <remarks>
    /// No <c>CanExecute</c> on the attribute, and the button binds <see cref="CanCheck"/> to
    /// <c>IsEnabled</c> instead — which is how every other button in this window is gated.
    /// </remarks>
    [RelayCommand]
    private Task Check() => CheckInternalAsync(CancellationToken.None, isLaunchCheck: false);

    [RelayCommand]
    private void Cancel() => _activeOperationCts?.Cancel();

    /// <summary>
    /// Stops any in-flight check or download and prevents any further update launch once window
    /// shutdown has started.
    /// </summary>
    internal void CancelForClose()
    {
        _closing = true;
        _activeOperationCts?.Cancel();
        NotifyStateChanged();
    }

    internal async Task WaitForCancellationAsync()
    {
        await WaitQuietlyAsync(_launchCheck).ConfigureAwait(true);
        await WaitQuietlyAsync(CheckCommand.ExecutionTask).ConfigureAwait(true);
        await WaitQuietlyAsync(InstallCommand.ExecutionTask).ConfigureAwait(true);
    }

    private static async Task WaitQuietlyAsync(Task? task)
    {
        if (task is null || task.IsCompleted)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(true);
        }
#pragma warning disable CA1031 // Shutdown only waits for cancelled update work to settle.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private async Task CheckInternalAsync(CancellationToken ct, bool isLaunchCheck)
    {
        if (!CanCheck)
        {
            return;
        }

        if (!isLaunchCheck)
        {
            _rebootRequired = false;
            _pendingPreviousFailure = null;
            SetBannerError(null);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeOperationCts = cts;
        try
        {
            IsChecking = true;
            Progress = 0;
            AvailableVersion = null;
            Status = "Checking for updates…";
            cts.Token.ThrowIfCancellationRequested();
            var available = await _updater.CheckAsync(cts.Token).ConfigureAwait(true);
            cts.Token.ThrowIfCancellationRequested();
            AvailableVersion = available;
            NotifyStateChanged();

            if (AvailableVersion is not null)
            {
                if (isLaunchCheck && _pendingPreviousFailure is not null)
                {
                    var combined = $"{_pendingPreviousFailure} Choose {InstallActionLabel} to try again.";
                    SetBannerError(combined);
                    Status = combined;
                }
                else
                {
                    SetBannerError(null);
                    Status = Notice;
                }
            }
            else if (NeedsRepair)
            {
                var reason = _updater.RepairReason ?? "This installation is incomplete.";
                var message = $"{reason} No matching installer was found on GitHub to repair version "
                    + $"{CurrentVersion}. Download the installer from the releases page.";
                SetBannerError(message);
                Status = message;
            }
            else if (isLaunchCheck && _pendingPreviousFailure is not null)
            {
                SetBannerError(_pendingPreviousFailure);
                Status = _pendingPreviousFailure;
            }
            else
            {
                SetBannerError(null);
                Status = $"Up to date: this is {CurrentVersion}.";
            }
        }
        catch (OperationCanceledException)
        {
            if (isLaunchCheck && _pendingPreviousFailure is not null)
            {
                SetBannerError(_pendingPreviousFailure);
                Status = _pendingPreviousFailure;
            }
            else
            {
                Status = "The check was cancelled.";
            }
        }
#pragma warning disable CA1031 // A failed update check must never be more than a line of text.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (isLaunchCheck && _pendingPreviousFailure is not null)
            {
                SetBannerError(_pendingPreviousFailure);
                Status = _pendingPreviousFailure;
            }
            else
            {
                // Offline, rate-limited, or GitHub is down. None of that stops the product working.
                Status = $"Could not check for updates: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_activeOperationCts, cts))
            {
                _activeOperationCts = null;
            }

            IsChecking = false;
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Download the newer release and restart into it. The click is the consent; nothing before it
    /// touches the installed files.
    /// </summary>
    [RelayCommand]
    private async Task Install()
    {
        if (!CanInstall || AvailableVersion is not { } targetVersion)
        {
            return;
        }

        _rebootRequired = false;
        _pendingPreviousFailure = null;
        SetBannerError(null);

        using var cts = new CancellationTokenSource();
        _activeOperationCts = cts;
        var ct = cts.Token;

        try
        {
            if (!_updater.HasVerifiedInstaller)
            {
                IsDownloading = true;
                Progress = 0;
                Status = $"Downloading and verifying the installer for version {targetVersion}.";

                await _updater.DownloadAsync(
                    new Progress<int>(p => Progress = p),
                    ct).ConfigureAwait(true);

                IsDownloading = false;
                NotifyStateChanged();
            }

            if (_closing || ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            IsApplying = true;
            Status = "Installing the update. Uindosill will reopen when setup finishes.";

            // Before the process is replaced, everything the window would do on a normal close has
            // to happen: stop a running batch, unload the model, and release the native backend
            // while the GPU driver is still alive. Mark shutdown attempted before awaiting so a
            // partial shutdown failure never falsely claims nothing changed, and only allow retry
            // when shutdown actually completed.
            if (!_shutdownSucceeded && _shutdown is not null)
            {
                _shutdownAttempted = true;
                NotifyStateChanged();
                await _shutdown().ConfigureAwait(true);
                _shutdownSucceeded = true;
            }
            else if (_shutdown is null)
            {
                _shutdownAttempted = true;
                _shutdownSucceeded = true;
            }

            if (_closing)
            {
                return;
            }

            _updater.ApplyAndRestart();
        }
        catch (OperationCanceledException)
        {
            if (_shutdownAttempted)
            {
                var message = "The update was cancelled after shutting down the transcription engine. "
                    + "Close Uindosill and open it again before transcribing anything.";
                SetBannerError(message);
                Status = message;
            }
            else
            {
                Progress = 0;
                SetBannerError(null);
                Status = "The update download was cancelled. Nothing was changed.";
            }
        }
#pragma warning disable CA1031 // A failed update leaves the installed copy exactly as it was.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Two different failures, and telling them apart matters to whoever reads this line.
            // Before the shutdown, nothing has changed and the application carries on working.
            // After shutdown begins, the engine/session may already be released — only allow
            // retrying the verified installer when shutdown completed cleanly.
            var message = _shutdownAttempted
                ? _shutdownSucceeded && _updater.HasVerifiedInstaller
                    ? $"The update could not be applied: {ex.Message}. This copy has already shut its "
                      + "engine down to make way for it; retry installing or close Uindosill and open "
                      + "it again before transcribing anything."
                    : $"The update could not be applied: {ex.Message}. This copy has already shut its "
                      + "engine down to make way for it, so close Uindosill and open it again before "
                      + "transcribing anything."
                : $"The update could not be installed: {ex.Message}. Nothing was changed.";
            SetBannerError(message);
            Status = message;
        }
        finally
        {
            if (ReferenceEquals(_activeOperationCts, cts))
            {
                _activeOperationCts = null;
            }

            IsDownloading = false;
            IsApplying = false;
            NotifyStateChanged();
        }
    }

    private void SetBannerError(string? message)
    {
        _bannerError = message;
        _showErrorBanner = !string.IsNullOrWhiteSpace(message);
        OnPropertyChanged(nameof(ShowBanner));
        OnPropertyChanged(nameof(BannerText));
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(NeedsRepair));
        OnPropertyChanged(nameof(IsRepairAvailable));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(InstallActionLabel));
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(ShowBanner));
        OnPropertyChanged(nameof(BannerText));
    }
}
