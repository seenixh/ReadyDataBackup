using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ReadyDataBackup.Core.Util;

/// <summary>
/// Keeps personal details out of logs and saved log files. Applied to every line as it is written, and again when
/// logs are saved for a report (lines written by older versions):
///   e-mail addresses → &lt;email-1a2b&gt;, IP addresses → &lt;ip-1a2b&gt; (not 127.x), home folders C:\Users\name → C:\Users\&lt;user&gt;,
///   Windows account IDs (S-1-5-21-…) → &lt;sid-1a2b&gt;, disk serial numbers → &lt;disk-1a2b&gt;,
///   this PC's name → &lt;this-pc&gt;, the signed-in user → &lt;user&gt;, other PCs and accounts the program knows → &lt;pc-1a2b&gt; / &lt;account-1a2b&gt;.
/// The tags come from a key only this PC has, so the same name always gets the same tag (a log still shows that two
/// lines are about the same PC) without the name being recoverable from the tag.
/// Shared with the companion (linked into its project), so it must only use the base library.
/// </summary>
public static partial class PrivacyMask
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    private static Regex? _namesRegex;
    private static readonly byte[] Key = MachineKey();

    /// <summary>Words that are names of things here, not of people: never masked as names.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "users", "admin", "administrator", "administrators", "guest", "owner", "system", "default", "public",
        "backup", "backups", "rdbbackup", "workgroup", "localhost", "local", "pc", "server", "windows", "home", "test",
        "none", "microsoft", "nt authority", "everyone", "service", "ip", "email", "account", "domain", "name", "this-pc",
    };

    static PrivacyMask()
    {
        AddName(Environment.UserName, "<user>");
        AddName(Environment.MachineName, "<this-pc>");
        var domain = Environment.UserDomainName;
        if (!string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) AddName(domain, "<domain>");
        try
        {
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            foreach (var value in new[] { "RegisteredOwner", "RegisteredOrganization" })
                if (nt?.GetValue(value) is string s) AddName(s, Tag("name", s));
        }
        catch { /* not readable: nothing to add */ }
    }

    /// <summary>Another PC's name (a paired PC, a network share's server).</summary>
    public static void AddComputer(string? name)
    {
        name = name?.Trim().TrimStart('\\');
        if (string.IsNullOrEmpty(name) || IPv4Regex().IsMatch(name)) return;
        AddName(name, Tag("pc", name));
        // A DNS name: its first part is the computer name too.
        var dot = name.IndexOf('.');
        if (dot > 0) AddName(name[..dot], Tag("pc", name[..dot]));
    }

    /// <summary>An account name, optionally as COMPUTER\account.</summary>
    public static void AddAccount(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Contains('@')) return;
        var slash = name.IndexOf('\\');
        if (slash > 0)
        {
            if (!name[..slash].Equals("NT AUTHORITY", StringComparison.OrdinalIgnoreCase)) AddComputer(name[..slash]);
            name = name[(slash + 1)..];
        }
        AddName(name, Tag("account", name));
    }

    /// <summary>A disk's serial number.</summary>
    public static void AddSerial(string? serial)
    {
        serial = serial?.Trim();
        if (serial is { Length: >= 6 }) AddName(serial, Tag("disk", serial));
    }

    /// <summary>A name masked as <paramref name="token"/> wherever it appears as a whole word.</summary>
    public static void AddName(string? name, string token)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length < 2 || Generic.Contains(name) || name.Contains('@')) return;
        lock (Gate)
        {
            if (Names.TryAdd(name, token)) _namesRegex = null;
        }
    }

    /// <summary>A short tag for a value: the same value always gets the same tag on this PC.</summary>
    public static string Tag(string kind, string? value)
    {
        var mac = HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes((value ?? "").Trim().ToUpperInvariant()));
        return $"<{kind}-{Convert.ToHexString(mac, 0, 2).ToLowerInvariant()}>";
    }

    /// <summary>The text with personal details replaced.</summary>
    public static string Mask(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        text = EmailRegex().Replace(text, m => Tag("email", m.Value));
        text = AccountIdRegex().Replace(text, m => Tag("sid", m.Value));
        text = HomeFolderRegex().Replace(text, m => m.Groups["pre"].Value + "<user>");
        text = IPv4Regex().Replace(text, m => KeepAddress(m.Value) ? m.Value : Tag("ip", m.Value));
        text = IPv6Regex().Replace(text, m => KeepAddress(m.Value) ? m.Value : Tag("ip", m.Value.Split('%')[0]));
        var names = NamesRegex();
        if (names != null) text = names.Replace(text, m => Lookup(m.Value));
        return text;
    }

    /// <summary>A file's path without its folders and name: E:\Photos\2024\Anna.jpg → E:\…\*.jpg.</summary>
    public static string HideFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        path = path.Trim().TrimEnd('\\', '/');
        string root;
        try { root = Path.GetPathRoot(path) ?? ""; }
        catch (ArgumentException) { root = ""; }
        if (root.Length >= path.Length) return Mask(path);
        var ext = Path.GetExtension(path);
        return Mask(root.TrimEnd('\\', '/') + @"\…" + (ext.Length is > 1 and <= 10 ? @"\*" + ext : ""));
    }

    private static bool KeepAddress(string ip) =>
        ip.StartsWith("127.", StringComparison.Ordinal) || ip is "0.0.0.0" or "::" or "::1" || ip.StartsWith("255.", StringComparison.Ordinal);

    private static string Lookup(string name)
    {
        lock (Gate) return Names.TryGetValue(name, out var t) ? t : name;
    }

    private static Regex? NamesRegex()
    {
        lock (Gate)
        {
            if (_namesRegex != null || Names.Count == 0) return _namesRegex;
            var alternatives = string.Join("|", Names.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape));
            _namesRegex = new Regex($"(?<![A-Za-z0-9])(?:{alternatives})(?![A-Za-z0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
            return _namesRegex;
        }
    }

    private static byte[] MachineKey()
    {
        try
        {
            using var crypto = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (crypto?.GetValue("MachineGuid") is string guid && guid.Length > 0)
                return SHA256.HashData(Encoding.UTF8.GetBytes("ReadyDataBackup.LogTags|" + guid));
        }
        catch { /* fall back below */ }
        return SHA256.HashData(Encoding.UTF8.GetBytes("ReadyDataBackup.LogTags|" + Environment.MachineName));
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    // The ID of one account, on this PC, in a domain or in Entra ID; not the built-in ones (S-1-5-18, S-1-5-32-544).
    [GeneratedRegex(@"\bS-1-(?:5-21|12-1)(?:-\d+){3,5}\b", RegexOptions.IgnoreCase)]
    private static partial Regex AccountIdRegex();

    // C:\Users\name, C:\\Users\\name (JSON), C:/Users/name; Public and Default are not someone's folder.
    [GeneratedRegex(@"(?<pre>\b[A-Za-z]:(?:\\{1,2}|/)(?:Users|Documents and Settings)(?:\\{1,2}|/))(?!(?:Public|Default|Default User|All Users)(?:[\\/""',;]|$))[^\\/:*?""<>|',;\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HomeFolderRegex();

    // Not a version number (version 1.2.3.4, v1.2.3.4, build 10.0.26100.1).
    [GeneratedRegex(@"(?<![\w.])(?<!\b(?:[Vv]ersion|[Vv]er|[Bb]uild|[Vv])\s?[:=]?\s?)(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\w.])")]
    private static partial Regex IPv4Regex();

    // At least two colons, a hex digit, and a letter or "::" (so 10:53:00 stays a time).
    [GeneratedRegex(@"(?<![\w:.%])(?=[0-9A-Fa-f:]*[0-9A-Fa-f])(?=[0-9A-Fa-f:]*(?:::|[A-Fa-f]))(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?:%[0-9A-Za-z]+)?(?![\w:])")]
    private static partial Regex IPv6Regex();
}

/// <summary>What a problem report needs to know about the program and Windows. Shared with the companion.</summary>
public static class SystemInfo
{
    /// <summary>For example "Windows 11 Pro 25H2 (build 26300.7171), 64-bit".</summary>
    public static string Windows { get; } = ReadWindows();

    public static string DotNet => ".NET " + Environment.Version;

    public static bool IsAdministrator
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    /// <summary>The program's version, without the commit hash: "1.3.0".</summary>
    public static string ProgramVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(SystemInfo).Assembly;
        var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? asm.GetName().Version?.ToString() ?? "?";
        var plus = v.IndexOf('+');
        return plus > 0 ? v[..plus] : v;
    }

    /// <summary>The commit the program was built from, when the build recorded it.</summary>
    public static string? ProgramCommit(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(SystemInfo).Assembly;
        var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var plus = v?.IndexOf('+') ?? -1;
        return plus > 0 ? v![(plus + 1)..] : null;
    }

    /// <summary>One line for the top of a log or report.</summary>
    public static string Describe(string program, Assembly? assembly = null) =>
        $"{program} {ProgramVersion(assembly)} on {Windows}, {DotNet}, " +
        (IsAdministrator ? "running as administrator" : "running without administrator rights");

    private static string ReadWindows()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "64-bit",
            Architecture.Arm64 => "ARM64",
            Architecture.X86 => "32-bit",
            var a => a.ToString(),
        };
        try
        {
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = nt?.GetValue("ProductName") as string ?? "Windows";
            var display = nt?.GetValue("DisplayVersion") as string;
            var build = Environment.OSVersion.Version.Build;
            var ubr = nt?.GetValue("UBR") is int u ? u : (int?)null;
            // Windows 11 still says "Windows 10" in ProductName.
            if (build >= 22000) product = product.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);
            return $"{product}{(string.IsNullOrEmpty(display) ? "" : " " + display)} (build {build}{(ubr is { } x ? "." + x : "")}), {arch}";
        }
        catch
        {
            return $"{RuntimeInformation.OSDescription}, {arch}";
        }
    }
}
