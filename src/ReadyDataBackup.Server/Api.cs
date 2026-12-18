using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

public sealed record LoginRequest(string? Password);
public sealed record PasswordChangeRequest(string? Current, string? New);
public sealed record PauseRequest(double? Hours, string? Reason);
public sealed record EnabledRequest(bool Enabled);
public sealed record PathRequest(string? Path);
public sealed record KeyRequest(string? Key);
public sealed record MarkerRequest(string? Folder, bool Source, string? JobName);
public sealed record RestoreItemRequest(string Snapshot, string Path);
public sealed record RestoreRequest(List<RestoreItemRequest>? Items, string? Target, RestoreConflict Conflict = RestoreConflict.KeepBoth);

public sealed class RemoteSettingsDto
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 8740;
    public bool UseHttps { get; set; } = true;
    public bool AllowOutsideLocalNetwork { get; set; }
    public int SessionDays { get; set; } = 30;
}

public sealed class ImportDto
{
    public string? Text { get; set; }
    public bool DryRun { get; set; }
    public bool Jobs { get; set; } = true;
    public bool Settings { get; set; } = true;
}

public sealed class SettingsDto
{
    public GeneralSettings? General { get; set; }
    public MonitorSettings? Monitor { get; set; }
    public NotificationSettings? Notifications { get; set; }
    public RemoteSettingsDto? Remote { get; set; }
    /// <summary>Write-only: a new SMTP password. Empty keeps the stored one.</summary>
    public string? EmailPassword { get; set; }
    public bool ClearEmailPassword { get; set; }
    public bool HasEmailPassword { get; set; }
}

internal static partial class Api
{
    public static void Map(WebApplication app, ServerContext ctx, bool https)
    {
        var api = app.MapGroup("/api");
        MapAuth(api, ctx, https);
        MapOverview(api, ctx);
        MapJobs(api, ctx);
        MapRuns(api, ctx);
        MapRestore(api, ctx);
        MapSettings(api, ctx);
        MapSystem(api, ctx);
        Diagnostics.Map(api, ctx);
        CompanionApi.Map(api, ctx);
        api.MapFallback(() => Err(404, "Unknown API endpoint."));
    }

    internal static IResult Err(int code, string message) => Results.Json(new { error = message }, statusCode: code);

    internal static string Actor(HttpContext h) => $"web dashboard ({NetworkRules.Describe(h.Connection.RemoteIpAddress)})";

    internal static IResult Download(string file, string? name = null, string contentType = "text/plain; charset=utf-8")
    {
        var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Results.Stream(fs, contentType, name ?? Path.GetFileName(file));
    }

    // ---- Sign-in -------------------------------------------------------------------------------------

    private static void MapAuth(RouteGroupBuilder api, ServerContext ctx, bool https)
    {
        api.MapGet("/auth/session", (HttpContext h) => Results.Ok(new
        {
            authenticated = ctx.Sessions.Validate(h.Request.Cookies[SessionStore.CookieName]) != null,
            machine = Environment.MachineName,
            version = ctx.Version,
            https,
        }));

        api.MapPost("/auth/login", async (LoginRequest req, HttpContext h) =>
        {
            var ip = NetworkRules.Describe(h.Connection.RemoteIpAddress);
            if (ctx.Throttle.LockedFor(ip) is { } wait)
                return Err(429, $"Too many wrong passwords. Try again in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} minute(s).");
            var cfg = ctx.GetConfig();
            if (!PasswordHasher.Verify(req.Password ?? "", cfg.Remote.PasswordHash))
            {
                ctx.Throttle.Failed(ip);
                EngineLog.Warn($"Wrong web dashboard password from {ip}");
                await Task.Delay(600);
                return Err(401, "Wrong password.");
            }
            ctx.Throttle.Succeeded(ip);
            var days = Math.Clamp(cfg.Remote.SessionDays, 1, 365);
            var token = ctx.Sessions.Create(days, ip, h.Request.Headers.UserAgent.ToString());
            h.Response.Cookies.Append(SessionStore.CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = h.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                Expires = DateTimeOffset.UtcNow.AddDays(days),
                IsEssential = true,
            });
            EngineLog.Info($"Web dashboard sign-in from {ip}");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/auth/logout", (HttpContext h) =>
        {
            ctx.Sessions.Remove(h.Request.Cookies[SessionStore.CookieName]);
            h.Response.Cookies.Delete(SessionStore.CookieName, new CookieOptions { Path = "/", Secure = h.Request.IsHttps, SameSite = SameSiteMode.Strict, HttpOnly = true });
            return Results.Ok(new { ok = true });
        });
    }

    // ---- Overview ------------------------------------------------------------------------------------

