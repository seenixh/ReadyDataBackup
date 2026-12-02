using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

/// <summary>
/// Remote troubleshooting: the program's own diagnostic log (every process writes to it), log downloads and a
/// one-click support bundle. Secrets (password hashes, SMTP password, certificates, sign-in sessions) are never included.
/// </summary>
internal static partial class Diagnostics
{
    [GeneratedRegex(@"^[A-Za-z0-9_\-.]{1,80}\.log$")]
    private static partial Regex LogNameRegex();

    public static void Map(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/diag", () => Results.Ok(Info(ctx)));

        api.MapGet("/diag/log", (string? file, string? level, string? q, int? max) =>
        {
            var path = ResolveLog(ctx, file);
            if (path == null) return Api.Err(404, "No log file yet.");
            var entries = EngineLog.ReadTail(path, Math.Clamp(max ?? 500, 10, 5000), level, q);
            return Results.Ok(new { file = Path.GetFileName(path), size = new FileInfo(path).Length, entries });
        });

        api.MapGet("/diag/logs/{name}", (string name) =>
        {
            var path = ResolveLog(ctx, name) ?? throw new KeyNotFoundException("No such log file.");
            return Api.Download(path, $"{Environment.MachineName}-{Path.GetFileName(path)}");
        });

        api.MapPost("/diag/debug", (EnabledRequest req, HttpContext h) =>
        {
            ctx.UpdateConfig(c => c.General.DebugLogging = req.Enabled);
            EngineLog.DebugEnabled = req.Enabled;
            EngineLog.Info($"Debug logging turned {(req.Enabled ? "on" : "off")} by {Api.Actor(h)}");
            return Results.Ok(new { debugLogging = req.Enabled });
        });

        api.MapGet("/diag/bundle", async (HttpContext h, CancellationToken ct) =>
        {
            EngineLog.Info($"Diagnostic bundle requested by {Api.Actor(h)}");
            var tmp = Path.Combine(Path.GetTempPath(), $"rdb-diag-{Guid.NewGuid():N}.zip");
            await WriteBundleAsync(ctx, tmp, ct);
            var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.DeleteOnClose);
            return Results.Stream(fs, "application/zip", $"ReadyDataBackup-diagnostics-{Environment.MachineName}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        });
    }

    /// <summary>Full path of a log file in the logs folder (newest when <paramref name="name"/> is empty), or null.</summary>
    private static string? ResolveLog(ServerContext ctx, string? name)
    {
        var dir = ctx.Paths.LogsDir;
        if (!Directory.Exists(dir)) return null;
        if (string.IsNullOrWhiteSpace(name))
            return new DirectoryInfo(dir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        if (!LogNameRegex().IsMatch(name)) throw new ArgumentException("Invalid log file name.");
        var path = Path.Combine(dir, name);
        return File.Exists(path) ? path : null;
    }

    public static object Info(ServerContext ctx)
    {
        var cfg = ctx.GetConfig();
        using var proc = Process.GetCurrentProcess();
        var logs = Directory.Exists(ctx.Paths.LogsDir)
            ? new DirectoryInfo(ctx.Paths.LogsDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new { name = f.Name, size = f.Length, modifiedUtc = f.LastWriteTimeUtc }).ToList<object>()
            : [];
        return new
        {
            version = ctx.Version,
            machine = Environment.MachineName,
            os = RuntimeInformation.OSDescription,
            runtime = RuntimeInformation.FrameworkDescription,
            account = Elevation.CurrentUser,
            elevated = Elevation.IsElevated,
            processId = Environment.ProcessId,
            serviceStartedUtc = ctx.StartedUtc,
            memoryMB = Math.Round(proc.WorkingSet64 / 1048576.0, 1),
            exePath = ctx.ExePath,
            dataFolder = ctx.Paths.Root,
            timeZone = TimeZoneInfo.Local.DisplayName,
            systemUptimeHours = Math.Round(Environment.TickCount64 / 3600000.0, 1),
            debugLogging = cfg.General.DebugLogging,
            configChangedUtc = ctx.ConfigStore.LastWriteUtc,
            jobs = cfg.Jobs.Count,
            web = ctx.Status,
            sessions = ctx.Sessions.List().Count,
            logFiles = logs,
        };
    }

    // ---- Support bundle ------------------------------------------------------------------------------

    public static async Task WriteBundleAsync(ServerContext ctx, string zipPath, CancellationToken ct)
    {
        var p = ctx.Paths;
        await using var file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            void AddText(string name, string text)
            {
                var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(text);
            }
            void AddFileTail(string name, string path, long maxBytes)
            {
                try
                {
                    if (File.Exists(path)) AddText(name, EngineLog.ReadTailText(path, maxBytes));
                }
                catch (Exception ex) { AddText(name + ".error.txt", ex.Message); }
            }
            void Try(string name, Func<string> make)
            {
                try { AddText(name, make()); }
                catch (Exception ex) { AddText(name + ".error.txt", ex.ToString()); }
            }

            Try("README.txt", () =>
                "Ready Data Backup diagnostic bundle\r\n" +
                $"Created {DateTime.Now:yyyy-MM-dd HH:mm:ss} on {Environment.MachineName}\r\n\r\n" +
                "summary.json      program, service and machine information\r\n" +
                "config.json       configuration with secrets removed\r\n" +
                "logs\\            diagnostic logs of all Ready Data Backup processes (most recent 3 months, last 20 MB each)\r\n" +
                "runs\\            the 40 most recent backup run records\r\n" +
                "run-logs\\        robocopy logs of the 5 most recent runs (tail)\r\n" +
                "state\\, status\\  job state, pause, alerts and live status files\r\n" +
                "events.jsonl      recent notifications\r\n" +
                "drives.json, monitor.json, tasks.json, environment.txt\r\n\r\n" +
                "Not included: passwords, password hashes, certificates, sign-in sessions, your files.\r\n");

            Try("summary.json", () => Json.Serialize(Info(ctx)));
            Try("config.json", () => RedactedConfig(p));

            if (Directory.Exists(p.LogsDir))
                foreach (var f in new DirectoryInfo(p.LogsDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(3))
                    AddFileTail("logs/" + f.Name, f.FullName, 20L * 1024 * 1024);

            foreach (var dir in new[] { p.StateDir, p.StatusDir })
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.json"))
                        AddFileTail($"{Path.GetFileName(dir)}/{Path.GetFileName(f)}", f, 4L * 1024 * 1024);

            AddFileTail("events.jsonl", p.EventsFile, 2L * 1024 * 1024);

            var runs = ctx.History.LoadRecentRuns(40);
            foreach (var r in runs) Try($"runs/{r.RunId}.json", () => Json.Serialize(r));
            foreach (var r in runs.Take(5))
            {
                foreach (var (kind, path) in new[] { ("scan", r.ScanLogFile), ("copy", r.CopyLogFile) })
                    if (path != null) AddFileTail($"run-logs/{r.RunId}-{kind}.log", path, 2L * 1024 * 1024);
            }

            try
            {
                var drives = await ctx.GetDrivesAsync(refresh: false, ct);
                AddText("drives.json", Json.Serialize(Api.DisksDto(drives)));
                var mon = await ctx.GetMonitorAsync(refresh: false, ct);
                AddText("monitor.json", Json.Serialize(new { mon.CheckedUtc, mon.Findings }));
            }
            catch (Exception ex) { AddText("drives.error.txt", ex.ToString()); }

            Try("tasks.json", () => Json.Serialize(new
            {
                tasks = TaskSchedulerService.ListOurTasks(),
                oldRobocopyTasks = TaskSchedulerService.FindLegacyRobocopyTasks(),
            }));
            Try("environment.txt", () => EnvironmentText(ctx));
        }
    }

    private static string RedactedConfig(AppPaths p)
    {
        if (!File.Exists(p.ConfigFile)) return "{}";
        var node = JsonNode.Parse(File.ReadAllText(p.ConfigFile), documentOptions: new System.Text.Json.JsonDocumentOptions
        {
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        static void Redact(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    var lower = key.ToLowerInvariant();
                    if (lower.Contains("password") || lower.Contains("secret") || lower.Contains("token"))
                        o[key] = o[key] == null ? null : "(removed)";
                    else if (lower == "url" && o[key]?.GetValue<string>() is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var u))
                        o[key] = $"{u.Scheme}://{u.Host}/(rest removed)";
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

    private static string EnvironmentText(ServerContext ctx)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Machine: {Environment.MachineName}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Program: {ctx.ExePath} (version {ctx.Version})");
        sb.AppendLine($"Account: {Elevation.CurrentUser} (elevated: {Elevation.IsElevated})");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz} ({TimeZoneInfo.Local.Id})");
        sb.AppendLine($"System uptime: {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm}");
        sb.AppendLine($"Paused: {JobControl.ReadPause(ctx.Paths)?.Describe() ?? "no"}");
        sb.AppendLine();
        sb.AppendLine("Drives:");
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                sb.AppendLine(d.IsReady
                    ? $"  {d.Name,-4} {d.DriveType,-10} {d.DriveFormat,-6} {d.VolumeLabel,-20} {Format.Bytes(d.AvailableFreeSpace)} free of {Format.Bytes(d.TotalSize)}"
                    : $"  {d.Name,-4} {d.DriveType,-10} (not ready)");
            }
            catch (Exception ex) { sb.AppendLine($"  {d.Name} error: {ex.Message}"); }
        }
        return sb.ToString();
    }
}
