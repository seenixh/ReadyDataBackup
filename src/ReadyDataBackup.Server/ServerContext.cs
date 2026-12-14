using System.Collections.Concurrent;
using System.Diagnostics;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Updates;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

/// <summary>What the service is doing, written to state\web-status.json for the desktop app's Remote access page.</summary>
public sealed class WebStatus
{
    public int ProcessId { get; set; }
    public string Version { get; set; } = "";
    public DateTime ServiceStartedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public bool Enabled { get; set; }
    public bool Listening { get; set; }
    public int Port { get; set; }
    public bool Https { get; set; }
    public List<string> Urls { get; set; } = new();
    public string? Error { get; set; }
    public string? CertificateThumbprint { get; set; }
    public DateTime? CertificateExpiresUtc { get; set; }
    public string? FirewallRule { get; set; }

    public static string FileFor(AppPaths paths) => Path.Combine(paths.StateDir, "web-status.json");
    public static WebStatus? Read(AppPaths paths) => Json.TryRead<WebStatus>(FileFor(paths));

    /// <summary>True when the service wrote the file recently and is still running.</summary>
    public bool IsCurrent()
    {
        if (DateTime.UtcNow - UpdatedUtc > TimeSpan.FromMinutes(2)) return false;
        try
        {
            using var p = Process.GetProcessById(ProcessId);
            return !p.HasExited;
        }
        catch { return false; }
    }
}

public sealed class PreviewState
{
    public string JobId { get; init; } = "";
    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    public string StartedBy { get; init; } = "";
    public LiveStatus? Live { get; set; }
    public RunRecord? Result { get; set; }
    public string? Error { get; set; }
    public bool Done => Result != null || Error != null;
}

/// <summary>State shared by the web endpoints; one per service process.</summary>
public sealed class ServerContext
{
    public ServerContext(AppPaths paths, string exePath)
    {
        Paths = paths;
        ExePath = exePath;
        ConfigStore = new ConfigStore(paths);
        History = new HistoryStore(paths);
        Directory.CreateDirectory(paths.WebDir);
        Sessions = new SessionStore(paths);
        Certificates = new CertificateManager(paths);
    }

