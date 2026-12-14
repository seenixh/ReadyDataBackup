using ReadyDataBackup.Core.Updates;

namespace ReadyDataBackup.Companion;

/// <summary>
/// New companion versions from GitHub Releases, on the window's Updates card (<see cref="UpdatesModel"/>, shared with
/// the app): checked a minute after start and about once a day unless that's turned off, mentioned once in the tray,
/// and installed only when Download and install is clicked. After Windows' administrator prompt Setup closes the
/// companion, updates it and opens it again on that card, which says how it went. The companion's own installer is
/// used when the release has it (it's much smaller); otherwise the installer for both apps, told to install the
/// companion.
/// </summary>
public sealed partial class CompanionModel
{
    private UpdatesModel? _updates;

    public UpdatesModel Updates => _updates ??= new UpdatesModel(
        new GitHubUpdates("ReadyDataBackupCompanion", Program.Version, ProjectLinks.CompanionInstallerPrefix, ProjectLinks.AppInstallerPrefix),
        new UpdatesHost(this));

    private void TickUpdates() => Updates.Tick();

    private sealed class UpdatesHost(CompanionModel model) : IUpdatesHost
    {
        private bool? _checkForUpdates;

        public string AppName => "Ready Data Backup Companion";
        // The client folder: every user of this PC can change it, like the options.
        public string DataFolder => CompanionPaths.ClientDir;
        public bool Demo => model.Demo;

        public bool CheckForUpdates
        {
            get => _checkForUpdates ??= CompanionOptions.Load().CheckForUpdates;
            set
            {
                _checkForUpdates = value;
                try
                {
                    var options = CompanionOptions.Load();
                    options.CheckForUpdates = value;
                    options.Save();
                }
                catch (Exception ex) { Companion.Log.Write("Could not save options: " + ex.Message); }
            }
        }

        public string? BusyReason() => null;
        // The companion's own installer ignores it; the installer for both apps installs the companion.
        public string InstallerArguments => "/ROLE=companion";
        public bool AsksForApproval => !Elevation.IsElevated;
        public string NoticeWhere => "Open the companion to install it.";

        public string HowText =>
            "Download and install gets the new installer from GitHub and checks it. After Windows' administrator prompt, Setup closes the " +
            "companion, installs the update with its progress showing and opens it again here. What this PC backs up is kept.";

        public void Log(string text, bool warning = false) => Companion.Log.Write(text);
    }
}
