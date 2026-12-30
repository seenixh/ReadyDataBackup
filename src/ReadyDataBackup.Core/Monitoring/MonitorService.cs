using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Monitoring;

public sealed class MonitorFinding
{
    public string Key { get; set; } = "";
    public NotifyLevel Level { get; set; }
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public string? JobId { get; set; }
    /// <summary>For a disk: the kinds of problem it has (e.g. hot), so turning off one doesn't hide another.</summary>
    public List<string>? Kinds { get; set; }
}

public sealed class MonitorReport
{
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
    public List<MonitorFinding> Findings { get; set; } = new();
    /// <summary>Findings the user turned off: not shown and not sent.</summary>
    public List<MonitorFinding> Muted { get; set; } = new();
    public DriveHealthReport? Drives { get; set; }
}

public sealed class AlertState
{
    public Dictionary<string, AlertEntry> Active { get; set; } = new();
}

public sealed class AlertEntry
{
    public NotifyLevel Level { get; set; }
    public string Title { get; set; } = "";
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSentUtc { get; set; }
    /// <summary>When a check last found it.</summary>
    public DateTime LastDetectedUtc { get; set; }
    /// <summary>For disks: what kinds of problems it was about (see <see cref="MonitorFinding.Kinds"/>).</summary>
    public List<string>? Kinds { get; set; }
}

/// <summary>
/// Periodic watchdog (scheduled hourly). Catches what a backup run can't report on its own:
/// backups that silently stopped happening, missing drives, failing disks, low space and broken schedules.
/// </summary>
public sealed class MonitorService
{
    private readonly AppConfig _config;
    private readonly AppPaths _paths;
    private readonly HistoryStore _history;

    public MonitorService(AppConfig config, AppPaths paths)
    {
        _config = config;
        _paths = paths;
        _history = new HistoryStore(paths);
    }

