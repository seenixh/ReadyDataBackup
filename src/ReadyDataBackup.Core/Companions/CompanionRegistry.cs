using System.Security.Cryptography;
using System.Text;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Companions;

/// <summary>A PC running Ready Data Backup Companion that has been paired with this server.</summary>
public sealed class CompanionPc
{
    public string Id { get; set; } = "";
    /// <summary>The PC's network name, e.g. OFFICE-PC.</summary>
    public string Computer { get; set; } = "";
    /// <summary>Who paired it (DOMAIN\user on that PC), for display.</summary>
    public string WindowsUser { get; set; } = "";
    /// <summary>SHA-256 of the companion's access token (the token itself is only stored on the companion PC).</summary>
    public string TokenHash { get; set; } = "";
    public DateTime PairedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    /// <summary>The PC's IPv4 addresses from its last check-in, used when its name doesn't resolve.</summary>
    public List<string> Addresses { get; set; } = new();
    public string Version { get; set; } = "";
}

public sealed class CompanionFile
{
    public List<CompanionPc> Pcs { get; set; } = new();
}

public sealed class PairingCodeState
{
    public string CodeHash { get; set; } = "";
    public DateTime ExpiresUtc { get; set; }
    public string CreatedBy { get; set; } = "";
    public int FailedAttempts { get; set; }
}

public sealed class PairingException(string message) : Exception(message);

