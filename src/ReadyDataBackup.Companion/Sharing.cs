using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace ReadyDataBackup.Companion;

/// <summary>
/// The Windows side of sharing a folder for backup (administrator only):
/// a local account the backup server signs in with (hidden from the sign-in screen, can't sign in locally),
/// a hidden read-only share per item, NTFS read access for that account, and a firewall rule for the server.
/// </summary>
public static class Sharing
{
    public const string AccountName = "RDBBackup";
    public const string FirewallRuleName = "Ready Data Backup Companion (backup server)";
    private const string HiddenUsersKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList";

    public static string QualifiedAccount => $"{Environment.MachineName}\\{AccountName}";

    // ---- Account ----------------------------------------------------------------------------------

    /// <summary>Makes sure the backup account exists with a known password; returns the password.</summary>
    public static string EnsureAccount(bool newPassword = false)
    {
        var record = Json.Read<AccountRecord>(CompanionPaths.AccountFile);
        var password = newPassword ? null : Secret.Unprotect(record?.ProtectedPassword);
        var exists = AccountSid() != null;
        if (exists && password != null) return password;

        password = NewPassword();
        if (exists)
        {
            var info = new USER_INFO_1003 { usri1003_password = password };
            Check(NetUserSetInfo(null, AccountName, 1003, ref info, out _), "set the password of the backup account");
            Log.Write($"Backup account {AccountName}: new password set");
        }
        else
        {
            var info = new USER_INFO_1
            {
                usri1_name = AccountName,
                usri1_password = password,
                usri1_priv = USER_PRIV_USER,
                usri1_comment = "Used by Ready Data Backup to read the folders chosen for backup. Can't sign in to this PC.",
                usri1_flags = UF_SCRIPT | UF_DONT_EXPIRE_PASSWD | UF_PASSWD_CANT_CHANGE | UF_NORMAL_ACCOUNT,
            };
            Check(NetUserAdd(null, 1, ref info, out _), "create the backup account");
            Log.Write($"Backup account {AccountName} created");
        }
        Json.Write(CompanionPaths.AccountFile, new AccountRecord { UserName = QualifiedAccount, ProtectedPassword = Secret.Protect(password) });

        // Not on the sign-in screen, and not able to sign in locally or by Remote Desktop: it only reads shares.
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(HiddenUsersKey);
            key.SetValue(AccountName, 0, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Write("Could not hide the backup account from the sign-in screen: " + ex.Message); }
        try { Lsa.AddRights(AccountSid()!, "SeDenyInteractiveLogonRight", "SeDenyRemoteInteractiveLogonRight", "SeDenyBatchLogonRight", "SeDenyServiceLogonRight"); }
        catch (Exception ex) { Log.Write("Could not restrict the backup account's sign-in rights: " + ex.Message); }
        return password;
    }

    public static SecurityIdentifier? AccountSid()
    {
        try { return (SecurityIdentifier)new NTAccount(Environment.MachineName, AccountName).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException) { return null; }
    }

