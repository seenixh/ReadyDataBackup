using System.Text;
using System.Text.RegularExpressions;

namespace ReadyDataBackup.Core.Util;

/// <summary>
/// Append-only diagnostic log shared by every Ready Data Backup process (desktop app, background service,
/// backup runs, health monitor). One file per month in the logs folder; each line names the process and its role:
///   2026-12-02 10:53:00.123 [  4312 service] INFO  Web dashboard listening on https://*:8740
/// Personal details are masked as each line is written (<see cref="PrivacyMask"/>), and each process starts with a
/// line naming the version and Windows.
/// </summary>
public static partial class EngineLog
{
    private static string? _dir;
    private static string _role = "app";
    private static string? _root;
    private static long _nextLearn;
    [ThreadStatic] private static bool _learning;
    private static readonly object Gate = new();

    /// <summary>Verbose logging (robocopy command lines, web requests, scheduler calls). Turned on and off on the Diagnostics page.</summary>
    public static bool DebugEnabled { get; set; }

    public static void Init(string logsDir, string role, bool logStart = true)
    {
        _dir = logsDir;
        _role = role;
        try { Directory.CreateDirectory(logsDir); } catch { /* ignore */ }
        try { _root = Path.GetDirectoryName(Path.GetFullPath(logsDir)); } catch { _root = null; }
        LearnNames();
        if (logStart) Info("Started: " + SystemInfo.Describe("Ready Data Backup"));
    }

    /// <summary>Reads the names of paired PCs and accounts again, so new ones are masked too (every few minutes on its own).</summary>
    public static void LearnNames()
    {
        if (_root == null || _learning) return;
        _learning = true;
        try
        {
            Interlocked.Exchange(ref _nextLearn, Environment.TickCount64 + 5 * 60_000);
            LogNames.Learn(_root);
        }
        catch { /* never fails logging */ }
        finally { _learning = false; }
    }

    public static string? LogsDirectory => _dir;
    public static string Role => _role;
    public static string? CurrentFile => _dir == null ? null : Path.Combine(_dir, $"engine-{DateTime.Now:yyyy-MM}.log");

    public static void Debug(string message)
    {
        if (DebugEnabled) Write("DEBUG", message);
    }

    public static void Info(string message) => Write("INFO ", message);
    public static void Warn(string message) => Write("WARN ", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var file = CurrentFile;
        if (file == null) return;
        if (Environment.TickCount64 >= Interlocked.Read(ref _nextLearn)) LearnNames();
        string masked;
        try { masked = PrivacyMask.Mask(message); }
        catch { masked = "(a message that could not be checked for personal details was left out)"; }
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId,6} {_role}] {level} {masked}{Environment.NewLine}";
        lock (Gate)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    fs.Write(Encoding.UTF8.GetBytes(line));
                    return;
                }
                catch (IOException) { Thread.Sleep(20); }
                catch (UnauthorizedAccessException) { return; }
            }
        }
    }

    // ---- Reading (log viewer) ---------------------------------------------------------------------

    public sealed record LogEntry(DateTime? Time, int? ProcessId, string Role, string Level, string Message);

    /// <summary>Last <paramref name="maxEntries"/> entries of a log file; continuation lines (stack traces) stay with their entry.</summary>
    public static List<LogEntry> ReadTail(string file, int maxEntries = 500, string? minLevel = null, string? contains = null)
    {
        var text = ReadTailText(file, 4 * 1024 * 1024);
        var entries = new List<LogEntry>();
        LogEntry? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = LineRegex().Match(line);
            if (m.Success)
            {
                if (current != null) entries.Add(current);
                current = new LogEntry(
                    DateTime.TryParse(m.Groups["t"].Value, out var t) ? t : null,
                    int.TryParse(m.Groups["pid"].Value, out var pid) ? pid : null,
                    m.Groups["role"].Success ? m.Groups["role"].Value : "",
                    m.Groups["lvl"].Value,
                    m.Groups["msg"].Value);
            }
            else if (current != null && line.Length > 0)
            {
                current = current with { Message = current.Message + "\n" + line };
            }
        }
        if (current != null) entries.Add(current);

        var min = LevelRank(minLevel);
        IEnumerable<LogEntry> q = entries;
        if (min > 0) q = q.Where(e => LevelRank(e.Level) >= min);
        if (!string.IsNullOrWhiteSpace(contains)) q = q.Where(e => e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase) || e.Role.Contains(contains, StringComparison.OrdinalIgnoreCase));
        return q.TakeLast(maxEntries).ToList();
    }

    public static int LevelRank(string? level) => level?.Trim().ToUpperInvariant() switch
    {
        "DEBUG" => 1,
        "INFO" => 2,
        "WARN" => 3,
        "ERROR" => 4,
        _ => 0,
    };

    /// <summary>
    /// Reads at most the last <paramref name="maxBytes"/> of a text file that other processes may be appending to.
    /// Handles UTF-8 and UTF-16 (robocopy's /UNILOG) even when the read starts mid-file, past the byte-order mark.
    /// </summary>
    public static string ReadTailText(string file, long maxBytes)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bom = new byte[3];
        var got = fs.Read(bom, 0, 3);
        var utf16 = got >= 2 && bom[0] == 0xFF && bom[1] == 0xFE;
        var utf8Bom = got == 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF;
        var truncated = fs.Length > maxBytes;
        long start = utf16 ? 2 : utf8Bom ? 3 : 0;
        if (truncated)
        {
            start = fs.Length - maxBytes;
            if (utf16 && start % 2 == 1) start++;
        }
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, utf16 ? Encoding.Unicode : Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var text = reader.ReadToEnd();
        if (truncated)
        {
            var nl = text.IndexOf('\n');
            if (nl >= 0) text = text[(nl + 1)..];
        }
        return text;
    }

    // Older lines have no role: "[  1234] INFO  ..."
    [GeneratedRegex(@"^(?<t>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}) \[\s*(?<pid>\d+)(?: (?<role>[\w-]+))?\] (?<lvl>DEBUG|INFO|WARN|ERROR) {0,2}(?<msg>.*)$")]
    private static partial Regex LineRegex();
}
