using System.Text;
using System.Text.Json;
using ReadyDataBackup.Core.Companions;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Tests;

/// <summary>Move to a new PC: the move file, drive matching, setting up the new PC and telling the paired PCs.</summary>
public static partial class Program
{
    private const string MovePassphrase = "correct horse battery";

    private static void Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
            Check(false, what + " (nothing was thrown)");
        }
        catch (T) { Check(true, what); }
        catch (Exception ex) { Check(false, $"{what} (threw {ex.GetType().Name}: {ex.Message})"); }
    }

    private static readonly List<VolumeInfo> OldPcVolumes =
    [
        new() { Letter = "C:", IsSystem = true, Serial = "1111-1111", Label = "Windows", SizeBytes = 500L << 30 },
        new() { Letter = "E:", Serial = "AAAA-0001", Label = "Data", SizeBytes = 4L << 40 },
        new() { Letter = "G:", Serial = "BBBB-0002", Label = "Backup", SizeBytes = 8L << 40 },
    ];

    /// <summary>An old PC with two jobs (one backing up another PC), passwords, history, pairings and a web certificate.</summary>
    private static (AppPaths Paths, AppConfig Config) MoveOldPc()
    {
        var paths = new AppPaths(Path.Combine(_work, "move-old"));
        if (Directory.Exists(paths.Root)) Directory.Delete(paths.Root, true);
        paths.EnsureCreated();
        var cfg = new AppConfig();
        cfg.Notifications.Email.ProtectedPassword = SecretProtector.Protect("smtp-secret");
        cfg.Remote.Enabled = true;
        cfg.Remote.Port = 8741;
        cfg.Remote.PasswordHash = PasswordHasher.Hash("dashboard-pass");
        cfg.Jobs.Add(new BackupJob { Id = "main01", Name = "Main data", SourcePath = @"E:\", DestinationPath = @"G:\Backup\Main" });
        cfg.Jobs.Add(new BackupJob
        {
            Id = "comp01", Name = "OFFICE-PC – Documents", SourcePath = @"\\OFFICE-PC\RDB-1a2b$", DestinationPath = @"G:\Companion PCs\OFFICE-PC\Documents",
            Network = new NetworkSource
            {
                CompanionId = "c1", Computer = "OFFICE-PC", ShareName = "RDB-1a2b$", LocalPath = @"C:\Users\Ann\Documents",
                UserName = @"OFFICE-PC\RDBBackup", ProtectedPassword = SecretProtector.Protect("share-secret"),
            },
        });
        cfg.Companions.DestinationRoot = @"G:\Companion PCs";

        File.WriteAllText(Path.Combine(paths.StateDir, "job-main01.json"), "{\"JobId\":\"main01\"}");
        Directory.CreateDirectory(Path.Combine(paths.RunsDir, "202612"));
        File.WriteAllText(Path.Combine(paths.RunsDir, "202612", "20261201-053000-main01.json"), "{\"RunId\":\"20261201-053000-main01\"}");
        File.WriteAllText(Path.Combine(paths.RunsDir, "202612", "20261201-053000-main01.log"), "detailed log");
        File.WriteAllText(paths.EventsFile, "{\"Title\":\"old event\"}\n");
        Directory.CreateDirectory(paths.WebDir);
        File.WriteAllBytes(Path.Combine(paths.WebDir, "ca.pfx"), [1, 2, 3]);
        File.WriteAllBytes(paths.CertificateFile, [4, 5, 6]);
        File.WriteAllText(CompanionRegistry.FileFor(paths), "{\"Pcs\":[{\"Id\":\"c1\",\"Computer\":\"OFFICE-PC\",\"TokenHash\":\"AB\"}]}");
        File.WriteAllText(Path.Combine(paths.StateDir, "server-id.txt"), "old0instance0000000000");
        File.WriteAllText(Path.Combine(paths.StateDir, "moved-to.json"), "{\"Url\":\"https://elsewhere:8740\"}");
        return (paths, cfg);
    }

    private static Task MoveFile()
    {
        var (paths, cfg) = MoveOldPc();
        var pkg = PcMove.Collect(paths, cfg, "1.3.0", OldPcVolumes);

        Check(pkg.Drives.Select(d => d.Letter).SequenceEqual(["E:", "G:"]), "the drives the jobs use: E: and G: (another PC's share is no drive here)");
        var g = pkg.Drives.First(d => d.Letter == "G:");
        Check(g.Serial == "BBBB-0002" && g.Label == "Backup" && g.UsedBy.Contains("Backups of other PCs") && g.UsedBy.Contains("Main data (backup)"),
            $"each drive is recorded with its serial number and uses ({string.Join(", ", g.UsedBy)})");
        Check(pkg.Config.Notifications.Email.ProtectedPassword == null && pkg.Config.Jobs[1].Network!.ProtectedPassword == null,
            "the passwords encrypted for this PC are not in the configuration part");
        Check(pkg.Secrets.EmailPassword == "smtp-secret" && pkg.Secrets.SharePasswords.GetValueOrDefault("comp01") == "share-secret",
            "the passwords themselves are carried");
        var files = pkg.Files.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Check(files.SequenceEqual(new[] { "events.jsonl", "runs/202612/20261201-053000-main01.json", "state/companions.json", "state/job-main01.json", "web/ca.pfx" }),
            "history, pairings and the certificate authority are carried; logs, the own certificate, the installation id and moved-to are not: " + string.Join(", ", files));

        var text = PcMove.Seal(pkg, MovePassphrase);
        Check(!text.Contains("smtp-secret") && !text.Contains("share-secret") && !text.Contains("main01") && !text.Contains("OFFICE-PC"),
            "nothing inside can be read without the passphrase");
        var header = PcMove.ReadHeader(text);
        Check(header.Machine == Environment.MachineName && header.AppVersion == "1.3.0" && header.Iterations >= 100_000, "the header says where and when it was made");

        var opened = PcMove.Open(text, MovePassphrase);
        Check(opened.Secrets.EmailPassword == "smtp-secret" && opened.Config.Jobs.Count == 2 && opened.Files.Count == 5 && opened.Drives.Count == 2,
            "it opens with the passphrase");
        var summary = PcMove.Summarize(opened);
        Check(summary.Jobs == 2 && summary.CompanionPcs == 1 && summary.Runs == 1 && summary.Passwords == 3 && summary.WebAccess && summary.HasCertificateAuthority,
            "summary: " + summary.Describe());

        Throws<WrongPassphraseException>(() => PcMove.Open(text, "wrong horse battery"), "a wrong passphrase is refused");
        var env = JsonSerializer.Deserialize<MoveEnvelope>(text, Json.Options)!;
        var data = Convert.FromBase64String(env.Data);
        data[data.Length / 2] ^= 1;
        env.Data = Convert.ToBase64String(data);
        Throws<WrongPassphraseException>(() => PcMove.Open(JsonSerializer.Serialize(env, Json.Options), MovePassphrase), "a changed file is refused");
        env = JsonSerializer.Deserialize<MoveEnvelope>(text, Json.Options)!;
        env.Iterations = 200_000;
        Throws<WrongPassphraseException>(() => PcMove.Open(JsonSerializer.Serialize(env, Json.Options), MovePassphrase), "a weakened key setting is refused");
        env.Iterations = 1000;
        Throws<InvalidDataException>(() => PcMove.Open(JsonSerializer.Serialize(env, Json.Options), MovePassphrase), "too few key rounds count as damaged");
        Throws<InvalidDataException>(() => PcMove.ReadHeader(SettingsTransfer.Export(cfg, "1.3.0")), "a settings export is not a move file");
        Throws<InvalidDataException>(() => PcMove.ReadHeader("not json"), "random text is not a move file");
        env = JsonSerializer.Deserialize<MoveEnvelope>(text, Json.Options)!;
        env.FormatVersion = 99;
        Throws<InvalidDataException>(() => PcMove.ReadHeader(JsonSerializer.Serialize(env, Json.Options)), "a file from a newer version asks for an update");
        Throws<ArgumentException>(() => PcMove.Seal(pkg, "short"), "a passphrase under 8 characters is refused");
        return Task.CompletedTask;
    }

    private static Task MoveDrives()
    {
        var drives = new List<MoveDrive>
        {
            new() { Letter = "C:", IsSystem = true, Serial = "1111-1111", Label = "Windows" },
            new() { Letter = "E:", Serial = "AAAA-0001", Label = "Data", SizeBytes = 4000 },
            new() { Letter = "G:", Serial = "BBBB-0002", Label = "Backup", SizeBytes = 8000 },
            new() { Letter = "H:", Serial = "CCCC-0003", Label = "Media", SizeBytes = 2000 },
            new() { Letter = "J:", Serial = null },
        };
        var here = new List<VolumeInfo>
        {
            new() { Letter = "C:", IsSystem = true, Serial = "9999-9999", Label = "Windows" },
            new() { Letter = "D:", Serial = "AAAA-0001", Label = "Data", SizeBytes = 4000 },   // E: is D: now
            new() { Letter = "E:", Serial = "BBBB-0002", Label = "Backup", SizeBytes = 8000 }, // G: is E: now
            new() { Letter = "F:", Serial = "DDDD-0004", Label = "Media", SizeBytes = 3000 },  // H: was copied to a new drive with the same name
        };
        var m = PcMove.MatchDrives(drives, here).ToDictionary(x => x.Drive.Letter);
        Check(m["C:"].Kind == DriveMatchKind.WindowsDrive && m["C:"].NewLetter == "C:", "the Windows drive becomes this PC's Windows drive");
        Check(m["E:"].Kind == DriveMatchKind.SameDrive && m["E:"].NewLetter == "D:", "E: is found by its serial number as D:");
        Check(m["G:"].Kind == DriveMatchKind.SameDrive && m["G:"].NewLetter == "E:", "G: is found as E: (a letter another drive had before)");
        Check(m["H:"].Kind == DriveMatchKind.SameName && m["H:"].NewLetter == "F:", "a different drive with the same name is offered, as a guess");
        Check(m["J:"].Kind == DriveMatchKind.NotFound && m["J:"].NewLetter == "J:", "a drive that isn't here keeps its letter");
        var cloned = here.Append(new VolumeInfo { Letter = "K:", Serial = "AAAA-0001", Label = "Data", SizeBytes = 4000 }).ToList();
        Check(PcMove.MatchDrives(drives, cloned).First(x => x.Drive.Letter == "E:").Kind == DriveMatchKind.Several, "two drives with one serial number are flagged");

        var cfg = new AppConfig();
        cfg.Jobs.Add(new BackupJob { Name = "Photos", SourcePath = @"E:\Photos", DestinationPath = @"G:\Backup\Photos" });
        cfg.Jobs.Add(new BackupJob { Name = "Whole drive", SourcePath = "e:", DestinationPath = @"\\nas\backup\data" });
        cfg.Jobs.Add(new BackupJob
        {
            Name = "Other PC", SourcePath = @"\\OFFICE-PC\RDB-1$", DestinationPath = @"G:\Companion PCs\OFFICE-PC",
            Network = new NetworkSource { Computer = "OFFICE-PC", ShareName = "RDB-1$" },
        });
        cfg.Jobs.Add(new BackupJob { Name = "Untouched", SourcePath = @"C:\Users\Ann", DestinationPath = @"J:\Ann" });
        cfg.Companions.DestinationRoot = @"G:\Companion PCs";
        var changed = PcMove.RemapDrives(cfg, m.ToDictionary(x => x.Key, x => x.Value.NewLetter));
        Check(cfg.Jobs[0].SourcePath == @"D:\Photos" && cfg.Jobs[0].DestinationPath == @"E:\Backup\Photos", "source and backup get their new letters (each changed once)");
        Check(cfg.Jobs[1].SourcePath == "D:" && cfg.Jobs[1].DestinationPath == @"\\nas\backup\data", "a bare drive letter changes; a network path doesn't");
        Check(cfg.Jobs[2].SourcePath == @"\\OFFICE-PC\RDB-1$" && cfg.Jobs[2].DestinationPath == @"E:\Companion PCs\OFFICE-PC", "another PC's share stays; its backup folder moves");
        Check(cfg.Jobs[3].SourcePath == @"C:\Users\Ann" && cfg.Jobs[3].DestinationPath == @"J:\Ann", "unchanged letters stay");
        Check(cfg.Companions.DestinationRoot == @"E:\Companion PCs", "the folder for other PCs' backups moves too");
        Check(changed == 5, $"5 paths changed ({changed})");

        Check(PcMove.LetterOf(@"E:\x") == "E:" && PcMove.LetterOf("e:") == "E:" && PcMove.LetterOf("\"F:\\a b\"") == "F:" &&
              PcMove.LetterOf(@"\\nas\x") == null && PcMove.LetterOf("E:x") == null && PcMove.LetterOf("") == null, "drive letters are read from paths");

        var real = PcMove.CurrentVolumes();
        Check(real.Any(v => v.IsSystem && v.Serial is { Length: 9 }), "this PC's Windows drive is listed with its serial number: " +
                                                                        string.Join(", ", real.Select(v => $"{v.Letter} {v.Serial}")));
        return Task.CompletedTask;
    }

    private static Task MoveApply()
    {
        var (oldPaths, oldCfg) = MoveOldPc();
        var text = PcMove.Seal(PcMove.Collect(oldPaths, oldCfg, "1.3.0", OldPcVolumes), MovePassphrase);

        var paths = new AppPaths(Path.Combine(_work, "move-new"));
        if (Directory.Exists(paths.Root)) Directory.Delete(paths.Root, true);
        paths.EnsureCreated();
        var here = new AppConfig();
        here.Jobs.Add(new BackupJob { Id = "local1", Name = "Set up here before" });
        new ConfigStore(paths).Save(here);
        File.WriteAllText(paths.EventsFile, "{\"Title\":\"new pc event\"}\n");
        File.WriteAllText(Path.Combine(paths.StateDir, "server-id.txt"), "new0instance0000000000");
        Directory.CreateDirectory(paths.WebDir);
        File.WriteAllBytes(paths.CertificateFile, [9]);
        File.WriteAllText(Path.Combine(paths.StateDir, "job-main01.json"), "{\"JobId\":\"stale\"}");
        PcMove.SetMovedTo(paths, "elsewhere", new RemoteSettings(), "tester");

        var pkg = PcMove.Open(text, MovePassphrase);
        pkg.Files.Add(new MoveFileEntry { Path = "../evil.txt", Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("x")) });
        pkg.Files.Add(new MoveFileEntry { Path = "config.json", Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("{}")) });
        pkg.Files.Add(new MoveFileEntry { Path = "state/server-id.txt", Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("forged")) });
        var result = PcMove.Apply(paths, pkg, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["E:"] = "D:", ["G:"] = "E:" });

        var cfg = new ConfigStore(paths).Load();
        Check(cfg.Jobs.Select(j => j.Id).SequenceEqual(["main01", "comp01"]) && result.Jobs == 2, "the jobs from the old PC replace the ones set up here");
        Check(cfg.Jobs[0].SourcePath == @"D:\" && cfg.Jobs[0].DestinationPath == @"E:\Backup\Main" && cfg.Companions.DestinationRoot == @"E:\Companion PCs",
            "the drive letters are the new PC's");
        Check(SecretProtector.Unprotect(cfg.Notifications.Email.ProtectedPassword) == "smtp-secret" &&
              SecretProtector.Unprotect(cfg.Jobs[1].Network!.ProtectedPassword) == "share-secret", "the passwords are encrypted again for this PC");
        Check(cfg.Remote.Enabled && cfg.Remote.Port == 8741 && PasswordHasher.Verify("dashboard-pass", cfg.Remote.PasswordHash),
            "web access and its password come along");
        Check(File.ReadAllBytes(Path.Combine(paths.WebDir, "ca.pfx")).SequenceEqual(new byte[] { 1, 2, 3 }) && !File.Exists(paths.CertificateFile),
            "the certificate authority moves; this PC's own certificate is issued again from it");
        Check(File.Exists(CompanionRegistry.FileFor(paths)) && File.Exists(Path.Combine(paths.RunsDir, "202612", "20261201-053000-main01.json")),
            "the pairings and the run history move");
        Check(File.ReadAllText(Path.Combine(paths.StateDir, "job-main01.json")).Contains("main01"), "the jobs' last-backup state replaces what was here");
        Check(!File.Exists(Path.Combine(_work, "evil.txt")) && PcMove.ServerInstance(paths) == "new0instance0000000000",
            "files a move doesn't carry are ignored, so this PC keeps its own installation id");
        var events = File.ReadAllText(paths.EventsFile);
        Check(events.IndexOf("old event", StringComparison.Ordinal) is >= 0 and var o && o < events.IndexOf("new pc event", StringComparison.Ordinal) &&
              events.Contains("Moved here from"), "the old PC's events come first, then this PC's, then the move");
        Check(PcMove.ReadMovedTo(paths) == null, "a new PC doesn't send paired PCs anywhere");
        Check(result.SafetyCopy != null && File.ReadAllText(result.SafetyCopy).Contains("local1"), "the setup it replaced is kept with the automatic copies");
        Check(result.DrivesChanged == 4, $"4 paths got new letters ({result.DrivesChanged})");
        return Task.CompletedTask;
    }

    private static Task MoveTellOtherPcs()
    {
        var paths = new AppPaths(Path.Combine(_work, "move-tell"));
        paths.EnsureCreated();
        var remote = new RemoteSettings { Port = 8740, UseHttps = true };
        Check(PcMove.NewServerUrl("NewServer", remote) == "https://newserver:8740", "a name gets this server's web port");
        Check(PcMove.NewServerUrl("newserver:9000", remote) == "https://newserver:9000", "a port can be given");
        Check(PcMove.NewServerUrl("http://192.168.1.20:8740", remote) == "http://192.168.1.20:8740", "an address with its scheme is kept");
        Check(PcMove.NewServerUrl("newserver.local", remote) == "https://newserver.local:8740", "a DNS name works");
        Check(PcMove.NewServerUrl("newserver", new RemoteSettings { Port = 8000, UseHttps = false }) == "http://newserver:8000", "plain HTTP servers stay on HTTP");
        Throws<ArgumentException>(() => PcMove.NewServerUrl("bad name!", remote), "a name with spaces is refused");
        Throws<ArgumentException>(() => PcMove.NewServerUrl("", remote), "an empty name is refused");
        Throws<ArgumentException>(() => PcMove.NewServerUrl("https://newserver:8740/somewhere", remote), "a web page address is refused");
        Throws<ArgumentException>(() => PcMove.NewServerUrl(Environment.MachineName, remote), "this PC's own name is refused");

        Check(PcMove.ReadMovedTo(paths) == null, "nothing is sent at first");
        PcMove.SetMovedTo(paths, "newserver", remote, "tester");
        Check(PcMove.ReadMovedTo(paths)?.Url == "https://newserver:8740", "the paired PCs are told the new address");
        PcMove.ClearMovedTo(paths);
        Check(PcMove.ReadMovedTo(paths) == null, "and can stop being told");

        var id = PcMove.ServerInstance(paths);
        Check(id.Length >= 16 && PcMove.ServerInstance(paths) == id, "the installation id is made once and kept");
        return Task.CompletedTask;
    }
}
