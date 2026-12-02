using System.Diagnostics;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Engine;

/// <summary>Global "pause all scheduled backups" switch. Kept as state (not config) so editing settings never clears it.</summary>
public sealed class PauseState
{
    /// <summary>Scheduled runs are skipped until this time. <see cref="DateTime.MaxValue"/> means until resumed.</summary>
    public DateTime PausedUntilUtc { get; set; }
    public DateTime PausedAtUtc { get; set; } = DateTime.UtcNow;
    public string PausedBy { get; set; } = "";
    public string? Reason { get; set; }

    public bool IsIndefinite => PausedUntilUtc >= DateTime.MaxValue.AddDays(-1);
    public bool IsActive(DateTime utcNow) => PausedUntilUtc > utcNow;
    public string Describe() => IsIndefinite ? "until you resume them" : "until " + Format.LocalTime(PausedUntilUtc);
}

/// <summary>Actions on jobs shared by the desktop app and the web dashboard.</summary>
public static class JobControl
{
    /// <summary>
    /// Starts a backup in the background. Prefers the job's scheduled task (runs as SYSTEM, survives logoff, appears in
    /// Task Scheduler history); otherwise launches <c>--run-job</c> directly.
    /// </summary>
    public static void Start(AppPaths paths, BackupJob job, RunTrigger trigger, string exePath)
    {
        var history = new HistoryStore(paths);
        if (history.ReadActiveStatus(job.Id) != null)
            throw new InvalidOperationException($"'{job.Name}' is already running.");
        if (Elevation.IsElevated && TaskSchedulerService.FindJobTask(job.Id) is { Enabled: true })
        {
            ControlFiles.MarkTrigger(paths, job.Id, trigger);
            if (TaskSchedulerService.RunJobTask(job.Id))
            {
                EngineLog.Info($"Started '{job.Name}' ({trigger}) through its scheduled task");
                return;
            }
        }
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
        };
        psi.ArgumentList.Add("--run-job");
        psi.ArgumentList.Add(job.Id);
        psi.ArgumentList.Add("--trigger");
        psi.ArgumentList.Add(trigger.ToString());
        var dataOverride = Environment.GetEnvironmentVariable(AppPaths.DataEnvVar);
        if (!string.IsNullOrEmpty(dataOverride)) psi.Environment[AppPaths.DataEnvVar] = dataOverride;
        Process.Start(psi)?.Dispose();
        EngineLog.Info($"Started '{job.Name}' ({trigger}) as a separate process");
    }

    public static void Cancel(AppPaths paths, BackupJob job)
    {
        ControlFiles.RequestCancel(paths, job.Id);
        EngineLog.Info($"Cancel requested for '{job.Name}'");
    }

    /// <summary>Approves the job's pending safety hold and starts the run that makes those changes.</summary>
    public static void ApproveHold(AppPaths paths, BackupJob job, string approvedBy, string exePath)
    {
        var state = new HistoryStore(paths).LoadJobState(job.Id);
        if (state.PendingHold is not { } hold) throw new InvalidOperationException("This job has no pending safety hold.");
        ControlFiles.WriteApproval(paths, job.Id, new Approval
        {
            MaxDeletes = hold.Deletes,
            MaxChanges = hold.Changes,
            HoldRunId = state.PendingHoldRunId,
            ApprovedBy = approvedBy,
        });
        EngineLog.Info($"Safety hold on '{job.Name}' approved by {approvedBy} ({hold.Deletes} deletes, {hold.Changes} overwrites)");
        Start(paths, job, RunTrigger.Approved, exePath);
    }

    // ---- Pause ----------------------------------------------------------------------------------

    public static PauseState? ReadPause(AppPaths paths)
    {
        var p = Json.TryRead<PauseState>(paths.PauseFile);
        return p != null && p.IsActive(DateTime.UtcNow) ? p : null;
    }

    public static PauseState Pause(AppPaths paths, TimeSpan? duration, string by, string? reason = null)
    {
        var state = new PauseState
        {
            PausedUntilUtc = duration is { } d ? DateTime.UtcNow + d : DateTime.MaxValue,
            PausedBy = by,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
        };
        Json.WriteAtomic(paths.PauseFile, state);
        EngineLog.Info($"Scheduled backups paused {state.Describe()} by {by}" + (state.Reason != null ? $" ({state.Reason})" : ""));
        new HistoryStore(paths).AppendEvent(new AppEvent
        {
            Level = NotifyLevel.Warning,
            Title = "Scheduled backups paused",
            Message = $"Paused {state.Describe()} by {by}." + (state.Reason != null ? " " + state.Reason : ""),
        });
        return state;
    }

    public static void Resume(AppPaths paths, string by)
    {
        if (!File.Exists(paths.PauseFile)) return;
        File.Delete(paths.PauseFile);
        EngineLog.Info($"Scheduled backups resumed by {by}");
        new HistoryStore(paths).AppendEvent(new AppEvent { Level = NotifyLevel.Info, Title = "Scheduled backups resumed", Message = $"Resumed by {by}." });
    }
}

/// <summary>Overall health of one job, as shown on dashboards.</summary>
public enum JobHealth { Neutral, Good, Info, Running, Warning, Error }

public static class JobStatus
{
    public static bool IsOverdue(BackupJob job, JobState state) =>
        state.LastSuccessUtc is { } t && job.Schedule.Enabled && job.Alerts.StaleAfterHours > 0 &&
        (DateTime.UtcNow - t).TotalHours > job.Alerts.StaleAfterHours;

    /// <summary>Colour category and short label for a job card.</summary>
    public static (JobHealth Health, string Text) Describe(BackupJob job, JobState state, LiveStatus? live, IReadOnlyCollection<MonitorFinding> findings)
    {
        if (live != null && live.Phase != RunPhase.Finished)
        {
            return (JobHealth.Running, live.Phase switch
            {
                RunPhase.Queued => "Queued",
                RunPhase.Scanning => "Comparing",
                RunPhase.Versioning => "Versioning",
                RunPhase.Copying => "Copying",
                RunPhase.Verifying => "Verifying",
                RunPhase.Pruning => "Cleaning up",
                _ => "Running",
            });
        }
        if (!job.Enabled) return (JobHealth.Neutral, "Disabled");
        if (state.PendingHold != null) return (JobHealth.Error, "Needs review");
        var mine = findings.Where(f => f.JobId == job.Id).ToList();
        if (mine.FirstOrDefault(f => f.Level >= NotifyLevel.Error) is { } err)
            return (JobHealth.Error, err.Key.StartsWith("missing") || err.Key.StartsWith("marker") ? "Drive missing" : "Attention");
        var health = state.LastOutcome switch
        {
            RunOutcome.Success => JobHealth.Good,
            RunOutcome.Warning => JobHealth.Warning,
            RunOutcome.Failed => JobHealth.Error,
            RunOutcome.Cancelled => JobHealth.Warning,
            _ => JobHealth.Neutral,
        };
        if (IsOverdue(job, state)) return (health == JobHealth.Error ? JobHealth.Error : JobHealth.Warning, "Overdue");
        if (health == JobHealth.Good && mine.Count > 0) health = JobHealth.Warning;
        return (health, state.LastOutcome switch
        {
            RunOutcome.Success => health == JobHealth.Good ? "Healthy" : "Warnings",
            RunOutcome.Warning => "Warnings",
            RunOutcome.Failed => "Failed",
            RunOutcome.Cancelled => "Cancelled",
            RunOutcome.Skipped => "Skipped",
            null => "Never run",
            _ => state.LastOutcome.ToString()!,
        });
    }
}
