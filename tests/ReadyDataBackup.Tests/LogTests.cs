using System.IO.Compression;
using System.Text;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Tests;

/// <summary>Logs: personal details are masked when written and when saved (Save logs).</summary>
public static partial class Program
{
    private static Task LogMasking()
    {
        var m = PrivacyMask.Mask("Mail to someone@example.com and other.person@mail.example.org failed");
        Check(!m.Contains("someone@example.com") && !m.Contains("other.person") && m.Contains("<email-"), "e-mail addresses: " + m);
        Check(PrivacyMask.Mask("a someone@example.com") == PrivacyMask.Mask("a someone@example.com") &&
              PrivacyMask.Tag("email", "someone@example.com") != PrivacyMask.Tag("email", "other@example.com"), "the same address always gets the same tag, another address another");

        Check(PrivacyMask.Mask(@"Copying C:\Users\Ann Smith\Documents\x.txt") == @"Copying C:\Users\<user>\Documents\x.txt", @"home folder: C:\Users\<user>\…");
        Check(PrivacyMask.Mask(@"""SourcePath"": ""C:\\Users\\ann\\Pictures""") == @"""SourcePath"": ""C:\\Users\\<user>\\Pictures""", "home folder in JSON");
        Check(PrivacyMask.Mask("d:/Users/ann/x") == "d:/Users/<user>/x", "home folder with forward slashes");
        var sid = PrivacyMask.Mask("\"RunAs\": \"S-1-5-21-1004336348-1177238915-682003330-1001\" and S-1-5-18, S-1-5-32-544");
        Check(!sid.Contains("1004336348") && sid.Contains("<sid-") && sid.EndsWith("and S-1-5-18, S-1-5-32-544"), "account IDs are masked, built-in ones stay: " + sid);
        PrivacyMask.AddSerial("9ZZ1TEST");
        PrivacyMask.AddSerial("0000_0006_TEST_00AF.");
        PrivacyMask.AddSerial("12");
        var serials = PrivacyMask.Mask("\"serial\": \"9ZZ1TEST\", \"serial\": \"0000_0006_TEST_00AF.\", \"disk:9ZZ1TEST\", 12 of 12");
        Check(!serials.Contains("9ZZ1TEST") && !serials.Contains("0006_TEST") && serials.EndsWith("12 of 12"), "disk serial numbers: " + serials);
        Check(PrivacyMask.Mask(@"C:\Users\Public\Documents") == @"C:\Users\Public\Documents", "the Public folder is nobody's");

        var ip = PrivacyMask.Mask("Sign-in from 192.168.1.20:8740 and 10.0.0.5");
        Check(!ip.Contains("192.168.1.20") && !ip.Contains("10.0.0.5") && ip.Contains(":8740") && ip.Contains("<ip-"), "IPv4 addresses: " + ip);
        Check(PrivacyMask.Mask("listening on 127.0.0.1 and 0.0.0.0") == "listening on 127.0.0.1 and 0.0.0.0", "loopback and any-address stay");
        Check(PrivacyMask.Mask("version 1.3.0.0, v10.0.26100.1, build 10.0.26100.7171, 1.2.3.4.5") == "version 1.3.0.0, v10.0.26100.1, build 10.0.26100.7171, 1.2.3.4.5",
            "version numbers are not addresses");
        var v6 = PrivacyMask.Mask("from fe80::1c2b:3a4d:5e6f:7a8b%12 and 2001:db8:85a3::8a2e:370:7334 at 10:53:00 via ::1");
        Check(!v6.Contains("fe80") && !v6.Contains("2001:db8") && v6.Contains("10:53:00") && v6.Contains("::1"), "IPv6 addresses, not times or loopback: " + v6);

        var pc = PrivacyMask.Mask($"Connected to {Environment.MachineName} as {Environment.UserName}");
        Check(!pc.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase) && pc.Contains("<this-pc>"), "this PC's name: " + pc);
        Check(!pc.Contains(" as " + Environment.UserName, StringComparison.OrdinalIgnoreCase), "the signed-in user's name");

        PrivacyMask.AddComputer("OFFICE-PC");
        PrivacyMask.AddAccount(@"OFFICE-PC\Ann");
        PrivacyMask.AddAccount(@"OFFICE-PC\RDBBackup");
        var other = PrivacyMask.Mask(@"Backing up \\OFFICE-PC\RDB-1$ for office-pc as OFFICE-PC\Ann (RDBBackup); MYOFFICE-PCS stays");
        Check(!other.Contains("OFFICE-PC\\") && !other.Contains("office-pc ") && !other.Contains("Ann") && other.Contains("<pc-") && other.Contains("<account-"),
            "paired PCs and accounts: " + other);
        Check(other.Contains("RDBBackup") && other.Contains("MYOFFICE-PCS"), "the program's own account and longer words stay");
        Check(PrivacyMask.Mask("OFFICE-PC") == PrivacyMask.Mask("office-pc"), "a name gets the same tag whatever its case");

