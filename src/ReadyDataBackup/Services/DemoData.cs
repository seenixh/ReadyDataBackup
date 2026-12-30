using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Storage;

namespace ReadyDataBackup.Services;

/// <summary>
/// Fills an empty data folder with realistic sample jobs, history, a running job, a safety hold,
/// drive health and version snapshots. Used by --screenshots to check every page without real drives.
/// </summary>
public static class DemoData
{
    private const long GB = 1024L * 1024 * 1024;
    private const long TB = 1024L * GB;

    public static AppServices Create(AppPaths paths)
    {
        paths.EnsureCreated();
        var now = DateTime.UtcNow;
        var main = new BackupJob
        {
            Name = "Main storage", SourcePath = @"D:\Storage\", DestinationPath = @"E:\Storage\",
            SourceMarker = "MainDrive.id", DestinationMarker = "BackupDrive.id",
        };
        var media = new BackupJob
        {
            Name = "Media", SourcePath = @"D:\Media\", DestinationPath = @"E:\Media\",
            SourceMarker = "MainDrive.id", DestinationMarker = "BackupDrive.id",
        };
        var inbox = new BackupJob
        {
            Name = "New files", SourcePath = @"D:\New\", DestinationPath = @"E:\New\",
            SourceMarker = "MainDrive.id", DestinationMarker = "BackupDrive.id",
        };
        inbox.Schedule.Times = ["06:00", "12:00", "18:00"];
        var cfg = new AppConfig { Jobs = [main, media, inbox] };
        cfg.Notifications.Webhook = new WebhookSettings { Enabled = true, Kind = WebhookKind.Ntfy, Url = "https://ntfy.sh/backups-example-topic" };
        new ConfigStore(paths).Save(cfg);

        var history = new HistoryStore(paths);
        var rng = new Random(42);
        var sizes = new Dictionary<string, (long files, long bytes)>
        {
            [main.Id] = (412_885, (long)(6.42 * TB)),
            [media.Id] = (58_204, (long)(4.87 * TB)),
            [inbox.Id] = (3_118, 212 * GB),
        };

        // ---- 15 days of twice-daily history ------------------------------------------------
        var lastRuns = new Dictionary<string, RunRecord>();
        for (var day = 14; day >= 0; day--)
        {
            foreach (var hm in new[] { (5, 30), (17, 30) })
            {
                foreach (var job in cfg.Jobs)
                {
                    var startLocal = DateTime.Today.AddDays(-day).AddHours(hm.Item1).AddMinutes(hm.Item2 + cfg.Jobs.IndexOf(job) * 7);
                    var start = startLocal.ToUniversalTime();
                    if (start > now.AddMinutes(-40)) continue;
                    var (files, bytes) = sizes[job.Id];
                    var newFiles = rng.Next(0, 180);
                    var changed = rng.Next(0, 25);
                    var deleted = rng.Next(0, 12);
                    var newBytes = (long)(rng.NextDouble() * 6 * GB) * (job == media ? 4 : 1);
                    var changedBytes = (long)(rng.NextDouble() * 400 * 1024 * 1024);
                    var scanSecs = job == main ? 240 + rng.Next(60) : 45 + rng.Next(20);
                    var copySecs = (newBytes + changedBytes) / (160.0 * 1024 * 1024);
                    var run = new RunRecord
                    {
                        RunId = $"{startLocal:yyyyMMdd-HHmmss}-{job.Id[..6]}",
                        JobId = job.Id, JobName = job.Name, Trigger = RunTrigger.Scheduled, RunAs = "NT AUTHORITY\\SYSTEM",
                        SourcePath = job.SourcePath, DestinationPath = job.DestinationPath, StartedUtc = start,
                        Scan = new ScanStats
                        {
                            NewFiles = newFiles, NewBytes = newBytes, ChangedFiles = changed, ChangedBytes = changedBytes,
                            DeletedFiles = deleted, DeletedBytes = deleted * 3_400_000L, SourceFiles = files, SourceBytes = bytes,
                            SourceDirs = files / 14, Seconds = scanSecs,
                        },
                        Copy = new CopyStats { ExitCode = newFiles + changed > 0 ? 3 : 0, FilesCopied = newFiles + changed, BytesCopied = newBytes + changedBytes, FilesRemoved = deleted, Seconds = copySecs },
                        Versions = changed + deleted > 0
                            ? new VersionStats { Snapshot = startLocal.ToString("yyyy-MM-dd_HHmmss"), ItemsVersioned = changed + deleted, BytesVersioned = changedBytes + deleted * 3_400_000L }
                            : new VersionStats(),
                        Verify = new VerifyStats { FilesChecked = Math.Min(40, newFiles) + 20, BytesChecked = (long)(rng.NextDouble() * 9 * GB) },
                        DestFreeBytes = (long)(14.55 * TB) - 5 * TB - bytes / 3, DestTotalBytes = (long)(14.55 * TB),
                    };
                    run.EndedUtc = start.AddSeconds(scanSecs + copySecs + 30);
                    run.Outcome = RunOutcome.Success;
                    run.Summary = $"{newFiles + changed:N0} files copied ({Core.Util.Format.Bytes(newBytes + changedBytes)}), {deleted:N0} removed. Verified {run.Verify.FilesChecked} files.";

                    if (job == main && day == 9 && hm.Item1 == 17)
                    {
                        run.Outcome = RunOutcome.Failed;
                        run.Scan = new ScanStats();
                        run.Copy = new CopyStats();
                        run.Versions = new VersionStats();
                        run.Verify = new VerifyStats();
                        run.EndedUtc = start.AddSeconds(2);
                        run.Errors.Add(@"Destination marker BackupDrive.id not found in E:\Storage\. The backup drive may be disconnected or has a different letter.");
                        run.Summary = "Failed: the backup drive was not found (marker file missing). Nothing was copied.";
                    }
                    else if (job == media && day == 6 && hm.Item1 == 5)
                    {
                        run.Outcome = RunOutcome.Warning;
                        run.Copy.FilesFailed = 2;
                        run.CopyErrors.Add(new RobocopyError { Code = 32, Action = "Copying File", Path = @"D:\Media\Projects\render-final.mov", Message = "The process cannot access the file because it is being used by another process." });
                        run.CopyErrors.Add(new RobocopyError { Code = 32, Action = "Copying File", Path = @"D:\Media\Projects\render-final.mov.tmp", Message = "The process cannot access the file because it is being used by another process." });
                        run.Warnings.Add("2 files could not be copied (in use). They will be retried on the next run.");
                        run.Summary = $"{newFiles + changed - 2:N0} files copied, 2 failed (in use).";
                    }
                    history.SaveRun(run);
                    lastRuns[job.Id] = run;
                }
            }
        }

        // ---- The newest "New files" run was held by the safety guard -------------------------
        var heldStartLocal = DateTime.Now.AddHours(-2.3);
        var hold = new HoldInfo
        {
            Reason = "4,186 files (31.4% of the backup) would be overwritten — far above the 15% limit. Mass changes like this are typical of ransomware",
            Deletes = 12, Changes = 4_186, DeletePercent = 0.09, ChangePercent = 31.4,
            SampleChanges = Enumerable.Range(1, 60).Select(i => $@"Scans\2024\Receipts\receipt-{i:0000}.pdf").ToList(),
            SampleDeletes = Enumerable.Range(1, 12).Select(i => $@"Scans\2024\Old\scan-{i:000}.jpg").ToList(),
        };
        var heldRun = new RunRecord
        {
            RunId = $"{heldStartLocal:yyyyMMdd-HHmmss}-{inbox.Id[..6]}", JobId = inbox.Id, JobName = inbox.Name, Trigger = RunTrigger.Scheduled,
            RunAs = "NT AUTHORITY\\SYSTEM", SourcePath = inbox.SourcePath, DestinationPath = inbox.DestinationPath,
            StartedUtc = heldStartLocal.ToUniversalTime(), EndedUtc = heldStartLocal.ToUniversalTime().AddSeconds(51),
            Outcome = RunOutcome.SafetyHold, Hold = hold,
            Scan = new ScanStats { ChangedFiles = 4_186, ChangedBytes = 9 * GB, DeletedFiles = 12, SourceFiles = 13_330, SourceBytes = 212 * GB, Seconds = 48 },
            Summary = "Safety hold — nothing was changed. " + hold.Reason + ".",
        };
        history.SaveRun(heldRun);

        foreach (var job in cfg.Jobs)
        {
            var last = job == inbox ? heldRun : lastRuns[job.Id];
            var lastOk = job == inbox ? lastRuns[job.Id] : last;
            history.SaveJobState(new JobState
            {
                JobId = job.Id, LastRunId = last.RunId, LastOutcome = last.Outcome, LastRunUtc = last.StartedUtc,
                LastSuccessUtc = lastOk.EndedUtc, LastSummary = last.Summary,
                LastSourceFiles = sizes[job.Id].files, LastSourceBytes = sizes[job.Id].bytes, LastScanSeconds = 60,
                PendingHold = job == inbox ? hold : null, PendingHoldRunId = job == inbox ? heldRun.RunId : null,
            });
        }

        // ---- Media is running right now (status file owned by this process) ----------------
        history.WriteLiveStatus(new LiveStatus
        {
            JobId = media.Id, RunId = "demo", Phase = RunPhase.Copying, PhaseText = "Copying 1,284 of 3,020 files…", Percent = 42.5,
            FilesDone = 1_284, FilesTotal = 3_020, BytesDone = 182 * GB, BytesTotal = 428 * GB,
            CurrentItem = @"Video\Family\2025\Summer trip\GX010184.MP4", StartedUtc = now.AddMinutes(-26), PhaseStartedUtc = now.AddMinutes(-19),
            UpdatedUtc = now, ProcessId = Environment.ProcessId,
        });

        // ---- Events ------------------------------------------------------------------------
        void Ev(double hoursAgo, NotifyLevel level, string title, string msg, string? jobId) =>
            history.AppendEvent(new AppEvent { TimeUtc = now.AddHours(-hoursAgo), Level = level, Title = title, Message = msg, JobId = jobId });
        Ev(30, NotifyLevel.Success, "Main storage backed up", "214 files copied (3.1 GB), 6 removed. Verified 60 files.", main.Id);
        Ev(29.5, NotifyLevel.Success, "Media backed up", "18 files copied (22.4 GB).", media.Id);
        Ev(20, NotifyLevel.Warning, "Disk 2 has reallocated sectors", "ST16000NM001G (E:) reports 8 reallocated sectors. Keep an eye on it.", null);
        Ev(6, NotifyLevel.Success, "Main storage backed up", "96 files copied (1.4 GB). Verified 60 files.", main.Id);
        Ev(2.3, NotifyLevel.Error, "New files: backup paused for review", hold.Reason + ".", inbox.Id);
        Ev(0.45, NotifyLevel.Info, "Media backup started", "Scheduled run.", media.Id);

        // ---- The log -----------------------------------------------------------------------
        void Log(double hoursAgo, int pid, string role, string level, string message) =>
            File.AppendAllText(Path.Combine(paths.LogsDir, $"engine-{DateTime.Now:yyyy-MM}.log"),
                $"{DateTime.Now.AddHours(-hoursAgo):yyyy-MM-dd HH:mm:ss.fff} [{pid,6} {role}] {level,-5} {message}{Environment.NewLine}");
        Log(30.4, 4312, "service", "INFO", "Started: Ready Data Backup on Windows 11 Pro 25H2 (build 26200.7019), 64-bit, .NET 10.0.0, running as administrator");
        Log(30.4, 4312, "service", "INFO", "Web dashboard listening on https://*:8740");
        Log(30, 9120, "job", "INFO", "Main storage: 214 files copied (3.1 GB), 6 removed. Verified 60 files.");
        Log(29.5, 9544, "job", "INFO", "Media: 18 files copied (22.4 GB).");
        Log(20, 6028, "monitor", "WARN", "Disk 2 (ST16000NM001G-2KK103) has 8 reallocated sectors");
        Log(8.2, 4312, "service", "ERROR", "Sending the e-mail failed: System.Net.Mail.SmtpException: The operation has timed out.\n   at System.Net.Mail.SmtpClient.Send(MailMessage message)");
        Log(8.1, 4312, "service", "INFO", "E-mail sent on the second try.");
        Log(6, 7716, "job", "INFO", "Main storage: 96 files copied (1.4 GB). Verified 60 files.");
        Log(2.3, 8840, "job", "WARN", "New files: paused by the safety guard. 4,186 files (31.4% of the backup) would be overwritten.");
        Log(0.45, 9984, "job", "INFO", "Media: backup started (scheduled run).");

        // ---- Drives ------------------------------------------------------------------------
        DriveHealthService.Override = new DriveHealthReport
        {
            Elevated = true,
            Disks =
            [
                new DiskHealth { Number = 0, Name = "Samsung SSD 980 500GB", MediaType = "SSD", BusType = "NVMe", Size = 500 * GB, Health = "Healthy", Temperature = 41, TemperatureMax = 82, PowerOnHours = 9_412, Wear = 3, ReallocatedSectors = null, Letters = ["C"], Serial = "S64DNX0R512345" },
                new DiskHealth { Number = 1, Name = "WDC WD161KFGX-68AFPN0", MediaType = "HDD", BusType = "SATA", Size = (long)(14.55 * TB), Health = "Healthy", Temperature = 38, PowerOnHours = 21_877, ReallocatedSectors = 0, PendingSectors = 0, OfflineUncorrectable = 0, StartStopCycles = 214, LoadUnloadCycles = 1_920, Letters = ["D"], Serial = "2BKX9L7T" },
                new DiskHealth { Number = 2, Name = "ST16000NM001G-2KK103", MediaType = "HDD", BusType = "SATA", Size = (long)(14.55 * TB), Health = "Healthy", Temperature = 44, PowerOnHours = 20_115, ReallocatedSectors = 8, PendingSectors = 0, OfflineUncorrectable = 0, StartStopCycles = 198, LoadUnloadCycles = 2_311, Letters = ["E"], Serial = "ZL2A8BQ1" },
            ],
            Volumes =
            [
                new VolumeHealth { Letter = "C", Label = "Windows", FileSystem = "NTFS", Size = 476 * GB, Free = 301 * GB },
                new VolumeHealth { Letter = "D", Label = "Main", FileSystem = "NTFS", Size = (long)(14.55 * TB), Free = (long)(3.04 * TB) },
                new VolumeHealth { Letter = "E", Label = "Backup", FileSystem = "NTFS", Size = (long)(14.55 * TB), Free = (long)(1.21 * TB) },
            ],
        };

        var services = new AppServices(paths, demoMode: true);
        services.DemoFindings =
        [
            new MonitorFinding { Key = $"hold:{inbox.Id}", Level = NotifyLevel.Error, JobId = inbox.Id, Title = "New files: backup paused by the safety guard", Message = "Review the held changes on the dashboard. Until then this job is not backed up." },
            new MonitorFinding { Key = "disk:2", Level = NotifyLevel.Warning, Title = "Disk 2 (ST16000NM001G-2KK103) has 8 reallocated sectors", Message = "The backup drive E: has started remapping bad sectors. One or two can be normal; if the number grows, plan to replace it." },
        ];

        // ---- Version snapshots for the Restore page ---------------------------------------
        var demoDest = Path.Combine(paths.Root, "demo-destination");
        services.DemoDestinations[main.Id] = demoDest;
        services.DemoDestinations[media.Id] = demoDest;
        services.DemoDestinations[inbox.Id] = demoDest;
        var versions = Path.Combine(demoDest, RobocopyCommand.AppFolderName, "versions");
        string[] folders = [@"Documents\Taxes\2025", @"Documents\Insurance", @"Photos\2025\Garden", @"Projects\House plans", @"Scans\2024\Receipts"];
        string[] names = ["Return draft.pdf", "W-2.pdf", "Policy renewal.pdf", "IMG_4412.HEIC", "IMG_4413.HEIC", "Floor plan v3.dwg", "Budget.xlsx", "receipt-0042.pdf", "Notes.docx", "Quote - roofing.pdf"];
        for (var s = 0; s < 6; s++)
        {
            var created = DateTime.Now.AddDays(-s * 2.5 - 0.3);
            var name = created.ToString("yyyy-MM-dd_HHmmss");
            var folder = Path.Combine(versions, name);
            var manifest = new SnapshotManifest { Snapshot = name, JobId = main.Id, RunId = "demo", CreatedUtc = created.ToUniversalTime() };
            var count = 4 + rng.Next(8);
            for (var i = 0; i < count; i++)
            {
                var rel = Path.Combine(folders[rng.Next(folders.Length)], names[rng.Next(names.Length)]);
                if (manifest.Items.Any(x => x.Path == rel)) continue;
                var full = Path.Combine(folder, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                var size = rng.Next(20_000, 4_000_000);
                File.WriteAllBytes(full, new byte[Math.Min(size, 4096)]);
                manifest.Items.Add(new SnapshotItem
                {
                    Path = rel, Kind = rng.Next(3) == 0 ? SnapshotItemKind.Deleted : SnapshotItemKind.Changed, Size = size,
                    LastWriteUtc = created.ToUniversalTime().AddDays(-rng.Next(1, 300)),
                });
            }
            if (s == 1) manifest.Items.Add(new SnapshotItem { Path = @"Projects\Old garage design", Kind = SnapshotItemKind.Deleted, IsDir = true });
            manifest.ItemCount = manifest.Items.Count;
            manifest.TotalBytes = manifest.Items.Sum(x => x.Size);
            Json.WriteAtomic(Path.Combine(versions, name + ".json"), manifest);
        }
        return services;
    }
}
