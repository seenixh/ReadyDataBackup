using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReadyDataBackup.Companion;

/// <summary>
/// Where the companion keeps its files. Pairing is per PC (every user of the PC shares it):
/// %ProgramData%\ReadyDataBackupCompanion\client  — pairing and last status, readable by users of this PC;
/// %ProgramData%\ReadyDataBackupCompanion\private — the backup account's password and the share list, administrators only.
/// </summary>
public static class CompanionPaths
{
    public const string DataEnvVar = "READYDATABACKUPCOMPANION_DATA";

    public static string Root =>
        Environment.GetEnvironmentVariable(DataEnvVar) is { Length: > 0 } d ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReadyDataBackupCompanion");

    public static string ClientDir => Path.Combine(Root, "client");
    public static string PrivateDir => Path.Combine(Root, "private");
    public static string PairingFile => Path.Combine(ClientDir, "pairing.json");
    public static string StatusFile => Path.Combine(ClientDir, "status.json");
    public static string LogFile => Path.Combine(ClientDir, "companion.log");
    public static string OptionsFile => Path.Combine(ClientDir, "options.json");
    public static string AccountFile => Path.Combine(PrivateDir, "account.json");
    public static string SharesFile => Path.Combine(PrivateDir, "shares.json");

    /// <summary>Creates the administrators-only folder (elevated helper only).</summary>
    public static void EnsurePrivateDir()
    {
        var dir = new DirectoryInfo(PrivateDir);
        if (!dir.Exists) dir.Create();
        var sec = new DirectorySecurity();
        // Owned by Administrators, even if a user created the folder first (ProgramData lets users create folders).
        sec.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        sec.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        try { dir.SetAccessControl(sec); }
        catch (Exception ex) { Log.Write("Could not protect the private folder: " + ex.Message); }
    }
}

/// <summary>Options for this PC (the client folder: every user can change them).</summary>
public sealed class CompanionOptions
{
    /// <summary>Look for a newer companion on GitHub at start and once a day.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public static CompanionOptions Load() => Json.Read<CompanionOptions>(CompanionPaths.OptionsFile) ?? new CompanionOptions();
    public void Save() => Json.Write(CompanionPaths.OptionsFile, this);
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        }
        catch (Exception ex)
        {
            Log.Write($"Could not read {path}: {ex.Message}");
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>DPAPI, machine scope: readable on this PC only (by any of its users for the token, by admins for the account file).</summary>
public static class Secret
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ReadyDataBackupCompanion.v1");

    public static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine));

    public static string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.LocalMachine)); }
        catch (Exception ex)
        {
            Log.Write("Could not decrypt a stored secret: " + ex.Message);
            return null;
        }
    }
}

/// <summary>
/// The companion's log (client\companion.log, 1 MB, then companion.log.old). Personal details are masked as each line
/// is written (<see cref="ReadyDataBackup.Core.Util.PrivacyMask"/>); Save logs puts it in one file for a problem report.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static long _nextLearn;

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                if (Environment.TickCount64 >= _nextLearn)
                {
                    _nextLearn = Environment.TickCount64 + 5 * 60_000;
                    CompanionLogs.LearnNames();
                }
                Directory.CreateDirectory(CompanionPaths.ClientDir);
                var file = CompanionPaths.LogFile;
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 1024 * 1024) File.Move(file, file + ".old", overwrite: true);
                var text = ReadyDataBackup.Core.Util.PrivacyMask.Mask(message);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId} {(Elevation.IsElevated ? "admin" : "user")}] {text}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break anything */ }
    }
}

public static class Elevation
{
    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}

// ---- What is stored --------------------------------------------------------------------------------