    private static void MapOverview(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/overview", async (bool? refresh, CancellationToken ct) =>
        {
            var cfg = ctx.GetConfig();
            var mon = await ctx.GetMonitorAsync(refresh == true, ct);
            return Results.Ok(new
            {
                machine = Environment.MachineName,
                version = ctx.Version,
                nowUtc = DateTime.UtcNow,
                pause = PauseDto(JobControl.ReadPause(ctx.Paths)),
                jobs = cfg.Jobs.Select(j => JobSummary(ctx, j, mon.Findings)).ToList(),
                findings = mon.Findings,
                muted = cfg.Monitor.Muted.Count,
                checkedUtc = mon.CheckedUtc,
                disks = mon.Drives == null ? null : DisksDto(mon.Drives),
                drivesError = mon.Drives?.Error,
                events = ctx.History.ReadEvents(15),
                debugLogging = cfg.General.DebugLogging,
                update = ctx.GetUpdate() is { } u ? new { version = u.VersionText, url = u.PageUrl } : null,
            });
        });

        api.MapPost("/pause", (PauseRequest req, HttpContext h) =>
        {
            TimeSpan? duration = req.Hours is > 0 ? TimeSpan.FromHours(Math.Min(req.Hours.Value, 24 * 365)) : null;
            var state = JobControl.Pause(ctx.Paths, duration, Actor(h), req.Reason);
            ctx.InvalidateMonitor();
            return Results.Ok(PauseDto(state));
        });

