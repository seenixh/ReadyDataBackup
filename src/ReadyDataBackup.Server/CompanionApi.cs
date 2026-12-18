using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ReadyDataBackup.Core.Companions;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

public sealed record PairRequest(string? Code, string? Computer, string? WindowsUser, string? Version);
public sealed record HeartbeatRequest(List<string>? Addresses, string? Version);
public sealed record CompanionSettingsDto(string? DestinationRoot, string? DefaultTime, int StaleAfterHours);

/// <summary>
/// Companion PCs. Two audiences:
/// /api/companions/... — the signed-in administrator (settings, pairing code, list, remove);
/// /api/companion/...  — the companion app itself, with the bearer token it got when pairing.
/// </summary>
internal static class CompanionApi
{
    public const string CompanionPrefix = "/api/companion";
    public const string PairPath = "/api/companion/pair";
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(12);

    /// <summary>Middleware step for /api/companion/*: bearer-token check (pairing uses the one-time code instead).</summary>
    public static async Task<bool> AuthenticateAsync(HttpContext http, ServerContext ctx)
    {
        if (http.Request.Path.StartsWithSegments(PairPath)) return true;
        var header = http.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        var pc = CompanionRegistry.Authenticate(ctx.Paths, token);
        if (pc == null)
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await http.Response.WriteAsJsonAsync(new { error = "This PC is not paired with the backup server (or it was removed). Pair it again with a new code." });
            return false;
        }
        http.Items["companion"] = pc;
        return true;
    }

    private static CompanionPc Pc(HttpContext h) => (CompanionPc)h.Items["companion"]!;

    public static void Map(RouteGroupBuilder api, ServerContext ctx)
    {
        // ---- Administrator ----

        api.MapGet("/companions", () => Results.Ok(Overview(ctx)));

        api.MapPut("/companions/settings", (CompanionSettingsDto dto, HttpContext h) =>
        {
            var root = (dto.DestinationRoot ?? "").Trim();
            if (root.Length > 0) root = PathUtil.NormalizeDir(root);
            var cfg = ctx.GetConfig();
            var (error, _) = CompanionJobs.CheckDestinationRoot(cfg, root);
            if (error != null) return Api.Err(400, error);
            if (TaskSchedulerService.ParseTime(dto.DefaultTime ?? "") is not { } time) return Api.Err(400, "Enter the daily time as HH:mm, e.g. 12:30.");
            if (dto.StaleAfterHours is < 0 or > 24 * 60) return Api.Err(400, "Alert after must be between 0 (off) and 1440 hours.");
            ctx.UpdateConfig(c =>
            {
                c.Companions.DestinationRoot = root;
                c.Companions.DefaultTime = $"{time.Hours:00}:{time.Minutes:00}";
                c.Companions.StaleAfterHours = dto.StaleAfterHours;
            });
            EngineLog.Info($"Companion settings changed by {Api.Actor(h)}: folder {root}, time {time:hh\\:mm}, alert after {dto.StaleAfterHours} h");
            return Results.Ok(Overview(ctx));
        });

        api.MapPost("/companions/pairing-code", (HttpContext h) =>
        {
            if (CompanionJobs.NotReadyReason(ctx.GetConfig()) is { } reason) return Api.Err(400, reason);
            var (code, expires) = CompanionRegistry.CreatePairingCode(ctx.Paths, Api.Actor(h));
            return Results.Ok(new { code, expiresUtc = expires, server = ServerAddressHint(ctx) });
        });

        api.MapDelete("/companions/pairing-code", () =>
        {
            CompanionRegistry.CancelPairingCode(ctx.Paths);
            return Results.Ok(new { ok = true });
        });

        api.MapDelete("/companions/{id}", (string id, bool? deleteJobs, HttpContext h) =>
        {
            var pc = CompanionRegistry.Find(ctx.Paths, id) ?? throw new KeyNotFoundException("That PC is not paired.");
            var cfg = ctx.GetConfig();
            if (deleteJobs == true && CompanionJobs.JobsOf(cfg, id).FirstOrDefault(j => ctx.History.ReadActiveStatus(j.Id) != null) is { } running)
                return Api.Err(409, $"'{running.Name}' is running. Stop it first.");
            CompanionRegistry.Remove(ctx.Paths, id);
            var log = new List<string>();
            if (deleteJobs == true)
            {
                var removed = new List<BackupJob>();
                cfg = ctx.UpdateConfig(c => removed = CompanionJobs.RemoveJobs(c, id));
                log = ctx.SyncSchedules(cfg);
                ctx.InvalidateMonitor();
                EngineLog.Info($"Companion PC {pc.Computer} removed by {Api.Actor(h)} with {removed.Count} backup job(s) (backed-up files were kept)");
            }
            else EngineLog.Info($"Companion PC {pc.Computer} removed by {Api.Actor(h)}; its backup jobs were kept");
            return Results.Ok(new { ok = true, schedule = log });
        });

        // ---- Companion app ----

        api.MapPost("/companion/pair", (PairRequest req, HttpContext h) =>
        {
            var who = NetworkRules.Describe(h.Connection.RemoteIpAddress);
            if (ctx.Throttle.LockedFor("pair:" + who) is { } wait)
                return Api.Err(429, $"Too many wrong codes. Try again in {Math.Ceiling(wait.TotalMinutes)} minute(s).");
            try
            {
                var (pc, token) = CompanionRegistry.Pair(ctx.Paths, req.Code, req.Computer, req.WindowsUser, req.Version);
                ctx.Throttle.Succeeded("pair:" + who);
                if (h.Connection.RemoteIpAddress is { } ip && ip.MapToIPv4() is var v4 && v4.AddressFamily == AddressFamily.InterNetwork)
                    CompanionRegistry.Touch(ctx.Paths, pc.Id, [v4.ToString()], req.Version);
                return Results.Ok(new { companionId = pc.Id, token, status = Status(ctx, pc) });
            }
            catch (PairingException ex)
            {
                ctx.Throttle.Failed("pair:" + who);
                EngineLog.Warn($"Companion pairing from {who} ({req.Computer}) refused: {ex.Message}");
                return Api.Err(403, ex.Message);
            }
        });

        api.MapPost("/companion/heartbeat", (HeartbeatRequest req, HttpContext h) =>
        {
            var previousSeen = Pc(h).LastSeenUtc;
            var pc = CompanionRegistry.Touch(ctx.Paths, Pc(h).Id, req.Addresses, req.Version);
            var started = CompanionJobs.CatchUp(ctx.GetConfig(), ctx.Paths, pc.Id, ctx.ExePath, previousSeen);
            return Results.Ok(Status(ctx, pc, started.Select(j => j.Id).ToHashSet()));
        });

        api.MapPost("/companion/items", (CompanionItemRequest req, HttpContext h) =>
        {
            var pc = Pc(h);
            if (CompanionJobs.NotReadyReason(ctx.GetConfig()) is { } reason) return Api.Err(409, reason);
            var existing = CompanionJobs.JobsOf(ctx.GetConfig(), pc.Id)
                .FirstOrDefault(j => string.Equals(j.Network!.ShareName, req.ShareName, StringComparison.OrdinalIgnoreCase));
            if (existing != null && ctx.History.ReadActiveStatus(existing.Id) != null)
                return Api.Err(409, $"'{existing.Name}' is being backed up right now. Try again when it has finished.");

            BackupJob job = null!;
            var created = false;
            var cfg = ctx.UpdateConfig(c =>
            {
                (job, created) = CompanionJobs.Upsert(c, pc, req);
                var v = Core.Monitoring.JobValidator.Validate(job, c.Jobs);
                if (!v.IsValid) throw new ArgumentException(string.Join(" ", v.Errors));
                if (CompanionJobs.PrepareDestination(job) is { } marker) job.DestinationMarker = marker;
            });
            var log = ctx.SyncSchedules(cfg);
            ctx.InvalidateMonitor();
            EngineLog.Info($"Companion PC {pc.Computer} {(created ? "added" : "updated")} '{job.Name}' ({job.Network!.LocalPath}" +
                           (job.IncludeFiles.Count > 0 ? $", {job.IncludeFiles.Count} file(s)" : "") + $") → {job.DestinationPath}");
            var saved = ctx.GetConfig().FindJob(job.Id)!;
            return Results.Ok(new { created, item = CompanionJobs.Status(saved, ctx.History), schedule = log });
        });

        api.MapDelete("/companion/items/{jobId}", (string jobId, HttpContext h) =>
        {
            var pc = Pc(h);
            var job = OwnJob(ctx, pc, jobId);
            if (ctx.History.ReadActiveStatus(job.Id) != null) return Api.Err(409, $"'{job.Name}' is being backed up right now. Try again when it has finished.");
            var cfg = ctx.UpdateConfig(c => c.Jobs.RemoveAll(j => j.Id == job.Id));
            ctx.SyncSchedules(cfg);
            ctx.InvalidateMonitor();
            EngineLog.Info($"Companion PC {pc.Computer} removed '{job.Name}' (the files already backed up in {job.DestinationPath} were kept)");
            return Results.Ok(new { ok = true, keptIn = job.DestinationPath });
        });

        api.MapPost("/companion/items/{jobId}/run", (string jobId, HttpContext h) =>
        {
            var pc = Pc(h);
            var job = OwnJob(ctx, pc, jobId);
            if (!job.Enabled) return Api.Err(409, $"'{job.Name}' is turned off on the backup server.");
            JobControl.Start(ctx.Paths, job, RunTrigger.Manual, ctx.ExePath);
            EngineLog.Info($"Backup of '{job.Name}' started from companion PC {pc.Computer}");
            return Results.Ok(new { ok = true });
        });
    }

    private static BackupJob OwnJob(ServerContext ctx, CompanionPc pc, string jobId) =>
        CompanionJobs.JobsOf(ctx.GetConfig(), pc.Id).FirstOrDefault(j => string.Equals(j.Id, jobId, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException("That backup item is not on the server any more.");

    /// <summary>What a companion needs to know: its items, whether the server can take new ones, and the server's addresses (for its firewall rule).</summary>
    private static object Status(ServerContext ctx, CompanionPc pc, HashSet<string>? justStarted = null)
    {
        var cfg = ctx.GetConfig();
        var pause = JobControl.ReadPause(ctx.Paths);
        return new
        {
            companionId = pc.Id,
            computer = pc.Computer,
            serverName = Environment.MachineName,
            serverVersion = ctx.Version,
            serverAddresses = ServerAddresses(),
            // Changes when the server moves to another PC (it isn't part of a move file).
            serverInstance = PcMove.ServerInstance(ctx.Paths),
            // Set on the old PC after a move: the companion checks that the new PC is the same server, then switches.
            movedTo = PcMove.ReadMovedTo(ctx.Paths)?.Url,
            notReady = CompanionJobs.NotReadyReason(cfg),
            paused = pause == null ? null : $"Scheduled backups are paused on the server {pause.Describe()}.",
            items = CompanionJobs.JobsOf(cfg, pc.Id).Select(j =>
            {
                var s = CompanionJobs.Status(j, ctx.History);
                if (justStarted?.Contains(j.Id) == true && !s.Running) { s.Running = true; s.StatusText = "Starting"; }
                return s;
            }).ToList(),
        };
    }

    private static object Overview(ServerContext ctx)
    {
        var cfg = ctx.GetConfig();
        var (rootError, rootNote) = CompanionJobs.CheckDestinationRoot(cfg, cfg.Companions.DestinationRoot);
        return new
        {
            settings = cfg.Companions,
            suggestedRoot = CompanionJobs.SuggestDestinationRoot(cfg),
            rootError,
            rootNote,
            notReady = CompanionJobs.NotReadyReason(cfg),
            webEnabled = cfg.Remote.Enabled,
            pairingExpiresUtc = CompanionRegistry.PairingCodeExpiry(ctx.Paths),
            server = ServerAddressHint(ctx),
            pcs = CompanionRegistry.List(ctx.Paths).OrderBy(p => p.Computer).Select(p => new
            {
                p.Id,
                p.Computer,
                p.WindowsUser,
                p.PairedUtc,
                p.LastSeenUtc,
                p.Addresses,
                p.Version,
                online = p.LastSeenUtc is { } seen && DateTime.UtcNow - seen < OnlineWindow,
                items = CompanionJobs.JobsOf(cfg, p.Id).Select(j => CompanionJobs.Status(j, ctx.History)).ToList(),
            }).ToList(),
        };
    }

    /// <summary>The address to type into the companion: this server's name and web port.</summary>
    private static string ServerAddressHint(ServerContext ctx)
    {
        var r = ctx.GetConfig().Remote;
        return $"{(r.UseHttps ? "https" : "http")}://{Environment.MachineName.ToLowerInvariant()}:{r.Port}";
    }

    private static List<string> ServerAddresses() =>
        CertificateManager.LocalAddresses()
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a))
            .Select(a => a.ToString()).Distinct().ToList();
}