        Check(PrivacyMask.HideFileName(@"E:\Photos\2024\Anna.jpg") == @"E:\…\*.jpg", "file names are left out: E:\\…\\*.jpg");
        var unc = PrivacyMask.HideFileName(@"\\OFFICE-PC\share$\Letters\Dr Smith.docx");
        Check(!unc.Contains("Smith") && !unc.Contains("OFFICE-PC") && unc.EndsWith(@"\…\*.docx"), "a network file: " + unc);

        EngineLog.Info("Test line for someone@example.com from 192.168.7.7 in C:\\Users\\ann\\x");
        var last = EngineLog.ReadTail(EngineLog.CurrentFile!, 5).Last().Message;
        Check(!last.Contains("someone@") && !last.Contains("192.168.7.7") && !last.Contains(@"Users\ann"), "lines are masked as they are written: " + last);
        var started = EngineLog.ReadTail(EngineLog.CurrentFile!, 500).LastOrDefault(e => e.Message.StartsWith("Started:"));
        Check(started != null && started.Message.Contains("Windows") && started.Message.Contains(".NET"), "each start is logged with the version and Windows: " + started?.Message);
        return Task.CompletedTask;
    }

    private static Task LogViewing()
    {
        var dir = Path.Combine(_work, "log-viewer");
        Check(LogViewer.Files(dir).Count == 0, "no logs folder yet: no files");
        Directory.CreateDirectory(dir);
        var newest = Path.Combine(dir, "engine-2026-12.log");
        File.WriteAllText(Path.Combine(dir, "engine-2026-11.log"), "2026-11-02 08:00:00.001 [  1234 ui] INFO  November\r\n");
        File.WriteAllText(Path.Combine(dir, "other.log"), "not the program's log");
        static string Line(int second, string level, string message) => $"2026-12-01 08:00:{second:00}.000 [  4312 service] {level,-5} {message}\r\n";
        File.WriteAllText(newest, Line(1, "INFO", "one") + Line(2, "WARN", "mail to someone@example.com") + Line(3, "INFO", "three"));

        var files = LogViewer.Files(dir);
        Check(files.Count == 2 && files[0].Path == newest && files[0].Name.Contains("2026") && !files[0].Name.Contains("engine"),
            "the program's logs by month, newest first: " + string.Join(", ", files));

        var first = LogViewer.Read(newest, 100, null, null);
        Check(first.Count == 3 && !first[1].Message.Contains("someone@"), "an old line that wasn't masked is masked when shown: " + first[1].Message);
        Check(LogViewer.NewSince(first[^1], LogViewer.Read(newest, 100, null, null)) is { Count: 0 }, "nothing new: nothing to add");

        File.AppendAllText(newest, Line(4, "ERROR", "four") + "   at Some.Method()\r\n" + Line(5, "INFO", "five"));
        var added = LogViewer.NewSince(first[^1], LogViewer.Read(newest, 100, null, null));
        Check(added is { Count: 2 } && added[0].Message == "four\n   at Some.Method()" && added[1].Message == "five", "following adds only what came after");
        Check(LogViewer.NewSince(first[^1], LogViewer.Read(newest, 2, null, null)) == null, "so much came that the last one shown is gone: start over");
        Check(LogViewer.NewSince(null, first) == null, "nothing shown yet: show it all");
        var warnings = LogViewer.Read(newest, 100, "WARN", null);
        Check(LogViewer.NewSince(warnings[0], warnings) is { Count: 1 }, "following works with a level chosen");
        return Task.CompletedTask;
    }

    private static Task LogBundleFile()
    {
        var paths = new AppPaths(Path.Combine(_work, "log-bundle"));
        if (Directory.Exists(paths.Root)) Directory.Delete(paths.Root, true);
        paths.EnsureCreated();

        var cfg = new AppConfig();
        cfg.Notifications.Email.Username = "ann.smith";
        cfg.Notifications.Email.From = "someone@example.com";
        cfg.Notifications.Email.ProtectedPassword = "c2VjcmV0";
        cfg.Remote.PasswordHash = "PBKDF2$abc$def";
        cfg.Jobs.Add(new BackupJob { Id = "j1", Name = "Photos", SourcePath = @"C:\Users\Ann\Pictures", DestinationPath = @"E:\Backup" });
        cfg.Jobs.Add(new BackupJob
        {
            Id = "j2", Name = "Office", SourcePath = @"\\ANNS-LAPTOP\RDB-1$", DestinationPath = @"E:\Companion PCs\ANNS-LAPTOP",
            Network = new NetworkSource { Computer = "ANNS-LAPTOP", ShareName = "RDB-1$", UserName = @"ANNS-LAPTOP\RDBBackup" },
        });
        new ConfigStore(paths).Save(cfg);
        File.WriteAllText(Path.Combine(paths.StateDir, "companions.json"),
            "{\"Pcs\":[{\"Id\":\"c1\",\"Computer\":\"ANNS-LAPTOP\",\"WindowsUser\":\"ANNS-LAPTOP\\\\annsmith\",\"TokenHash\":\"5EC2E7T0KENHASH\"}]}");
        File.WriteAllText(Path.Combine(paths.LogsDir, "engine-2026-11.log"),
            "2026-11-30 10:00:00.000 [  1234 ui] ERROR Sending mail to someone@example.com from 192.168.1.20 failed for ANNS-LAPTOP\\annsmith\r\n" +
            $"2026-11-30 10:00:01.000 [  1234 ui] INFO  Saved C:\\Users\\ann\\Desktop\\taxes.pdf on {Environment.MachineName}\r\n");

        Directory.CreateDirectory(Path.Combine(paths.RunsDir, "202611"));
        var robocopy = Path.Combine(paths.RunsDir, "202611", "20261130-053000-j1-copy.log");
        File.WriteAllText(robocopy,
            "-------------------------------------------------------------------------------\r\n" +
            "   ROBOCOPY     ::     Robust File Copy for Windows\r\n" +
            "  Started : Monday, November 30, 2026 5:30:00 AM\r\n" +
            "   Source : C:\\Users\\Ann\\Pictures\\\r\n" +
            "     Dest : E:\\Backup\\\r\n" +
            "\t    New File  \t\t  1234\tC:\\Users\\Ann\\Pictures\\Anna at the beach.jpg\r\n" +
            "2026/11/30 05:30:12 ERROR 5 (0x00000005) Copying File C:\\Users\\Ann\\Pictures\\Private letter.docx\r\n" +
            "Access is denied.\r\n" +
            "    Files :         2         1         0         0         1         0\r\n");
        new HistoryStore(paths).SaveRun(new RunRecord
        {
            RunId = "20261130-053000-j1", JobId = "j1", JobName = "Photos", StartedUtc = DateTime.UtcNow.AddMinutes(-5), EndedUtc = DateTime.UtcNow,
            Outcome = RunOutcome.Warning, SourcePath = @"C:\Users\Ann\Pictures", DestinationPath = @"E:\Backup", CopyLogFile = robocopy,
            CopyErrors = [new RobocopyError { Code = 5, Action = "Copying File", Path = @"C:\Users\Ann\Pictures\Private letter.docx", Message = "Access is denied." }],
            Hold = new HoldInfo { Reason = "many deletes", SampleDeletes = [@"C:\Users\Ann\Pictures\Anna at the beach.jpg"] },
        });

        var zipPath = Path.Combine(_work, "log-bundle.zip");
        LogBundle.WriteAsync(new LogBundleOptions
        {
            Paths = paths,
            History = new HistoryStore(paths),
            SavedFrom = "the tests",
            Extra = _ => Task.FromResult<IReadOnlyList<(string, string)>>([("extra.json", "{\"seenFrom\":\"10.1.2.3\"}")]),
        }, zipPath).GetAwaiter().GetResult();

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        string Read(string name)
        {
            using var r = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
            return r.ReadToEnd();
        }
        var all = string.Join("\n", names.Select(Read));
        Check(names.Contains("report.txt") && names.Contains("config.json") && names.Contains("logs/engine-2026-11.log") &&
              names.Contains("runs/20261130-053000-j1.json") && names.Contains("run-logs/20261130-053000-j1-copy.log") && names.Contains("extra.json"),
            "one zip with the report, settings, logs, runs and robocopy's summary: " + string.Join(", ", names));
        Check(!names.Any(n => n.StartsWith("logs/") && !n.StartsWith("logs/engine-")), "only the program's own logs come whole");
        var report = Read("report.txt");
        Check(report.Contains("Windows") && report.Contains("Program:") && report.Contains("Recent problems") && report.Contains("Sending mail to <email-"),
            "the report names the version and Windows and lists recent problems");
        foreach (var secret in new[] { "someone@example.com", "192.168.1.20", "10.1.2.3", "ANNS-LAPTOP", "annsmith", "ann.smith", @"Users\Ann", @"Users\\Ann", @"Users\ann",
                     "Anna at the beach", "Private letter", "5EC2E7T0KENHASH", "PBKDF2$abc", "c2VjcmV0" })
            Check(!all.Contains(secret, StringComparison.OrdinalIgnoreCase), $"no '{secret}' anywhere in it");
        Check(!all.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase), "no name of this PC");
        Check(!all.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase) || Environment.UserName.Length < 2, "no name of the signed-in user");
        var copyLog = Read("run-logs/20261130-053000-j1-copy.log");
        Check(copyLog.Contains("ERROR 5") && copyLog.Contains("Access is denied.") && copyLog.Contains(@"C:\…\*.docx") && copyLog.Contains("Files :"),
            "robocopy's errors and summary stay, without file names:\n" + copyLog);
        return Task.CompletedTask;
    }
}
