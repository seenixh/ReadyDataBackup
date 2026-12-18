using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReadyDataBackup.Core.Companions;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Storage;

/// <summary>A drive that a backup job uses, as it was on the old PC.</summary>
public sealed class MoveDrive
{
    public string Letter { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>The volume serial number ("1A2B-3C4D"). It is stored on the drive, so it moves with it. Null when the drive wasn't connected.</summary>
    public string? Serial { get; set; }
    public long SizeBytes { get; set; }
    public string FileSystem { get; set; } = "";
    /// <summary>The old PC's Windows drive. It stays behind; the new PC's Windows drive takes its place.</summary>
    public bool IsSystem { get; set; }
    /// <summary>What uses the drive, e.g. "Main data (backup)".</summary>
    public List<string> UsedBy { get; set; } = new();
}

/// <summary>The passwords, in plain text. They only exist inside the encrypted part of a move file.</summary>
public sealed class MoveSecrets
{
    public string? EmailPassword { get; set; }
    /// <summary>Sign-ins to other PCs' shared folders, by backup job id.</summary>
    public Dictionary<string, string> SharePasswords { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A file from the data folder (history, paired PCs, the web dashboard's certificate authority).</summary>
public sealed class MoveFileEntry
{
    /// <summary>Path in the data folder with forward slashes, e.g. runs/202612/20261217-053000-1a2b3c.json.</summary>
    public string Path { get; set; } = "";
    /// <summary>Base64.</summary>
    public string Data { get; set; } = "";
}

/// <summary>Everything a move file carries, once it is opened.</summary>
public sealed class MovePackage
{
    public string Machine { get; set; } = "";
    public DateTime ExportedUtc { get; set; }
    public string AppVersion { get; set; } = "";
    /// <summary>The whole configuration, web access included, with the machine-encrypted passwords removed (they are in <see cref="Secrets"/>).</summary>
    public AppConfig Config { get; set; } = new();
    public MoveSecrets Secrets { get; set; } = new();
    public List<MoveDrive> Drives { get; set; } = new();
    public List<MoveFileEntry> Files { get; set; } = new();
}

/// <summary>The move file on disk: a readable header, then the package compressed and encrypted (AES-256-GCM) with a key made from the passphrase.</summary>
public sealed class MoveEnvelope
{
    public const string FormatName = "ReadyDataBackup.Move";
    public const int CurrentFormatVersion = 1;

    public string Format { get; set; } = FormatName;
    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string Note { get; set; } = "";
    /// <summary>Shown before the passphrase is entered; the same values inside the encrypted part are the ones used.</summary>
    public string Machine { get; set; } = "";
    public DateTime ExportedUtc { get; set; }
    public string AppVersion { get; set; } = "";
    public int Iterations { get; set; }
    public string Salt { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Data { get; set; } = "";
}

/// <summary>A drive connected to this PC.</summary>
public sealed class VolumeInfo
{
    public string Letter { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Serial { get; set; }
    public long SizeBytes { get; set; }
    public string FileSystem { get; set; } = "";
    public bool IsSystem { get; set; }

    public string Describe() => PcMove.DescribeDrive(Letter, Label, SizeBytes, IsSystem);
}

public enum DriveMatchKind
{
    /// <summary>The same drive (same serial number), possibly with another letter.</summary>
    SameDrive,
    /// <summary>The old PC's Windows drive: this PC's Windows drive takes its place.</summary>
    WindowsDrive,
    /// <summary>No drive with the same serial number, but one with the same name.</summary>
    SameName,
    /// <summary>More than one connected drive has that serial number (cloned drives).</summary>
    Several,
    NotFound,
}

/// <summary>Where a drive of the old PC is on this one.</summary>
public sealed class DriveMatch
{
    public MoveDrive Drive { get; init; } = new();
    public string NewLetter { get; set; } = "";
    public DriveMatchKind Kind { get; init; }
}

/// <summary>What a move file holds, for showing before it is applied.</summary>
public sealed class MoveSummary
{
    public int Jobs { get; init; }
    public int CompanionPcs { get; init; }
    public int Runs { get; init; }
    public int Passwords { get; init; }
    public bool WebAccess { get; init; }
    public int WebPort { get; init; }
    public bool HasCertificateAuthority { get; init; }

    public string Describe()
    {
        var parts = new List<string> { Plural(Jobs, "backup job") };
        if (CompanionPcs > 0) parts.Add(Plural(CompanionPcs, "paired PC"));
        if (Passwords > 0) parts.Add(Plural(Passwords, "password"));
        parts.Add(Runs > 0 ? $"the history of {Plural(Runs, "run")}" : "no history yet");
        parts.Add(WebAccess ? $"web access on port {WebPort}" : "web access off");
        return string.Join(" · ", parts);
    }

    public static string Plural(int n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";
}

public sealed class MoveResult
{
    public int Jobs { get; set; }
    public int FilesWritten { get; set; }
    public int DrivesChanged { get; set; }
    public string? SafetyCopy { get; set; }
}

/// <summary>The other PCs are being told that this server moved (state\moved-to.json on the old PC).</summary>
public sealed class MovedToState
{
    public string Url { get; set; } = "";
    public DateTime SinceUtc { get; set; }
    public string By { get; set; } = "";
}

public sealed class WrongPassphraseException(string message) : Exception(message);

/// <summary>
/// Moving Ready Data Backup to a new PC. The old PC writes a move file: the whole configuration with its passwords, the
/// drives the jobs use (by serial number, so a drive is found again under another letter), the paired PCs, the web
/// dashboard's certificate authority (so paired PCs and browsers keep trusting it) and the history. A passphrase
/// protects it. The new PC opens it, matches the drives, and applies everything.
/// </summary>
public static class PcMove
{
    public const string FileExtension = ".rdbmove";
    public const int MinimumPassphraseLength = 8;
    private const int Iterations = 600_000;
    private static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,40}$", RegexOptions.CultureInvariant);

    /// <summary>The data folder files a move carries. Anything else in a move file is ignored.</summary>
    private static readonly Regex AllowedFile = new(
        @"^(web/ca\.pfx|web/ca\.cer|state/companions\.json|events\.jsonl|state/job-[A-Za-z0-9_-]{1,40}\.json|runs/[0-9]{6}/[A-Za-z0-9_.-]{1,100}\.json)$",
        RegexOptions.CultureInvariant);

    public static string SuggestedFileName => $"ReadyDataBackup-move-{Environment.MachineName}-{DateTime.Now:yyyy-MM-dd}{FileExtension}";

    // ---- On the old PC -------------------------------------------------------------------------

    /// <summary>Gathers everything for the move file.</summary>
    public static MovePackage Collect(AppPaths paths, AppConfig config, string appVersion, IReadOnlyList<VolumeInfo>? volumes = null)
    {
        var cfg = config.Clone();
        var secrets = new MoveSecrets { EmailPassword = SecretProtector.Unprotect(cfg.Notifications.Email.ProtectedPassword) };
        cfg.Notifications.Email.ProtectedPassword = null;
        foreach (var job in cfg.Jobs.Where(j => j.Network != null))
        {
            if (SecretProtector.Unprotect(job.Network!.ProtectedPassword) is { } password) secrets.SharePasswords[job.Id] = password;
            job.Network.ProtectedPassword = null;
        }
        return new MovePackage
        {
            Machine = Environment.MachineName,
            ExportedUtc = DateTime.UtcNow,
            AppVersion = appVersion,
            Config = cfg,
            Secrets = secrets,
            Drives = DrivesOf(cfg, volumes ?? CurrentVolumes()),
            Files = CollectFiles(paths),
        };
    }

    private static List<MoveFileEntry> CollectFiles(AppPaths paths)
    {
        var files = new List<string>
        {
            Path.Combine(paths.WebDir, "ca.pfx"), Path.Combine(paths.WebDir, "ca.cer"),
            CompanionRegistry.FileFor(paths), paths.EventsFile,
        };
        if (Directory.Exists(paths.StateDir)) files.AddRange(Directory.EnumerateFiles(paths.StateDir, "job-*.json"));
        if (Directory.Exists(paths.RunsDir))
            foreach (var month in Directory.EnumerateDirectories(paths.RunsDir))
                files.AddRange(Directory.EnumerateFiles(month, "*.json"));

        var list = new List<MoveFileEntry>();
        foreach (var full in files)
        {
            var rel = Path.GetRelativePath(paths.Root, full).Replace('\\', '/');
            if (!AllowedFile.IsMatch(rel) || !File.Exists(full)) continue;
            try
            {
                // The service may be appending to events.jsonl, so read it shared.
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                list.Add(new MoveFileEntry { Path = rel, Data = Convert.ToBase64String(ms.ToArray()) });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                EngineLog.Warn($"Move file: skipped {rel}: {ex.Message}");
            }
        }
        return list;
    }

    /// <summary>The drives that jobs and the other PCs' backups use, with what identifies each one.</summary>
    public static List<MoveDrive> DrivesOf(AppConfig cfg, IReadOnlyList<VolumeInfo> volumes)
    {
        var uses = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Use(string? path, string what)
        {
            if (LetterOf(path) is not { } letter) return;
            if (!uses.TryGetValue(letter, out var list)) uses[letter] = list = new();
            if (!list.Contains(what)) list.Add(what);
        }
        foreach (var job in cfg.Jobs)
        {
            if (job.Network == null) Use(job.SourcePath, $"{job.Name} (source)");
            Use(job.DestinationPath, $"{job.Name} (backup)");
        }
        Use(cfg.Companions.DestinationRoot, "Backups of other PCs");

        var system = SystemLetter();
        return uses.Select(u =>
        {
            var v = volumes.FirstOrDefault(x => string.Equals(x.Letter, u.Key, StringComparison.OrdinalIgnoreCase));
            return new MoveDrive
            {
                Letter = u.Key,
                Label = v?.Label ?? "",
                Serial = v?.Serial,
                SizeBytes = v?.SizeBytes ?? 0,
                FileSystem = v?.FileSystem ?? "",
                IsSystem = v?.IsSystem ?? string.Equals(u.Key, system, StringComparison.OrdinalIgnoreCase),
                UsedBy = u.Value,
            };
        }).ToList();
    }

    /// <summary>Compresses and encrypts the package. Returns the file's text.</summary>
    public static string Seal(MovePackage package, string passphrase)
    {
        if ((passphrase ?? "").Length < MinimumPassphraseLength)
            throw new ArgumentException($"Use a passphrase of at least {MinimumPassphraseLength} characters.");
        byte[] plain;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                JsonSerializer.Serialize(gz, package, Json.Compact);
            plain = ms.ToArray();
        }
        var env = new MoveEnvelope
        {
            Note = "Ready Data Backup move file. Open it on the new PC: Settings › Move to a new PC › Open move file. It is encrypted with the passphrase chosen when it was made.",
            Machine = package.Machine,
            ExportedUtc = package.ExportedUtc,
            AppVersion = package.AppVersion,
            Iterations = Iterations,
        };
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase!, salt, env.Iterations, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData(env));
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
        env.Salt = Convert.ToBase64String(salt);
        env.Nonce = Convert.ToBase64String(nonce);
        env.Tag = Convert.ToBase64String(tag);
        env.Data = Convert.ToBase64String(cipher);
        return JsonSerializer.Serialize(env, Json.Options);
    }

    /// <summary>The format, version and key strength can't be changed without the passphrase check failing.</summary>
    private static byte[] AssociatedData(MoveEnvelope env) => Encoding.UTF8.GetBytes($"{env.Format}|{env.FormatVersion}|{env.Iterations}");

    // ---- On the new PC -------------------------------------------------------------------------

    /// <summary>Reads the readable part of a move file (which PC made it and when).</summary>
    public static MoveEnvelope ReadHeader(string text)
    {
        const string notAMoveFile = "This is not a Ready Data Backup move file. Make one on the old PC with Settings › Move to a new PC › Create move file.";
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("The file is empty.");
        MoveEnvelope? env;
        try { env = JsonSerializer.Deserialize<MoveEnvelope>(text, Json.Options); }
        catch (JsonException) { throw new InvalidDataException(notAMoveFile); }
        if (env == null || env.Format != MoveEnvelope.FormatName || string.IsNullOrEmpty(env.Data)) throw new InvalidDataException(notAMoveFile);
        if (env.FormatVersion > MoveEnvelope.CurrentFormatVersion)
            throw new InvalidDataException("This move file was made by a newer version of Ready Data Backup. Update this PC first (Settings › Updates).");
        return env;
    }

    /// <summary>Decrypts a move file. Throws <see cref="WrongPassphraseException"/> when the passphrase doesn't fit.</summary>
    public static MovePackage Open(string text, string passphrase)
    {
        var env = ReadHeader(text);
        const string damaged = "The move file is damaged. Make it again on the old PC.";
        if (env.Iterations is < 100_000 or > 10_000_000) throw new InvalidDataException(damaged);
        byte[] salt, nonce, tag, cipher;
        try
        {
            salt = Convert.FromBase64String(env.Salt);
            nonce = Convert.FromBase64String(env.Nonce);
            tag = Convert.FromBase64String(env.Tag);
            cipher = Convert.FromBase64String(env.Data);
        }
        catch (FormatException) { throw new InvalidDataException(damaged); }
        if (salt.Length != 16 || nonce.Length != 12 || tag.Length != 16) throw new InvalidDataException(damaged);

        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase ?? "", salt, env.Iterations, HashAlgorithmName.SHA256, 32);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Decrypt(nonce, cipher, tag, plain, AssociatedData(env));
        }
        catch (CryptographicException)
        {
            throw new WrongPassphraseException("That passphrase doesn't open this move file. Check it and try again (capital letters count).");
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        MovePackage? package;
        try
        {
            using var gz = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
            package = JsonSerializer.Deserialize<MovePackage>(gz, Json.Compact);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException) { throw new InvalidDataException(damaged); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        if (package?.Config == null) throw new InvalidDataException(damaged);

        package.Secrets ??= new();
        package.Secrets.SharePasswords = new(package.Secrets.SharePasswords ?? new(), StringComparer.OrdinalIgnoreCase);
        package.Drives ??= new();
        package.Files ??= new();
        ConfigStore.Normalize(package.Config);
        // Job ids end up in file names, so only simple ones are accepted (a share password follows its job's new id).
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in package.Config.Jobs)
        {
            if (!string.IsNullOrWhiteSpace(job.Id) && SafeId.IsMatch(job.Id) && seen.Add(job.Id)) continue;
            var newId = new BackupJob().Id;
            if (package.Secrets.SharePasswords.Remove(job.Id ?? "", out var pw)) package.Secrets.SharePasswords[newId] = pw;
            job.Id = newId;
            seen.Add(newId);
        }
        return package;
    }

    public static MoveSummary Summarize(MovePackage p)
    {
        var pcs = 0;
        if (p.Files.FirstOrDefault(f => f.Path == "state/companions.json") is { } entry)
        {
            try { pcs = JsonSerializer.Deserialize<CompanionFile>(Convert.FromBase64String(entry.Data), Json.Options)?.Pcs.Count ?? 0; }
            catch (Exception ex) when (ex is JsonException or FormatException) { }
        }
        return new MoveSummary
        {
            Jobs = p.Config.Jobs.Count,
            CompanionPcs = pcs,
            Runs = p.Files.Count(f => f.Path.StartsWith("runs/", StringComparison.Ordinal)),
            Passwords = (string.IsNullOrEmpty(p.Secrets.EmailPassword) ? 0 : 1) + p.Secrets.SharePasswords.Count +
                        (string.IsNullOrEmpty(p.Config.Remote.PasswordHash) ? 0 : 1),
            WebAccess = p.Config.Remote.Enabled,
            WebPort = p.Config.Remote.Port,
            HasCertificateAuthority = p.Files.Any(f => f.Path == "web/ca.pfx"),
        };
    }

    /// <summary>Finds each of the old PC's drives among the drives connected here.</summary>
    public static List<DriveMatch> MatchDrives(IReadOnlyList<MoveDrive> drives, IReadOnlyList<VolumeInfo> volumes)
    {
        var system = volumes.FirstOrDefault(v => v.IsSystem)?.Letter ?? SystemLetter();
        var result = new List<DriveMatch>();
        foreach (var d in drives)
        {
            if (d.IsSystem)
            {
                result.Add(new DriveMatch { Drive = d, NewLetter = system, Kind = DriveMatchKind.WindowsDrive });
                continue;
            }
            var same = d.Serial == null ? [] : volumes.Where(v => !v.IsSystem && string.Equals(v.Serial, d.Serial, StringComparison.OrdinalIgnoreCase)).ToList();
            if (same.Count == 1)
            {
                result.Add(new DriveMatch { Drive = d, NewLetter = same[0].Letter, Kind = DriveMatchKind.SameDrive });
                continue;
            }
            if (same.Count > 1)
            {
                var best = same.FirstOrDefault(v => string.Equals(v.Letter, d.Letter, StringComparison.OrdinalIgnoreCase))
                           ?? same.FirstOrDefault(v => string.Equals(v.Label, d.Label, StringComparison.OrdinalIgnoreCase) && v.SizeBytes == d.SizeBytes)
                           ?? same[0];
                result.Add(new DriveMatch { Drive = d, NewLetter = best.Letter, Kind = DriveMatchKind.Several });
                continue;
            }
            var named = d.Label.Length == 0 ? [] : volumes.Where(v => !v.IsSystem && string.Equals(v.Label, d.Label, StringComparison.OrdinalIgnoreCase)).ToList();
            result.Add(named.Count == 1
                ? new DriveMatch { Drive = d, NewLetter = named[0].Letter, Kind = DriveMatchKind.SameName }
                : new DriveMatch { Drive = d, NewLetter = d.Letter, Kind = DriveMatchKind.NotFound });
        }
        return result;
    }

    /// <summary>Changes the drive letters in the jobs and the other PCs' backup folder. Returns how many paths changed.</summary>
    public static int RemapDrives(AppConfig cfg, IReadOnlyDictionary<string, string> oldToNew)
    {
        var changed = 0;
        string Fix(string path)
        {
            if (LetterOf(path) is not { } letter || !oldToNew.TryGetValue(letter, out var to) || LetterOf(to) is not { } newLetter ||
                string.Equals(newLetter, letter, StringComparison.OrdinalIgnoreCase)) return path;
            changed++;
            return newLetter + path.Trim().Trim('"')[2..];
        }
        foreach (var job in cfg.Jobs)
        {
            if (job.Network == null) job.SourcePath = Fix(job.SourcePath);
            job.DestinationPath = Fix(job.DestinationPath);
        }
        cfg.Companions.DestinationRoot = Fix(cfg.Companions.DestinationRoot);
        return changed;
    }

    /// <summary>
    /// Sets this PC up from the move file: the configuration with the drive letters changed and the passwords encrypted
    /// for this PC, then the paired PCs, the certificate authority and the history. The configuration it replaces is
    /// saved in the automatic copies first. Scheduled tasks are the caller's job.
    /// </summary>
    public static MoveResult Apply(AppPaths paths, MovePackage package, IReadOnlyDictionary<string, string> oldToNew)
    {
        paths.EnsureCreated();
        var cfg = package.Config.Clone();
        ConfigStore.Normalize(cfg);
        var result = new MoveResult { DrivesChanged = RemapDrives(cfg, oldToNew), Jobs = cfg.Jobs.Count };
        cfg.Notifications.Email.ProtectedPassword = SecretProtector.Protect(package.Secrets.EmailPassword);
        foreach (var job in cfg.Jobs.Where(j => j.Network != null))
            job.Network!.ProtectedPassword = package.Secrets.SharePasswords.TryGetValue(job.Id, out var pw) ? SecretProtector.Protect(pw) : null;

        result.SafetyCopy = SettingsTransfer.SaveSafetyCopy(paths, "before-move");
        new ConfigStore(paths).Update(c =>
        {
            c.SchemaVersion = cfg.SchemaVersion;
            c.Jobs = cfg.Jobs;
            c.Notifications = cfg.Notifications;
            c.Monitor = cfg.Monitor;
            c.General = cfg.General;
            c.Remote = cfg.Remote;
            c.Companions = cfg.Companions;
        });

        foreach (var file in package.Files)
        {
            if (!AllowedFile.IsMatch(file.Path ?? "")) continue;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(file.Data ?? ""); }
            catch (FormatException) { continue; }
            var full = Path.Combine(paths.Root, file.Path!.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                if (file.Path == "events.jsonl") MergeEvents(full, bytes);
                else if (file.Path.StartsWith("runs/", StringComparison.Ordinal) && File.Exists(full)) continue;
                else WriteReplacing(full, bytes);
                result.FilesWritten++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                EngineLog.Warn($"Move: could not write {file.Path}: {ex.Message}");
            }
        }
        // The web server's own certificate is issued again by the moved certificate authority, for this PC's name and addresses.
        if (package.Files.Any(f => f.Path == "web/ca.pfx"))
            try { File.Delete(paths.CertificateFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ClearMovedTo(paths);

        var from = string.IsNullOrEmpty(package.Machine) ? "the old PC" : package.Machine;
        EngineLog.Info($"Moved here from {from}: {result.Jobs} job(s), {result.DrivesChanged} path(s) with a new drive letter, {result.FilesWritten} file(s) of history and pairing" +
                       (result.SafetyCopy != null ? $"; the previous configuration was saved as {result.SafetyCopy}" : ""));
        new HistoryStore(paths).AppendEvent(new AppEvent
        {
            Level = NotifyLevel.Info,
            Title = $"Moved here from {from}",
            Message = $"{MoveSummary.Plural(result.Jobs, "backup job")} and the settings, passwords, paired PCs and history were moved to {Environment.MachineName}.",
        });
        return result;
    }

    /// <summary>The old PC's events first, then anything already recorded here.</summary>
    private static void MergeEvents(string full, byte[] imported)
    {
        byte[] existing = [];
        if (File.Exists(full))
        {
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            existing = ms.ToArray();
        }
        using var outMs = new MemoryStream();
        outMs.Write(imported);
        if (imported.Length > 0 && imported[^1] != (byte)'\n') outMs.WriteByte((byte)'\n');
        outMs.Write(existing);
        WriteReplacing(full, outMs.ToArray());
    }

    private static void WriteReplacing(string full, byte[] bytes)
    {
        var tmp = full + $".{Environment.ProcessId}.tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, full, overwrite: true);
    }

    // ---- Telling the other PCs (on the old PC) ---------------------------------------------------

    private static string MovedToFile(AppPaths paths) => Path.Combine(paths.StateDir, "moved-to.json");

    public static MovedToState? ReadMovedTo(AppPaths paths) =>
        Json.TryRead<MovedToState>(MovedToFile(paths)) is { Url.Length: > 0 } s ? s : null;

    /// <summary>From now on, paired PCs that check in are told to use the new PC (they check that it is really this server first).</summary>
    public static MovedToState SetMovedTo(AppPaths paths, string nameOrAddress, RemoteSettings remote, string by)
    {
        var state = new MovedToState { Url = NewServerUrl(nameOrAddress, remote), SinceUtc = DateTime.UtcNow, By = by };
        Json.WriteAtomic(MovedToFile(paths), state);
        EngineLog.Info($"Paired PCs will be told to use {state.Url} (set by {by})");
        return state;
    }

    public static void ClearMovedTo(AppPaths paths)
    {
        if (!File.Exists(MovedToFile(paths))) return;
        File.Delete(MovedToFile(paths));
        EngineLog.Info("Paired PCs are no longer told to use another server");
    }

    /// <summary>"newpc", "newpc:8740", "https://newpc:8740" or an IP address → the new server's address, with this server's web port and scheme by default.</summary>
    public static string NewServerUrl(string input, RemoteSettings remote)
    {
        var t = (input ?? "").Trim();
        if (t.Length == 0) throw new ArgumentException("Enter the new PC's name, e.g. NEWSERVER.");
        var scheme = remote.UseHttps ? "https" : "http";
        if (!t.Contains("://")) t = scheme + "://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || string.IsNullOrEmpty(u.Host) || u.AbsolutePath.Trim('/').Length > 0)
            throw new ArgumentException($"'{input}' is not a PC name or address. Enter the new PC's name, e.g. NEWSERVER.");
        var host = u.Host;
        var isIp = IPAddress.TryParse(host.Trim('[', ']'), out _);
        if (!isIp && !host.Split('.').All(part => CompanionRegistry.CleanComputerName(part) != null))
            throw new ArgumentException($"'{input}' is not a PC name or address. Enter the new PC's name, e.g. NEWSERVER.");
        if (string.Equals(host.Split('.')[0], Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("That is this PC's own name. If the new PC gets the same name, the other PCs find it by themselves once this PC is switched off.");
        var port = t.Contains($":{u.Port}") ? u.Port : remote.Port;
        return $"{u.Scheme}://{host.ToLowerInvariant()}:{port}";
    }

    /// <summary>
    /// Identifies this installation. It is not moved, so a paired PC that sees it change knows that the server moved to
    /// another PC (and that its firewall must let the new PC in).
    /// </summary>
    public static string ServerInstance(AppPaths paths)
    {
        var file = Path.Combine(paths.StateDir, "server-id.txt");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: >= 16 } id) return id;
                Directory.CreateDirectory(paths.StateDir);
                var created = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
                using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    fs.Write(Encoding.ASCII.GetBytes(created));
                return created;
            }
            catch (IOException) { Thread.Sleep(50); } // created by the other process at the same moment: read it
        }
        return "";
    }

    // ---- Drives --------------------------------------------------------------------------------

    /// <summary>"E:" for E:\… paths; null for network paths and anything else.</summary>
    public static string? LetterOf(string? path)
    {
        var p = (path ?? "").Trim().Trim('"');
        if (p.Length < 2 || !char.IsAsciiLetter(p[0]) || p[1] != ':') return null;
        if (p.Length > 2 && p[2] is not ('\\' or '/')) return null;
        return char.ToUpperInvariant(p[0]) + ":";
    }

    public static string SystemLetter()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "";
        return root.Length >= 2 ? root[..2].ToUpperInvariant() : "C:";
    }