    public AppPaths Paths { get; }
    public string ExePath { get; }
    public ConfigStore ConfigStore { get; }
    public HistoryStore History { get; }
    public SessionStore Sessions { get; }
    public LoginThrottle Throttle { get; } = new();
    public CertificateManager Certificates { get; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public string Version { get; } = ServiceHost.Version;
    public WebStatus Status { get; set; } = new();
    public ConcurrentDictionary<string, PreviewState> Previews { get; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- Config (cached until the file changes) ----------------------------------------------------

    private AppConfig? _config;
    private DateTime _configStamp;
    private readonly object _configGate = new();

    public AppConfig GetConfig()
    {
        lock (_configGate)
        {
            var stamp = ConfigStore.LastWriteUtc;
            if (_config == null || stamp != _configStamp)
            {
                _config = ConfigStore.Load();
                _configStamp = stamp;
            }
            return _config;
        }
    }

    public AppConfig UpdateConfig(Action<AppConfig> change)
    {
        var cfg = ConfigStore.Update(change);
        lock (_configGate)
        {
            _config = cfg;
            _configStamp = ConfigStore.LastWriteUtc;
        }
        return cfg;
    }

    public BackupJob RequireJob(string id) =>
        GetConfig().FindJob(id) ?? throw new KeyNotFoundException("No backup job with that id.");

    /// <summary>Brings Task Scheduler in line with the configuration. Never touches the desktop app's logon task.</summary>
    public List<string> SyncSchedules(AppConfig cfg)
    {
        try
        {
            var log = TaskSchedulerService.SyncAll(cfg, ExePath, trayUser: null);
            foreach (var line in log.Where(l => l.StartsWith("ERROR"))) EngineLog.Warn("Schedule sync: " + line);
            return log;
        }
        catch (Exception ex)
        {
            EngineLog.Error("Schedule sync failed", ex);
            return ["ERROR " + ex.Message];
        }
    }

    // ---- Drive health and monitor findings (cached; these take a few seconds) ------------------------

    private DriveHealthReport? _drives;
    private DateTime _drivesAt;
    private MonitorReport? _monitor;
    private DateTime _monitorAt;
    private readonly SemaphoreSlim _healthGate = new(1, 1);

    public async Task<DriveHealthReport> GetDrivesAsync(bool refresh, CancellationToken ct = default)
    {
        await _healthGate.WaitAsync(ct);
        try
        {
            if (refresh || _drives == null || DateTime.UtcNow - _drivesAt > TimeSpan.FromMinutes(5))
            {
                _drives = await DriveHealthService.CollectAsync(GetConfig().Monitor, ct);
                _drivesAt = DateTime.UtcNow;
            }
            return _drives;
        }
        finally { _healthGate.Release(); }
    }

    public async Task<MonitorReport> GetMonitorAsync(bool refresh, CancellationToken ct = default)
    {
        if (!refresh && _monitor != null && DateTime.UtcNow - _monitorAt < TimeSpan.FromSeconds(45)) return _monitor;
        var drives = await GetDrivesAsync(refresh, ct);
        var report = await new MonitorService(GetConfig(), Paths).EvaluateAsync(checkTasks: true, drives, ct);
        _monitor = report;
        _monitorAt = DateTime.UtcNow;
        return report;
    }

    public void InvalidateMonitor() => _monitorAt = DateTime.MinValue;

    // ---- New version on GitHub (checked in the background, at most every 12 hours) -------------------

    private readonly GitHubUpdates _updates = new("ReadyDataBackup", ServiceHost.Version, ProjectLinks.AppInstallerPrefix);
    private ReleaseInfo? _update;
    private DateTime _updateCheckedUtc = DateTime.MinValue;
    private int _updateChecking;

    /// <summary>The newer version the last check found, if any. Starts a new check when the last one is old.</summary>
    public ReleaseInfo? GetUpdate()
    {
        if (!GetConfig().General.CheckForUpdates) return null;
        if (DateTime.UtcNow - _updateCheckedUtc > TimeSpan.FromHours(12) && Interlocked.Exchange(ref _updateChecking, 1) == 0)
        {
            _updateCheckedUtc = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try
                {
                    var r = await _updates.CheckAsync();
                    if (r.Outcome == UpdateCheckOutcome.UpdateAvailable)
                    {
                        if (_update?.Version != r.Release!.Version) EngineLog.Info($"Update check: version {r.Release.VersionText} is available (this is {Version})");
                        _update = r.Release;
                    }
                    else if (r.Outcome is UpdateCheckOutcome.UpToDate or UpdateCheckOutcome.NoReleases) _update = null;
                    else EngineLog.Debug("Update check failed: " + r.Error);
                }
                catch (Exception ex) { EngineLog.Debug("Update check failed: " + ex.Message); }
                finally { Interlocked.Exchange(ref _updateChecking, 0); }
            });
        }
        if (_update is { } found && DateTime.UtcNow - _skipReadUtc > TimeSpan.FromSeconds(30))
        {
            // "Skip this version" in the app's Settings › Updates: no reminder here either.
            _skipReadUtc = DateTime.UtcNow;
            _skipped = UpdateState.Load(Path.Combine(Paths.Root, UpdateState.FileName)).SkipVersion;
        }
        return _update is { } u && u.VersionText == _skipped ? null : _update;
    }

    private DateTime _skipReadUtc;
    private string? _skipped;

    // ---- Previews (dry runs) run inside the service --------------------------------------------------

    public PreviewState StartPreview(BackupJob job, string by)
    {
        if (Previews.TryGetValue(job.Id, out var existing) && !existing.Done)
            throw new InvalidOperationException("A preview of this job is already running.");
        var cfg = GetConfig();
        var state = new PreviewState { JobId = job.Id, StartedBy = by };
        Previews[job.Id] = state;
        EngineLog.Info($"Preview of '{job.Name}' started by {by}");
        _ = Task.Run(async () =>
        {
            try
            {
                state.Result = await new BackupRunner(cfg, job, Paths, RunTrigger.Preview, live => state.Live = Json.Clone(live)).RunAsync();
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                EngineLog.Error($"Preview of '{job.Name}' failed", ex);
            }
        });
        return state;
    }
}
