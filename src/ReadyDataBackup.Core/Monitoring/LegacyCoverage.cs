using ReadyDataBackup.Core.Import;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Monitoring;

/// <summary>A copy an old robocopy task made: robocopy on its command line, or in a batch file it ran.</summary>
public sealed record LegacyCopy(string Source, string Destination, string? Script);

/// <summary>A drive or folder an old task backed up that no job here backs up now.</summary>
public sealed record LegacyGap(ScheduledTaskInfo Task, LegacyCopy Copy);

/// <summary>
/// Compares the old robocopy tasks (the scripts used before this app) with the jobs, so a drive doesn't stop
/// being backed up when its old task is turned off and no job took over.
/// </summary>
public static class LegacyCoverage
{
    private static readonly object Gate = new();
    private static List<ScheduledTaskInfo>? _tasks;
    private static DateTime _tasksAt;

    /// <summary>The old robocopy tasks. Task Scheduler is scanned at most every 10 minutes.</summary>
    public static List<ScheduledTaskInfo> LegacyTasks(bool refresh = false)
    {
        lock (Gate)
        {
            if (refresh || _tasks == null || DateTime.UtcNow - _tasksAt > TimeSpan.FromMinutes(10))
            {
                _tasks = TaskSchedulerService.FindLegacyRobocopyTasks();
                _tasksAt = DateTime.UtcNow;
            }
            return _tasks;
        }
    }

    public static void Invalidate()
    {
        lock (Gate) _tasks = null;
    }

    /// <summary>Sources of turned-off old tasks that still exist and that no turned-on job backs up.</summary>
    public static List<LegacyGap> Find(IEnumerable<ScheduledTaskInfo> tasks, IEnumerable<BackupJob> jobs)
    {
        var jobList = jobs.ToList();
        var gaps = new List<LegacyGap>();
        foreach (var task in tasks.Where(t => !t.Enabled))
            foreach (var copy in Copies(task.Action))
                if (!IsCovered(copy.Source, jobList) && Exists(copy.Source) && gaps.All(g => !PathUtil.SamePath(g.Copy.Source, copy.Source)))
                    gaps.Add(new LegacyGap(task, copy));
        return gaps;
    }

    /// <summary>True when a turned-on job backs up this folder (the same folder or one that contains it).</summary>
    public static bool IsCovered(string source, IEnumerable<BackupJob> jobs) =>
        jobs.Any(j => j.Enabled && !j.IsNetworkSource && !string.IsNullOrWhiteSpace(j.SourcePath) && PathUtil.IsWithin(source, j.SourcePath));

    /// <summary>The job that backs up this folder, if any.</summary>
    public static BackupJob? CoveredBy(string source, IEnumerable<BackupJob> jobs) =>
        jobs.FirstOrDefault(j => j.Enabled && !j.IsNetworkSource && !string.IsNullOrWhiteSpace(j.SourcePath) && PathUtil.IsWithin(source, j.SourcePath));

    public static List<LegacyCopy> Copies(string action)
    {
        var list = new List<LegacyCopy>();
        if (string.IsNullOrWhiteSpace(action)) return list;
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(action);
            if (expanded.Contains("robocopy", StringComparison.OrdinalIgnoreCase))
                Add(RobocopyScriptImporter.Import(expanded, "task"), null);
            foreach (var token in Robocopy.RobocopyCommand.SplitArguments(expanded))
            {
                if (!token.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) && !token.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var file = new FileInfo(token);
                    if (file.Exists && file.Length < 1_000_000) Add(RobocopyScriptImporter.ImportFile(file.FullName), file.FullName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
        }
        catch (Exception ex) { EngineLog.Debug("Couldn't read an old task's action: " + ex.Message); }
        return list;

        void Add(ImportResult result, string? script)
        {
            foreach (var j in result.Jobs)
                if (Path.IsPathFullyQualified(j.SourcePath) && list.All(c => !PathUtil.SamePath(c.Source, j.SourcePath)))
                    list.Add(new LegacyCopy(j.SourcePath, j.DestinationPath, script));
        }
    }

    private static bool Exists(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception) { return false; }
    }
}
