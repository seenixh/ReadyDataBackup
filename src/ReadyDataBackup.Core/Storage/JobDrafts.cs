using ReadyDataBackup.Core.Models;

namespace ReadyDataBackup.Core.Storage;

/// <summary>A job added, imported or changed in the desktop app but not saved yet. Unsaved jobs don't run.</summary>
public sealed class JobDraft
{
    /// <summary>The saved job this draft changes, or null for a job that was never saved.</summary>
    public string? OriginalId { get; set; }
    /// <summary>When the job was added or first changed.</summary>
    public DateTime SinceUtc { get; set; }
    public BackupJob Job { get; set; } = new();
}

public sealed class JobDraftFile
{
    public List<JobDraft> Drafts { get; set; } = new();
}

/// <summary>
/// Keeps the desktop app's unsaved jobs in state/job-drafts.json, so closing the app, an update or a restart
/// doesn't lose them, and the health check can warn that they don't run.
/// </summary>
public static class JobDrafts
{
    public static List<JobDraft> Read(AppPaths paths)
    {
        var drafts = Json.TryRead<JobDraftFile>(paths.JobDraftsFile)?.Drafts?.Where(d => d?.Job != null).ToList() ?? new();
        ConfigStore.Normalize(new AppConfig { Jobs = drafts.Select(d => d.Job).ToList() });
        return drafts;
    }

    /// <summary>Writes the drafts, or removes the file when there are none. False when it couldn't be written.</summary>
    public static bool Write(AppPaths paths, IEnumerable<JobDraft> drafts)
    {
        var list = drafts.Select(d => new JobDraft { OriginalId = d.OriginalId, SinceUtc = d.SinceUtc, Job = WithoutSecrets(d.Job) }).ToList();
        try
        {
            if (list.Count == 0)
            {
                if (File.Exists(paths.JobDraftsFile)) File.Delete(paths.JobDraftsFile);
            }
            else
            {
                paths.EnsureCreated();
                Json.WriteAtomic(paths.JobDraftsFile, new JobDraftFile { Drafts = list });
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Util.EngineLog.Warn("Unsaved jobs could not be kept for next time: " + ex.Message);
            return false;
        }
    }

    /// <summary>The other PC's sign-in stays in the saved job only.</summary>
    private static BackupJob WithoutSecrets(BackupJob job)
    {
        var copy = job.Clone();
        if (copy.Network != null) copy.Network.ProtectedPassword = null;
        return copy;
    }
}