    public static void DeleteAccount()
    {
        var sid = AccountSid();
        if (sid != null)
        {
            try { Lsa.RemoveAllRights(sid); } catch (Exception ex) { Log.Write("Could not clear account rights: " + ex.Message); }
            var code = NetUserDel(null, AccountName);
            if (code != 0 && code != NERR_UserNotFound) Log.Write($"Could not delete the backup account: {code}");
            else Log.Write($"Backup account {AccountName} deleted");
        }
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(HiddenUsersKey, writable: true);
            key?.DeleteValue(AccountName, throwOnMissingValue: false);
        }
        catch { /* ignore */ }
        try { File.Delete(CompanionPaths.AccountFile); } catch { }
    }

    private static string NewPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", lower = "abcdefghijkmnopqrstuvwxyz", digits = "23456789", symbols = "!#%+-=?@_";
        const string all = upper + lower + digits + symbols;
        var chars = new List<char>
        {
            upper[RandomNumberGenerator.GetInt32(upper.Length)], lower[RandomNumberGenerator.GetInt32(lower.Length)],
            digits[RandomNumberGenerator.GetInt32(digits.Length)], symbols[RandomNumberGenerator.GetInt32(symbols.Length)],
        };
        while (chars.Count < 28) chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);
        return new string(chars.OrderBy(_ => RandomNumberGenerator.GetInt32(1000)).ToArray());
    }

    // ---- Shares -----------------------------------------------------------------------------------

    public static string NewShareName() => "RDB-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant() + "$";

    /// <summary>Creates (or re-creates) a hidden share for <paramref name="path"/> that only the backup account can read.</summary>
    public static void CreateShare(string shareName, string path, string description)
    {
        var sid = AccountSid() ?? throw new InvalidOperationException("The backup account is missing.");
        var existing = SharePath(shareName);
        if (existing != null)
        {
            if (string.Equals(existing.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            DeleteShare(shareName);
        }

        var acl = new RawAcl(GenericAcl.AclRevision, 1);
        acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, SHARE_READ, sid, false, null));
        var sd = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent | ControlFlags.SelfRelative, null, null, null, acl);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        var sdPtr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, sdPtr, bytes.Length);
            var info = new SHARE_INFO_502
            {
                shi502_netname = shareName,
                shi502_type = STYPE_DISKTREE,
                shi502_remark = description.Length > 200 ? description[..200] : description,
                shi502_max_uses = -1,
                shi502_path = path,
                shi502_security_descriptor = sdPtr,
            };
            var code = NetShareAdd(null, 502, ref info, out _);
            if (code == NERR_ServerNotStarted)
            {
                StartFileSharingService();
                code = NetShareAdd(null, 502, ref info, out _);
            }
            Check(code, $"share {path}");
        }
        finally { Marshal.FreeHGlobal(sdPtr); }
        Log.Write($"Shared {path} as {shareName}");
    }

    public static string? SharePath(string shareName)
    {
        var code = NetShareGetInfo(null, shareName, 2, out var buf);
        if (code != 0) return null;
        try { return Marshal.PtrToStructure<SHARE_INFO_2>(buf).shi2_path; }
        finally { NetApiBufferFree(buf); }
    }

    public static void DeleteShare(string shareName)
    {
        var code = NetShareDel(null, shareName, 0);
        if (code != 0 && code != NERR_NetNameNotFound) Log.Write($"Could not remove share {shareName}: {code}");
        else Log.Write($"Removed share {shareName}");
    }

    private static void StartFileSharingService()
    {
        Log.Write("Starting the Server (file sharing) service");
        Run("sc.exe", "config LanmanServer start= auto");
        Run("sc.exe", "start LanmanServer");
        for (var i = 0; i < 20 && NetShareGetInfo(null, "IPC$", 2, out var b) is var c && c != 0; i++) Thread.Sleep(500);
    }

    // ---- NTFS -------------------------------------------------------------------------------------

    /// <summary>
    /// Read access for the backup account: the whole folder, or (with <paramref name="files"/>) just those files plus
    /// listing the folder itself.
    /// </summary>
    public static List<string> GrantRead(string folder, IReadOnlyCollection<string> files)
    {
        var problems = new List<string>();
        var sid = AccountSid() ?? throw new InvalidOperationException("The backup account is missing.");
        try
        {
            var dir = new DirectoryInfo(folder);
            var sec = dir.GetAccessControl();
            if (files.Count == 0)
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            else
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes |
                    FileSystemRights.ReadExtendedAttributes | FileSystemRights.Traverse | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(sec);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            // FAT/exFAT drives have no permissions: the share permission alone limits access.
            problems.Add($"Could not set permissions on {folder}: {ex.Message}");
        }
        foreach (var name in files)
        {
            try
            {
                var file = new FileInfo(Path.Combine(folder, name));
                if (!file.Exists) { problems.Add($"{name} was not found in {folder}."); continue; }
                var sec = file.GetAccessControl();
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, AccessControlType.Allow));
                file.SetAccessControl(sec);
            }
            catch (Exception ex) { problems.Add($"Could not set permissions on {name}: {ex.Message}"); }
        }
        foreach (var p in problems) Log.Write(p);
        return problems;
    }

    /// <summary>Removes the backup account's own permissions from the folder (and from the listed files).</summary>
    public static void RevokeRead(string folder, IEnumerable<string> files)
    {
        var sid = AccountSid();
        if (sid == null) return;
        try
        {
            var dir = new DirectoryInfo(folder);
            if (dir.Exists)
            {
                var sec = dir.GetAccessControl();
                sec.PurgeAccessRules(sid);
                dir.SetAccessControl(sec);
            }
        }
        catch (Exception ex) { Log.Write($"Could not remove permissions from {folder}: {ex.Message}"); }
        foreach (var name in files)
        {
            try
            {
                var file = new FileInfo(Path.Combine(folder, name));
                if (!file.Exists) continue;
                var sec = file.GetAccessControl();
                sec.PurgeAccessRules(sid);
                file.SetAccessControl(sec);
            }
            catch (Exception ex) { Log.Write($"Could not remove permissions from {name}: {ex.Message}"); }
        }
    }

    // ---- Firewall ---------------------------------------------------------------------------------

    /// <summary>Lets the backup server (only) reach file sharing on this PC, on any network type.</summary>
    public static void EnsureFirewall(IEnumerable<string> serverAddresses)
    {
        var ips = serverAddresses.Where(a => System.Net.IPAddress.TryParse(a, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Distinct().ToList();
        var remote = ips.Count > 0 ? string.Join(",", ips) : "LocalSubnet";
        Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
        var (code, output) = Run("netsh.exe", $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=TCP localport=445 " +
                                              $"remoteip={remote} profile=any description=\"Lets the Ready Data Backup server read the folders shared for backup.\"");
        if (code != 0) throw new InvalidOperationException("Could not add the firewall rule: " + output.Trim());
        Log.Write($"Firewall rule set for {remote}");
    }

    public static void RemoveFirewall() => Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");

    // ---- Checks -----------------------------------------------------------------------------------

    /// <summary>Why a path can't be shared for backup (null when it can).</summary>
    public static string? CannotShare(string path)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return $"'{path}' is not a valid path."; }
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return $"{path} is on another computer. Only folders on this PC can be backed up from here.";
        var root = Path.GetPathRoot(full) ?? "";
        try
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType == DriveType.Network) return $"{path} is a network drive. Add it on the computer it belongs to.";
            if (drive.DriveType == DriveType.CDRom) return $"{path} is a CD/DVD drive.";
        }
        catch { /* not a drive letter */ }
        var system = Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
        if (string.Equals(full, system, StringComparison.OrdinalIgnoreCase))
            return $"The whole system drive ({system}) is too much: add the folders with your files instead (Documents, Pictures, ...).";
        foreach (var sf in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var p = Environment.GetFolderPath(sf).TrimEnd('\\');
            if (p.Length > 0 && string.Equals(full, p, StringComparison.OrdinalIgnoreCase)) return $"{full} is a Windows system folder. Add a specific folder inside it instead.";
        }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (full.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)) return $"{full} is inside the Windows folder.";
        var users = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))?.TrimEnd('\\');
        if (users != null && string.Equals(full, users, StringComparison.OrdinalIgnoreCase)) return "Add your own folders instead of every user's folder.";
        return null;
    }

    // ---- Helpers ----------------------------------------------------------------------------------

    public static (int Code, string Output) Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, output);
    }

    private static void Check(int code, string what)
    {
        if (code == 0) return;
        var message = code switch
        {
            NERR_UserExists => "the account already exists",
            NERR_PasswordTooShort => "Windows rejected the password (password policy)",
            NERR_DuplicateShare => "a share with that name already exists",
            NERR_ServerNotStarted => "the Server (file sharing) service is not running",
            >= 2100 and < 2999 => $"network management error {code}",
            _ => new Win32Exception(code).Message,
        };
        throw new InvalidOperationException($"Could not {what}: {message}.");
    }

    // ---- Win32 ------------------------------------------------------------------------------------

    private const int USER_PRIV_USER = 1;
    private const int UF_SCRIPT = 0x0001;
    private const int UF_PASSWD_CANT_CHANGE = 0x0040;
    private const int UF_NORMAL_ACCOUNT = 0x0200;
    private const int UF_DONT_EXPIRE_PASSWD = 0x10000;
    private const int STYPE_DISKTREE = 0;
    private const int SHARE_READ = 0x001200A9;
    private const int NERR_UserExists = 2224;
    private const int NERR_UserNotFound = 2221;
    private const int NERR_PasswordTooShort = 2245;
    private const int NERR_DuplicateShare = 2118;
    private const int NERR_NetNameNotFound = 2310;
    private const int NERR_ServerNotStarted = 2114;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string usri1_password;
        public int usri1_password_age;
        public int usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public int usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1003
    {
        public string usri1003_password;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_502
    {
        public string shi502_netname;
        public int shi502_type;
        public string? shi502_remark;
        public int shi502_permissions;
        public int shi502_max_uses;
        public int shi502_current_uses;
        public string shi502_path;
        public string? shi502_passwd;
        public int shi502_reserved;
        public IntPtr shi502_security_descriptor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_2
    {
        public string shi2_netname;
        public int shi2_type;
        public string? shi2_remark;
        public int shi2_permissions;
        public int shi2_max_uses;
        public int shi2_current_uses;
        public string shi2_path;
        public string? shi2_passwd;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? server, int level, ref USER_INFO_1 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string userName, int level, ref USER_INFO_1003 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserDel(string? server, string userName);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareAdd(string? server, int level, ref SHARE_INFO_502 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareDel(string? server, string netName, int reserved);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareGetInfo(string? server, string netName, int level, out IntPtr buf);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);

    /// <summary>Account rights (Local Security Policy › User Rights Assignment).</summary>
    private static class Lsa
    {
        private const int POLICY_ALL_ACCESS = 0x00F0FFF;

        [StructLayout(LayoutKind.Sequential)]
        private struct LSA_OBJECT_ATTRIBUTES
        {
            public int Length;
            public IntPtr RootDirectory;
            public IntPtr ObjectName;
            public int Attributes;
            public IntPtr SecurityDescriptor;
            public IntPtr SecurityQualityOfService;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct LSA_UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public string Buffer;
        }

        [DllImport("advapi32.dll")]
        private static extern uint LsaOpenPolicy(IntPtr systemName, ref LSA_OBJECT_ATTRIBUTES attributes, int access, out IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint LsaAddAccountRights(IntPtr handle, byte[] sid, LSA_UNICODE_STRING[] rights, int count);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint LsaRemoveAccountRights(IntPtr handle, byte[] sid, bool allRights, LSA_UNICODE_STRING[]? rights, int count);

        [DllImport("advapi32.dll")]
        private static extern uint LsaClose(IntPtr handle);

        [DllImport("advapi32.dll")]
        private static extern int LsaNtStatusToWinError(uint status);

        private static IntPtr Open()
        {
            var attributes = new LSA_OBJECT_ATTRIBUTES { Length = Marshal.SizeOf<LSA_OBJECT_ATTRIBUTES>() };
            var status = LsaOpenPolicy(IntPtr.Zero, ref attributes, POLICY_ALL_ACCESS, out var handle);
            if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
            return handle;
        }

        private static byte[] Bytes(SecurityIdentifier sid)
        {
            var b = new byte[sid.BinaryLength];
            sid.GetBinaryForm(b, 0);
            return b;
        }

        public static void AddRights(SecurityIdentifier sid, params string[] rights)
        {
            var handle = Open();
            try
            {
                var list = rights.Select(r => new LSA_UNICODE_STRING { Buffer = r, Length = (ushort)(r.Length * 2), MaximumLength = (ushort)(r.Length * 2 + 2) }).ToArray();
                var status = LsaAddAccountRights(handle, Bytes(sid), list, list.Length);
                if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
            }
            finally { LsaClose(handle); }
        }

        public static void RemoveAllRights(SecurityIdentifier sid)
        {
            var handle = Open();
            try { LsaRemoveAccountRights(handle, Bytes(sid), true, null, 0); }
            finally { LsaClose(handle); }
        }
    }
}
