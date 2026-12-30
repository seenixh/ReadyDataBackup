using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Companions;

/// <summary>A folder (or some files in one folder) that a companion PC shared for backup.</summary>
public sealed class CompanionItemRequest
{
    /// <summary>Display name, e.g. "Documents" or "Firefox".</summary>
    public string? Name { get; set; }
    /// <summary>The folder as it is called on the companion PC, e.g. C:\Users\Ann\Documents.</summary>
    public string? LocalPath { get; set; }
    /// <summary>Only these files of the folder (plain names). Empty = the whole folder.</summary>
    public List<string>? Files { get; set; }
    /// <summary>The hidden share the companion created for it, e.g. RDB-1a2b3c4d$.</summary>
    public string? ShareName { get; set; }
    /// <summary>Local account on the companion PC that may read the share (COMPUTER\RDBBackup).</summary>
    public string? UserName { get; set; }
    public string? Password { get; set; }
}

/// <summary>What a companion shows for one of its items.</summary>
public sealed class CompanionItemStatus
{
    public string JobId { get; set; } = "";
    public string Name { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public string ShareName { get; set; } = "";
    public bool Enabled { get; set; }
    public JobHealth Health { get; set; }
    public string StatusText { get; set; } = "";
    public string? LastSummary { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public DateTime? NextRunUtc { get; set; }
    public bool Running { get; set; }
    public double? Percent { get; set; }
    public string? PhaseText { get; set; }
    public string DestinationPath { get; set; } = "";
}

/// <summary>Backup jobs that belong to companion PCs: creating them, their status, and catching up after a PC was off.</summary>
public static class CompanionJobs
{
    public static IEnumerable<BackupJob> JobsOf(AppConfig cfg, string companionId) =>
        cfg.Jobs.Where(j => j.Network != null && string.Equals(j.Network.CompanionId, companionId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why companions can't add folders yet (null when they can).</summary>
    public static string? NotReadyReason(AppConfig cfg)
    {
        var root = cfg.Companions.DestinationRoot;
        if (string.IsNullOrWhiteSpace(root))
            return "The backup server has no folder for companion backups yet. Set one in Ready Data Backup › Settings › Companion PCs.";
        if (!Path.IsPathFullyQualified(root))
            return "The companion backup folder on the server must be a full path, e.g. G:\\Companion PCs.";
        if (CheckDestinationRoot(cfg, root).Error is { } error) return error;
        var drive = Path.GetPathRoot(root);
        if (!string.IsNullOrEmpty(drive) && !Directory.Exists(drive))
            return $"The backup drive {drive} for companion backups is not connected on the server.";
        return null;
    }

    /// <summary>
    /// Companion backups must not land inside a mirror job's destination: that job would delete them as "removed from
    /// the source". Inside a job's source is fine, and gives a second copy.
    /// </summary>
    public static (string? Error, string? Note) CheckDestinationRoot(AppConfig cfg, string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return (null, null);
        if (!Path.IsPathFullyQualified(root.Trim())) return (@"Use a full path, e.g. E:\Companion PCs.", null);
        var others = cfg.Jobs.Where(j => j.Network == null && !string.IsNullOrWhiteSpace(j.DestinationPath)).ToList();
        if (others.FirstOrDefault(j => j.Mode == BackupMode.Mirror && PathUtil.IsWithin(root, j.DestinationPath)) is { } mirror)
            return ($"{PathUtil.NormalizeDir(root)} is inside {PathUtil.NormalizeDir(mirror.DestinationPath)}, which '{mirror.Name}' keeps as an exact copy of " +
                    $"{PathUtil.NormalizeDir(mirror.SourcePath)} and would delete anything else there. " +
                    $"Choose a folder on {PathUtil.DisplayRoot(mirror.SourcePath)} instead (it is then also copied to {PathUtil.DisplayRoot(mirror.DestinationPath)} by that job) or on another drive.", null);
        if (others.FirstOrDefault(j => j.Enabled && PathUtil.IsWithin(root, j.SourcePath)) is { } copier)
            return (null, $"Also copied to {PathUtil.NormalizeDir(copier.DestinationPath)} by '{copier.Name}', so there are two copies.");
        return (null, null);
    }

    /// <summary>A sensible default: a folder on the source drive of the first whole-drive mirror job (so it gets a second copy).</summary>
    public static string SuggestDestinationRoot(AppConfig cfg)
    {
        var job = cfg.Jobs.FirstOrDefault(j => j.Network == null && j.Enabled && j.Mode == BackupMode.Mirror && PathUtil.NormalizeDir(j.SourcePath) is { Length: 3 } s && s[1] == ':')
                  ?? cfg.Jobs.FirstOrDefault(j => j.Network == null && PathUtil.NormalizeDir(j.SourcePath) is { Length: 3 } s && s[1] == ':');
        return job != null ? Path.Combine(PathUtil.NormalizeDir(job.SourcePath), "Companion PCs") : "";
    }

    public static void ValidateRequest(CompanionPc pc, CompanionItemRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.ShareName) || req.ShareName.Length > 80 ||
            !req.ShareName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '$'))
            throw new ArgumentException("The companion sent an invalid share name.");
        if (string.IsNullOrWhiteSpace(req.UserName) || req.UserName.Length > 120 || req.UserName.IndexOfAny(['"', '/', ':', '*', '?', '<', '>', '|']) >= 0)
            throw new ArgumentException("The companion sent an invalid account name.");
        if (string.IsNullOrEmpty(req.Password) || req.Password.Length > 256)
            throw new ArgumentException("The companion did not send the account password.");
        if (string.IsNullOrWhiteSpace(req.LocalPath) || req.LocalPath.Length > 1024)
            throw new ArgumentException("The companion did not say which folder this is.");
        foreach (var f in req.Files ?? [])
            if (!RobocopyCommand.IsPlainFileName(f)) throw new ArgumentException($"'{f}' is not a plain file name.");
        if ((req.Files?.Count ?? 0) > 500) throw new ArgumentException("Too many single files in one folder (500 at most); add the whole folder instead.");
    }

    /// <summary>
    /// Creates the job for a companion item, or updates the existing one for the same share. Runs inside a config
    /// update. Also renews the stored password on all of this PC's jobs (the companion uses one account for all of them).
    /// </summary>
    public static (BackupJob Job, bool Created) Upsert(AppConfig cfg, CompanionPc pc, CompanionItemRequest req)
    {
        ValidateRequest(pc, req);
        var protectedPassword = SecretProtector.Protect(req.Password);
        var files = RobocopyCommand.CleanFileList(req.Files);
        var job = JobsOf(cfg, pc.Id).FirstOrDefault(j => string.Equals(j.Network!.ShareName, req.ShareName, StringComparison.OrdinalIgnoreCase));
        var created = job == null;
        var itemName = CleanItemName(req.Name, req.LocalPath!);

        if (job == null)
        {
            var root = cfg.Companions.DestinationRoot;
            job = new BackupJob
            {
                Name = UniqueName(cfg, $"{pc.Computer} – {itemName}"),
                Mode = BackupMode.Mirror,
                DestinationPath = UniqueFolder(cfg, Path.Combine(root, pc.Computer, itemName)),
                Copy = new CopyOptions { Threads = 4, UseBackupMode = false, CopySecurity = false },
                Schedule = new ScheduleOptions
                {
                    Enabled = true,
                    Times = [TaskSchedulerService.ParseTime(cfg.Companions.DefaultTime) is { } t ? $"{t.Hours:00}:{t.Minutes:00}" : "12:30"],
                    RunMissedOnStartup = true,
                },
                Alerts = new AlertOptions { StaleAfterHours = Math.Max(0, cfg.Companions.StaleAfterHours), AlertWhenDriveMissing = true },
            };
            job.ExcludeFiles.AddRange(["desktop.ini", "~$*", "*.tmp"]);
            cfg.Jobs.Add(job);
        }

        job.Network ??= new NetworkSource();
        job.Network.CompanionId = pc.Id;
        job.Network.Computer = pc.Computer;
        job.Network.ShareName = req.ShareName!.Trim();
        job.Network.LocalPath = req.LocalPath!.Trim();
        job.Network.UserName = req.UserName!.Trim();
        job.Network.ProtectedPassword = protectedPassword;
        job.SourcePath = job.Network.UncRoot;
        job.SourceMarker = null;
        job.IncludeFiles = files;

        foreach (var other in JobsOf(cfg, pc.Id).Where(j => j != job && string.Equals(j.Network!.UserName, job.Network.UserName, StringComparison.OrdinalIgnoreCase)))
            other.Network!.ProtectedPassword = protectedPassword;
        return (job, created);
    }

    /// <summary>Creates the destination folder and its identity marker (outside the config update; touches the disk).</summary>
    public static string? PrepareDestination(BackupJob job)
    {
        var dir = PathUtil.NormalizeDir(job.DestinationPath);
        Directory.CreateDirectory(dir);
        if (!string.IsNullOrWhiteSpace(job.DestinationMarker) && File.Exists(Path.Combine(dir, job.DestinationMarker))) return null;
        var name = $"ReadyDataBackup-Destination-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}.id";
        File.WriteAllText(Path.Combine(dir, name),
            "Ready Data Backup drive identity marker. Please don't delete or move this file:\r\n" +
            "backups check for it before touching this drive.\r\n\r\n" +
            $"Role: Destination\r\nJob: {job.Name}\r\nCreated: {DateTime.Now:g} on {Environment.MachineName} (companion PC {job.Network?.Computer})\r\n");
        return name;
    }

    public static CompanionItemStatus Status(BackupJob job, HistoryStore history)
    {
        var state = history.LoadJobState(job.Id);
        var live = history.ReadActiveStatus(job.Id);
        var (health, text) = JobStatus.Describe(job, state, live, []);
        return new CompanionItemStatus
        {
            JobId = job.Id,
            Name = job.Name,
            LocalPath = job.Network?.LocalPath ?? job.SourcePath,
            Files = job.IncludeFiles.ToList(),
            ShareName = job.Network?.ShareName ?? "",
            Enabled = job.Enabled,
            Health = health,
            StatusText = text,
            LastSummary = state.LastSummary,
            LastSuccessUtc = state.LastSuccessUtc,
            LastRunUtc = state.LastRunUtc,
            NextRunUtc = TaskSchedulerService.NextRunLocal(job)?.ToUniversalTime(),
            Running = live != null,
            Percent = live?.Percent,
            PhaseText = live?.PhaseText,
            DestinationPath = job.DestinationPath,
        };
    }

    /// <summary>
    /// The PC just checked in: start any of its backups whose latest scheduled time was missed because it was off.
    /// Returns the jobs that were started.
    /// </summary>
    /// <param name="previousSeenUtc">The PC's check-in before this one: tells whether it was on when the last run was skipped.</param>
    public static List<BackupJob> CatchUp(AppConfig cfg, AppPaths paths, string companionId, string exePath, DateTime? previousSeenUtc, DateTime? nowLocal = null)
    {
        var started = new List<BackupJob>();
        if (JobControl.ReadPause(paths) != null) return started;
        var history = new HistoryStore(paths);
        foreach (var job in JobsOf(cfg, companionId).Where(j => j.Enabled))
        {
            var state = history.LoadJobState(job.Id);
            if (!NeedsCatchUp(job, state, nowLocal ?? DateTime.Now, previousSeenUtc)) continue;
            if (history.ReadActiveStatus(job.Id) != null) continue;
            try
            {
                JobControl.Start(paths, job, RunTrigger.Scheduled, exePath);
                EngineLog.Info(state.LastRunUtc == null
                    ? $"'{job.Name}': running its first backup"
                    : $"'{job.Name}': {job.Network!.Computer} is back on the network; running the backup it missed");
                started.Add(job);
            }
            catch (Exception ex)
            {
                EngineLog.Warn($"Could not start the missed backup of '{job.Name}': {ex.Message}");
            }
        }
        return started;
    }

    /// <summary>
    /// True when the latest scheduled time passed without a successful backup because the PC wasn't reachable (or the
    /// job hasn't run since). Failed runs are not retried here: they are reported and retried at the next scheduled time.
    /// A run skipped while the PC was on (it checked in, but its share couldn't be reached) is retried at most hourly.
    /// </summary>
    public static bool NeedsCatchUp(BackupJob job, JobState state, DateTime nowLocal, DateTime? previousSeenUtc = null)
    {
        if (!job.Enabled || !job.Schedule.Enabled || state.PendingHold != null) return false;
        if (TaskSchedulerService.PreviousRunLocal(job, nowLocal) is not { } slotLocal) return false;
        var slot = slotLocal.ToUniversalTime();
        var nowUtc = nowLocal.ToUniversalTime();
        if (state.LastSuccessUtc >= slot) return false;
        if (state.LastRunUtc is { } last)
        {
            if (last >= slot && state.LastOutcome != RunOutcome.Skipped) return false;
            var wasOnAtLastRun = previousSeenUtc is { } seen && seen >= last;
            if (nowUtc - last < TimeSpan.FromMinutes(wasOnAtLastRun ? 60 : 10)) return false;
        }
        // Give Task Scheduler the first few minutes after the scheduled time.
        return nowUtc - slot >= TimeSpan.FromMinutes(3);
    }

    /// <summary>Removes a companion's jobs from the configuration (their backup files stay on the drive).</summary>
    public static List<BackupJob> RemoveJobs(AppConfig cfg, string companionId)
    {
        var mine = JobsOf(cfg, companionId).ToList();
        cfg.Jobs.RemoveAll(mine.Contains);
        return mine;
    }

    // ---- Names -------------------------------------------------------------------------------------

    public static string CleanItemName(string? name, string localPath)
    {
        var n = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(localPath.TrimEnd('\\', '/')) : name.Trim();
        if (string.IsNullOrWhiteSpace(n)) n = localPath.Length >= 2 && localPath[1] == ':' ? $"Drive {char.ToUpperInvariant(localPath[0])}" : "Folder";
        var invalid = Path.GetInvalidFileNameChars();
        n = new string(n.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (n.Length > 60) n = n[..60].Trim();
        return n.Length == 0 ? "Folder" : n;
    }

    private static string UniqueName(AppConfig cfg, string name)
    {
        var candidate = name;
        for (var i = 2; cfg.Jobs.Any(j => string.Equals(j.Name, candidate, StringComparison.OrdinalIgnoreCase)); i++) candidate = $"{name} ({i})";
        return candidate;
    }

    private static string UniqueFolder(AppConfig cfg, string folder)
    {
        var candidate = folder;
        for (var i = 2; cfg.Jobs.Any(j => j.Network != null && PathUtil.Overlaps(PathUtil.NormalizeDir(j.DestinationPath), candidate)) ||
                        (Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any()); i++)
            candidate = $"{folder} ({i})";
        return candidate;
    }
}
