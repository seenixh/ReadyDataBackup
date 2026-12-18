using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Updates;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Server;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.ViewModels;

/// <summary>
/// New versions from GitHub Releases, under Settings › Updates (<see cref="UpdatesModel"/>, shared with the companion):
/// checked a minute after start and about once a day unless that's turned off, shown in the navigation pane and once in
/// the tray, and installed only when Download and install is clicked. Setup then stops the service, updates the app
/// and the service, and opens the app again on its Updates card, which says how it went.
/// </summary>
public sealed class UpdateViewModel : IUpdatesHost
{
    private readonly AppServices _s;

    public UpdateViewModel(AppServices s)
    {
        _s = s;
        Model = new UpdatesModel(new GitHubUpdates("ReadyDataBackup", ServiceHost.Version, ProjectLinks.AppInstallerPrefix), this);
    }

    /// <summary>The Updates card's model (its DataContext), the navigation pane's badge and the tray's notice.</summary>
    public UpdatesModel Model { get; }

    /// <summary>Called every second by the main window's timer.</summary>
    public void Tick() => Model.Tick();

    // ---- IUpdatesHost ----------------------------------------------------------------------------------

    public string AppName => "Ready Data Backup";
    public string DataFolder => _s.Paths.Root;
    public bool Demo => _s.DemoMode;

    public bool CheckForUpdates
    {
        get => _s.Config.General.CheckForUpdates;
        // Saved right away (Save settings keeps it).
        set => _s.UpdateConfig(c => c.General.CheckForUpdates = value);
    }

    /// <summary>The desktop app's unsaved jobs (set by the main window's view model).</summary>
    public Func<IReadOnlyList<string>>? UnsavedJobs { get; set; }

    public string? BusyReason()
    {
        if (UnsavedJobs?.Invoke() is { Count: > 0 } unsaved)
            return (unsaved.Count == 1 ? $"The job '{unsaved[0]}' isn't saved. Save or discard it" : $"{unsaved.Count} jobs aren't saved. Save or discard them") +
                   " on the Jobs page, then install the update.";
        var running = _s.Config.Jobs.Where(j => _s.History.ReadActiveStatus(j.Id) is { Phase: not RunPhase.Finished }).Select(j => j.Name).ToList();
        return running.Count == 0 ? null
            : $"A backup is running ({string.Join(", ", running)}). Install the update when it has finished.";
    }

    public string InstallerArguments => "/ROLE=server";
    public bool AsksForApproval => false; // this app runs as administrator already, and Setup with it
    public string NoticeWhere => "Open Settings › Updates to install it.";

    public string HowText =>
        "Download and install gets the new installer from GitHub and checks it. Setup then closes this app, stops the service, " +
        "installs the update with its progress showing and opens Ready Data Backup again here. Jobs, settings and history are kept; " +
        "it can't start while a backup is running.";

    public void Log(string text, bool warning = false)
    {
        if (warning) EngineLog.Warn(text);
        else EngineLog.Info(text);
    }
}