        api.MapPost("/resume", (HttpContext h) =>
        {
            JobControl.Resume(ctx.Paths, Actor(h));
            ctx.InvalidateMonitor();
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/events", (int? max) => Results.Ok(ctx.History.ReadEvents(Math.Clamp(max ?? 200, 1, 2000))));
    }

    private static object? PauseDto(PauseState? p) => p == null ? null : new
    {
        pausedUntilUtc = p.IsIndefinite ? (DateTime?)null : p.PausedUntilUtc,
        indefinite = p.IsIndefinite,
        p.PausedAtUtc,
        p.PausedBy,
        p.Reason,
        description = p.Describe(),
    };

    internal static object DisksDto(DriveHealthReport r) => new
    {
        r.CollectedUtc,
        r.Error,
        disks = r.Disks.Select(d => new
        {
            d.Number,
            d.Name,
            d.Serial,
            d.MediaType,
            d.BusType,
            d.Size,
            d.Health,
            d.Operational,
            temperature = d.EffectiveTemperature,
            d.TemperatureMax,
            d.PowerOnHours,
            d.Wear,
            d.ReallocatedSectors,
            d.PendingSectors,
            d.OfflineUncorrectable,
            d.ReadErrorsUncorrected,
            d.WriteErrorsUncorrected,
            d.StartStopCycles,
            level = d.Level.ToString(),
            d.Issues,
            d.Letters,
        }),
        volumes = r.Volumes.Select(v => new
        {
            v.Letter,
            v.Label,
            v.FileSystem,
            v.Size,
            v.Free,
            freePercent = Math.Round(v.FreePercent, 1),
            v.Health,
            v.DriveType,
            v.DiskNumber,
        }),
    };

    private static object JobSummary(ServerContext ctx, BackupJob j, IReadOnlyCollection<MonitorFinding> findings)
    {
        var state = ctx.History.LoadJobState(j.Id);
        var live = ctx.History.ReadActiveStatus(j.Id);
        var (health, text) = JobStatus.Describe(j, state, live, findings);
        ctx.Previews.TryGetValue(j.Id, out var preview);
        DateTime? next = null;
        try
        {
            if (j.Enabled && j.Schedule.Enabled) next = TaskSchedulerService.NextRunLocal(j)?.ToUniversalTime();
        }
        catch { /* ignore */ }
        var space = PathUtil.GetDiskSpace(PathUtil.NormalizeDir(j.DestinationPath));
        return new
        {
            j.Id,
            j.Name,
            j.Enabled,
            source = j.SourceDisplay,
            network = j.Network?.Computer,
            destination = j.DestinationPath,
            j.Mode,
            health = health.ToString(),
            statusText = text,
            live,
            state.LastOutcome,
            state.LastRunUtc,
            state.LastSuccessUtc,
            state.LastSummary,
            state.LastRunId,
            state.ConsecutiveFailures,
            state.LastSourceFiles,
            state.LastSourceBytes,
            pendingHold = state.PendingHold,
            overdue = JobStatus.IsOverdue(j, state),
            schedule = new { j.Schedule.Enabled, j.Schedule.Times, j.Schedule.Days },
            nextRunUtc = next,
            destFree = space?.free,
            destTotal = space?.total,
            previewRunning = preview is { Done: false },
            findings = findings.Where(f => f.JobId == j.Id).ToList(),
        };
    }

    // ---- Jobs ----------------------------------------------------------------------------------------

    private static void MapJobs(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/jobs", () => Results.Ok(ctx.GetConfig().Jobs));
        api.MapGet("/job-template", () => Results.Ok(new BackupJob()));
        api.MapGet("/jobs/{id}", (string id) => Results.Ok(ctx.RequireJob(id)));

        api.MapPost("/markers", (MarkerRequest req) => CreateMarker(req));

        api.MapPost("/jobs/validate", (BackupJob job) =>
        {
            var v = Validate(ctx, job);
            return Results.Ok(new { valid = v.IsValid, errors = v.Errors, warnings = v.Warnings });
        });

        api.MapPost("/jobs", (BackupJob job, HttpContext h) => SaveJob(ctx, job, isNew: true, Actor(h)));

        api.MapPut("/jobs/{id}", (string id, BackupJob job, HttpContext h) =>
        {
            ctx.RequireJob(id);
            job.Id = id;
            return SaveJob(ctx, job, isNew: false, Actor(h));
        });

        api.MapDelete("/jobs/{id}", (string id, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            if (ctx.History.ReadActiveStatus(id) != null) return Err(409, $"'{job.Name}' is running. Stop it first.");
            var cfg = ctx.UpdateConfig(c => c.Jobs.RemoveAll(j => j.Id == id));
            var log = ctx.SyncSchedules(cfg);
            ctx.InvalidateMonitor();
            EngineLog.Info($"Job '{job.Name}' deleted by {Actor(h)} (its backup files and history were kept)");
            return Results.Ok(new { ok = true, schedule = log });
        });

        api.MapPost("/jobs/{id}/enabled", (string id, EnabledRequest req, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            var cfg = ctx.UpdateConfig(c => c.FindJob(id)!.Enabled = req.Enabled);
            var log = ctx.SyncSchedules(cfg);
            ctx.InvalidateMonitor();
            EngineLog.Info($"Job '{job.Name}' {(req.Enabled ? "enabled" : "disabled")} by {Actor(h)}");
            return Results.Ok(new { ok = true, schedule = log });
        });

        api.MapPost("/jobs/{id}/run", (string id, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            if (!job.Enabled) return Err(409, $"'{job.Name}' is disabled. Enable it first.");
            JobControl.Start(ctx.Paths, job, RunTrigger.Manual, ctx.ExePath);
            EngineLog.Info($"Backup of '{job.Name}' started by {Actor(h)}");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/jobs/{id}/stop", (string id, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            JobControl.Cancel(ctx.Paths, job);
            EngineLog.Info($"Stop of '{job.Name}' requested by {Actor(h)}");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/jobs/{id}/approve", (string id, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            JobControl.ApproveHold(ctx.Paths, job, Actor(h), ctx.ExePath);
            ctx.InvalidateMonitor();
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/jobs/{id}/preview", (string id, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            return Results.Ok(PreviewDto(ctx.StartPreview(job, Actor(h))));
        });

        api.MapGet("/jobs/{id}/preview", (string id) =>
            ctx.Previews.TryGetValue(id, out var p) ? Results.Ok(PreviewDto(p)) : Err(404, "No preview has been run for this job since the service started."));

        api.MapGet("/jobs/{id}/preview/changes", (string id, bool? download) =>
        {
            if (!ctx.Previews.TryGetValue(id, out var p) || p.Result?.ChangesFile is not { } file || !File.Exists(file))
                return Err(404, "No list of changes is available.");
            return download == true ? Download(file) : Results.Text(EngineLog.ReadTailText(file, 2 * 1024 * 1024), "text/plain; charset=utf-8");
        });

        api.MapGet("/jobs/{id}/hold/changes", (string id, bool? download) =>
        {
            ctx.RequireJob(id);
            var file = ctx.History.LoadJobState(id).PendingHold?.ChangesFile;
            if (file == null || !File.Exists(file)) return Err(404, "No list of changes is available.");
            return download == true ? Download(file) : Results.Text(EngineLog.ReadTailText(file, 2 * 1024 * 1024), "text/plain; charset=utf-8");
        });
    }

    /// <summary>Drive identity marker, same format as the desktop app's "Create marker".</summary>
    private static IResult CreateMarker(MarkerRequest req)
    {
        var dir = PathUtil.NormalizeDir(req.Folder ?? "");
        if (dir.Length == 2 && dir[1] == ':') dir += "\\";
        if (!Path.IsPathFullyQualified(dir) || !Directory.Exists(dir))
            return Err(400, "Choose an existing folder first — the marker file is created inside it.");
        var role = req.Source ? "Source" : "Destination";
        var name = $"ReadyDataBackup-{role}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}.id";
        File.WriteAllText(Path.Combine(dir, name),
            "Ready Data Backup drive identity marker. Please don't delete or move this file:\r\n" +
            "backups check for it before touching this drive.\r\n\r\n" +
            $"Role: {role}\r\nJob: {req.JobName}\r\nCreated: {DateTime.Now:g} on {Environment.MachineName} (web dashboard)\r\n");
        EngineLog.Info($"Created marker {name} in {dir}");
        return Results.Ok(new { name });
    }

    private static object PreviewDto(PreviewState p) => new
    {
        p.JobId,
        p.StartedUtc,
        p.StartedBy,
        p.Done,
        p.Error,
        p.Live,
        result = p.Result == null ? null : new
        {
            p.Result.Outcome,
            p.Result.Summary,
            p.Result.Scan,
            p.Result.Warnings,
            p.Result.Errors,
            p.Result.Notes,
            p.Result.Hold,
            hasChanges = p.Result.ChangesFile != null && File.Exists(p.Result.ChangesFile),
        },
    };

    private static ValidationResult Validate(ServerContext ctx, BackupJob job)
    {
        job.SourcePath = PathUtil.NormalizeDir(job.SourcePath ?? "");
        job.DestinationPath = PathUtil.NormalizeDir(job.DestinationPath ?? "");
        var all = ctx.GetConfig().Jobs.Where(j => j.Id != job.Id).Append(job).ToList();
        return JobValidator.Validate(job, all);
    }

    private static IResult SaveJob(ServerContext ctx, BackupJob job, bool isNew, string actor)
    {
        if (isNew && (string.IsNullOrWhiteSpace(job.Id) || ctx.GetConfig().FindJob(job.Id) != null))
            job.Id = new BackupJob().Id;
        job.Name = (job.Name ?? "").Trim();
        // The other PC's share and sign-in belong to its companion app; the job editor can't change them.
        job.Network = isNew ? null : ctx.GetConfig().FindJob(job.Id)?.Network;
        if (job.Network != null)
        {
            job.SourcePath = job.Network.UncRoot;
            job.SourceMarker = null;
        }
        var v = Validate(ctx, job);
        if (!v.IsValid)
            return Results.Json(new { error = string.Join(" ", v.Errors), errors = v.Errors, warnings = v.Warnings }, statusCode: 400);
        if (!isNew && ctx.History.ReadActiveStatus(job.Id) != null)
            return Err(409, $"'{job.Name}' is running. Save your changes after it finishes (or stop it).");
        var saved = job.Clone();
        var cfg = ctx.UpdateConfig(c =>
        {
            var i = c.Jobs.FindIndex(j => j.Id == saved.Id);
            if (i >= 0) c.Jobs[i] = saved;
            else c.Jobs.Add(saved);
        });
        var log = ctx.SyncSchedules(cfg);
        ctx.InvalidateMonitor();
        EngineLog.Info($"Job '{saved.Name}' {(isNew ? "created" : "updated")} by {actor}");
        return Results.Ok(new { job = saved, warnings = v.Warnings, schedule = log });
    }

    // ---- Run history ---------------------------------------------------------------------------------

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{8,80}$")]
    private static partial Regex RunIdRegex();

    private static RunRecord LoadRun(ServerContext ctx, string runId)
    {
        if (!RunIdRegex().IsMatch(runId)) throw new ArgumentException("Invalid run id.");
        return ctx.History.LoadRun(runId) ?? throw new KeyNotFoundException("That run is not in the history (it may have been cleaned up).");
    }

    private static void MapRuns(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/runs", (string? job, int? limit) =>
        {
            var runs = ctx.History.LoadRecentRuns(Math.Clamp(limit ?? 100, 1, 2000), string.IsNullOrWhiteSpace(job) ? null : job);
            return Results.Ok(runs.Select(r => new
            {
                r.RunId,
                r.JobId,
                r.JobName,
                r.Trigger,
                r.StartedUtc,
                r.EndedUtc,
                durationSeconds = Math.Round(r.Duration.TotalSeconds),
                r.Outcome,
                r.Summary,
                warningCount = r.Warnings.Count,
                errorCount = r.Errors.Count + r.CopyErrors.Count,
                r.Scan,
                r.Copy,
            }));
        });

        api.MapGet("/runs/{runId}", (string runId) =>
        {
            var r = LoadRun(ctx, runId);
            var copyErrors = r.CopyErrors.Count;
            if (copyErrors > 500) r.CopyErrors = r.CopyErrors.Take(500).ToList();
            return Results.Ok(new
            {
                run = r,
                durationSeconds = Math.Round(r.Duration.TotalSeconds),
                copyErrorTotal = copyErrors,
                logs = new
                {
                    scan = r.ScanLogFile != null && File.Exists(r.ScanLogFile),
                    copy = r.CopyLogFile != null && File.Exists(r.CopyLogFile),
                    changes = r.ChangesFile != null && File.Exists(r.ChangesFile),
                },
            });
        });

        api.MapGet("/runs/{runId}/log/{kind}", (string runId, string kind, bool? download, int? maxKb) =>
        {
            var r = LoadRun(ctx, runId);
            var file = kind switch
            {
                "scan" => r.ScanLogFile,
                "copy" => r.CopyLogFile,
                "changes" => r.ChangesFile,
                _ => throw new ArgumentException("Unknown log kind."),
            };
            if (file == null || !File.Exists(file))
                return Err(404, $"That log is no longer available (detailed logs are kept for {ctx.GetConfig().General.DetailedLogRetentionDays} days).");
            if (download == true) return Download(file, $"{r.JobName}-{r.RunId}-{kind}{Path.GetExtension(file)}");
            return Results.Text(EngineLog.ReadTailText(file, Math.Clamp(maxKb ?? 512, 16, 16 * 1024) * 1024L), "text/plain; charset=utf-8");
        });
    }