    /// <summary>Drives connected to this PC (fixed and removable, with a file system).</summary>
    public static List<VolumeInfo> CurrentVolumes()
    {
        var system = SystemLetter();
        var list = new List<VolumeInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable) || !d.IsReady) continue;
                var letter = d.Name[..2].ToUpperInvariant();
                list.Add(new VolumeInfo
                {
                    Letter = letter,
                    Label = d.VolumeLabel ?? "",
                    Serial = SerialOf(d.Name),
                    SizeBytes = d.TotalSize,
                    FileSystem = d.DriveFormat ?? "",
                    IsSystem = letter == system,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list.OrderBy(v => v.Letter, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string DescribeDrive(string letter, string label, long sizeBytes, bool isSystem)
    {
        var parts = new List<string>();
        if (label.Length > 0) parts.Add(label);
        if (isSystem) parts.Add("Windows");
        if (sizeBytes > 0) parts.Add(Format.Bytes(sizeBytes));
        return parts.Count == 0 ? letter : $"{letter}  {string.Join(" · ", parts)}";
    }

    private static string? SerialOf(string root)
    {
        if (!GetVolumeInformationW(root, IntPtr.Zero, 0, out var serial, out _, out _, IntPtr.Zero, 0)) return null;
        return $"{serial >> 16:X4}-{serial & 0xFFFF:X4}";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPathName, IntPtr volumeNameBuffer, int volumeNameSize, out uint volumeSerialNumber,
        out uint maximumComponentLength, out uint fileSystemFlags, IntPtr fileSystemNameBuffer, int fileSystemNameSize);
}