    public async Task<MonitorReport> EvaluateAsync(bool checkTasks, DriveHealthReport? drives = null, CancellationToken ct = default)
    {
        var report = new MonitorReport();
        var m = _config.Monitor;
        drives ??= await DriveHealthService.CollectAsync(m, ct);
        report.Drives = drives;
        var tasks = checkTasks ? TaskSchedulerService.ListOurTasks() : null;
        var pause = Engine.JobControl.ReadPause(_paths);
        if (pause != null)
            Add("paused", NotifyLevel.Warning, "Scheduled backups are paused",
                $"Paused {pause.Describe()} by {pause.PausedBy}" + (pause.Reason != null ? $": {pause.Reason}" : "") + ". Nothing is being backed up automatically.");

        foreach (var job in _config.Jobs.Where(j => j.Enabled))
        {
            var state = _history.LoadJobState(job.Id);
            var src = PathUtil.NormalizeDir(job.SourcePath);
            var dst = PathUtil.NormalizeDir(job.DestinationPath);

            if (state.LastSuccessUtc is { } last)
            {
                var age = DateTime.UtcNow - last;
                if (pause == null && job.Schedule.Enabled && job.Alerts.StaleAfterHours > 0 && age.TotalHours > job.Alerts.StaleAfterHours)
                    Add($"stale:{job.Id}", age.TotalHours > job.Alerts.StaleAfterHours * 2 ? NotifyLevel.Error : NotifyLevel.Warning,
                        $"{job.Name}: no successful backup for {Format.Duration(age)}",
                        $"The last successful run finished {Format.LocalTime(last)}. Last result: {state.LastOutcome} — {state.LastSummary}", job.Id);
            }
            else if (state.LastRunUtc != null)
            {
                Add($"never:{job.Id}", NotifyLevel.Warning, $"{job.Name}: has never completed successfully",
                    $"Last result: {state.LastOutcome} — {state.LastSummary}", job.Id);
            }

            if (state.PendingHold != null)
                Add($"hold:{job.Id}", NotifyLevel.Error, $"{job.Name}: waiting for your approval",
                    $"The last run was held for safety: {state.PendingHold.Reason}. Open Ready Data Backup to review.", job.Id);

            if (state.ConsecutiveFailures >= 2)
                Add($"failing:{job.Id}", NotifyLevel.Error, $"{job.Name}: failed {state.ConsecutiveFailures} times in a row",
                    state.LastSummary ?? "", job.Id);

            if (job.Alerts.AlertWhenDriveMissing)
            {
                // Another PC's share is only connected during a run (and the PC is often off); the stale alert covers it.
                if (!job.IsNetworkSource) CheckLocation(job, src, "Source", job.SourceMarker);
                CheckLocation(job, dst, "Destination", job.DestinationMarker);
            }

            var vol = drives.VolumeFor(dst);
            if (vol != null && m.FreeSpaceWarnPercent > 0 && vol.FreePercent < m.FreeSpaceWarnPercent)
                Add($"space:{vol.Letter}", vol.FreePercent < m.FreeSpaceWarnPercent / 2.0 ? NotifyLevel.Error : NotifyLevel.Warning,
                    $"Backup drive {vol.Letter}: is almost full",
                    $"{Format.Bytes(vol.Free)} free of {Format.Bytes(vol.Size)} ({vol.FreePercent:0.#}%). Reduce version retention or add capacity.", job.Id);

            if (tasks != null && job.Schedule.Enabled)
            {
                var task = tasks.FirstOrDefault(t => t.Name.EndsWith($"[{job.Id}]", StringComparison.OrdinalIgnoreCase));
                if (task == null)
                    Add($"task:{job.Id}", NotifyLevel.Warning, $"{job.Name}: schedule is not installed",
                        "Use 'Repair schedules' (web dashboard › Drives & schedule, or desktop app › Settings › Install / repair scheduled tasks).", job.Id);
                else if (!task.Enabled)
                    Add($"task:{job.Id}", NotifyLevel.Warning, $"{job.Name}: scheduled task is disabled",
                        $"The task '{task.Name}' is disabled in Task Scheduler, so this backup will not run automatically.", job.Id);
            }
        }

        foreach (var d in drives.Disks.Where(d => d.Level is HealthLevel.Warning or HealthLevel.Critical))
            Add($"disk:{d.Serial ?? d.Number.ToString()}", d.Level == HealthLevel.Critical ? NotifyLevel.Error : NotifyLevel.Warning,
                $"Disk {d.Name} ({string.Join(", ", d.Letters.Select(l => l + ":"))}) needs attention",
                string.Join(" ", d.Issues), kinds: d.IssueKinds.Distinct().OrderBy(k => k).ToList());

        // Jobs imported or changed in the desktop app but never saved don't run (or run with their old settings).
        foreach (var draft in JobDrafts.Read(_paths).Where(d => DateTime.UtcNow - d.SinceUtc > DraftGrace))
        {
            var saved = draft.OriginalId == null ? null : _config.FindJob(draft.OriginalId);
            if (draft.OriginalId == null && _config.FindJob(draft.Job.Id) != null) continue; // saved meanwhile
            var since = Format.LocalTime(draft.SinceUtc);
            if (saved == null)
                Add($"draft:{draft.Job.Id}", NotifyLevel.Warning, $"{draft.Job.Name}: not saved, so it doesn't run",
                    $"This job ({draft.Job.SourceDisplay} → {draft.Job.DestinationPath}) was added in the desktop app ({since}) but never saved. " +
                    "Open Ready Data Backup › Jobs, check it and click Save, or delete it if you don't want it.");
            else
                Add($"draft:{saved.Id}", NotifyLevel.Warning, $"{saved.Name}: changes not saved",
                    $"Changes made in the desktop app ({since}) aren't saved, so the job still runs with its old settings. " +
                    "Open Ready Data Backup › Jobs and click Save or Discard changes.", saved.Id);
        }

        // A drive the old scripts backed up, whose old task is turned off, and no job here took over.
        if (checkTasks)
            foreach (var gap in LegacyCoverage.Find(LegacyCoverage.LegacyTasks(), _config.Jobs))
                AddGap(gap);

        // Warnings the user turned off stay hidden, unless they get worse.
        foreach (var f in report.Findings.Where(f => IsMuted(f, m.Muted)).ToList())
        {
            report.Findings.Remove(f);
            report.Muted.Add(f);
        }
        return report;

        void Add(string key, NotifyLevel level, string title, string message, string? jobId = null, List<string>? kinds = null)
        {
            if (report.Findings.Any(f => f.Key == key)) return;
            report.Findings.Add(new MonitorFinding { Key = key, Level = level, Title = title, Message = message, JobId = jobId, Kinds = kinds });
        }

        void AddGap(LegacyGap gap)
        {
            var src = PathUtil.NormalizeDir(gap.Copy.Source);
            var vol = drives.VolumeFor(src);
            var name = src + (vol is { Label: { Length: > 0 } label } && PathUtil.SamePath(src, vol.Letter + ":\\") ? $" ({label})" : "");
            var last = gap.Task.LastRun is { } run ? $" (last run {Format.LocalTime(run.ToUniversalTime())})" : "";
            Add($"uncovered:{PathUtil.WithSlash(src).ToUpperInvariant()}", NotifyLevel.Error, $"{name} is not backed up",
                $"The old scheduled task '{gap.Task.Name}' copied {src} to {gap.Copy.Destination}, but it is turned off{last} " +
                $"and no job here backs up {src}. " +
                (gap.Copy.Script != null ? $"To add one, go to Jobs › Import, choose {gap.Copy.Script} and click Save. " : "Add a job for it on the Jobs page. ") +
                $"If {src} doesn't need a backup any more, delete the old task in Task Scheduler or turn this warning off.");
        }

        void CheckLocation(BackupJob job, string path, string label, string? marker)
        {
            var root = Path.GetPathRoot(path) ?? path;
            if (!Directory.Exists(path))
                Add($"missing:{job.Id}:{label}", NotifyLevel.Error, $"{job.Name}: {label.ToLowerInvariant()} {(Directory.Exists(root) ? "folder" : "drive")} missing",
                    $"{path} is not available. Backups for this job cannot run.", job.Id);
            else if (!string.IsNullOrWhiteSpace(marker) && !File.Exists(Path.Combine(path, marker)))
                Add($"marker:{job.Id}:{label}", NotifyLevel.Error, $"{job.Name}: {label.ToLowerInvariant()} identity marker missing",
                    $"{marker} is not on {path}. A different drive may now be using that letter.", job.Id);
        }
    }

