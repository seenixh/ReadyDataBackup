using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Storage;

public sealed class LogBundleOptions
{
    public required AppPaths Paths { get; init; }
    public required HistoryStore History { get; init; }

    /// <summary>"the desktop app" or "the web dashboard".</summary>
    public required string SavedFrom { get; init; }

    /// <summary>More files for the bundle (drives, health monitor, web status); masked like the rest.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<(string Name, string Text)>>>? Extra { get; init; }
}

/// <summary>
/// "Save logs": the logs and what is needed to understand them in one zip file, from the desktop app and the web dashboard.
/// Personal details are masked (<see cref="PrivacyMask"/>), file names from backup runs are left out, and there are no
/// passwords, password hashes, tokens, certificates or sign-in sessions.
/// </summary>
public static partial class LogBundle
{
    public const string Program = "Ready Data Backup";

    public static string SuggestedFileName => $"ReadyDataBackup-logs-{DateTime.Now:yyyy-MM-dd-HHmm}.zip";

    public static async Task WriteAsync(LogBundleOptions o, string zipPath, CancellationToken ct = default)
    {
        var p = o.Paths;
        EngineLog.LearnNames();
        LogNames.Learn(p.Root);
        var tmp = zipPath + ".tmp";
        await using (var file = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            void AddText(string name, string text)
            {
                var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(PrivacyMask.Mask(text));
            }
            void Try(string name, Func<string> make)
            {
                try { AddText(name, make()); }
                catch (Exception ex) { AddText(name + ".error.txt", ex.Message); }
            }

            var config = Json.TryRead<AppConfig>(p.ConfigFile);
            Try("report.txt", () => Report(o, config));
            Try("config.json", () => File.Exists(p.ConfigFile) ? RedactJson(File.ReadAllText(p.ConfigFile)) : "{}");

            if (Directory.Exists(p.LogsDir))
                foreach (var f in new DirectoryInfo(p.LogsDir).GetFiles("engine-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(3))
                    Try("logs/" + f.Name, () => EngineLog.ReadTailText(f.FullName, 20L * 1024 * 1024));

            foreach (var dir in new[] { p.StateDir, p.StatusDir })
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.json"))
                        Try($"{Path.GetFileName(dir)}/{Path.GetFileName(f)}", () => RedactJson(EngineLog.ReadTailText(f, 4L * 1024 * 1024)));

            if (File.Exists(p.EventsFile)) Try("events.jsonl", () => EngineLog.ReadTailText(p.EventsFile, 2L * 1024 * 1024));

            var runs = o.History.LoadRecentRuns(40);
            foreach (var r in runs) Try($"runs/{r.RunId}.json", () => Json.Serialize(WithoutFileNames(r)));
            foreach (var r in runs.Take(5))
                foreach (var (kind, path) in new[] { ("scan", r.ScanLogFile), ("copy", r.CopyLogFile) })
                    if (path != null && File.Exists(path))
                        Try($"run-logs/{r.RunId}-{kind}.log", () => RobocopySummary(EngineLog.ReadTailText(path, 20L * 1024 * 1024)));

            Try("tasks.json", () => Json.Serialize(new
            {
                tasks = TaskSchedulerService.ListOurTasks(),
                oldRobocopyTasks = TaskSchedulerService.FindLegacyRobocopyTasks(),
            }));
            Try("environment.txt", () => EnvironmentText(p));

            if (o.Extra != null)
            {
                try
                {
                    foreach (var (name, text) in await o.Extra(ct)) AddText(name, text);
                }
                catch (Exception ex) { AddText("extra.error.txt", ex.Message); }
            }
        }
        File.Move(tmp, zipPath, overwrite: true);
        EngineLog.Info($"Logs saved from {o.SavedFrom} ({new FileInfo(zipPath).Length / 1024} KB)");
    }

    private static string Report(LogBundleOptions o, AppConfig? cfg)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Ready Data Backup logs");
        sb.AppendLine("======================");
        sb.AppendLine($"Saved:          {DateTime.Now:yyyy-MM-dd HH:mm} from {o.SavedFrom}");
        var commit = SystemInfo.ProgramCommit();
        sb.AppendLine($"Program:        {Program} {SystemInfo.ProgramVersion()}{(commit is { Length: >= 7 } c ? $" (commit {c[..7]})" : "")}");
        sb.AppendLine($"Windows:        {SystemInfo.Windows}");
        sb.AppendLine($".NET:           {Environment.Version}");
        sb.AppendLine($"Saved by:       {(SystemInfo.IsAdministrator ? "an administrator" : "a user without administrator rights")}");
        sb.AppendLine($"System running: {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm} (days.hours:minutes)");
        if (cfg != null)
        {
            sb.AppendLine($"Backup jobs:    {cfg.Jobs.Count} ({cfg.Jobs.Count(j => j.Enabled)} turned on)");
            sb.AppendLine($"Web access:     {(cfg.Remote.Enabled ? "on" : "off")}");
            sb.AppendLine($"Debug logging:  {(cfg.General.DebugLogging ? "on" : "off")}");
        }
        sb.AppendLine($"Paused:         {JobControl.ReadPause(o.Paths)?.Describe() ?? "no"}");
        sb.AppendLine();

        var problems = RecentProblems(o.Paths, 40);
        sb.AppendLine($"Recent problems ({(problems.Count == 0 ? "none in the logs" : "newest last")})");
        sb.AppendLine("---------------");
        foreach (var e in problems)
            sb.AppendLine($"{e.Time:yyyy-MM-dd HH:mm:ss} [{e.Role}] {e.Level.Trim()} {e.Message}");
        sb.AppendLine();

        sb.AppendLine("In this file");
        sb.AppendLine("------------");
        sb.AppendLine("report.txt        this summary");
        sb.AppendLine("logs\\             what every part of Ready Data Backup did (the 3 newest months)");
        sb.AppendLine("config.json       the backup jobs and settings, without passwords");
        sb.AppendLine("runs\\             the 40 newest backup runs");
        sb.AppendLine("run-logs\\         robocopy's summary and errors for the 5 newest runs");
        sb.AppendLine("state\\, status\\   job state, pause, alerts and live status");
        sb.AppendLine("events.jsonl      recent notifications");
        sb.AppendLine("tasks.json, environment.txt, and drives, health and web status where available");
        sb.AppendLine();
        sb.AppendLine("Personal details are masked: e-mail and IP addresses, user and account names and IDs, the names of this PC");
        sb.AppendLine("and the other PCs, disk serial numbers and home folders (C:\\Users\\<user>) are replaced by tags such as <user>");
        sb.AppendLine("or <pc-1a2b>.");
        sb.AppendLine("The same name always gets the same tag. The details of backup runs leave out the names of backed-up files.");
        sb.AppendLine("There are no passwords, password hashes, certificates, sign-in sessions or backed-up files in here.");
        return sb.ToString();
    }

    /// <summary>The newest warnings and errors in the diagnostic logs.</summary>
    public static List<EngineLog.LogEntry> RecentProblems(AppPaths paths, int max)
    {
        if (!Directory.Exists(paths.LogsDir)) return [];
        return new DirectoryInfo(paths.LogsDir).GetFiles("engine-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(2)
            .SelectMany(f =>
            {
                try { return EngineLog.ReadTail(f.FullName, max, "WARN"); }
                catch { return []; }
            })
            .OrderBy(e => e.Time ?? DateTime.MinValue)
            .TakeLast(max)
            .ToList();
    }

    /// <summary>JSON without passwords, hashes, tokens and the rest of web addresses (which may hold keys).</summary>
    public static string RedactJson(string text)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch { return "(not readable as JSON, left out)"; }

        static void Redact(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    var lower = key.ToLowerInvariant();
                    if (lower.Contains("password") || lower.Contains("secret") || lower.Contains("token") || lower.Contains("hash") ||
                        lower.Contains("topic") || lower == "key" || lower.EndsWith("key", StringComparison.Ordinal))
                        o[key] = o[key] == null ? null : "(removed)";
                    else if (lower.Contains("url") && o[key] is JsonValue v && v.TryGetValue<string>(out var url) &&
                             Uri.TryCreate(url, UriKind.Absolute, out var u))
                        o[key] = $"{u.Scheme}://{u.Host}{(u.IsDefaultPort ? "" : ":" + u.Port)}/(rest removed)";
                    else Redact(o[key]);
                }
            }
            else if (n is JsonArray a)
            {
                foreach (var item in a) Redact(item);
            }
        }
        Redact(node);
        return node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "{}";
    }

    /// <summary>A copy of a run without the names of backed-up files.</summary>
    public static RunRecord WithoutFileNames(RunRecord run)
    {
        var r = Json.Clone(run);
        foreach (var e in r.CopyErrors) e.Path = PrivacyMask.HideFileName(e.Path);
        if (r.Hold != null)
        {
            r.Hold.SampleDeletes = r.Hold.SampleDeletes.Count == 0 ? [] : [$"({r.Hold.SampleDeletes.Count} file names left out)"];
            r.Hold.SampleChanges = r.Hold.SampleChanges.Count == 0 ? [] : [$"({r.Hold.SampleChanges.Count} file names left out)"];
            r.Hold.ChangesFile = r.Hold.ChangesFile == null ? null : Path.GetFileName(r.Hold.ChangesFile);
        }
        r.ScanLogFile = r.ScanLogFile == null ? null : Path.GetFileName(r.ScanLogFile);
        r.CopyLogFile = r.CopyLogFile == null ? null : Path.GetFileName(r.CopyLogFile);
        r.ChangesFile = r.ChangesFile == null ? null : Path.GetFileName(r.ChangesFile);
        r.Errors = r.Errors.Select(HidePathsAtEnd).ToList();
        r.Warnings = r.Warnings.Select(HidePathsAtEnd).ToList();
        return r;
    }

    /// <summary>Robocopy's header, summary and error lines, with the files' names left out.</summary>
    public static string RobocopySummary(string log)
    {
        var sb = new StringBuilder();
        var lines = log.Replace("\r\n", "\n").Split('\n');
        var kept = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (RobocopyKeepRegex().IsMatch(line))
            {
                sb.AppendLine(line);
                kept++;
            }
            else if (line.Contains(" ERROR ", StringComparison.Ordinal))
            {
                sb.AppendLine(HidePathsAtEnd(line));
                // The next line is the error's text ("Access is denied.").
                if (i + 1 < lines.Length && !PathAtEndRegex().IsMatch(lines[i + 1])) sb.AppendLine(lines[++i].TrimEnd());
                kept++;
            }
        }
        return kept == 0 ? "(nothing but file names in this log)" : sb.ToString();
    }

    private static string HidePathsAtEnd(string line) =>
        PathAtEndRegex().Replace(line, m => PrivacyMask.HideFileName(m.Value));

    private static string EnvironmentText(AppPaths p)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Windows: {SystemInfo.Windows}");
        sb.AppendLine($".NET: {Environment.Version}");
        sb.AppendLine($"Program: {Program} {SystemInfo.ProgramVersion()}, in {AppContext.BaseDirectory}");
        sb.AppendLine($"Data folder: {p.Root}");
        sb.AppendLine($"Administrator: {(SystemInfo.IsAdministrator ? "yes" : "no")}");
        sb.AppendLine();
        sb.AppendLine("Drives:");
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                sb.AppendLine(d.IsReady
                    ? $"  {d.Name,-4} {d.DriveType,-10} {d.DriveFormat,-6} {Format.Bytes(d.AvailableFreeSpace)} free of {Format.Bytes(d.TotalSize)}"
                    : $"  {d.Name,-4} {d.DriveType,-10} (not ready)");
            }
            catch (Exception ex) { sb.AppendLine($"  {d.Name} error: {ex.Message}"); }
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^\s*(?:-{10,}|ROBOCOPY\s+::|Started :|Source :|Dest :|Files :|Options :|Total\s+Copied|Dirs :|Bytes :|Times :|Speed :|Ended :|Exclude|Error\b)", RegexOptions.IgnoreCase)]
    private static partial Regex RobocopyKeepRegex();

    [GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\)[^\r\n]*$")]
    private static partial Regex PathAtEndRegex();
}
