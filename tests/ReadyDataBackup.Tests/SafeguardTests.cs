using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Tests;

/// <summary>Safeguards: unsaved jobs, drives the old scripts backed up, the log of job changes, and turned-off warnings.</summary>
public static partial class Program
{
    private static AppPaths SafeguardPaths(string name)
    {
        var root = Path.Combine(_work, "safeguard-" + name);
        if (Directory.Exists(root)) VersionStore.TryDeleteDirectory(root);
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        return paths;
    }

    private static Task JobChangeLog()
    {
        var a = new BackupJob { Name = "File Backup", SourcePath = @"E:\", DestinationPath = @"G:\" };
        var b = new BackupJob { Name = "File Backup Media", SourcePath = @"F:\", DestinationPath = @"H:\" };
        var lines = JobChanges.Describe([b], [b, a]);
        Check(lines.Count == 1 && lines[0].StartsWith("Job added: 'File Backup' (E:\\ → G:\\, mirror, daily at 05:30, 17:30"), "added: " + string.Join(" | ", lines));

        var a2 = a.Clone();
        a2.Schedule.Times = ["17:30"];
        a2.Schedule.Days = [DayOfWeek.Monday, DayOfWeek.Friday];
        a2.Enabled = false;
        a2.Versioning.KeepDays = 7;
        a2.Name = "Main storage";
        lines = JobChanges.Describe([a, b], [a2, b]);
        var line = lines.SingleOrDefault() ?? "";
        Check(line.StartsWith("Job changed: 'Main storage': renamed from 'File Backup'") && line.Contains("turned off") &&
              line.Contains("schedule daily at 05:30, 17:30 → on Mon, Fri at 17:30") && line.Contains("versions changed"), "changed: " + line);

        lines = JobChanges.Describe([a, b], [b]);
        Check(lines.SequenceEqual(["Job deleted: 'File Backup' (E:\\ → G:\\)"]), "deleted: " + string.Join(" | ", lines));

        var net = new BackupJob { Name = "PC – Docs", Network = new NetworkSource { Computer = "PC", ShareName = "RDB-1$", ProtectedPassword = "old" } };
        var renewed = net.Clone();
        renewed.Network!.ProtectedPassword = "new";
        Check(JobChanges.Describe([net], [renewed]).Count == 0, "a renewed password for the other PC isn't logged");
        Check(JobChanges.Describe([a, b], [a.Clone(), b.Clone()]).Count == 0, "saving without changes logs nothing");

        // Every save of the configuration logs its job changes, whichever app made it.
        var paths = SafeguardPaths("changes");
        var store = new ConfigStore(paths);
        store.Save(new AppConfig { Jobs = [b] });
        store.Update(c => c.Jobs.Add(a));
        store.Update(c => c.Jobs.RemoveAll(j => j.Id == b.Id));
        var log = string.Join("\n", Directory.GetFiles(Path.Combine(_work, "logs"), "engine-*.log").Select(File.ReadAllText));
        Check(log.Contains("Job added: 'File Backup Media' (F:\\ → H:\\") && log.Contains("Job added: 'File Backup' (E:\\ → G:\\") &&
              log.Contains("Job deleted: 'File Backup Media' (F:\\ → H:\\)"), "the log has the jobs added and deleted");
        return Task.CompletedTask;
    }

    private static async Task UnsavedJobs()
    {
        var paths = SafeguardPaths("drafts");
        var saved = new BackupJob { Name = "File Backup Media", SourcePath = @"F:\", DestinationPath = @"H:\" };
        var config = new AppConfig { Jobs = [saved] };
        new ConfigStore(paths).Save(config);

        var imported = new BackupJob { Name = "File Backup", SourcePath = @"E:\", DestinationPath = @"G:\" };
        var changed = saved.Clone();
        changed.Schedule.Times = ["19:00"];
        var net = new BackupJob { Name = "PC – Docs", Network = new NetworkSource { Computer = "PC", ShareName = "RDB-1$", ProtectedPassword = "secret" } };
        var old = DateTime.UtcNow.AddHours(-2);
        Check(JobDrafts.Write(paths, [
            new JobDraft { Job = imported, SinceUtc = old },
            new JobDraft { OriginalId = saved.Id, Job = changed, SinceUtc = old },
            new JobDraft { Job = net, SinceUtc = DateTime.UtcNow },
        ]), "unsaved jobs written");
        Check(!File.ReadAllText(paths.JobDraftsFile).Contains("secret"), "the other PC's password isn't kept with unsaved jobs");
        var back = JobDrafts.Read(paths);
        Check(back.Count == 3 && back[0].Job.Name == "File Backup" && back[1].OriginalId == saved.Id && back[1].Job.Schedule.Times.SequenceEqual(["19:00"]),
            "unsaved jobs read back");

        var report = await new MonitorService(config, paths).EvaluateAsync(checkTasks: false, new DriveHealthReport());
        var titles = report.Findings.Select(f => f.Title).ToList();
        Check(titles.Contains("File Backup: not saved, so it doesn't run"), "health check: a job that was never saved doesn't run");
        Check(titles.Contains("File Backup Media: changes not saved"), "health check: unsaved changes to a saved job");
        Check(!titles.Any(t => t.StartsWith("PC – Docs")), "health check: a job being edited right now isn't reported yet");

        Check(JobDrafts.Write(paths, []) && !File.Exists(paths.JobDraftsFile), "no unsaved jobs: the file is removed");
    }

    private static Task OldTaskCoverage()
    {
        var root = Path.Combine(_work, "legacy");
        if (Directory.Exists(root)) VersionStore.TryDeleteDirectory(root);
        var main = Directory.CreateDirectory(Path.Combine(root, "MainStor")).FullName;
        var media = Directory.CreateDirectory(Path.Combine(root, "Media")).FullName;
        var backup = Path.Combine(root, "BackupStor");
        var gone = Path.Combine(root, "Unplugged");
        var bat = Path.Combine(root, "FileBackup.bat");
        File.WriteAllText(bat, $"""
            IF EXIST "{main}\MainStorSource231.txt" (
              ROBOCOPY "{main}" "{backup}" /mir /b /r:0 /copyall /xd 'system volume information' /mt:2 /np xf/ MainStorSource231.txt
            )
            ROBOCOPY "{gone}" "{backup}\old" /e
            """);

        var copies = LegacyCoverage.Copies($"\"{bat}\"");
        Check(copies.Count == 2 && PathUtil.SamePath(copies[0].Source, main) && PathUtil.SamePath(copies[0].Destination, backup) && copies[0].Script == Path.GetFullPath(bat),
            "what an old task's batch file copies: " + string.Join(", ", copies.Select(c => $"{c.Source} → {c.Destination}")));
        var direct = LegacyCoverage.Copies($"robocopy.exe \"{media}\" \"{backup}\\media\" /mir");
        Check(direct.Count == 1 && PathUtil.SamePath(direct[0].Source, media) && direct[0].Script == null, "robocopy run straight from the task");

        var offTask = new ScheduledTaskInfo { Name = "FileBackup", Path = @"\FileBackup", Enabled = false, State = "Disabled", Action = $"\"{bat}\"", LastRun = new DateTime(2026, 12, 1, 17, 30, 0) };
        var onTask = new ScheduledTaskInfo { Name = "FileBackupMedia", Path = @"\FileBackupMedia", Enabled = true, State = "Ready", Action = $"robocopy \"{media}\" \"{backup}\\media\" /mir" };
        var gaps = LegacyCoverage.Find([offTask, onTask], []);
        Check(gaps.Count == 1 && PathUtil.SamePath(gaps[0].Copy.Source, main),
            "only the turned-off task's drive that still exists is reported: " + string.Join(", ", gaps.Select(g => g.Copy.Source)));

        var job = new BackupJob { Name = "File Backup", SourcePath = main, DestinationPath = backup };
        Check(LegacyCoverage.Find([offTask], [job]).Count == 0, "a job for the same folder takes over");
        Check(LegacyCoverage.Find([offTask], [new BackupJob { SourcePath = root, DestinationPath = backup }]).Count == 0, "a job for a folder that contains it takes over");
        job.Enabled = false;
        Check(LegacyCoverage.Find([offTask], [job]).Count == 1, "a turned-off job doesn't count");
        Check(LegacyCoverage.Find([offTask], [new BackupJob { SourcePath = Path.Combine(main, "Photos"), DestinationPath = backup }]).Count == 1,
            "a job for only part of it doesn't count");
        return Task.CompletedTask;
    }

    private static async Task TurnedOffWarnings()
    {
        var paths = SafeguardPaths("muted");
        var config = new AppConfig();
        var settings = config.Monitor;
        var disk = new DiskHealth { Number = 1, Name = "WD Elements", Serial = "9ZZ1TEST", Health = "Healthy", Operational = "OK", Temperature = 56, Letters = ["E", "F"] };
        DriveHealthService.Assess(disk, settings);
        var drives = new DriveHealthReport { Disks = [disk] };
        var service = new MonitorService(config, paths);

        var report = await service.EvaluateAsync(checkTasks: false, drives);
        var hot = report.Findings.SingleOrDefault(f => f.Key == "disk:9ZZ1TEST");
        Check(hot != null && hot.Kinds!.SequenceEqual(["hot"]) && hot.Level == NotifyLevel.Warning, "a hot disk is a warning of kind hot");
        await service.AlertAsync(report);
        Check(Json.TryRead<AlertState>(paths.AlertsFile)!.Active.ContainsKey("disk:9ZZ1TEST"), "the warning was sent");

        config.Monitor.Muted.Add(MonitorService.MuteFor(hot!));
        report = await service.EvaluateAsync(checkTasks: false, drives);
        Check(report.Findings.All(f => f.Key != "disk:9ZZ1TEST") && report.Muted.Any(f => f.Key == "disk:9ZZ1TEST"), "turned off: not shown");
        var eventsBefore = new HistoryStore(paths).ReadEvents(100).Count;
        await service.AlertAsync(report);
        var events = new HistoryStore(paths).ReadEvents(100);
        Check(events.Count == eventsBefore && !Json.TryRead<AlertState>(paths.AlertsFile)!.Active.ContainsKey("disk:9ZZ1TEST"),
            "turned off: no 'Resolved' message, since it isn't resolved");

        disk.ReallocatedSectors = 8;
        DriveHealthService.Assess(disk, settings);
        report = await service.EvaluateAsync(checkTasks: false, drives);
        Check(report.Findings.Any(f => f.Key == "disk:9ZZ1TEST"), "the same disk with a different problem shows again");

        disk.ReallocatedSectors = null;
        disk.Health = "Unhealthy";
        DriveHealthService.Assess(disk, settings);
        report = await service.EvaluateAsync(checkTasks: false, drives);
        Check(report.Findings.Any(f => f.Key == "disk:9ZZ1TEST" && f.Level == NotifyLevel.Error), "the disk getting worse shows again");

        // Turned off in the config: the desktop app's Save settings and the web dashboard's keep the list.
        var store = new ConfigStore(paths);
        store.Save(config);
        Check(store.Load().Monitor.Muted.Count == 1, "turned-off warnings are saved with the settings");
        File.WriteAllText(paths.ConfigFile, """{"Monitor":{"Enabled":true,"Muted":null}}""");
        Check(store.Load().Monitor.Muted is { Count: 0 }, "older settings files get an empty list");
    }

    private static async Task WarningsThatComeAndGo()
    {
        var paths = SafeguardPaths("comeandgo");
        var config = new AppConfig();
        var service = new MonitorService(config, paths);
        var disk = new DiskHealth { Number = 1, Name = "WD Elements", Serial = "9ZZ1TEST", Health = "Healthy", Operational = "OK", Letters = ["E", "F"] };
        var start = new DateTime(2026, 12, 2, 19, 7, 0, DateTimeKind.Utc);
        IReadOnlyList<AppEvent> Events() => new HistoryStore(paths).ReadEvents(200);
        async Task At(double hours, int temperature, string? error = null)
        {
            disk.Temperature = temperature;
            DriveHealthService.Assess(disk, config.Monitor);
            var drives = error == null ? new DriveHealthReport { Disks = [disk] } : new DriveHealthReport { Error = error };
            await service.AlertAsync(await service.EvaluateAsync(checkTasks: false, drives), start.AddHours(hours));
        }

        await At(0, 56);
        Check(Events().Count == 1, "a hot disk: one message");
        for (var h = 1; h < 24; h++) await At(h, h % 2 == 0 ? 55 : 54);
        Check(Events().Count == 1, $"up and down around the limit all day: nothing more ({Events().Count})");
        await At(25, 55);
        Check(Events().Count == 2 && Events().All(e => e.Level == NotifyLevel.Warning), "still hot a day later: one reminder");
        await At(26, 54, "Drive health query timed out.");
        await At(60, 54, "Drive health query timed out.");
        Check(Events().Count == 2, "the drives can't be read: not called resolved");
        await At(61, 50);
        Check(Events().Count == 3 && Events().Count(e => e.Title.StartsWith("Resolved: ")) == 1, "below the limit for a day: resolved, once");

        await At(62, 56);
        disk.ReallocatedSectors = 8;
        await At(63, 56);
        Check(Events().Count == 5 && Events().Count(e => e.Message.Contains("8 reallocated sectors")) == 1, "another problem on a disk that is already hot is sent right away");
        disk.ReallocatedSectors = null;
        await At(64, 50);
        Check(Events().Count == 6, "other problems are resolved as soon as they are gone");
    }
}
