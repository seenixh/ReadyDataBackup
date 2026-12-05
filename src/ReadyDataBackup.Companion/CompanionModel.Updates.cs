using System.Windows;
using ReadyDataBackup.Core.Updates;

namespace ReadyDataBackup.Companion;

/// <summary>
/// New companion versions from GitHub Releases: checked a minute after start and once a day (unless turned off),
/// shown in the window and once as a balloon. Installing downloads and verifies the installer, then runs it silently
/// after Windows' administrator prompt; Setup closes the companion, updates it and starts it again next to the clock.
/// The companion's own installer is used when the release has it (it is much smaller); otherwise the installer for
/// both apps, told to install the companion.
/// </summary>
public sealed partial class CompanionModel
{
    private readonly GitHubUpdates _updates = new("ReadyDataBackupCompanion", Program.Version,
        ProjectLinks.CompanionInstallerPrefix, ProjectLinks.AppInstallerPrefix);
    private ReleaseInfo? _update;
    private string? _updateStatus;
    private bool _updating;
    private DateTime _updateCheckDue = DateTime.UtcNow.AddMinutes(1);
    private string? _notifiedUpdate;
    private bool _checkForUpdates = CompanionOptions.Load().CheckForUpdates;

    public bool HasUpdate => _update != null;
    public string UpdateTitle => _update == null ? "" : $"Version {_update.VersionText} of the companion is available (you have {Program.Version}).";
    public string? UpdateStatus { get => _updateStatus; private set { _updateStatus = value; Changed(); } }
    public bool NotUpdating => !_updating;
    public string RepositoryUrl => ProjectLinks.RepositoryUrl;

    public bool CheckForUpdates
    {
        get => _checkForUpdates;
        set
        {
            if (value == _checkForUpdates) return;
            _checkForUpdates = value;
            try
            {
                var options = CompanionOptions.Load();
                options.CheckForUpdates = value;
                options.Save();
            }
            catch (Exception ex) { Log.Write("Could not save options: " + ex.Message); }
            if (value) _updateCheckDue = DateTime.UtcNow;
            Changed();
        }
    }

    /// <summary>Raised once per new version found by an automatic check (for the tray balloon).</summary>
    public event Action<ReleaseInfo>? UpdateFound;

    private void TickUpdates()
    {
        if (Demo || _updating || !_checkForUpdates || DateTime.UtcNow < _updateCheckDue) return;
        _updateCheckDue = DateTime.UtcNow.AddHours(24);
        _ = CheckUpdatesAsync(manual: false);
    }

    public async Task CheckUpdatesAsync(bool manual)
    {
        if (Demo || _updating) return;
        SetUpdating(true);
        if (manual) UpdateStatus = "Checking GitHub for a new version…";
        try
        {
            var r = await _updates.CheckAsync();
            switch (r.Outcome)
            {
                case UpdateCheckOutcome.UpdateAvailable:
                    SetUpdate(r.Release);
                    UpdateStatus = null;
                    if (!manual && _notifiedUpdate != r.Release!.VersionText)
                    {
                        _notifiedUpdate = r.Release.VersionText;
                        UpdateFound?.Invoke(r.Release);
                    }
                    break;
                case UpdateCheckOutcome.UpToDate:
                case UpdateCheckOutcome.NoReleases:
                    SetUpdate(null);
                    UpdateStatus = manual ? $"You have the latest version ({Program.Version})." : null;
                    break;
                default:
                    if (manual) UpdateStatus = r.Error;
                    Log.Write("Update check failed: " + r.Error);
                    break;
            }
        }
        finally
        {
            SetUpdating(false);
        }
    }

    public async Task InstallUpdateAsync(Window? owner)
    {
        var release = _update;
        if (release == null || _updating) return;
        var text = $"Install Ready Data Backup Companion {release.VersionText}?\n\n" +
                   "It is downloaded from GitHub and checked first. Windows then asks for administrator approval, and Setup " +
                   "updates the companion in the background and starts it again next to the clock. What this PC backs up is kept.\n\n" +
                   "This software has not been thoroughly tested. Use it at your own risk.";
        var answer = owner is { IsVisible: true }
            ? MessageBox.Show(owner, text, "Install update", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes)
            : MessageBox.Show(text, "Install update", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer != MessageBoxResult.Yes) return;

        SetUpdating(true);
        UpdateStatus = $"Downloading version {release.VersionText}…";
        try
        {
            var progress = new Progress<double>(p => UpdateStatus = $"Downloading version {release.VersionText}… {p:P0}");
            var path = await _updates.DownloadInstallerAsync(release, progress);
            UpdateStatus = "Starting Setup…";
            Log.Write($"Installing update {release.VersionText} from {path}");
            // /ROLE is for the installer for both apps; the companion's own installer ignores it.
            using var setup = GitHubUpdates.StartInstaller(path, "/ROLE=companion");
            if (setup == null)
            {
                UpdateStatus = "The update wasn't installed: the administrator prompt was declined.";
                return;
            }
            UpdateStatus = "Setup is installing the update. The companion closes and starts again when it's done.";
            // Setup closes the companion before it installs. Still here when Setup ends: it stopped early.
            await setup.WaitForExitAsync();
            var code = 0;
            try { code = setup.ExitCode; } catch { /* not allowed to read it */ }
            UpdateStatus = code == 0 ? GitHubUpdates.DescribeSetupExit(0) : "The update wasn't installed. " + GitHubUpdates.DescribeSetupExit(code, path);
        }
        catch (Exception ex)
        {
            UpdateStatus = "The update wasn't installed. " + ex.Message;
            Log.Write("Update failed: " + ex);
        }
        finally
        {
            SetUpdating(false);
        }
    }

    private void SetUpdate(ReleaseInfo? release)
    {
        _update = release;
        Changed(nameof(HasUpdate));
        Changed(nameof(UpdateTitle));
    }

    private void SetUpdating(bool on)
    {
        _updating = on;
        Changed(nameof(NotUpdating));
    }
}
