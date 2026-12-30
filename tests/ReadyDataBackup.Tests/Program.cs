using System.Text;
using ReadyDataBackup.Core.Companions;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Import;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Updates;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Tests;

/// <summary>
/// Self-contained test runner (no test framework dependency). Scenario tests drive real robocopy against
/// throw-away folders. Usage: ReadyDataBackup.Tests [workDir] [filter]
/// </summary>
public static partial class Program
{
    private static int _failures, _checks;
    private static string _work = "";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        _work = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "ReadyDataBackupTests");
        var filter = args.Length > 1 ? args[1] : null;
        if (Directory.Exists(_work)) VersionStore.TryDeleteDirectory(_work);
        Directory.CreateDirectory(_work);
        EngineLog.Init(Path.Combine(_work, "logs"), "test");
        Console.WriteLine($"Work dir: {_work}  elevated={Elevation.IsElevated}");

        var tests = new (string Name, Func<Task> Body)[]
        {
            ("Parser: entry lines", ParserEntries),
            ("Parser: errors and summary", ParserErrorsAndSummary),
            ("Paths: normalization", PathNormalization),
            ("Importer: user's robocopy scripts", ImporterUserScripts),
            ("Scenario: first run copies everything", FirstRun),
            ("Scenario: second run with no changes", NoChanges),
            ("Scenario: changes and deletions are versioned", Versioning),
            ("Scenario: restore from a snapshot", Restore),
            ("Scenario: mass deletion triggers safety hold, approval releases it", SafetyHoldAndApproval),
            ("Scenario: mass modification (ransomware pattern) triggers hold", RansomwareHold),
            ("Scenario: missing marker blocks the run", MarkerMissing),
            ("Scenario: verification detects silent corruption", VerifyCorruption),
            ("Scenario: additive mode never removes", AdditiveMode),
            ("Scenario: cancel stops a running copy", Cancel),
            ("Scenario: preview changes nothing", Preview),
            ("Scenario: unelevated run downgrades /B and warns", UnelevatedWarns),
            ("Retention: prune by age, keep protected", Prune),
            ("Scheduler: task XML validates", TaskXml),
            ("Scheduler: read-only queries", SchedulerQueries),
            ("Health: drive report", DriveHealth),
            ("Monitor: findings", MonitorFindings),
            ("Core: diagnostic log parsing", LogParsing),
            ("Core: password hashes", Passwords),
            ("Core: pause, config update, job status", PauseAndConfig),
            ("Core: settings export and import", SettingsExportImport),
            ("Companion: network jobs, catch-up, destination rules", CompanionJobRules),
            ("Companion: folders that are already backed up", CompanionOverlaps),
            ("Updates: GitHub release parsing and version checks", UpdateParsing),
            ("Updates: notes, remembered state and installer checks", UpdateStateAndNotes),
            ("Move: file, passphrase and passwords", MoveFile),
            ("Move: drives found by serial number", MoveDrives),
            ("Move: setting up the new PC", MoveApply),
            ("Move: telling the other PCs", MoveTellOtherPcs),
            ("Logs: personal details are masked", LogMasking),
            ("Logs: Save logs file", LogBundleFile),
            ("Logs: the Diagnostics page's log", LogViewing),
            ("Safeguards: the log of job changes", JobChangeLog),
            ("Safeguards: unsaved jobs are kept and reported", UnsavedJobs),
            ("Safeguards: drives the old tasks backed up", OldTaskCoverage),
            ("Safeguards: turning a warning off", TurnedOffWarnings),
            ("Safeguards: warnings that come and go", WarningsThatComeAndGo),
        };

        foreach (var (name, body) in tests)
        {
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            Console.WriteLine();
            Console.WriteLine("== " + name);
            try { await body(); }
            catch (Exception ex)
            {
                _failures++;
                Console.WriteLine("  EXCEPTION: " + ex);
            }
        }

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? $"ALL PASSED ({_checks} checks)" : $"{_failures} FAILED of {_checks} checks");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string what)
    {
        _checks++;
        if (condition) Console.WriteLine("  ok   " + what);
        else { _failures++; Console.WriteLine("  FAIL " + what); }
    }

    // ---- Unit-level -----------------------------------------------------------------------

    private static Task UpdateParsing()
    {
        Check(GitHubUpdates.ParseVersion("v1.2.3") == new Version(1, 2, 3, 0), "v1.2.3 → 1.2.3.0");
        Check(GitHubUpdates.ParseVersion("1.2") == new Version(1, 2, 0, 0), "1.2 → 1.2.0.0");
        Check(GitHubUpdates.ParseVersion("V2") == new Version(2, 0, 0, 0), "V2 → 2.0.0.0");
        Check(GitHubUpdates.ParseVersion("1.4.0-beta.1") == new Version(1, 4, 0, 0), "1.4.0-beta.1 → 1.4.0.0");
        Check(GitHubUpdates.ParseVersion("1.0.0+abc123") == new Version(1, 0, 0, 0), "build metadata ignored");
        Check(GitHubUpdates.ParseVersion("latest") == null && GitHubUpdates.ParseVersion("") == null, "no number → null");

        Check(GitHubUpdates.IsNewer(new Version(1, 0, 1), "1.0.0"), "1.0.1 is newer than 1.0.0");
        Check(GitHubUpdates.IsNewer(new Version(1, 10, 0), "1.9.9"), "1.10.0 is newer than 1.9.9 (numeric, not text)");
        Check(!GitHubUpdates.IsNewer(new Version(1, 0, 0), "1.0.0"), "same version is not newer");
        Check(!GitHubUpdates.IsNewer(new Version(1, 0), "1.0.0"), "1.0 equals 1.0.0");
        Check(!GitHubUpdates.IsNewer(new Version(0, 9, 5), "1.0.0"), "older is not newer");
        Check(GitHubUpdates.Format(new Version(1, 2, 0, 0)) == "1.2.0" && GitHubUpdates.Format(new Version(1, 2, 3, 4)) == "1.2.3.4", "version text");

        var hash = new string('a', 32) + new string('B', 32);
        Check(GitHubUpdates.ParseSha256($"{hash}  ReadyDataBackup-Setup-1.1.0.exe\n") == hash.ToLowerInvariant(), "sha256 file with name");
        Check(GitHubUpdates.ParseSha256($"{hash}\r\n") == hash.ToLowerInvariant(), "sha256 file with only the hash");
        Check(GitHubUpdates.ParseSha256("not a hash") == null, "no hash → null");

        var json = $$"""
        {
          "tag_name": "v1.1.0", "name": "Ready Data Backup 1.1.0",
          "html_url": "https://github.com/seenixh/ReadyDataBackup/releases/tag/v1.1.0",
          "published_at": "2026-12-10T09:30:00Z",
          "assets": [
            { "name": "ReadyDataBackup-Setup-1.1.0.exe", "size": 75000000, "digest": "sha256:{{hash}}",
              "browser_download_url": "https://github.com/seenixh/ReadyDataBackup/releases/download/v1.1.0/ReadyDataBackup-Setup-1.1.0.exe" },
            { "name": "ReadyDataBackup-Setup-1.1.0.exe.sha256", "size": 100,
              "browser_download_url": "https://github.com/seenixh/ReadyDataBackup/releases/download/v1.1.0/ReadyDataBackup-Setup-1.1.0.exe.sha256" },
            { "name": "ReadyDataBackupCompanion-Setup-1.1.0.exe", "size": 2300000,
              "browser_download_url": "https://github.com/seenixh/ReadyDataBackup/releases/download/v1.1.0/ReadyDataBackupCompanion-Setup-1.1.0.exe" },
            { "name": "evil.exe", "size": 1, "browser_download_url": "http://example.com/evil.exe" }
          ]
        }
        """;
        var r = GitHubUpdates.Parse(json)!;
        Check(r.Version == new Version(1, 1, 0, 0) && r.VersionText == "1.1.0", "release version from the tag");
        Check(r.PageUrl.EndsWith("/releases/tag/v1.1.0") && r.PublishedUtc?.Year == 2026, "release page and date");
        Check(r.Assets.Count == 3, "assets that aren't on GitHub over HTTPS are ignored");
        var app = r.Installer(ProjectLinks.AppInstallerPrefix);
        var companion = r.Installer(ProjectLinks.CompanionInstallerPrefix);
        Check(app?.Name == "ReadyDataBackup-Setup-1.1.0.exe", "the app's installer (not the companion's, which shares the start of its name)");
        Check(companion?.Name == "ReadyDataBackupCompanion-Setup-1.1.0.exe", "the companion's installer");
        Check(app != null && r.ChecksumFor(app)?.Name == "ReadyDataBackup-Setup-1.1.0.exe.sha256", "checksum file next to the app installer");
        Check(app?.Sha256 == hash.ToLowerInvariant(), "GitHub's digest is read");
        Check(companion != null && r.ChecksumFor(companion) == null && companion.Sha256 == null, "a companion installer without checksum is noticed");
        Check(GitHubUpdates.Parse("""{ "tag_name": "nightly" }""") == null, "a tag without a version is ignored");
        Check(GitHubUpdates.DescribeSetupExit(7).Contains("Nothing was changed"), "Setup's exit code 7 is explained");

        // Which installer each app updates with (1.1 and later).
        var appUpdates = new GitHubUpdates("Test", "1.0.0", ProjectLinks.AppInstallerPrefix);
        var companionUpdates = new GitHubUpdates("Test", "1.0.0", ProjectLinks.CompanionInstallerPrefix, ProjectLinks.AppInstallerPrefix);
        Check(appUpdates.InstallerIn(r)?.Name == "ReadyDataBackup-Setup-1.1.0.exe", "the app updates with the installer for both apps");
        Check(companionUpdates.InstallerIn(r)?.Name == "ReadyDataBackupCompanion-Setup-1.1.0.exe", "the companion prefers its own, smaller installer");
        var onlyCombined = r with { Assets = r.Assets.Where(a => !a.Name.StartsWith(ProjectLinks.CompanionInstallerPrefix)).ToList() };
        Check(companionUpdates.InstallerIn(onlyCombined)?.Name == "ReadyDataBackup-Setup-1.1.0.exe", "...and falls back to the installer for both apps");

        // Why Setup stopped, from its log (lines without a time stamp continue the message).
        string[] setupLog =
        [
            "﻿2026-12-05 08:46:36.600   Log opened. (Time zone: UTC-05:00)",
            "2026-12-05 08:46:36.619   PrepareToInstall failed: Ready Data Backup was not installed or updated.",
            "                          ",
            "                          A backup or health check is running right now.",
            "                          Let it finish, then run Setup again.",
            "2026-12-05 08:46:36.619   Need to restart Windows? No",
        ];
        Check(GitHubUpdates.SetupStopReason(setupLog) ==
              "Ready Data Backup was not installed or updated. A backup or health check is running right now. Let it finish, then run Setup again.",
              "Setup's reason for stopping is read from its log");
        Check(GitHubUpdates.SetupStopReason(["2026-12-05 08:46:36.619   Installation process succeeded."]) == null, "no reason in a log without one");
        var setupExe = Path.Combine(Path.GetTempPath(), $"rdb-test-{Guid.NewGuid():N}.exe");
        File.WriteAllLines(GitHubUpdates.SetupLogPath(setupExe), setupLog);
        try
        {
            var described = GitHubUpdates.DescribeSetupExit(7, setupExe);
            Check(described.Contains("nothing was changed") && described.EndsWith("then run Setup again."), "exit code 7 is explained with Setup's reason");
            Check(GitHubUpdates.DescribeSetupExit(7, setupExe + ".missing").Contains("Nothing was changed"), "...or without it when there's no log");
        }
        finally { File.Delete(GitHubUpdates.SetupLogPath(setupExe)); }
        return Task.CompletedTask;
    }

    private static Task UpdateStateAndNotes()
    {
        // Release notes as plain text for the Updates card.
        var notes = GitHubUpdates.NotesToPlainText(
            "## What's new\r\n\r\n- **Updates page** with [release notes](https://example.com)\r\n  - nested `item`\r\n\r\n\r\n\r\n" +
            "> A quote\r\n\r\n| Part | Change |\r\n|---|---|\r\n| App | Faster |\r\n");
        Check(notes == "What's new\n\n• Updates page with release notes\n  • nested item\n\nA quote\n\n• App — Faster", "notes: headings, bullets, links, code, quotes and tables");
        Check(GitHubUpdates.NotesToPlainText(null) == "" && GitHubUpdates.NotesToPlainText("  ") == "", "notes: none");
        var withBody = GitHubUpdates.Parse("""
            { "tag_name": "v1.2.0", "body": "- One\n- Two", "html_url": "https://github.com/seenixh/ReadyDataBackup/releases/tag/v1.2.0", "assets": [] }
            """)!;
        Check(withBody.Notes == "- One\n- Two", "a release's notes are read");

        // The product name an installer must carry, by its file name.
        Check(ProjectLinks.ProductOf("ReadyDataBackup-Setup-1.2.0.exe") == "Ready Data Backup", "product of the installer for both apps");
        Check(ProjectLinks.ProductOf("ReadyDataBackupCompanion-Setup-1.2.0.exe") == "Ready Data Backup Companion", "product of the companion's installer");
        // (This test runner's file details say "Ready Data Backup", like every project here, and the current version.)
        string? Refused(string product, string current)
        {
            try
            {
                GitHubUpdates.CheckInstallerFile(Environment.ProcessPath!, product, current);
                return null;
            }
            catch (InvalidOperationException ex) { return ex.Message; }
        }
        Check(Refused("Ready Data Backup Companion", "1.0.0")?.Contains("isn't the Ready Data Backup Companion installer") == true,
            "another product's file is refused");
        Check(Refused("Ready Data Backup", "99.0.0")?.Contains("isn't newer") == true, "a file that isn't newer is refused");
        Check(Refused("Ready Data Backup", "1.0.0") == null, "the product's newer file is accepted");
        Check(UpdatesModel.CloseEventName(1234) == @"Local\ReadyDataBackup.UpdateClose.1234", "the event Setup sets to close the app (UpdateFromApp.iss)");

        // A test feed and downloads from this PC only for a test copy.
        const string local = """
            { "tag_name": "v1.2.0", "assets": [ { "name": "ReadyDataBackup-Setup-1.2.0.exe", "size": 5, "browser_download_url": "http://127.0.0.1:8769/a.exe" } ] }
            """;
        var savedData = Environment.GetEnvironmentVariable(AppPaths.DataEnvVar);
        var savedFeed = Environment.GetEnvironmentVariable("READYDATABACKUP_UPDATE_URL");
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataEnvVar, null);
            Environment.SetEnvironmentVariable("READYDATABACKUP_UPDATE_URL", "http://127.0.0.1:8769/latest");
            Check(ProjectLinks.TestFeed == null && GitHubUpdates.Parse(local)!.Assets.Count == 0, "the real app ignores a test feed and downloads from this PC");
            Environment.SetEnvironmentVariable(AppPaths.DataEnvVar, Path.Combine(_work, "update-test-copy"));
            Check(ProjectLinks.TestFeed == "http://127.0.0.1:8769/latest" && GitHubUpdates.Parse(local)!.Assets.Count == 1, "a test copy reads a test feed on this PC");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataEnvVar, savedData);
            Environment.SetEnvironmentVariable("READYDATABACKUP_UPDATE_URL", savedFeed);
        }

        // What's remembered between runs, and how an update went.
        var file = Path.Combine(_work, "update-state", UpdateState.FileName);
        Check(UpdateState.Load(file).Installing == null, "no state file: nothing remembered");
        var state = new UpdateState { SkipVersion = "1.2.0", Installing = "1.2.1", InstallerPid = 42, LastCheckUtc = new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc) };
        state.Save(file);
        var loaded = UpdateState.Load(file);
        Check(loaded.SkipVersion == "1.2.0" && loaded.Installing == "1.2.1" && loaded.InstallerPid == 42 && loaded.LastCheckUtc?.Hour == 8, "the state is saved and read back");
        Check(loaded.IsSkipped(withBody) && !new UpdateState().IsSkipped(withBody), "a skipped version");
        File.WriteAllText(file, "{ not json");
        Check(UpdateState.Load(file).SkipVersion == null, "a damaged state file is ignored");

        var log = Path.Combine(_work, "update-state", "setup.log");
        File.WriteAllLines(log,
        [
            "2026-12-13 08:46:36.619   PrepareToInstall failed: Ready Data Backup was not installed or updated.",
            "                          A backup or health check is running right now.",
            "                          Details: C:\\Temp\\ReadyDataBackup-Setup-1.2.1 (server).log",
            "2026-12-13 08:46:36.700   Need to restart Windows? No",
        ]);
        UpdateState Installing(int pid = 0) => new() { Installing = "1.2.1", InstallerPid = pid, InstallerLog = log };

        var s1 = new UpdateState();
        Check(s1.AfterStart("1.2.0", true, _ => false, out _, out _) == UpdateOutcome.None, "nothing to say without an update");
        var s2 = Installing();
        Check(s2.AfterStart("1.2.1", true, _ => false, out var v2, out _) == UpdateOutcome.Installed && v2 == "1.2.1" && s2.Installing == null,
            "updated: said once");
        var s3 = Installing(7);
        Check(s3.AfterStart("1.2.0", true, _ => true, out _, out var why3) == UpdateOutcome.NotInstalled && s3.Installing == null,
            "not updated (opened again by Setup): said once");
        Check(why3 == "A backup or health check is running right now.", "...with Setup's reason, without repeating that it wasn't installed or its log");
        var s4 = Installing(7);
        Check(s4.AfterStart("1.2.0", false, pid => pid == 7, out _, out _) == UpdateOutcome.None && s4.Installing == "1.2.1",
            "opened by hand while Setup still runs: nothing said yet");
        Check(s4.AfterStart("1.2.0", false, _ => false, out _, out _) == UpdateOutcome.NotInstalled, "...and said once Setup has ended");
        var s5 = Installing();
        Check(s5.AfterStart("1.3.0", false, _ => false, out _, out _) == UpdateOutcome.Installed, "a newer version than the one installed counts as updated");
        return Task.CompletedTask;
    }

    private static Task CompanionJobRules()
    {
        // Robocopy arguments for a file list on another PC.
        var net = new BackupJob
        {
            Name = "OFFICE-PC – Taxes", SourcePath = @"\\OFFICE-PC\RDB-1a2b3c4d$", DestinationPath = @"E:\Companion PCs\OFFICE-PC\Taxes",
            IncludeFiles = ["2025 return.pdf", "receipts.xlsx", @"..\evil.txt", "*.doc", "receipts.xlsx"],
            Network = new NetworkSource { CompanionId = "pc12345678", Computer = "OFFICE-PC", ShareName = "RDB-1a2b3c4d$", LocalPath = @"D:\Paperwork\Taxes" },
        };
        net.Copy.UseBackupMode = true;
        net.Copy.CopySecurity = true;
        var args = RobocopyCommand.Build(net, net.SourcePath, net.DestinationPath, listOnly: false, unicodeLog: null, elevated: true);
        Check(args[0] == net.SourcePath && args[1] == net.DestinationPath && args[2] == "2025 return.pdf" && args[3] == "receipts.xlsx" && args[4] == "/MIR",
            "file names follow source and destination, before /MIR");
        Check(!args.Contains("..\\evil.txt") && !args.Contains("*.doc") && args.Count(a => a == "receipts.xlsx") == 1, "paths, wildcards and duplicates are dropped from the file list");
        Check(args.Contains("/LEV:1"), "a file list copies the top folder only");
        Check(!args.Contains("/B") && args.Contains("/COPY:DAT") && !args.Contains("/COPYALL"), "network source: no backup mode, data/attributes/times only");
        var local = new BackupJob { SourcePath = @"E:\", DestinationPath = @"G:\" };
        local.Copy.UseBackupMode = true;
        var largs = RobocopyCommand.Build(local, local.SourcePath, local.DestinationPath, false, null, elevated: true);
        Check(largs.Contains("/B") && !largs.Contains("/LEV:1"), "local job keeps backup mode and full depth");
        Check(net.SourceDisplay.Contains("OFFICE-PC") && net.SourceDisplay.Contains(@"D:\Paperwork\Taxes") && net.Network!.UncRoot == @"\\OFFICE-PC\RDB-1a2b3c4d$",
            $"source shown as the PC's own path ({net.SourceDisplay})");

        // How a failed connection is reported.
        Check(NetworkShare.Classify(53) == ShareProblem.Unreachable && NetworkShare.Classify(1231) == ShareProblem.Unreachable, "path not found / network unreachable = PC off");
        Check(NetworkShare.Classify(67) == ShareProblem.ShareMissing, "bad net name = share gone");
        Check(NetworkShare.Classify(1326) == ShareProblem.SignInRejected && NetworkShare.Classify(86) == ShareProblem.SignInRejected, "bad password = sign-in rejected");
        Check(NetworkShare.Classify(1219) == ShareProblem.Other, "credential conflict is its own case");

        // Schedule slots.
        var job = new BackupJob { Name = "j", Schedule = { Times = ["12:30"] } };
        var day = new DateTime(2026, 12, 2);
        Check(TaskSchedulerService.PreviousRunLocal(job, day.AddHours(15)) == day.AddHours(12.5), "previous slot today");
        Check(TaskSchedulerService.PreviousRunLocal(job, day.AddHours(9)) == day.AddDays(-1).AddHours(12.5), "previous slot yesterday");
        var twice = new BackupJob { Schedule = { Times = ["05:30", "17:30"] } };
        Check(TaskSchedulerService.PreviousRunLocal(twice, day.AddHours(4)) == day.AddDays(-1).AddHours(17.5), "latest of two times, the day before");

        // Catch-up when the PC comes back.
        var now = day.AddHours(15);
        DateTime U(double hours) => day.AddHours(hours).ToUniversalTime();
        Check(CompanionJobs.NeedsCatchUp(job, new JobState(), now), "never ran: catch up");
        Check(!CompanionJobs.NeedsCatchUp(job, new JobState(), day.AddHours(12.5).AddMinutes(1)), "not in the first minutes after the slot (Task Scheduler's turn)");
        Check(!CompanionJobs.NeedsCatchUp(job, new JobState { LastSuccessUtc = U(12.6), LastRunUtc = U(12.6), LastOutcome = RunOutcome.Success }, now), "succeeded since the slot: nothing to do");
        Check(CompanionJobs.NeedsCatchUp(job, new JobState { LastRunUtc = U(12.51), LastOutcome = RunOutcome.Skipped, LastSuccessUtc = U(-10) }, now),
            "skipped at the slot (PC was off): catch up");
        Check(!CompanionJobs.NeedsCatchUp(job, new JobState { LastRunUtc = U(14.95), LastOutcome = RunOutcome.Skipped }, now), "skipped minutes ago: wait");
        Check(!CompanionJobs.NeedsCatchUp(job, new JobState { LastRunUtc = U(14.2), LastOutcome = RunOutcome.Skipped }, now, previousSeenUtc: U(14.5)),
            "skipped while the PC was on: retried at most hourly");
        Check(CompanionJobs.NeedsCatchUp(job, new JobState { LastRunUtc = U(13.9), LastOutcome = RunOutcome.Skipped }, now, previousSeenUtc: U(14.5)),
            "... and again after an hour");
        Check(!CompanionJobs.NeedsCatchUp(job, new JobState { LastRunUtc = U(12.51), LastOutcome = RunOutcome.Failed }, now), "failed run is not retried by catch-up");
        Check(CompanionJobs.NeedsCatchUp(job, new JobState { LastRunUtc = U(-11.5), LastOutcome = RunOutcome.Success, LastSuccessUtc = U(-11.5) }, now),
            "last success before today's slot: catch up");
        Check(!CompanionJobs.NeedsCatchUp(job, new JobState { PendingHold = new HoldInfo() }, now), "not while a safety hold waits");
        var off = job.Clone();
        off.Schedule.Enabled = false;
        Check(!CompanionJobs.NeedsCatchUp(off, new JobState(), now), "not when the schedule is off");

        // Where companion backups may go.
        var mirror = new BackupJob { Name = "Main storage", SourcePath = @"E:\", DestinationPath = @"G:\", Mode = BackupMode.Mirror };
        var media = new BackupJob { Name = "Media", SourcePath = @"F:\", DestinationPath = @"H:\", Mode = BackupMode.Mirror };
        var cfg = new AppConfig { Jobs = [mirror, media] };
        Check(CompanionJobs.CheckDestinationRoot(cfg, @"G:\Companion PCs").Error?.Contains("would delete") == true, "root inside a mirrored destination refused");
        var ok = CompanionJobs.CheckDestinationRoot(cfg, @"E:\Companion PCs");
        Check(ok.Error == null && ok.Note?.Contains(@"G:\") == true, $"root on a mirrored source is fine and noted ({ok.Note})");
        Check(CompanionJobs.CheckDestinationRoot(cfg, @"Companion PCs").Error != null, "relative root refused");
        Check(CompanionJobs.SuggestDestinationRoot(cfg) == @"E:\Companion PCs", "suggested root on the first mirrored source drive");

        net.DestinationPath = @"G:\Companion PCs\OFFICE-PC\Taxes";
        var v = JobValidator.Validate(net, [mirror, media, net]);
        Check(v.Errors.Any(e => e.Contains("would delete this backup")), "validator: companion job inside a mirror destination");
        net.DestinationPath = @"E:\Companion PCs\OFFICE-PC\Taxes";
        v = JobValidator.Validate(net, [mirror, media, net]);
        Check(!v.Errors.Any(e => e.Contains("would delete")) && v.Errors.Any(e => e.Contains("not a plain file name")), "validator: fine on E:, but flags bad listed files");
        var wide = new BackupJob { Name = "Everything", SourcePath = @"D:\", DestinationPath = @"E:\", Mode = BackupMode.Mirror };
        v = JobValidator.Validate(wide, [mirror, media, net, wide]);
        Check(v.Errors.Any(e => e.Contains("Mirroring here would delete")), "validator: a mirror over another job's destination");
        return Task.CompletedTask;
    }

    private static Task ParserEntries()
    {
        RobocopyLineParser.TryParseEntry("\t*EXTRA Dir        -1\tC:\\b\\dst\\olddir\\", out var d);
        Check(d.Kind == RoboEntryKind.ExtraDir && d.Path == "C:\\b\\dst\\olddir\\", "*EXTRA Dir");
        RobocopyLineParser.TryParseEntry("\t  *EXTRA File \t\t       4\tC:\\b\\dst\\olddir\\gone2.txt", out var xf);
        Check(xf.Kind == RoboEntryKind.ExtraFile && xf.Size == 4, "*EXTRA File with size");
        RobocopyLineParser.TryParseEntry("\t    New File  \t\t       9\tC:\\b\\src\\café_日本.txt", out var nf);
        Check(nf.Kind == RoboEntryKind.NewFile && nf.Path.EndsWith("café_日本.txt") && nf.Size == 9, "New File with unicode");
        RobocopyLineParser.TryParseEntry("\t    Newer     \t\t      20\tC:\\b\\src\\docs\\changed.txt", out var nw);
        Check(nw.Kind == RoboEntryKind.ChangedFile, "Newer = changed");
        RobocopyLineParser.TryParseEntry("\t    Older     \t\t      11\tC:\\b\\src\\a\\old.txt", out var ol);
        Check(ol.Kind == RoboEntryKind.ChangedFile, "Older = changed");
        RobocopyLineParser.TryParseEntry("\t  New Dir          1\tC:\\b\\src\\newdir\\", out var nd);
        Check(nd.Kind == RoboEntryKind.NewDir, "New Dir");
        RobocopyLineParser.TryParseEntry("\t                   4\tC:\\b\\src\\", out var sd);
        Check(sd.Kind == RoboEntryKind.Dir, "plain dir line");
        RobocopyLineParser.TryParseEntry("\t    New File  \t\t       3\tC:\\b\\src\\deep\\a.txtWaiting 1 seconds...", out var rt);
        Check(rt.Path == "C:\\b\\src\\deep\\a.txt", "retry suffix stripped");
        Check(!RobocopyLineParser.TryParseEntry("   Source : C:\\x\\", out _), "header line is not an entry");
        return Task.CompletedTask;
    }

    private static Task ParserErrorsAndSummary()
    {
        var acc = new RobocopyAccumulator("C:\\b\\src", "C:\\b\\dst", collectLists: true);
        foreach (var l in new[]
                 {
                     "   Source : C:\\b\\src\\",
                     "     Dest : C:\\b\\dst\\",
                     "\t    New File  \t\t       8\tC:\\b\\src\\locked.txt",
                     "2026/12/02 09:59:40 ERROR 32 (0x00000020) Copying File C:\\b\\src\\locked.txt",
                     "The process cannot access the file because it is being used by another process.",
                     "",
                     "ERROR: RETRY LIMIT EXCEEDED.",
                     "               Total    Copied   Skipped  Mismatch    FAILED    Extras",
                     "    Dirs :         6         6         3         0         0         3",
                     "   Files :         9         5         3         0         1         4",
                     "   Bytes :        58        38        12         0         8        13",
                     "   Times :   0:00:01   0:00:00                       0:00:00   0:00:01",
                 }) acc.Feed(l);
        Check(acc.Errors.Count == 1 && acc.Errors[0].Code == 32 && acc.Errors[0].Action == "Copying File", "error parsed");
        Check(acc.Errors[0].Message.StartsWith("The process cannot access"), "error message attached");
        Check(acc.Errors[0].Path == "C:\\b\\src\\locked.txt", "error path parsed");
        Check(acc.FatalErrors.Count == 0, "retry-limit line is not fatal");
        Check(acc.Files?.Total == 9 && acc.Files.Failed == 1 && acc.Files.Extras == 4, "files summary");
        Check(acc.Bytes?.Copied == 38 && acc.Dirs?.Total == 6, "bytes and dirs summary");
        var fatal = new RobocopyAccumulator("C:\\a", "C:\\b", false);
        fatal.Feed("ERROR : You do not have the Backup and Restore Files user rights.");
        Check(fatal.FatalErrors.Count == 1, "fatal error captured");
        return Task.CompletedTask;
    }

    private static Task PathNormalization()
    {
        Check(PathUtil.NormalizeDir("E:") == "E:\\", "E: → E:\\");
        Check(PathUtil.NormalizeDir("\"G:\\Backup\\\"") == "G:\\Backup", "quotes and trailing slash removed");
        Check(PathUtil.Overlaps("E:\\", "E:\\Backup"), "root overlaps child");
        Check(!PathUtil.Overlaps("E:\\Data", "E:\\Data2"), "sibling prefix does not overlap");
        Check(PathUtil.Relative("E:\\", "E:\\a\\b.txt") == "a\\b.txt", "relative from root");
        return Task.CompletedTask;
    }

    private static Task ImporterUserScripts()
    {
        const string script1 = """
            IF EXIST "G:\BackupStorDestination623.txt" ( echo file one exists
            ) ELSE (
                START C:\Users\Owner\Documents\FileBackupScript\WarningImage.png
            	EXIT
            )
            IF EXIST "E:\MainStorSource231.txt" (
              ROBOCOPY "E:" "G:" /mir /b /r:0 /copyall /dcopy:dat /xd 'system volume information' /xf 'thumbs.db' /mt:2 /np xf/ BackupStorDestination623.txt MainStorSource231.txt /log:C:\Users\Owner\Documents\FileBackupScript\RobocopyLog.txt
            ) ELSE (
                START C:\Users\Owner\Documents\FileBackupScript\WarningImage.png
            )
            """;
        var r = RobocopyScriptImporter.Import(script1, "FileBackup");
        Check(r.Jobs.Count == 1, "one job imported");
        var j = r.Jobs[0];
        Check(j.SourcePath == "E:\\" && j.DestinationPath == "G:\\", $"paths E:\\ → G:\\ (got {j.SourcePath} → {j.DestinationPath})");
        Check(j.SourceMarker == "MainStorSource231.txt" && j.DestinationMarker == "BackupStorDestination623.txt", "markers detected");
        Check(j.Mode == BackupMode.Mirror && j.Copy.UseBackupMode && j.Copy.CopySecurity && j.Copy.Threads == 2, "mirror, /B, /COPYALL, /MT:2");
        Check(j.ExcludeDirs.Contains("system volume information", StringComparer.OrdinalIgnoreCase), "SVI exclusion repaired");
        Check(j.ExcludeFiles.Contains("thumbs.db", StringComparer.OrdinalIgnoreCase) && !j.ExcludeFiles.Contains("xf/"), "thumbs.db kept, xf/ typo dropped");
        Check(!j.ExcludeFiles.Any(f => f.Contains("Stor")), "markers not duplicated in exclusions");
        Check(r.Notes.Any(n => n.Contains("single quotes")), "note explains the quote fix");
        foreach (var n in r.Notes) Console.WriteLine("       note: " + n);

        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "FileBackupScript", "FileBackupMedia.bat");
        if (File.Exists(desktop))
        {
            var m = RobocopyScriptImporter.ImportFile(desktop);
            Check(m.Jobs.Count == 1 && m.Jobs[0].SourcePath == "F:\\" && m.Jobs[0].DestinationPath == "H:\\" &&
                  m.Jobs[0].SourceMarker == "MediaSource2976.txt" && m.Jobs[0].DestinationMarker == "BackupMediaDestination3918.txt",
                "real FileBackupMedia.bat imports F:\\ → H:\\ with markers");
        }
        return Task.CompletedTask;
    }

    // ---- Scenarios ------------------------------------------------------------------------

    private sealed class Sandbox
    {
        public readonly string Root, Src, Dst, Data;
        public readonly AppPaths Paths;
        public readonly AppConfig Config;
        public readonly BackupJob Job;

        public Sandbox(string name)
        {
            Root = Path.Combine(_work, name);
            Src = Path.Combine(Root, "source drive");
            Dst = Path.Combine(Root, "backup drive");
            Data = Path.Combine(Root, "data");
            Directory.CreateDirectory(Src);
            Directory.CreateDirectory(Dst);
            File.WriteAllText(Path.Combine(Src, "src.marker"), "source");
            File.WriteAllText(Path.Combine(Dst, "dst.marker"), "dest");
            Job = new BackupJob
            {
                Name = name,
                SourcePath = Src + "\\", // trailing slash on purpose
                DestinationPath = Dst,
                SourceMarker = "src.marker",
                DestinationMarker = "dst.marker",
            };
            Job.Copy.Threads = 2;
            // Tests run unelevated; /B and /COPYALL need admin and would (correctly) downgrade the outcome to Warning.
            Job.Copy.UseBackupMode = Elevation.IsElevated;
            Job.Copy.CopySecurity = Elevation.IsElevated;
            Job.Copy.Retries = 0;
            Job.Copy.RetryWaitSeconds = 0;
            Job.Schedule.Enabled = false;
            Job.Verify.ExistingFileSamples = 5;
            Config = new AppConfig { Jobs = { Job } };
            Paths = new AppPaths(Data);
            Paths.EnsureCreated();
        }

        public void Put(string rel, string content, DateTime? mtime = null) => PutAt(Src, rel, content, mtime);

        public static void PutAt(string root, string rel, string content, DateTime? mtime = null)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, content);
            File.SetLastWriteTime(p, mtime ?? DateTime.Now.AddMinutes(-30));
        }

        public string ReadDst(string rel) => File.ReadAllText(Path.Combine(Dst, rel));
        public bool DstHas(string rel) => File.Exists(Path.Combine(Dst, rel)) || Directory.Exists(Path.Combine(Dst, rel));

        public async Task<RunRecord> Run(RunTrigger trigger = RunTrigger.Manual, CancellationToken ct = default)
        {
            var r = await new BackupRunner(Config, Job, Paths, trigger) { SendNotifications = false }.RunAsync(ct);
            Console.WriteLine($"       → {r.Outcome}: {r.Summary}");
            foreach (var w in r.Warnings) Console.WriteLine("         warn: " + w);
            foreach (var e in r.Errors) Console.WriteLine("         err:  " + e);
            return r;
        }

        public VersionStore Versions => new(Dst);
    }

    private static Sandbox? _main;

    private static async Task FirstRun()
    {
        var s = _main = new Sandbox("main");
        s.Put("docs\\report.docx", "report v1");
        s.Put("docs\\sub\\notes.txt", "notes");
        s.Put("photos\\café_日本.jpg", "unicode name");
        s.Put("photos\\Thumbs.db", "thumbs");
        s.Put("System Volume Information\\tracking.log", "svi");
        s.Put("old project\\a.txt", "a");
        s.Put("old project\\deep\\b.txt", "b");
        s.Put("to-delete.txt", "bye");
        s.Put("to-change.txt", "version 1");
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Success, "outcome Success");
        Check(s.DstHas("docs\\sub\\notes.txt") && s.ReadDst("photos\\café_日本.jpg") == "unicode name", "files copied incl. unicode");
        Check(!s.DstHas("photos\\Thumbs.db"), "Thumbs.db excluded");
        Check(!s.DstHas("System Volume Information"), "System Volume Information excluded");
        Check(!s.DstHas("src.marker") && s.DstHas("dst.marker"), "source marker not copied; destination marker kept");
        Check(r.Scan.NewFiles == 7 && r.Copy.FilesCopied == 7, $"7 new files scanned and copied (scan {r.Scan.NewFiles}, copied {r.Copy.FilesCopied})");
        Check(r.Verify.FilesChecked > 0 && r.Verify.Mismatches == 0, $"verification ran ({r.Verify.FilesChecked} files)");
        Check(File.Exists(s.Paths.JobStateFile(s.Job.Id)) && new HistoryStore(s.Paths).LoadJobState(s.Job.Id).LastSuccessUtc != null, "job state records success");
        Check(new HistoryStore(s.Paths).LoadRecentRuns(10).Count == 1, "run saved to history");
        Check(!File.Exists(s.Paths.LiveStatusFile(s.Job.Id)), "live status cleared after run");
        Check(r.ChangesFile != null && File.ReadAllText(r.ChangesFile).Contains("+ photos\\café_日本.jpg"), "changes file lists new files (unicode intact)");
    }

    private static async Task NoChanges()
    {
        var s = _main ?? throw new InvalidOperationException("depends on first run");
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Success && !r.Scan.HasChanges, "no changes detected");
        Check(r.Copy.ExitCode == 0 && r.CopyLogFile == null, "copy step skipped");
        // robocopy's total includes excluded files at their level (Thumbs.db, the marker) but not excluded folders.
        Check(r.Scan.SourceFiles == 9, $"source file count from summary ({r.Scan.SourceFiles})");
    }

    private static async Task Versioning()
    {
        var s = _main ?? throw new InvalidOperationException("depends on first run");
        s.Put("to-change.txt", "version 2 is longer", DateTime.Now);
        File.Delete(Path.Combine(s.Src, "to-delete.txt"));
        Directory.Delete(Path.Combine(s.Src, "old project"), recursive: true);
        s.Put("new.txt", "fresh");
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Success, "outcome Success");
        Check(r.Scan.NewFiles == 1 && r.Scan.ChangedFiles == 1 && r.Scan.DeletedFiles == 3, $"scan: 1 new, 1 changed, 3 removed (got {r.Scan.NewFiles}/{r.Scan.ChangedFiles}/{r.Scan.DeletedFiles})");
        Check(s.ReadDst("to-change.txt") == "version 2 is longer" && !s.DstHas("to-delete.txt") && !s.DstHas("old project") && s.DstHas("new.txt"), "destination mirrors source");
        var snap = r.Versions.Snapshot;
        Check(snap != null && r.Versions.ItemsVersioned == 4, $"snapshot created with 4 items (got {r.Versions.ItemsVersioned})");
        var folder = s.Versions.SnapshotFolder(snap!);
        Check(File.ReadAllText(Path.Combine(folder, "to-change.txt")) == "version 1", "old version of changed file preserved");
        Check(File.Exists(Path.Combine(folder, "to-delete.txt")), "deleted file preserved");
        Check(File.Exists(Path.Combine(folder, "old project\\deep\\b.txt")), "deleted folder preserved with structure");
        var manifest = s.Versions.LoadManifest(snap!);
        Check(manifest.Items.Any(i => i.Path == "to-change.txt" && i.Kind == SnapshotItemKind.Changed) &&
              manifest.Items.Any(i => i.Path == "old project\\deep\\b.txt" && i.Kind == SnapshotItemKind.Deleted), "manifest describes items");
        Check(new DirectoryInfo(s.Versions.AppFolder).Attributes.HasFlag(FileAttributes.Hidden), ".readydatabackup folder is hidden");

        var again = await s.Run();
        Check(again.Outcome == RunOutcome.Success && !again.Scan.HasChanges && s.Versions.ListSnapshots().Count == 1, "versions folder is invisible to the mirror (not purged, not re-scanned)");
    }

    private static Task Restore()
    {
        var s = _main ?? throw new InvalidOperationException("depends on first run");
        var snap = s.Versions.ListSnapshots().Single();
        var target = Path.Combine(s.Root, "restore-target");
        var res = s.Versions.Restore(snap.Name, ["to-delete.txt", "old project"], target, RestoreConflict.KeepBoth);
        Check(res.Restored == 3 && res.Errors.Count == 0, $"3 files restored (got {res.Restored}, errors {res.Errors.Count})");
        Check(File.ReadAllText(Path.Combine(target, "old project\\deep\\b.txt")) == "b", "folder restored with content");
        File.WriteAllText(Path.Combine(s.Src, "to-change.txt"), "current");
        var res2 = s.Versions.Restore(snap.Name, ["to-change.txt"], s.Src, RestoreConflict.KeepBoth);
        Check(res2.Restored == 1 && File.ReadAllText(Path.Combine(s.Src, "to-change.txt")) == "current" &&
              Directory.GetFiles(s.Src, "to-change (restored *).txt").Length == 1, "keep-both restore does not overwrite current file");
        return Task.CompletedTask;
    }

    private static async Task SafetyHoldAndApproval()
    {
        var s = new Sandbox("hold");
        s.Job.Safety.MinAffectedFiles = 5;
        s.Job.Safety.MaxDeletePercent = 20;
        for (var i = 0; i < 50; i++) s.Put($"f{i:00}.txt", "file " + i);
        Check((await s.Run()).Outcome == RunOutcome.Success, "initial backup");
        for (var i = 0; i < 30; i++) File.Delete(Path.Combine(s.Src, $"f{i:00}.txt"));

        var held = await s.Run();
        Check(held.Outcome == RunOutcome.SafetyHold, "run held");
        Check(held.Hold != null && held.Hold.Deletes == 30 && held.Hold.SampleDeletes.Count == 30, "hold lists the pending deletions");
        Check(Directory.GetFiles(s.Dst, "f*.txt").Length == 50, "destination untouched");
        var state = new HistoryStore(s.Paths).LoadJobState(s.Job.Id);
        Check(state.PendingHold != null && state.PendingHoldRunId == held.RunId, "pending hold recorded in job state");

        ControlFiles.WriteApproval(s.Paths, s.Job.Id, new Approval { MaxDeletes = 30, MaxChanges = 0, HoldRunId = held.RunId });
        var approved = await s.Run(RunTrigger.Approved);
        Check(approved.Outcome == RunOutcome.Success && approved.Notes.Any(n => n.Contains("overridden")), "approved run proceeds");
        Check(Directory.GetFiles(s.Dst, "f*.txt").Length == 20 && approved.Versions.ItemsVersioned == 30, "30 files moved into versions");
        Check(ControlFiles.ReadApproval(s.Paths, s.Job.Id) == null, "approval consumed");
        Check(new HistoryStore(s.Paths).LoadJobState(s.Job.Id).PendingHold == null, "pending hold cleared");
    }

    private static async Task RansomwareHold()
    {
        var s = new Sandbox("ransom");
        s.Job.Safety.MinAffectedFiles = 5;
        for (var i = 0; i < 40; i++) s.Put($"doc{i:00}.txt", "plain " + i);
        Check((await s.Run()).Outcome == RunOutcome.Success, "initial backup");
        for (var i = 0; i < 36; i++) s.Put($"doc{i:00}.txt", "ENCRYPTED-GARBAGE-" + Guid.NewGuid(), DateTime.Now);
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.SafetyHold && r.Hold!.Reason.Contains("ransomware"), "mass modification held");
        Check(s.ReadDst("doc05.txt") == "plain 5", "good copies untouched");
    }

    private static async Task MarkerMissing()
    {
        var s = new Sandbox("marker");
        s.Put("a.txt", "a");
        File.Delete(Path.Combine(s.Dst, "dst.marker"));
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Failed && r.Errors.Any(e => e.Contains("identity check")), "fails identity check");
        Check(!s.DstHas("a.txt"), "nothing copied");
        Check(r.Scan.SourceFiles == 0 && r.ScanLogFile == null, "did not even scan");
    }

    private static async Task VerifyCorruption()
    {
        var s = new Sandbox("verify");
        s.Job.Verify.ExistingFileSamples = 200;
        for (var i = 0; i < 6; i++) s.Put($"v{i}.bin", new string((char)('a' + i), 5000));
        Check((await s.Run()).Outcome == RunOutcome.Success, "initial backup");
        // Flip bytes in the backup while keeping size and timestamp: invisible to robocopy.
        var victim = Path.Combine(s.Dst, "v3.bin");
        var mtime = File.GetLastWriteTimeUtc(victim);
        var bytes = File.ReadAllBytes(victim);
        bytes[100] ^= 0xFF;
        File.WriteAllBytes(victim, bytes);
        File.SetLastWriteTimeUtc(victim, mtime);
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Warning && r.Verify.MismatchPaths.Contains("v3.bin"), "mismatch detected and reported");
    }

    private static async Task AdditiveMode()
    {
        var s = new Sandbox("additive");
        s.Job.Mode = BackupMode.Additive;
        s.Put("keep.txt", "1");
        s.Put("gone.txt", "2");
        await s.Run();
        File.Delete(Path.Combine(s.Src, "gone.txt"));
        s.Put("keep.txt", "1 changed", DateTime.Now);
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Success && s.DstHas("gone.txt"), "removed source file stays in backup");
        Check(r.Scan.DeletedFiles == 0 && r.Versions.ItemsVersioned == 1, "only the overwritten file is versioned");
    }

    private static async Task Cancel()
    {
        var s = new Sandbox("cancel");
        s.Job.Copy.Retries = 60;
        s.Job.Copy.RetryWaitSeconds = 1;
        s.Job.Copy.Threads = 1;
        s.Put("locked.bin", "x");
        s.Put("other.txt", "y");
        using var hold = new FileStream(Path.Combine(s.Src, "locked.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var started = DateTime.UtcNow;
        var runTask = s.Run();
        await Task.Delay(4000);
        var live = new HistoryStore(s.Paths).ReadActiveStatus(s.Job.Id);
        Check(live != null && live.Phase == RunPhase.Copying, $"live status visible while copying (phase {live?.Phase})");
        ControlFiles.RequestCancel(s.Paths, s.Job.Id);
        var r = await runTask;
        Check(r.Outcome == RunOutcome.Cancelled, "outcome Cancelled");
        Check(r.Summary == "Cancelled by user. The files copied so far are kept; the next run copies the rest.", "says what happens to the rest: " + r.Summary);
        Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "stopped promptly (robocopy would have retried for 60s)");
        Check(!File.Exists(s.Paths.CancelFile(s.Job.Id)), "cancel signal consumed");
    }

    private static async Task Preview()
    {
        var s = new Sandbox("preview");
        s.Put("a.txt", "a");
        s.Put("b.txt", "b");
        var r = await s.Run(RunTrigger.Preview);
        Check(r.Outcome == RunOutcome.Preview && r.Scan.NewFiles == 2, "preview reports 2 new files");
        Check(!s.DstHas("a.txt"), "nothing copied");
        Check(new HistoryStore(s.Paths).LoadRecentRuns(5).Count == 0, "preview not saved to history");
    }

    private static async Task UnelevatedWarns()
    {
        if (Elevation.IsElevated) { Console.WriteLine("       (skipped: elevated)"); return; }
        var s = new Sandbox("unelevated");
        s.Job.Copy.UseBackupMode = true;
        s.Job.Copy.CopySecurity = true;
        s.Put("a.txt", "a");
        var r = await s.Run();
        Check(r.Outcome == RunOutcome.Warning && r.Warnings.Any(w => w.Contains("/B")) && s.DstHas("a.txt"), "copies without /B and reports a warning");
    }

    private static Task Prune()
    {
        var s = new Sandbox("prune");
        var store = s.Versions;
        var now = DateTime.Now;
        foreach (var age in new[] { 45, 31, 10, 2 })
        {
            var name = store.NewSnapshotName(now.AddDays(-age));
            Sandbox.PutAt(store.SnapshotFolder(name), "x.txt", new string('x', 1000));
        }
        Check(store.ListSnapshots().Count == 4, "4 snapshots present");
        var res = store.Prune(new VersioningOptions { KeepDays = 30, MinimumKeepDays = 7, MinFreeSpacePercent = 0 });
        var left = store.ListSnapshots();
        Check(res.Removed == 2 && left.Count == 2, $"2 expired snapshots removed (removed {res.Removed})");
        var res2 = store.Prune(new VersioningOptions { KeepDays = 30, MinimumKeepDays = 7, MaxSizeGB = 0, MinFreeSpacePercent = 100 });
        Check(store.ListSnapshots().Count == 1 && store.ListSnapshots()[0].CreatedLocal > now.AddDays(-7), "space pressure removes old ones but never the protected newest");
        return Task.CompletedTask;
    }

    private static Task TaskXml()
    {
        var job = new BackupJob { Name = "Main <Storage> & Co", SourcePath = "E:\\", DestinationPath = "G:\\" };
        job.Schedule.Times = ["05:30", "17:30"];
        var exe = @"C:\Program Files\Ready Data Backup\ReadyDataBackup.exe";
        Check(TaskSchedulerService.ValidateXml(TaskSchedulerService.BuildJobXml(job, exe)) is null, "daily job XML valid");
        job.Schedule.Days = [DayOfWeek.Monday, DayOfWeek.Thursday];
        job.Schedule.WakeComputer = true;
        var err = TaskSchedulerService.ValidateXml(TaskSchedulerService.BuildJobXml(job, exe));
        Check(err is null, "weekly job XML valid " + err);
        err = TaskSchedulerService.ValidateXml(TaskSchedulerService.BuildMonitorXml(new MonitorSettings(), exe));
        Check(err is null, "monitor XML valid " + err);
        err = TaskSchedulerService.ValidateXml(TaskSchedulerService.BuildTrayXml(Elevation.CurrentUser, exe));
        Check(err is null, "tray XML valid " + err);
        Check(TaskSchedulerService.ValidateXml("<Task><Bogus/></Task>") is not null, "invalid XML is rejected (validator works)");
        var next = TaskSchedulerService.NextRunLocal(new BackupJob { Schedule = { Times = ["05:30", "17:30"] } }, new DateTime(2026, 12, 2, 12, 0, 0));
        Check(next == new DateTime(2026, 12, 2, 17, 30, 0), "next run computed");
        return Task.CompletedTask;
    }

    private static Task SchedulerQueries()
    {
        var ours = TaskSchedulerService.ListOurTasks();
        Check(ours != null, $"listing our task folder works ({ours!.Count} tasks)");
        var legacy = TaskSchedulerService.FindLegacyRobocopyTasks();
        Check(legacy != null, $"legacy scan works ({legacy!.Count} robocopy tasks found on this PC)");
        foreach (var t in legacy) Console.WriteLine($"       legacy: {t.Path} → {t.Action}");
        return Task.CompletedTask;
    }

    private static async Task DriveHealth()
    {
        var report = await DriveHealthService.CollectAsync(new MonitorSettings());
        Check(report.Error == null, "no error " + report.Error);
        Check(report.Disks.Count > 0 && report.Volumes.Any(v => v.Letter == "C"), $"{report.Disks.Count} disk(s), C: volume found");
        foreach (var d in report.Disks)
            Console.WriteLine($"       disk {d.Number}: {d.Name} [{d.BusType}/{d.MediaType}] {Format.Bytes(d.Size)} health={d.Health} temp={d.EffectiveTemperature} level={d.Level} letters={string.Join(",", d.Letters)}");
        Check(report.Volumes.First(v => v.Letter == "C").DiskNumber != null, "C: mapped to its disk");
    }

    private static async Task MonitorFindings()
    {
        var s = new Sandbox("monitor");
        s.Job.Schedule.Enabled = true;
        s.Put("a.txt", "a");
        await s.Run();
        var drives = new DriveHealthReport();
        var report = await new MonitorService(s.Config, s.Paths).EvaluateAsync(checkTasks: false, drives);
        Check(report.Findings.Count == 0, "healthy job has no findings");
        File.Delete(Path.Combine(s.Dst, "dst.marker"));
        var state = new HistoryStore(s.Paths).LoadJobState(s.Job.Id);
        state.LastSuccessUtc = DateTime.UtcNow.AddHours(-30);
        new HistoryStore(s.Paths).SaveJobState(state);
        report = await new MonitorService(s.Config, s.Paths).EvaluateAsync(checkTasks: false, drives);
        Check(report.Findings.Any(f => f.Key.StartsWith("marker:")), "missing marker reported");
        Check(report.Findings.Any(f => f.Key.StartsWith("stale:")), "overdue backup reported");
    }

    // ---- Remote-access support ----------------------------------------------------------------

    private static Task LogParsing()
    {
        var file = Path.Combine(_work, "logparse.log");
        File.WriteAllText(file, string.Join("\r\n", new[]
        {
            "2026-12-01 08:00:00.001 [  1234] INFO  old style line without a role",
            "2026-12-01 08:00:01.002 [  4312 service] WARN  Something odd",
            "2026-12-01 08:00:02.003 [  4312 service] ERROR Request failed: System.Exception: boom",
            "   at Foo.Bar() in X.cs:line 1",
            "   at Foo.Baz()",
            "2026-12-01 08:00:03.004 [   777 job] DEBUG robocopy \"E:\\\" \"G:\\\"",
            "2026-12-01 08:00:04.005 [   777 job] INFO  Finished",
            "",
        }));
        var all = EngineLog.ReadTail(file);
        Check(all.Count == 5, $"5 entries parsed ({all.Count})");
        Check(all[0].Role == "" && all[0].ProcessId == 1234, "old format without role");
        Check(all[2].Level == "ERROR" && all[2].Message.Contains("at Foo.Baz()"), "stack trace kept with its entry");
        Check(all[1].Role == "service" && all[1].Time?.Second == 1, "role and time parsed");
        Check(EngineLog.ReadTail(file, minLevel: "WARN").Count == 2, "level filter");
        Check(EngineLog.ReadTail(file, contains: "job").Count == 2, "text filter matches role");
        Check(EngineLog.ReadTail(file, maxEntries: 2).Last().Message == "Finished", "tail limit keeps the newest");

        // Writing while another handle holds the file open (as the service does) must work.
        var logs = Path.Combine(_work, "logs2");
        EngineLog.Init(logs, "test");
        using (var reader = new FileStream(Path.Combine(logs, $"engine-{DateTime.Now:yyyy-MM}.log"), FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            EngineLog.Info("hello from the test");
        }
        var mine = EngineLog.ReadTail(EngineLog.CurrentFile!);
        Check(mine.Any(e => e.Role == "test" && e.ProcessId == Environment.ProcessId && e.Message == "hello from the test"), "round trip with role and pid");
        EngineLog.Init(Path.Combine(_work, "logs"), "test");
        return Task.CompletedTask;
    }

    private static Task Passwords()
    {
        var h = PasswordHasher.Hash("correct horse");
        Check(h.StartsWith("pbkdf2-sha256$"), "format");
        Check(PasswordHasher.Verify("correct horse", h), "right password verifies");
        Check(!PasswordHasher.Verify("Correct horse", h), "wrong password rejected");
        Check(PasswordHasher.Hash("correct horse") != h, "salted");
        Check(!PasswordHasher.Verify("x", null) && !PasswordHasher.Verify("x", "garbage") && !PasswordHasher.Verify("x", "pbkdf2-sha256$1$!!$!!"), "bad stored values rejected");
        var threw = false;
        try { PasswordHasher.Hash("short"); } catch (ArgumentException) { threw = true; }
        Check(threw, "short password refused");
        return Task.CompletedTask;
    }

    private static Task SettingsExportImport()
    {
        var s = new Sandbox("transfer");
        var paths = s.Paths;
        var cfg = s.Config.Clone();
        cfg.Notifications.Email.ProtectedPassword = "secret-blob";
        cfg.Remote.PasswordHash = "hash-value";
        cfg.Remote.Port = 9555;
        cfg.General.HistoryRetentionDays = 123;

        var text = SettingsTransfer.Export(cfg, "1.2.3");
        Check(!text.Contains("secret-blob") && !text.Contains("hash-value"), "export leaves out the passwords");
        Check(text.Contains(SettingsFile.FormatName) && text.Contains(s.Job.Name), "export has the format marker and the jobs");

        var file = SettingsTransfer.Parse(text);
        Check(file.Config.Jobs.Count == 1 && file.Config.Jobs[0].Id == s.Job.Id && file.AppVersion == "1.2.3", "export parses back");

        var target = new AppConfig();
        target.Notifications.Email.ProtectedPassword = "target-secret";
        target.Remote.PasswordHash = "target-hash";
        target.Remote.Port = 8740;
        SettingsTransfer.Apply(target, file, jobs: true, settings: true);
        Check(target.Jobs.Count == 1 && target.General.HistoryRetentionDays == 123, "import applies jobs and settings");
        Check(target.Notifications.Email.ProtectedPassword == "target-secret" && target.Remote.PasswordHash == "target-hash", "import keeps the passwords already set");
        Check(target.Remote.Port == 8740, "import doesn't change web access settings");

        var settingsOnly = new AppConfig();
        SettingsTransfer.Apply(settingsOnly, file, jobs: false, settings: true);
        Check(settingsOnly.Jobs.Count == 0 && settingsOnly.General.HistoryRetentionDays == 123, "settings-only import leaves jobs alone");

        // Plain config.json backups are accepted too; unsafe or duplicate job ids are replaced.
        var raw = cfg.Clone();
        raw.Jobs.Add(s.Job.Clone());
        raw.Jobs.Add(s.Job.Clone());
        raw.Jobs[1].Id = s.Job.Id;
        raw.Jobs[2].Id = "..\\..\\evil";
        var parsed = SettingsTransfer.Parse(Json.Serialize(raw));
        var ids = parsed.Config.Jobs.Select(j => j.Id).ToList();
        Check(ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 && ids.All(i => !i.Contains('.') && !i.Contains('\\')), "duplicate and unsafe job ids are replaced");

        var bad = 0;
        foreach (var junk in new[] { "", "[]", "{\"hello\":1}", "{\"Format\":\"Other\"}", "not json", "{\"Format\":\"ReadyDataBackup.Settings\",\"FormatVersion\":99,\"Config\":{}}" })
        {
            try { SettingsTransfer.Parse(junk); }
            catch (InvalidDataException) { bad++; }
        }
        Check(bad == 6, "non-settings files are rejected with a clear error");

        var summary = SettingsTransfer.Preview(file, new AppConfig(), paths);
        Check(summary.Jobs.Count == 1 && summary.RunningJobs.Count == 0, "preview lists the jobs");
        var moved = SettingsTransfer.Parse(text);
        moved.Config.Jobs[0].SourcePath = @"Q:\does-not-exist\";
        Check(SettingsTransfer.Preview(moved, new AppConfig(), paths).Warnings.Any(w => w.Contains("doesn't exist")), "preview warns about missing folders");

        // A copy of config.json is kept automatically (once a day) and before an import.
        var store = new ConfigStore(paths);
        store.Save(cfg);
        store.Save(cfg);
        Check(Directory.Exists(paths.ConfigBackupsDir) && Directory.GetFiles(paths.ConfigBackupsDir, $"config-{DateTime.Now:yyyy-MM-dd}.json").Length == 1, "daily configuration copy");
        var copy = SettingsTransfer.SaveSafetyCopy(paths, "before-import");
        Check(copy != null && File.Exists(copy) && SettingsTransfer.Parse(File.ReadAllText(copy)).Config.Jobs.Count == 1, "safety copy before import can be imported again");
        return Task.CompletedTask;
    }

    private static async Task PauseAndConfig()
    {
        var s = new Sandbox("pause");
        s.Job.Schedule.Enabled = true;
        s.Put("a.txt", "a");
        await s.Run();
        var paths = s.Paths;

        Check(JobControl.ReadPause(paths) == null, "not paused initially");
        JobControl.Pause(paths, TimeSpan.FromHours(2), "tester", "disk swap");
        var p = JobControl.ReadPause(paths);
        Check(p != null && !p.IsIndefinite && p.Reason == "disk swap", "timed pause active");
        JobControl.Pause(paths, null, "tester");
        Check(JobControl.ReadPause(paths)?.IsIndefinite == true, "indefinite pause");
        var report = await new MonitorService(s.Config, paths).EvaluateAsync(checkTasks: false, new DriveHealthReport());
        Check(report.Findings.Any(f => f.Key == "paused"), "monitor reports the pause");
        JobControl.Resume(paths, "tester");
        Check(JobControl.ReadPause(paths) == null, "resumed");
        Json.WriteAtomic(paths.PauseFile, new PauseState { PausedUntilUtc = DateTime.UtcNow.AddMinutes(-1) });
        Check(JobControl.ReadPause(paths) == null, "expired pause is ignored");
        File.Delete(paths.PauseFile);

        // Read-modify-write keeps changes made by another process.
        var store = new ConfigStore(paths);
        store.Save(s.Config);
        var a = store.Load();
        store.Update(c => c.Remote.Port = 9001);
        store.Update(c => c.General.DebugLogging = true);
        var b = store.Load();
        Check(b.Remote.Port == 9001 && b.General.DebugLogging && b.Jobs.Count == a.Jobs.Count, "sequential updates both kept");
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() => store.Update(c => c.Jobs[0].Name += i))).ToArray();
        await Task.WhenAll(tasks);
        var desc = store.Load().Jobs[0].Name["pause".Length..];
        Check(desc.Length == 8 && Enumerable.Range(0, 8).All(i => desc.Contains(i.ToString())), $"concurrent updates all kept ({desc})");

        var state = new HistoryStore(paths).LoadJobState(s.Job.Id);
        Check(JobStatus.Describe(s.Job, state, null, []).Health == JobHealth.Good, "healthy job status");
        state.LastSuccessUtc = DateTime.UtcNow.AddHours(-(s.Job.Alerts.StaleAfterHours + 1));
        Check(JobStatus.Describe(s.Job, state, null, []).Text == "Overdue", "overdue job status");
        var off = s.Job.Clone();
        off.Enabled = false;
        Check(JobStatus.Describe(off, state, null, []).Text == "Disabled", "disabled job status");
    }
}
