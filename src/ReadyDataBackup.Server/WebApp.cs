using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

internal static class WebApp
{
    /// <summary>
    /// Request pipeline: security headers → local-network check → error handling → anti-CSRF header check →
    /// sign-in check for /api (except /api/auth) → static files and API endpoints.
    /// </summary>
    public static WebApplication Build(ServerContext ctx, int port, X509Certificate2? cert, bool allowOutside)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ApplicationName = "ReadyDataBackup",
            ContentRootPath = AppContext.BaseDirectory,
            Args = [],
        });
        b.Logging.ClearProviders();
        b.Logging.AddProvider(new EngineLogProvider());
        b.WebHost.UseKestrelHttpsConfiguration();
        b.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 4 * 1024 * 1024;
            k.ListenAnyIP(port, lo =>
            {
                if (cert != null) lo.UseHttps(cert);
            });
        });
        b.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        b.Services.AddSingleton(ctx);

        var app = b.Build();
        var https = cert != null;
        var deniedLogged = new HashSet<string>();

        app.Use(async (http, next) =>
        {
            var h = http.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
                                           "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

            var ip = http.Connection.RemoteIpAddress;
            if (!allowOutside && !NetworkRules.IsLocal(ip))
            {
                var who = NetworkRules.Describe(ip);
                lock (deniedLogged)
                {
                    if (deniedLogged.Add(who))
                        EngineLog.Warn($"Refused web request from {who}: not on the local network (Settings › Remote access › Allow outside the local network)");
                }
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                await http.Response.WriteAsync("Ready Data Backup only accepts connections from the local network.");
                return;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                await next();
            }
            catch (Exception ex) when (!http.Response.HasStarted)
            {
                var (code, message) = ex switch
                {
                    KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException => (404, ex.Message),
                    InvalidOperationException or ArgumentException or FormatException or InvalidDataException or BadHttpRequestException or UnauthorizedAccessException or IOException => (400, ex.Message),
                    OperationCanceledException => (499, "Cancelled"),
                    _ => (500, "Unexpected error: " + ex.Message),
                };
                if (code == 500) EngineLog.Error($"Web request {http.Request.Method} {http.Request.Path} failed", ex);
                else EngineLog.Debug($"Web request {http.Request.Method} {http.Request.Path} → {code}: {message}");
                http.Response.StatusCode = code;
                await http.Response.WriteAsJsonAsync(new { error = message });
            }
            finally
            {
                if (EngineLog.DebugEnabled && http.Request.Path.StartsWithSegments("/api") && !http.Request.Path.StartsWithSegments("/api/diag/log"))
                    EngineLog.Debug($"{http.Request.Method} {http.Request.Path}{http.Request.QueryString} → {http.Response.StatusCode} in {sw.ElapsedMilliseconds} ms from {NetworkRules.Describe(ip)}");
            }
        });

        app.Use(async (http, next) =>
        {
            var path = http.Request.Path;
            if (!path.StartsWithSegments("/api"))
            {
                await next();
                return;
            }
            http.Response.Headers.CacheControl = "no-store";
            // A custom header can't be sent cross-site without CORS, which this server never grants: blocks CSRF.
            if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) &&
                http.Request.Headers["X-RDB"] != "1")
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                await http.Response.WriteAsJsonAsync(new { error = "Missing X-RDB request header." });
                return;
            }
            if (path.StartsWithSegments("/api/auth"))
            {
                await next();
                return;
            }
            // Companion PCs sign in with their own token, not a browser session.
            if (path.StartsWithSegments(CompanionApi.CompanionPrefix))
            {
                if (await CompanionApi.AuthenticateAsync(http, ctx)) await next();
                return;
            }
            var session = ctx.Sessions.Validate(http.Request.Cookies[SessionStore.CookieName]);
            if (session == null)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await http.Response.WriteAsJsonAsync(new { error = "Please sign in." });
                return;
            }
            http.Items["session"] = session;
            await next();
        });

        StaticAssets.Map(app, ctx);
        Api.Map(app, ctx, https);
        return app;
    }
}

/// <summary>The browser app (index.html, app.js, app.css, icon) is embedded in the exe.</summary>
internal static class StaticAssets
{
    private static readonly (string Url, string Resource, string Type)[] Files =
    [
        ("/", "index.html", "text/html; charset=utf-8"),
        ("/index.html", "index.html", "text/html; charset=utf-8"),
        ("/core.js", "core.js", "text/javascript; charset=utf-8"),
        ("/pages.js", "pages.js", "text/javascript; charset=utf-8"),
        ("/more.js", "more.js", "text/javascript; charset=utf-8"),
        ("/settings-index.js", "settings-index.js", "text/javascript; charset=utf-8"),
        ("/app.css", "app.css", "text/css; charset=utf-8"),
        ("/icon.png", "icon.png", "image/png"),
        ("/manifest.webmanifest", "manifest.webmanifest", "application/manifest+json"),
    ];

    private static readonly Dictionary<string, (byte[] Bytes, string ETag)> Cache = new();

    /// <summary>Development aid: serve the web files from this folder (edited live) instead of the copies in the exe.</summary>
    private static readonly string? DevRoot = Environment.GetEnvironmentVariable("READYDATABACKUP_WEBROOT");

    private static (byte[] Bytes, string ETag) Load(string resource)
    {
        if (!string.IsNullOrEmpty(DevRoot))
        {
            var b = File.ReadAllBytes(Path.Combine(DevRoot, resource));
            return (b, "\"" + Convert.ToHexString(SHA256.HashData(b))[..16] + "\"");
        }
        lock (Cache)
        {
            if (Cache.TryGetValue(resource, out var hit)) return hit;
            using var s = typeof(StaticAssets).Assembly.GetManifestResourceStream("wwwroot/" + resource)
                          ?? throw new FileNotFoundException("Missing embedded web asset " + resource);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            var etag = "\"" + Convert.ToHexString(SHA256.HashData(bytes))[..16] + "\"";
            return Cache[resource] = (bytes, etag);
        }
    }

    public static void Map(WebApplication app, ServerContext ctx)
    {
        foreach (var (url, resource, type) in Files)
        {
            app.MapGet(url, (HttpContext http) =>
            {
                var (bytes, etag) = Load(resource);
                http.Response.Headers.CacheControl = "no-cache";
                http.Response.Headers.ETag = etag;
                if (http.Request.Headers.IfNoneMatch == etag) return Results.StatusCode(StatusCodes.Status304NotModified);
                return Results.Bytes(bytes, type);
            });
        }

        // Public part of the dashboard's certificate authority, for installing on phones/PCs. Not secret.
        app.MapGet("/ca.cer", () =>
            Results.File(ctx.Certificates.ExportCaCertificate(), "application/x-x509-ca-cert", $"ReadyDataBackup-CA-{Environment.MachineName}.cer"));
    }
}