    /// <summary>Unsaved jobs are expected while someone is editing; they're only reported after this long.</summary>
    public static readonly TimeSpan DraftGrace = TimeSpan.FromMinutes(30);

    /// <summary>True when the user turned this warning off and it hasn't become worse since.</summary>
    public static bool IsMuted(MonitorFinding f, IEnumerable<MutedWarning>? muted) =>
        muted != null && muted.Any(m => m.Key == f.Key && f.Level <= m.Level &&
                                        (f.Kinds is not { Count: > 0 } || f.Kinds.All(k => m.Kinds?.Contains(k) == true)));

    /// <summary>What to store to turn this warning off.</summary>
    public static MutedWarning MuteFor(MonitorFinding f) =>
        new() { Key = f.Key, Kinds = f.Kinds?.ToList(), Level = f.Level, Title = f.Title, MutedUtc = DateTime.UtcNow };

    /// <summary>Evaluate, persist the report for the dashboard and send alerts for new / escalated / overdue findings.</summary>
    public async Task<MonitorReport> RunAndAlertAsync(CancellationToken ct = default) =>
        await AlertAsync(await EvaluateAsync(checkTasks: true, ct: ct));

    /// <summary>Persists a report and sends alerts for its new / escalated / overdue findings, and for resolved ones.</summary>
    public async Task<MonitorReport> AlertAsync(MonitorReport report, DateTime? nowUtc = null)
    {
        Json.WriteAtomic(_paths.MonitorReportFile, report);

        var state = Json.TryRead<AlertState>(_paths.AlertsFile) ?? new AlertState();
        var notifier = new Notifier(_config, _history);
        var now = nowUtc ?? DateTime.UtcNow;
        var remind = TimeSpan.FromHours(Math.Max(1, _config.Monitor.RemindAfterHours));

        foreach (var f in report.Findings)
        {
            var isNew = !state.Active.TryGetValue(f.Key, out var entry);
            entry ??= new AlertEntry { FirstSeenUtc = now };
            // Worse, or a disk with another problem than the one already reported
            var escalated = !isNew && (f.Level > entry.Level || entry.Kinds != null && f.Kinds?.Except(entry.Kinds).Any(k => k != "hot") == true);
            var due = now - entry.LastSentUtc > remind;
            entry.Level = f.Level;
            entry.Title = f.Title;
            entry.Kinds = f.Kinds;
            entry.LastDetectedUtc = now;
            if (isNew || escalated)
            {
                var line = $"{f.Title}: {f.Message}";
                if (f.Level >= NotifyLevel.Error) EngineLog.Error(line);
                else EngineLog.Warn(line);
            }
            if (isNew || escalated || due)
            {
                await notifier.PublishAsync(new AppEvent { Level = f.Level, Title = f.Title, Message = f.Message, JobId = f.JobId },
                    isNew ? null : $"(Ongoing since {Format.LocalTime(entry.FirstSeenUtc)}.)");
                entry.LastSentUtc = now;
            }
            state.Active[f.Key] = entry;
        }

        foreach (var key in state.Active.Keys.Where(k => report.Findings.All(f => f.Key != k)).ToList())
        {
            var old = state.Active[key];
            var muted = report.Muted.Any(f => f.Key == key);
            if (!muted && MayComeBack(key, old, report, now)) continue;
            state.Active.Remove(key);
            // Turned off by the user: it isn't resolved, so don't say so.
            if (muted) continue;
            EngineLog.Info("Resolved: " + old.Title);
            if (old.Level >= NotifyLevel.Warning)
                await notifier.PublishAsync(new AppEvent { Level = NotifyLevel.Success, Title = "Resolved: " + old.Title, Message = "This issue is no longer detected." });
        }

        Json.WriteAtomic(_paths.AlertsFile, state);
        _history.Cleanup(_config.General);
        return report;
    }

    /// <summary>A disk's temperature goes up and down around the limit all day; it counts as resolved after staying below it this long.</summary>
    public static readonly TimeSpan HeatQuietTime = TimeSpan.FromHours(24);

    /// <summary>True when a problem wasn't found this time but that doesn't mean it is over.</summary>
    private static bool MayComeBack(string key, AlertEntry old, MonitorReport report, DateTime now)
    {
        // The drives couldn't be read this time, so nothing is known about them.
        if (report.Drives?.Error != null && (key.StartsWith("disk:", StringComparison.Ordinal) || key.StartsWith("space:", StringComparison.Ordinal))) return true;
        return old.Kinds is ["hot"] && now - old.LastDetectedUtc < HeatQuietTime;
    }
}
