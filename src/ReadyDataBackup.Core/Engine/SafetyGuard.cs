using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Engine;

public sealed record SafetyVerdict(bool Hold, string Reason, double DeletePercent, double ChangePercent, long DestinationFiles);

/// <summary>
/// Stops a run before it touches the destination when the change set looks abnormal: mass deletion
/// (wrong/empty source, accidental delete) or mass modification (a classic ransomware signature).
/// </summary>
public static class SafetyGuard
{
    public static SafetyVerdict Evaluate(SafetyOptions o, BackupMode mode, ScanStats s)
    {
        // Files on the destination before this run ≈ unchanged + changed + extra = source − new + extra.
        var destFiles = Math.Max(0, s.SourceFiles - s.NewFiles + s.DeletedFiles);
        var baseCount = Math.Max(1, destFiles);
        var deletes = mode == BackupMode.Mirror ? s.DeletedFiles : 0;
        var delPct = deletes * 100.0 / baseCount;
        var chgPct = s.ChangedFiles * 100.0 / baseCount;

        if (!o.Enabled) return new SafetyVerdict(false, "", delPct, chgPct, destFiles);

        var reasons = new List<string>();
        if (mode == BackupMode.Mirror && s.SourceFiles == 0 && destFiles > 0)
            reasons.Add("the source appears to be empty");
        if (o.MaxDeletedFiles > 0 && deletes > o.MaxDeletedFiles)
            reasons.Add($"{deletes:N0} files would be removed from the backup (limit {o.MaxDeletedFiles:N0})");
        if (deletes >= o.MinAffectedFiles && delPct > o.MaxDeletePercent)
            reasons.Add($"{deletes:N0} files ({delPct:0.#}% of the backup) would be removed (limit {o.MaxDeletePercent:0.#}%)");
        if (s.ChangedFiles >= o.MinAffectedFiles && chgPct > o.MaxChangePercent)
            reasons.Add($"{s.ChangedFiles:N0} existing files ({chgPct:0.#}%) would be overwritten (limit {o.MaxChangePercent:0.#}%) — mass modification can indicate ransomware");

        return new SafetyVerdict(reasons.Count > 0, string.Join("; ", reasons), delPct, chgPct, destFiles);
    }

    /// <summary>An approval lets one run through as long as the change set is not meaningfully bigger than what was approved.</summary>
    public static bool ApprovalCovers(Approval a, ScanStats s, TimeSpan maxAge)
    {
        if (DateTime.UtcNow - a.ApprovedUtc > maxAge) return false;
        bool Within(long actual, long approved) => actual <= approved + Math.Max(100, approved / 10);
        return Within(s.DeletedFiles, a.MaxDeletes) && Within(s.ChangedFiles, a.MaxChanges);
    }
}

/// <summary>File-based signals between the desktop app and running engine processes (works across users/sessions).</summary>
public static class ControlFiles
{
    public static void RequestCancel(AppPaths p, string jobId)
    {
        Directory.CreateDirectory(p.ControlDir);
        File.WriteAllText(p.CancelFile(jobId), DateTime.UtcNow.ToString("O"));
    }

    public static bool IsCancelRequested(AppPaths p, string jobId) => File.Exists(p.CancelFile(jobId));

    public static void ClearCancel(AppPaths p, string jobId)
    {
        try { File.Delete(p.CancelFile(jobId)); } catch { }
    }

    public static void WriteApproval(AppPaths p, string jobId, Approval a) => Json.WriteAtomic(p.ApprovalFile(jobId), a);

    public static Approval? ReadApproval(AppPaths p, string jobId) => Json.TryRead<Approval>(p.ApprovalFile(jobId));

    public static void ClearApproval(AppPaths p, string jobId)
    {
        try { File.Delete(p.ApprovalFile(jobId)); } catch { }
    }

    /// <summary>Tells the next engine process (e.g. one started through Task Scheduler) why it was started.</summary>
    public static void MarkTrigger(AppPaths p, string jobId, RunTrigger trigger)
    {
        Directory.CreateDirectory(p.ControlDir);
        File.WriteAllText(p.ManualMarkerFile(jobId), trigger.ToString());
    }

    public static RunTrigger? ConsumeTrigger(AppPaths p, string jobId)
    {
        var f = p.ManualMarkerFile(jobId);
        if (!File.Exists(f)) return null;
        try
        {
            var fresh = DateTime.UtcNow - File.GetLastWriteTimeUtc(f) < TimeSpan.FromMinutes(5);
            var text = File.ReadAllText(f).Trim();
            File.Delete(f);
            return fresh && Enum.TryParse<RunTrigger>(text, out var t) ? t : null;
        }
        catch { return null; }
    }
}
