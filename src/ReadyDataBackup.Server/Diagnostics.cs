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
/// Remote troubleshooting: the program's own diagnostic log (every process writes to it), log downloads and Save logs
/// (<see cref="LogBundle"/>, the same file the desktop app saves). Personal details are masked in all of them, and
/// secrets (password hashes, SMTP password, certificates, sign-in sessions) are never included.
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
            var entries = EngineLog.ReadTail(path, Math.Clamp(max ?? 500, 10, 5000), level, q)
                .Select(e => e with { Message = PrivacyMask.Mask(e.Message) }).ToList();
            return Results.Ok(new { file = Path.GetFileName(path), size = new FileInfo(path).Length, entries });
        });

        api.MapGet("/diag/logs/{name}", (string name) =>
        {
            var path = ResolveLog(ctx, name) ?? throw new KeyNotFoundException("No such log file.");
            // Lines written before 1.3.0 weren't masked yet.
            var text = PrivacyMask.Mask(EngineLog.ReadTailText(path, 64L * 1024 * 1024));
            return Results.File(new UTF8Encoding(false).GetBytes(text), "text/plain; charset=utf-8", Path.GetFileName(path));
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
            EngineLog.Info($"Save logs from the web dashboard by {Api.Actor(h)}");
            var tmp = Path.Combine(Path.GetTempPath(), $"rdb-logs-{Guid.NewGuid():N}.zip");
            await LogBundle.WriteAsync(BundleOptions(ctx), tmp, ct);
            var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.DeleteOnClose);
            return Results.Stream(fs, "application/zip", LogBundle.SuggestedFileName);
        });
    }

    private static LogBundleOptions BundleOptions(ServerContext ctx) => new()
    {
        Paths = ctx.Paths,
        History = ctx.History,
        SavedFrom = "the web dashboard",
        Extra = async ct =>
        {
            var files = new List<(string, string)>();
            var drives = await ctx.GetDrivesAsync(refresh: false, ct);
            files.Add(("drives.json", Json.Serialize(Api.DisksDto(drives))));
            var mon = await ctx.GetMonitorAsync(refresh: false, ct);
            files.Add(("monitor.json", Json.Serialize(new { mon.CheckedUtc, mon.Findings })));
            using var proc = Process.GetCurrentProcess();
            files.Add(("web.json", Json.Serialize(new
            {
                ctx.Status,
                serviceStartedUtc = ctx.StartedUtc,
                memoryMB = Math.Round(proc.WorkingSet64 / 1048576.0, 1),
                sessions = ctx.Sessions.List().Count,
            })));
            return files;
        },
    };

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
}