/// <summary>
/// Paired companion PCs (state\companions.json) and the one-time pairing code (state\companion-pairing.json).
/// Runtime state, not configuration: it isn't exported with the settings, and a token is only ever stored hashed here.
/// </summary>
public static class CompanionRegistry
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    private const int MaxCodeAttempts = 5;
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private static readonly object Gate = new();

    public static string FileFor(AppPaths paths) => Path.Combine(paths.StateDir, "companions.json");
    private static string PairingFile(AppPaths paths) => Path.Combine(paths.StateDir, "companion-pairing.json");

    public static List<CompanionPc> List(AppPaths paths)
    {
        lock (Gate) return Load(paths).Pcs;
    }

    public static CompanionPc? Find(AppPaths paths, string id) =>
        List(paths).FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Last known addresses of a companion PC (empty when unknown).</summary>
    public static List<string> AddressesFor(AppPaths paths, string companionId)
    {
        try { return Find(paths, companionId)?.Addresses ?? []; }
        catch (Exception ex)
        {
            EngineLog.Debug("Could not read companion addresses: " + ex.Message);
            return [];
        }
    }

    // ---- Pairing ------------------------------------------------------------------------------------

    /// <summary>Creates a new one-time code (replacing any earlier one). Shown as XXXX-XXXX.</summary>
    public static (string Code, DateTime ExpiresUtc) CreatePairingCode(AppPaths paths, string createdBy)
    {
        var chars = new char[8];
        for (var i = 0; i < chars.Length; i++) chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        var code = new string(chars);
        var state = new PairingCodeState { CodeHash = Hash(code), ExpiresUtc = DateTime.UtcNow + CodeLifetime, CreatedBy = createdBy };
        lock (Gate)
        {
            Directory.CreateDirectory(paths.StateDir);
            Json.WriteAtomic(PairingFile(paths), state);
        }
        EngineLog.Info($"Companion pairing code created by {createdBy} (valid until {Format.LocalTime(state.ExpiresUtc)})");
        return (code[..4] + "-" + code[4..], state.ExpiresUtc);
    }

    /// <summary>When the current pairing code expires (null when there is none).</summary>
    public static DateTime? PairingCodeExpiry(AppPaths paths)
    {
        lock (Gate)
        {
            var s = Json.TryRead<PairingCodeState>(PairingFile(paths));
            return s != null && s.ExpiresUtc > DateTime.UtcNow ? s.ExpiresUtc : null;
        }
    }

    public static void CancelPairingCode(AppPaths paths)
    {
        lock (Gate)
        {
            try { File.Delete(PairingFile(paths)); } catch { }
        }
    }

    /// <summary>
    /// Uses the pairing code: registers the PC (or renews it when the same PC pairs again, so its backups stay linked)
    /// and returns its new access token. The code works once.
    /// </summary>
    public static (CompanionPc Pc, string Token) Pair(AppPaths paths, string? code, string? computer, string? windowsUser, string? version)
    {
        var name = CleanComputerName(computer) ?? throw new PairingException("The companion did not say which PC it is on.");
        var normalized = new string((code ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        lock (Gate)
        {
            var state = Json.TryRead<PairingCodeState>(PairingFile(paths));
            if (state == null || state.ExpiresUtc <= DateTime.UtcNow)
                throw new PairingException("There is no valid pairing code. Create a new one on the backup server (Settings › Companion PCs) and try again.");
            if (normalized.Length != 8 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(normalized)), Encoding.ASCII.GetBytes(state.CodeHash)))
            {
                state.FailedAttempts++;
                if (state.FailedAttempts >= MaxCodeAttempts)
                {
                    File.Delete(PairingFile(paths));
                    EngineLog.Warn($"Companion pairing code cancelled after {MaxCodeAttempts} wrong attempts (last from {name})");
                    throw new PairingException("That code is wrong, and it has now been cancelled after too many attempts. Create a new one on the backup server.");
                }
                Json.WriteAtomic(PairingFile(paths), state);
                throw new PairingException("That pairing code is wrong. Check it on the backup server (codes look like ABCD-2345).");
            }
            File.Delete(PairingFile(paths));

            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var file = Load(paths);
            var pc = file.Pcs.FirstOrDefault(p => string.Equals(p.Computer, name, StringComparison.OrdinalIgnoreCase));
            var renewed = pc != null;
            if (pc == null)
            {
                pc = new CompanionPc { Id = NewId(file) };
                file.Pcs.Add(pc);
            }
            pc.Computer = name;
            pc.WindowsUser = Trim(windowsUser, 120);
            pc.Version = Trim(version, 40);
            pc.TokenHash = Hash(token);
            pc.PairedUtc = DateTime.UtcNow;
            pc.LastSeenUtc = DateTime.UtcNow;
            Save(paths, file);
            EngineLog.Info($"Companion PC {name} {(renewed ? "paired again" : "paired")} ({pc.WindowsUser}, version {pc.Version})");
            return (pc, token);
        }
    }

    /// <summary>The companion PC this token belongs to, or null.</summary>
    public static CompanionPc? Authenticate(AppPaths paths, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) return null;
        var hash = Encoding.ASCII.GetBytes(Hash(token.Trim()));
        CompanionPc? match = null;
        foreach (var pc in List(paths))
            if (CryptographicOperations.FixedTimeEquals(hash, Encoding.ASCII.GetBytes(pc.TokenHash))) match = pc;
        return match;
    }

    /// <summary>Records a check-in. Returns the updated record.</summary>
    public static CompanionPc Touch(AppPaths paths, string id, IEnumerable<string>? addresses, string? version)
    {
        lock (Gate)
        {
            var file = Load(paths);
            var pc = file.Pcs.FirstOrDefault(p => p.Id == id) ?? throw new KeyNotFoundException("This PC is no longer paired.");
            var newAddresses = (addresses ?? []).Select(a => a.Trim())
                .Where(a => System.Net.IPAddress.TryParse(a, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Distinct().Take(8).ToList();
            var changed = !newAddresses.SequenceEqual(pc.Addresses) || pc.Version != Trim(version, 40) ||
                          pc.LastSeenUtc == null || DateTime.UtcNow - pc.LastSeenUtc.Value > TimeSpan.FromMinutes(2);
            if (newAddresses.Count > 0) pc.Addresses = newAddresses;
            if (!string.IsNullOrWhiteSpace(version)) pc.Version = Trim(version, 40);
            pc.LastSeenUtc = DateTime.UtcNow;
            if (changed) Save(paths, file);
            return pc;
        }
    }

    public static bool Remove(AppPaths paths, string id)
    {
        lock (Gate)
        {
            var file = Load(paths);
            var removed = file.Pcs.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) Save(paths, file);
            return removed;
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------------

    /// <summary>A NetBIOS/DNS-style computer name, or null when the text isn't one.</summary>
    public static string? CleanComputerName(string? name)
    {
        var n = (name ?? "").Trim().ToUpperInvariant();
        if (n.Length is 0 or > 63) return null;
        return n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? n : null;
    }

    private static string Trim(string? s, int max) => (s ?? "").Trim() is var t && t.Length > max ? t[..max] : (s ?? "").Trim();

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string NewId(CompanionFile file)
    {
        while (true)
        {
            var id = "pc" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
            if (file.Pcs.All(p => p.Id != id)) return id;
        }
    }

    private static CompanionFile Load(AppPaths paths) => Json.TryRead<CompanionFile>(FileFor(paths)) ?? new CompanionFile();

    private static void Save(AppPaths paths, CompanionFile file)
    {
        Directory.CreateDirectory(paths.StateDir);
        Json.WriteAtomic(FileFor(paths), file);
    }
}