/// <summary>The link to the backup server (client\pairing.json).</summary>
public sealed class Pairing
{
    public string ServerUrl { get; set; } = "";
    /// <summary>The server's own certificate authority (DER, base64), pinned when pairing. Null for plain HTTP.</summary>
    public string? CaCertificate { get; set; }
    public string ProtectedToken { get; set; } = "";
    public string CompanionId { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string Computer { get; set; } = "";
    public DateTime PairedUtc { get; set; }
    /// <summary>The server installation last seen. When it changes, the server moved to another PC.</summary>
    public string? ServerInstance { get; set; }
    /// <summary>The server moved to another PC: this PC's sharing must let the new PC in (one administrator step).</summary>
    public bool SharingNeedsUpdate { get; set; }

    public static Pairing? Load() => Json.Read<Pairing>(CompanionPaths.PairingFile);
    public void Save() => Json.Write(CompanionPaths.PairingFile, this);
    public static void Delete() { try { File.Delete(CompanionPaths.PairingFile); File.Delete(CompanionPaths.StatusFile); } catch { } }
}

/// <summary>The last status the server sent, shown while it can't be reached (client\status.json).</summary>
public sealed class CachedStatus
{
    public DateTime? LastContactUtc { get; set; }
    public ServerStatus? Status { get; set; }

    public static CachedStatus Load() => Json.Read<CachedStatus>(CompanionPaths.StatusFile) ?? new CachedStatus();
    public void Save() { try { Json.Write(CompanionPaths.StatusFile, this); } catch (Exception ex) { Log.Write("Could not save status: " + ex.Message); } }
}

/// <summary>The local account the server signs in with (private\account.json).</summary>
public sealed class AccountRecord
{
    public string UserName { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
}

/// <summary>A folder this PC shares for backup (private\shares.json), so it can be removed again.</summary>
public sealed class ShareRecord
{
    public string ShareName { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>Only these files in the folder; empty = the whole folder.</summary>
    public List<string> Files { get; set; } = new();
    public string? JobId { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}

public sealed class ShareList
{
    public List<ShareRecord> Shares { get; set; } = new();
    public List<string> FirewallAddresses { get; set; } = new();

    public static ShareList Load() => Json.Read<ShareList>(CompanionPaths.SharesFile) ?? new ShareList();
    public void Save() => Json.Write(CompanionPaths.SharesFile, this);
}

// ---- Server messages -------------------------------------------------------------------------------

public sealed class ItemStatus
{
    public string JobId { get; set; } = "";
    public string Name { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public string ShareName { get; set; } = "";
    public bool Enabled { get; set; }
    public string Health { get; set; } = "Neutral";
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

public sealed class ServerStatus
{
    public string CompanionId { get; set; } = "";
    public string Computer { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string ServerVersion { get; set; } = "";
    public List<string> ServerAddresses { get; set; } = new();
    /// <summary>Identifies the server installation; it changes when the server moves to another PC.</summary>
    public string? ServerInstance { get; set; }
    /// <summary>Sent by a server that moved to another PC: the new address.</summary>
    public string? MovedTo { get; set; }
    public string? NotReady { get; set; }
    public string? Paused { get; set; }
    public List<ItemStatus> Items { get; set; } = new();
}

public sealed class PairResponse
{
    public string CompanionId { get; set; } = "";
    public string Token { get; set; } = "";
    public ServerStatus Status { get; set; } = new();
}

public sealed class AddItemResponse
{
    public bool Created { get; set; }
    public ItemStatus Item { get; set; } = new();
}

/// <summary>Sent to the server when a folder is shared.</summary>
public sealed class ItemRequest
{
    public string Name { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public List<string> Files { get; set; } = new();
    public string ShareName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
}

// ---- Between the app and its elevated helper ---------------------------------------------------------

public sealed class AddSpec
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public List<string> Files { get; set; } = new();
}

public sealed class ApplyRequest
{
    /// <summary>add, remove, repair or cleanup.</summary>
    public string Action { get; set; } = "";
    public List<AddSpec> Adds { get; set; } = new();
    public string? JobId { get; set; }
    public string? ShareName { get; set; }
    /// <summary>Remove locally even when the server can't be told.</summary>
    public bool Force { get; set; }
    public List<string> ServerAddresses { get; set; } = new();
}

public sealed class ApplyResult
{
    public bool Ok { get; set; }
    public List<string> Errors { get; set; } = new();
    public List<string> Messages { get; set; } = new();
    public bool ServerUnreachable { get; set; }
}
