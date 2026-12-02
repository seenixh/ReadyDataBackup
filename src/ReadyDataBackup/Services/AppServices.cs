using System.Diagnostics;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Services;

/// <summary>Shared state and operations for the desktop app.</summary>
public sealed class AppServices
{
    public AppServices(AppPaths paths, bool demoMode = false)
    {
        Paths = paths;
        DemoMode = demoMode;
        ConfigStore = new ConfigStore(paths);
        History = new HistoryStore(paths);
        IsElevated = Elevation.IsElevated;
        Config = ConfigStore.Load();
        _configWriteUtc = ConfigStore.LastWriteUtc;
        EngineLog.DebugEnabled = Config.General.DebugLogging;
    }

    public AppPaths Paths { get; }
    public ConfigStore ConfigStore { get; }
    public HistoryStore History { get; }
    public AppConfig Config { get; private set; }
    public bool IsElevated { get; }
    public bool DemoMode { get; }
    public DriveHealthReport? Drives { get; private set; }

    /// <summary>Demo mode maps job destinations to sample folders so the Restore page has something to show.</summary>
    public Dictionary<string, string> DemoDestinations { get; } = new();

    /// <summary>Demo mode: fixed monitor findings (the demo drives don't exist on this machine).</summary>
    public List<MonitorFinding>? DemoFindings { get; set; }

    public string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ReadyDataBackup.exe");

    public event Action? ConfigChanged;
    public event Action? DrivesChanged;

    public void SaveConfig(AppConfig config)
    {
        ConfigStore.Save(config);
        _configWriteUtc = ConfigStore.LastWriteUtc;
        Config = config;
        ConfigChanged?.Invoke();
    }

    private DateTime _configWriteUtc;

    public string ResolveDestination(BackupJob job) =>
        DemoMode && DemoDestinations.TryGetValue(job.Id, out var d) ? d : PathUtil.NormalizeDir(job.DestinationPath);

    /// <summary>Re-registers all scheduled tasks. Returns a summary or throws if not possible.</summary>
    public List<string> SyncSchedules()
    {
        if (DemoMode) return ["(demo mode: schedules not changed)"];
        if (!IsElevated) throw new InvalidOperationException("Administrator rights are required to change scheduled tasks. Restart Ready Data Backup as administrator.");
        return TaskSchedulerService.SyncAll(Config, ExePath, Elevation.CurrentUser);
    }

    /// <summary>Starts a backup in the background. Prefers the job's scheduled task (runs as SYSTEM and survives logoff).</summary>
    public void StartJob(BackupJob job, RunTrigger trigger = RunTrigger.Manual)
    {
        if (DemoMode) return;
        JobControl.Start(Paths, job, trigger, ExePath);
    }

    public void CancelJob(string jobId)
    {
        if (DemoMode) return;
        if (Config.FindJob(jobId) is { } job) JobControl.Cancel(Paths, job);
    }

    /// <summary>Global pause of scheduled backups (null when not paused).</summary>
    public PauseState? Pause => JobControl.ReadPause(Paths);

    /// <summary>
    /// Applies a change to the latest config on disk (the web dashboard may have changed it) and saves it.
    /// </summary>
    public AppConfig UpdateConfig(Action<AppConfig> change)
    {
        var cfg = ConfigStore.Update(change);
        _configWriteUtc = ConfigStore.LastWriteUtc;
        Config = cfg;
        EngineLog.DebugEnabled = cfg.General.DebugLogging;
        ConfigChanged?.Invoke();
        return cfg;
    }

    /// <summary>Picks up config changes made by another process (the web dashboard). Cheap; called every few seconds.</summary>
    public bool ReloadIfChangedExternally()
    {
        var stamp = ConfigStore.LastWriteUtc;
        if (stamp == _configWriteUtc) return false;
        _configWriteUtc = stamp;
        Config = ConfigStore.Load();
        EngineLog.DebugEnabled = Config.General.DebugLogging;
        EngineLog.Info("Configuration changed by another process; reloaded.");
        ConfigChanged?.Invoke();
        return true;
    }

    public async Task<DriveHealthReport> RefreshDrivesAsync()
    {
        Drives = await DriveHealthService.CollectAsync(Config.Monitor);
        DrivesChanged?.Invoke();
        return Drives;
    }

    public static void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new FileNotFoundException($"{path} does not exist (it may have been cleaned up by log retention).");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Opens a web address in the default browser (only http/https).</summary>
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }

    public static void OpenInNotepad(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"{path} does not exist (it may have been cleaned up by log retention).");
        Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path }, UseShellExecute = false })?.Dispose();
    }
}