    // ---- Snapshots and restore -----------------------------------------------------------------------

    private static VersionStore StoreFor(ServerContext ctx, string jobId) =>
        new(PathUtil.NormalizeDir(ctx.RequireJob(jobId).DestinationPath));

    private static string CheckSnapshotName(string name) =>
        VersionStore.TryParseName(name, out _) && name.IndexOfAny(['\\', '/', '.']) < 0 ? name : throw new ArgumentException("Invalid snapshot name.");

    private static void MapRestore(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/jobs/{id}/snapshots", (string id) =>
        {
            var store = StoreFor(ctx, id);
            return Results.Ok(store.ListSnapshots().OrderByDescending(s => s.CreatedLocal).Select(s => new
            {
                s.Name,
                createdUtc = s.CreatedLocal.ToUniversalTime(),
                s.TotalBytes,
                s.ItemCount,
                s.RunId,
                s.HasManifest,
            }));
        });

        api.MapGet("/jobs/{id}/snapshots/{name}", (string id, string name) =>
        {
            var m = StoreFor(ctx, id).LoadManifest(CheckSnapshotName(name));
            return Results.Ok(m);
        });

        api.MapPost("/jobs/{id}/restore", (string id, RestoreRequest req, HttpContext h) =>
        {
            var job = ctx.RequireJob(id);
            var items = req.Items ?? [];
            if (items.Count == 0) return Err(400, "Select at least one item to restore.");
            if (items.Any(i => i.Path.Split('\\', '/').Any(seg => seg == "..") || Path.IsPathRooted(i.Path)))
                return Err(400, "Invalid item path.");
            if (string.IsNullOrWhiteSpace(req.Target) && job.Network is { } n)
                return Err(400, $"{n.Computer} only shares {n.LocalPath} for reading. Restore into a folder on this computer instead, then copy the files back on {n.Computer}.");
            var target = string.IsNullOrWhiteSpace(req.Target) ? PathUtil.NormalizeDir(job.SourcePath) : PathUtil.NormalizeDir(req.Target);
            if (!Path.IsPathFullyQualified(target)) return Err(400, "The restore folder must be a full path, e.g. E:\\Restored.");
            var store = StoreFor(ctx, id);
            var results = items.GroupBy(i => CheckSnapshotName(i.Snapshot))
                .Select(g => store.Restore(g.Key, g.Select(i => i.Path).ToList(), target, req.Conflict)).ToList();
            var restored = results.Sum(r => r.Restored);
            var skipped = results.Sum(r => r.Skipped);
            var errors = results.SelectMany(r => r.Errors).ToList();
            EngineLog.Info($"Restore from '{job.Name}' by {Actor(h)}: {restored} restored, {skipped} skipped, {errors.Count} error(s) → {target}");
            return Results.Ok(new { restored, skipped, errors = errors.Take(200), errorCount = errors.Count, target });
        });

