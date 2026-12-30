using System.Globalization;

namespace ReadyDataBackup.Core.Util;

/// <summary>What the app's Diagnostics page needs to show the log (<see cref="EngineLog"/>) and follow it live.</summary>
public static class LogViewer
{
    /// <summary>One month's log. <paramref name="Name"/> is what it's called on the page: "December 2026".</summary>
    public sealed record LogFile(string Path, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>The log files, newest month first.</summary>
    public static List<LogFile> Files(string logsDir)
    {
        if (!Directory.Exists(logsDir)) return [];
        return Directory.GetFiles(logsDir, "engine-*.log").OrderDescending(StringComparer.OrdinalIgnoreCase)
            .Select(f => new LogFile(f, NameOf(f))).ToList();
    }

    private static string NameOf(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        return DateTime.TryParseExact(name["engine-".Length..], "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month)
            ? month.ToString("MMMM yyyy", CultureInfo.CurrentCulture)
            : name;
    }

    /// <summary>The newest entries. Personal details are masked again: lines written before 1.3.0 weren't.</summary>
    public static List<EngineLog.LogEntry> Read(string file, int max, string? minLevel, string? contains) =>
        EngineLog.ReadTail(file, max, minLevel, contains).Select(e => e with { Message = PrivacyMask.Mask(e.Message) }).ToList();

    /// <summary>
    /// The entries in <paramref name="now"/> that came after the last one shown, so a list being followed only grows at
    /// its end and keeps its place. Null when the last one shown isn't there any more: show <paramref name="now"/> instead.
    /// </summary>
    public static List<EngineLog.LogEntry>? NewSince(EngineLog.LogEntry? lastShown, List<EngineLog.LogEntry> now)
    {
        if (lastShown == null) return null;
        var i = now.LastIndexOf(lastShown);
        return i < 0 ? null : now.GetRange(i + 1, now.Count - i - 1);
    }
}
