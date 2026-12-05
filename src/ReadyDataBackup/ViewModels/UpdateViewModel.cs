using System.Windows;
using System.Windows.Input;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Updates;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Server;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.ViewModels;

/// <summary>
/// New versions from GitHub Releases: checked at start and once a day (Settings › General › Check for updates), shown
/// in the navigation pane and under Settings › Updates. Installing downloads and verifies the installer, then runs it;
/// Setup stops the service, closes this app, updates both and opens the app again.
/// </summary>
public sealed class UpdateViewModel : ObservableObject
{
    private readonly AppServices _s;
    private readonly GitHubUpdates _updates = new("ReadyDataBackup", ServiceHost.Version, ProjectLinks.AppInstallerPrefix);
    private ReleaseInfo? _available;
    private string _status = "";
    private bool _busy;
    private double? _progress;
    private DateTime _lastCheckUtc = DateTime.MinValue;
    private string? _notifiedVersion;

    public UpdateViewModel(AppServices s)
    {
        _s = s;
        CheckCommand = new AsyncCommand(() => CheckAsync(manual: true), () => !_busy);
        InstallCommand = new AsyncCommand(InstallAsync, () => !_busy && _available != null && !_s.DemoMode);
        OpenReleaseCommand = new RelayCommand(() => AppServices.OpenUrl(_available?.PageUrl ?? ProjectLinks.ReleasesUrl));
        OpenRepositoryCommand = new RelayCommand(() => AppServices.OpenUrl(ProjectLinks.RepositoryUrl));
        OpenIssuesCommand = new RelayCommand(() => AppServices.OpenUrl(ProjectLinks.IssuesUrl));
    }

    public ICommand CheckCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand OpenReleaseCommand { get; }
    public ICommand OpenRepositoryCommand { get; }
    public ICommand OpenIssuesCommand { get; }

    public string CurrentVersion => ServiceHost.Version;
    public string RepositoryUrl => ProjectLinks.RepositoryUrl;
    public bool HasUpdate => _available != null;
    public string AvailableTitle => _available == null ? "" : $"Version {_available.VersionText} is available";
    public string AvailableDetail => _available == null ? "" : $"You have {CurrentVersion}." +
        (_available.PublishedUtc is { } p ? $" Released {p.LocalDateTime:d MMMM yyyy}." : "");
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public double? Progress { get => _progress; private set { Set(ref _progress, value); OnPropertyChanged(nameof(ShowProgress)); } }
    public bool ShowProgress => _progress != null;

    /// <summary>Raised once per new version found by an automatic check (for the tray balloon).</summary>
    public event Action<ReleaseInfo>? Found;

    /// <summary>Called every second by the main window's timer.</summary>
    public void Tick()
    {
        if (_s.DemoMode || _busy || !_s.Config.General.CheckForUpdates) return;
        // First check a little after start, then once a day.
        var due = _lastCheckUtc == DateTime.MinValue ? _startedUtc.AddSeconds(20) : _lastCheckUtc.AddHours(24);
        if (DateTime.UtcNow >= due) _ = CheckAsync(manual: false);
    }

    private readonly DateTime _startedUtc = DateTime.UtcNow;

    public async Task CheckAsync(bool manual)
    {
        if (_busy) return;
        IsBusy = true;
        _lastCheckUtc = DateTime.UtcNow;
        if (manual) Status = "Checking GitHub for a new version…";
        try
        {
            var r = await _updates.CheckAsync();
            switch (r.Outcome)
            {
                case UpdateCheckOutcome.UpdateAvailable:
                    SetAvailable(r.Release);
                    Status = "";
                    if (!manual && _notifiedVersion != r.Release!.VersionText)
                    {
                        _notifiedVersion = r.Release.VersionText;
                        Found?.Invoke(r.Release);
                    }
                    EngineLog.Info($"Update check: version {r.Release!.VersionText} is available (this is {CurrentVersion})");
                    break;
                case UpdateCheckOutcome.UpToDate:
                    SetAvailable(null);
                    Status = $"You have the latest version ({CurrentVersion}). Checked {DateTime.Now:t}.";
                    break;
                case UpdateCheckOutcome.NoReleases:
                    SetAvailable(null);
                    Status = "No versions have been published on GitHub yet.";
                    break;
                default:
                    Status = r.Error ?? "The update check failed.";
                    if (manual) EngineLog.Warn("Update check failed: " + r.Error);
                    else EngineLog.Debug("Update check failed: " + r.Error);
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetAvailable(ReleaseInfo? release)
    {
        _available = release;
        OnPropertiesChanged(nameof(HasUpdate), nameof(AvailableTitle), nameof(AvailableDetail));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task InstallAsync()
    {
        var release = _available;
        if (release == null || _busy) return;
        var running = _s.Config.Jobs.Where(j => _s.History.ReadActiveStatus(j.Id) is { Phase: not RunPhase.Finished }).Select(j => j.Name).ToList();
        if (running.Count > 0)
        {
            Dialogs.Warn($"A backup is running ({string.Join(", ", running)}). Install the update when it has finished.");
            return;
        }
        if (!Dialogs.Confirm($"Install Ready Data Backup {release.VersionText}?\n\n" +
                             "It is downloaded from GitHub and checked first. Then Setup stops the service, closes this window, " +
                             "updates the program in the background and opens it again (this takes a minute or two). " +
                             "Your jobs, settings and history are kept.\n\n" +
                             "This software has not been thoroughly tested. Use it at your own risk.",
                "Install update"))
            return;

        IsBusy = true;
        Progress = 0;
        Status = $"Downloading version {release.VersionText}…";
        try
        {
            var progress = new Progress<double>(p =>
            {
                Progress = p * 100;
                Status = $"Downloading version {release.VersionText}… {p:P0}";
            });
            var path = await _updates.DownloadInstallerAsync(release, progress);
            Progress = null;
            Status = "Starting Setup…";
            EngineLog.Info($"Installing update {release.VersionText} from {path}");
            // The installer for both apps: update this one, and open it again afterwards.
            using var setup = GitHubUpdates.StartInstaller(path, "/ROLE=server /RELAUNCH=1");
            if (setup == null)
            {
                Status = "The update wasn't installed: Windows' administrator prompt was declined.";
                return;
            }
            Status = "Setup is installing the update. This window closes and opens again when it's done.";
            // Setup closes this app before it installs. If this app is still here when Setup ends, it stopped early.
            await setup.WaitForExitAsync();
            var message = GitHubUpdates.DescribeSetupExit(setup.ExitCode, path);
            Status = setup.ExitCode == 0 ? message : "The update wasn't installed. " + message;
            EngineLog.Warn($"Update setup ended with code {setup.ExitCode} while the app was still open");
        }
        catch (Exception ex)
        {
            Progress = null;
            Status = "The update wasn't installed. " + ex.Message;
            EngineLog.Error("Update failed", ex);
            Dialogs.Error("The update wasn't installed.\n\n" + ex.Message);
        }
        finally
        {
            Progress = null;
            IsBusy = false;
        }
    }
}