        // Folder picker for the job editor and restore target (runs as SYSTEM, so it sees every local drive).
        api.MapGet("/fs", (string? path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.Ok(new
                {
                    path = "",
                    parent = (string?)null,
                    entries = DriveInfo.GetDrives().Select(DriveEntry).ToList(),
                    truncated = false,
                });
            }
            var dir = PathUtil.NormalizeDir(path);
            if (dir.Length == 2 && dir[1] == ':') dir += "\\";
            if (!Path.IsPathFullyQualified(dir)) return Err(400, "Enter a full path, e.g. E:\\Photos.");
            var di = new DirectoryInfo(dir);
            if (!di.Exists) return Err(404, $"{dir} does not exist or is not reachable.");
            var all = di.EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Select(d => new
                {
                    name = d.Name,
                    path = d.FullName,
                    hidden = (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0,
                })
                .OrderBy(e => e.hidden).ThenBy(e => e.name, StringComparer.OrdinalIgnoreCase)
                .Take(5001).ToList();
            return Results.Ok(new
            {
                path = di.FullName,
                parent = di.Parent?.FullName ?? "",
                entries = all.Take(5000).Select(e => new { e.name, e.path, e.hidden, isDrive = false, label = (string?)null, free = (long?)null, total = (long?)null }),
                truncated = all.Count > 5000,
            });
        });
    }

    private static object DriveEntry(DriveInfo d)
    {
        string? label = null;
        long? free = null, total = null;
        try
        {
            if (d.IsReady)
            {
                label = d.VolumeLabel;
                free = d.AvailableFreeSpace;
                total = d.TotalSize;
            }
        }
        catch { /* not ready */ }
        return new { name = d.Name, path = d.Name, hidden = false, isDrive = true, label, free, total };
    }

    // ---- Settings ------------------------------------------------------------------------------------

    private static void MapSettings(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/settings", () =>
        {
            var cfg = ctx.GetConfig();
            var n = Json.Clone(cfg.Notifications);
            var has = !string.IsNullOrEmpty(n.Email.ProtectedPassword);
            n.Email.ProtectedPassword = null;
            return Results.Ok(new SettingsDto
            {
                General = cfg.General,
                Monitor = cfg.Monitor,
                Notifications = n,
                HasEmailPassword = has,
                Remote = new RemoteSettingsDto
                {
                    Enabled = cfg.Remote.Enabled,
                    Port = cfg.Remote.Port,
                    UseHttps = cfg.Remote.UseHttps,
                    AllowOutsideLocalNetwork = cfg.Remote.AllowOutsideLocalNetwork,
                    SessionDays = cfg.Remote.SessionDays,
                },
            });
        });

        api.MapPut("/settings", (SettingsDto s, HttpContext h) =>
        {
            if (s.Remote is { } r)
            {
                if (r.Port is < 1 or > 65535) return Err(400, "The port must be between 1 and 65535.");
                if (r.SessionDays is < 1 or > 365) return Err(400, "Stay signed in for 1–365 days.");
            }
            if (s.Monitor is { IntervalMinutes: < 5 or > 1440 }) return Err(400, "Check health every 5–1440 minutes.");
            var before = ctx.GetConfig();
            var cfg = ctx.UpdateConfig(c =>
            {
                if (s.General != null)
                {
                    var theme = c.General.Theme; // the desktop theme is set in the desktop app
                    c.General = s.General;
                    c.General.Theme = theme;
                }
                if (s.Monitor != null)
                {
                    s.Monitor.Muted = c.Monitor.Muted; // turned on and off on their own, not with Save settings
                    c.Monitor = s.Monitor;
                }
                if (s.Notifications != null)
                {
                    var keep = c.Notifications.Email.ProtectedPassword;
                    c.Notifications = s.Notifications;
                    c.Notifications.Email.ProtectedPassword =
                        !string.IsNullOrEmpty(s.EmailPassword) ? SecretProtector.Protect(s.EmailPassword) : s.ClearEmailPassword ? null : keep;
                }
                if (s.Remote != null)
                {
                    c.Remote.Enabled = s.Remote.Enabled;
                    c.Remote.Port = s.Remote.Port;
                    c.Remote.UseHttps = s.Remote.UseHttps;
                    c.Remote.AllowOutsideLocalNetwork = s.Remote.AllowOutsideLocalNetwork;
                    c.Remote.SessionDays = s.Remote.SessionDays;
                }
            });
            EngineLog.DebugEnabled = cfg.General.DebugLogging;
            List<string>? log = null;
            if (Json.Serialize(before.Monitor) != Json.Serialize(cfg.Monitor)) log = ctx.SyncSchedules(cfg);
            ctx.InvalidateMonitor();
            var remoteChanged = before.Remote.Port != cfg.Remote.Port || before.Remote.UseHttps != cfg.Remote.UseHttps ||
                                before.Remote.Enabled != cfg.Remote.Enabled || before.Remote.AllowOutsideLocalNetwork != cfg.Remote.AllowOutsideLocalNetwork;
            EngineLog.Info($"Settings changed by {Actor(h)}" + (remoteChanged ? " (web access settings changed; the dashboard restarts)" : ""));
            return Results.Ok(new { ok = true, schedule = log, remoteChanged });
        });

        api.MapGet("/settings/export", (HttpContext h) =>
        {
            var text = SettingsTransfer.Export(ctx.GetConfig(), ctx.Version);
            EngineLog.Info($"Settings exported by {Actor(h)}");
            return Results.File(Json.Utf8NoBom.GetBytes(text), "application/json", SettingsTransfer.SuggestedFileName);
        });

        // dryRun: only describe what would change. Passwords and web access settings are never imported.
        api.MapPost("/settings/import", (ImportDto d, HttpContext h) =>
        {
            var file = SettingsTransfer.Parse(d.Text ?? "");
            var summary = SettingsTransfer.Preview(file, ctx.GetConfig(), ctx.Paths);
            if (d.DryRun) return Results.Ok(summary);
            if (!d.Jobs && !d.Settings) return Err(400, "Choose the backup jobs, the settings, or both.");
            if (d.Jobs && summary.RunningJobs.Count > 0)
                return Err(409, "Wait until these backups finish, then import again: " + string.Join(", ", summary.RunningJobs));
            var copy = SettingsTransfer.SaveSafetyCopy(ctx.Paths, "before-import");
            var cfg = ctx.UpdateConfig(c => SettingsTransfer.Apply(c, file, d.Jobs, d.Settings));
            EngineLog.DebugEnabled = cfg.General.DebugLogging;
            var log = ctx.SyncSchedules(cfg);
            ctx.InvalidateMonitor();
            EngineLog.Info($"Settings imported by {Actor(h)} (jobs: {(d.Jobs ? cfg.Jobs.Count : "unchanged")}, settings: {(d.Settings ? "replaced" : "unchanged")}); " +
                           $"previous configuration saved as {copy ?? "(none)"}");
            return Results.Ok(new { ok = true, jobs = cfg.Jobs.Count, backup = copy == null ? null : Path.GetFileName(copy), schedule = log });
        });

        api.MapPost("/settings/test-email", async (SettingsDto s) =>
        {
            var email = Json.Clone(s.Notifications?.Email ?? ctx.GetConfig().Notifications.Email);
            email.ProtectedPassword = !string.IsNullOrEmpty(s.EmailPassword)
                ? SecretProtector.Protect(s.EmailPassword)
                : ctx.GetConfig().Notifications.Email.ProtectedPassword;
            if (string.IsNullOrWhiteSpace(email.SmtpHost) || string.IsNullOrWhiteSpace(email.To)) return Err(400, "Fill in the SMTP server and the To address first.");
            try
            {
                await Notifier.SendEmailAsync(email, $"Ready Data Backup test from {Environment.MachineName}",
                    $"This is a test message from Ready Data Backup on {Environment.MachineName}, sent from the web dashboard at {DateTime.Now:g}.");
                return Results.Ok(new { ok = true, message = $"Test e-mail sent to {email.To}." });
            }
            catch (Exception ex)
            {
                EngineLog.Warn("Test e-mail failed: " + ex.Message);
                return Err(400, "Sending failed: " + (ex.InnerException?.Message ?? ex.Message));
            }
        });

        api.MapPost("/settings/test-webhook", async (SettingsDto s) =>
        {
            var hook = s.Notifications?.Webhook ?? ctx.GetConfig().Notifications.Webhook;
            if (string.IsNullOrWhiteSpace(hook.Url)) return Err(400, "Fill in the URL first.");
            try
            {
                await Notifier.SendWebhookAsync(hook, "Ready Data Backup test", $"Test notification from {Environment.MachineName}.", NotifyLevel.Info);
                return Results.Ok(new { ok = true, message = "Test notification sent." });
            }
            catch (Exception ex)
            {
                EngineLog.Warn("Test webhook failed: " + ex.Message);
                return Err(400, "Sending failed: " + ex.Message);
            }
        });

        api.MapPost("/password", (PasswordChangeRequest req, HttpContext h) =>
        {
            var ip = NetworkRules.Describe(h.Connection.RemoteIpAddress);
            if (ctx.Throttle.LockedFor(ip) != null) return Err(429, "Too many wrong passwords. Try again in a few minutes.");
            if (!PasswordHasher.Verify(req.Current ?? "", ctx.GetConfig().Remote.PasswordHash))
            {
                ctx.Throttle.Failed(ip);
                return Err(400, "The current password is wrong.");
            }
            var hash = PasswordHasher.Hash(req.New ?? "");
            ctx.UpdateConfig(c => c.Remote.PasswordHash = hash);
            var signedOut = ctx.Sessions.RemoveAll((h.Items["session"] as WebSession)?.Id);
            EngineLog.Info($"Web dashboard password changed by {Actor(h)}; {signedOut} other session(s) signed out");
            return Results.Ok(new { ok = true, signedOut });
        });

        api.MapGet("/sessions", (HttpContext h) =>
        {
            var mine = (h.Items["session"] as WebSession)?.Id;
            return Results.Ok(ctx.Sessions.List().Select(s => new { s.CreatedUtc, s.LastSeenUtc, s.ExpiresUtc, s.Address, s.Device, current = s.Id == mine }));
        });

        api.MapPost("/sessions/sign-out-others", (HttpContext h) =>
        {
            var n = ctx.Sessions.RemoveAll((h.Items["session"] as WebSession)?.Id);
            EngineLog.Info($"{n} other web session(s) signed out by {Actor(h)}");
            return Results.Ok(new { signedOut = n });
        });
    }

    // ---- Scheduler, drives, health -------------------------------------------------------------------

    private static void MapSystem(RouteGroupBuilder api, ServerContext ctx)
    {
        api.MapGet("/tasks", () =>
        {
            var jobs = ctx.GetConfig().Jobs;
            return Results.Ok(new
            {
                tasks = TaskSchedulerService.ListOurTasks().Select(TaskDto),
                legacy = LegacyCoverage.LegacyTasks(refresh: true).Select(t => LegacyDto(t, jobs)),
            });
        });

        api.MapPost("/tasks/sync", (HttpContext h) =>
        {
            var log = ctx.SyncSchedules(ctx.GetConfig());
            ctx.InvalidateMonitor();
            EngineLog.Info($"Scheduled tasks repaired by {Actor(h)}");
            return Results.Ok(new { log });
        });

        api.MapPost("/tasks/legacy/disable", (PathRequest req, HttpContext h) =>
        {
            var t = TaskSchedulerService.FindLegacyRobocopyTasks().FirstOrDefault(x => string.Equals(x.Path, req.Path, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException("That task was not found.");
            TaskSchedulerService.SetEnabled(t.Path, false);
            LegacyCoverage.Invalidate();
            ctx.InvalidateMonitor();
            var uncovered = LegacyCoverage.Copies(t.Action).Where(c => !LegacyCoverage.IsCovered(c.Source, ctx.GetConfig().Jobs)).Select(c => c.Source).ToList();
            EngineLog.Info($"Old robocopy task '{t.Path}' disabled by {Actor(h)}" +
                           (uncovered.Count > 0 ? $"; no job backs up {string.Join(", ", uncovered)}" : ""));
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/drives", async (bool? refresh, CancellationToken ct) =>
            Results.Ok(DisksDto(await ctx.GetDrivesAsync(refresh == true, ct))));

        api.MapPost("/monitor/check", async (CancellationToken ct) =>
        {
            var r = await ctx.GetMonitorAsync(refresh: true, ct);
            return Results.Ok(new { r.CheckedUtc, r.Findings });
        });

        // Turn a warning off: it isn't shown or sent any more, unless it gets worse.
        api.MapPost("/monitor/mute", async (KeyRequest req, HttpContext h, CancellationToken ct) =>
        {
            var r = await ctx.GetMonitorAsync(refresh: false, ct);
            var f = r.Findings.FirstOrDefault(x => x.Key == req.Key) ?? throw new KeyNotFoundException("That warning isn't showing any more.");
            ctx.UpdateConfig(c =>
            {
                c.Monitor.Muted.RemoveAll(m => m.Key == f.Key);
                c.Monitor.Muted.Add(MonitorService.MuteFor(f));
            });
            ctx.InvalidateMonitor();
            EngineLog.Info($"Warning turned off by {Actor(h)}: '{f.Title}'");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/monitor/unmute", (KeyRequest req, HttpContext h) =>
        {
            MutedWarning? removed = null;
            ctx.UpdateConfig(c =>
            {
                removed = c.Monitor.Muted.FirstOrDefault(m => m.Key == req.Key);
                c.Monitor.Muted.RemoveAll(m => m.Key == req.Key);
            });
            ctx.InvalidateMonitor();
            if (removed != null) EngineLog.Info($"Warning turned back on by {Actor(h)}: '{removed.Title}'");
            return Results.Ok(new { ok = true });
        });
    }

    /// <summary>An old robocopy task, and whether a job here backs up what it copied.</summary>
    private static object LegacyDto(ScheduledTaskInfo t, IReadOnlyList<BackupJob> jobs)
    {
        var copies = LegacyCoverage.Copies(t.Action).Select(c => new
        {
            source = c.Source,
            destination = c.Destination,
            job = LegacyCoverage.CoveredBy(c.Source, jobs)?.Name,
        }).ToList();
        return new
        {
            t.Name, t.Path, t.Enabled, t.State, t.LastRun, t.LastResult, t.LastResultText, t.NextRun, t.Action, t.RunAs,
            copies,
            uncovered = copies.Where(c => c.job == null).Select(c => c.source).ToList(),
        };
    }

    private static object TaskDto(ScheduledTaskInfo t) => new
    {
        t.Name,
        t.Path,
        t.Enabled,
        t.State,
        t.LastRun,
        t.LastResult,
        t.LastResultText,
        t.NextRun,
        t.Action,
        t.RunAs,
    };
}
