using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ReadyDataBackup.Core.Util;

/// <summary>An exclusive lock backed by an open file handle; released automatically if the process dies.</summary>
public sealed class FileLock : IDisposable
{
    private FileStream? _stream;

    private FileLock(FileStream stream) => _stream = stream;

    public static FileLock? TryAcquire(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            return new FileLock(fs);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static bool IsHeld(string path)
    {
        using var l = TryAcquire(path);
        return l == null;
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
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

    public static bool IsSystem
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.IsSystem;
        }
    }

    public static string CurrentUser
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.Name;
        }
    }
}

public static class PathUtil
{
    /// <summary>Normalizes "E:" to "E:\", removes quotes and trailing separators (except on roots).</summary>
    public static string NormalizeDir(string path)
    {
        var p = (path ?? "").Trim().Trim('"').Trim();
        if (p.Length == 0) return p;
        if (p.Length == 2 && p[1] == ':') p += "\\";
        p = p.Replace('/', '\\');
        try { p = Path.GetFullPath(p); } catch { /* leave as-is; validation will complain */ }
        if (p.Length > 3 && p.EndsWith('\\') && !IsUncRoot(p)) p = p.TrimEnd('\\');
        return p;
    }

    private static bool IsUncRoot(string p) =>
        p.StartsWith(@"\\", StringComparison.Ordinal) && p.TrimEnd('\\').Count(c => c == '\\') <= 3;

    public static string WithSlash(string dir) => dir.EndsWith('\\') ? dir : dir + "\\";

    public static bool SamePath(string a, string b) =>
        string.Equals(WithSlash(NormalizeDir(a)), WithSlash(NormalizeDir(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when one path is the other or nested inside it.</summary>
    public static bool Overlaps(string a, string b)
    {
        var x = WithSlash(NormalizeDir(a));
        var y = WithSlash(NormalizeDir(b));
        return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or somewhere inside it.</summary>
    public static bool IsWithin(string path, string folder) =>
        WithSlash(NormalizeDir(path)).StartsWith(WithSlash(NormalizeDir(folder)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Path of <paramref name="full"/> relative to <paramref name="root"/>, or null if it is not inside it.</summary>
    public static string? Relative(string root, string full)
    {
        var r = WithSlash(root);
        if (full.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return full[r.Length..];
        if (string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "";
        return null;
    }

    public static string DisplayRoot(string path)
    {
        try { return Path.GetPathRoot(path) ?? path; } catch { return path; }
    }

    public static (long free, long total)? GetDiskSpace(string path)
    {
        try
        {
            var p = WithSlash(path);
            if (GetDiskFreeSpaceEx(p, out var freeToCaller, out var total, out _))
                return ((long)freeToCaller, (long)total);
        }
        catch { /* ignore */ }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string lpDirectoryName, out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim();
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double v = bytes;
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes:N0} B" : v >= 100 ? $"{v:0} {units[u]}" : v >= 10 ? $"{v:0.0} {units[u]}" : $"{v:0.00} {units[u]}";
    }

    public static string Bytes(long? bytes) => bytes.HasValue ? Bytes(bytes.Value) : "—";

    public static string Count(long n) => n.ToString("N0");

    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalSeconds < 60) return $"{Math.Max(0, (int)t.TotalSeconds)}s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes}m {t.Seconds:00}s";
        if (t.TotalHours < 48) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
        return $"{(int)t.TotalDays}d {t.Hours}h";
    }

    public static string Relative(DateTime? utc, DateTime? nowUtc = null)
    {
        if (utc == null) return "never";
        var now = nowUtc ?? DateTime.UtcNow;
        var delta = now - utc.Value;
        var future = delta < TimeSpan.Zero;
        var a = future ? -delta : delta;
        string text;
        if (a.TotalSeconds < 45) return future ? "in a moment" : "just now";
        if (a.TotalMinutes < 60) text = Plural((int)Math.Round(a.TotalMinutes), "minute");
        else if (a.TotalHours < 36) text = Plural((int)Math.Round(a.TotalHours), "hour");
        else text = Plural((int)Math.Round(a.TotalDays), "day");
        return future ? $"in {text}" : $"{text} ago";
    }

    public static string LocalTime(DateTime? utc)
    {
        if (utc == null) return "—";
        var local = utc.Value.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today) return $"Today {local:t}";
        if (local.Date == today.AddDays(1)) return $"Tomorrow {local:t}";
        if (local.Date == today.AddDays(-1)) return $"Yesterday {local:t}";
        return local.ToString("ddd MMM d, h:mm tt");
    }

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
}
