using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

/// <summary>
/// Keeps the web dashboard in line with Settings › Remote access: starts, stops or restarts it within a few seconds of
/// a change (made in the desktop app or in the dashboard itself), keeps the firewall rule matching, renews the
/// certificate, and records its state for the desktop app.
/// </summary>
internal sealed class WebSupervisor(ServerContext ctx) : BackgroundService
{
    private readonly record struct Wanted(bool Enabled, int Port, bool Https, bool AllowOutside);

    private WebApplication? _app;
    private X509Certificate2? _cert;
    private Wanted? _current;
    private DateTime _retryAfterUtc = DateTime.MinValue;
    private DateTime _nextCertCheckUtc = DateTime.MinValue;
    private bool _warnedNoPassword;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { ctx.Paths.EnsureCreated(); } catch { /* reported below if it matters */ }
        EngineLog.Info($"Service started (version {ctx.Version}, account {Elevation.CurrentUser}, data {ctx.Paths.Root})");
        ctx.Status = new WebStatus { ProcessId = Environment.ProcessId, Version = ctx.Version, ServiceStartedUtc = ctx.StartedUtc };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cfg = ctx.GetConfig();
                EngineLog.DebugEnabled = cfg.General.DebugLogging;
                var r = cfg.Remote;
                var hasPassword = !string.IsNullOrEmpty(r.PasswordHash);
                var want = new Wanted(r.Enabled && hasPassword, Math.Clamp(r.Port, 1, 65535), r.UseHttps, r.AllowOutsideLocalNetwork);

                if (r.Enabled && !hasPassword && !_warnedNoPassword)
                {
                    EngineLog.Warn("Web access is turned on but no password has been set, so the dashboard stays off. Set a password in Settings › Remote access.");
                    _warnedNoPassword = true;
                }
                if (hasPassword) _warnedNoPassword = false;

                var certStale = false;
                // A move from another PC brings that PC's certificate authority and removes this PC's own certificate.
                if (_app != null && _cert != null && want.Https && !File.Exists(ctx.Paths.CertificateFile))
                {
                    EngineLog.Info("Restarting the web dashboard with a new certificate (the certificate authority was replaced)");
                    certStale = true;
                }
                else if (_app != null && _cert != null && want.Https && DateTime.UtcNow >= _nextCertCheckUtc)
                {
                    _nextCertCheckUtc = DateTime.UtcNow.AddMinutes(10);
                    var why = CertificateManager.RenewalReason(_cert);
                    if (why != null)
                    {
                        EngineLog.Info($"Restarting the web dashboard to renew its certificate ({why})");
                        certStale = true;
                    }
                }

                if (want != _current || certStale || (_app == null && want.Enabled && DateTime.UtcNow >= _retryAfterUtc))
                {
                    await StopWebAsync();
                    if (want != _current) Firewall.Apply(want.Enabled, want.Port, want.AllowOutside, ctx.Status);
                    _current = want;
                    ctx.Status.Enabled = want.Enabled;
                    ctx.Status.Port = want.Port;
                    ctx.Status.Https = want.Https;
                    ctx.Status.Error = r.Enabled && !hasPassword ? "No password set" : null;
                    if (want.Enabled)
                    {
                        try
                        {
                            await StartWebAsync(cfg, stoppingToken);
                        }
                        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                        {
                            await StopWebAsync();
                            ctx.Status.Error = Explain(ex, want.Port);
                            _retryAfterUtc = DateTime.UtcNow.AddMinutes(1);
                            EngineLog.Error($"Web dashboard could not start on port {want.Port}: {ctx.Status.Error}", ex is IOException ? null : ex);
                        }
                    }
                }
                ctx.Sessions.PruneExpired();
            }
            catch (Exception ex)
            {
                EngineLog.Error("Web supervisor error", ex);
            }
            WriteStatus();
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        await StopWebAsync();
        ctx.Status.Error = "Service stopped";
        WriteStatus();
        EngineLog.Info("Service stopped");
    }

    private async Task StartWebAsync(AppConfig cfg, CancellationToken ct)
    {
        var r = cfg.Remote;
        if (r.UseHttps)
        {
            _cert?.Dispose();
            _cert = ctx.Certificates.GetServerCertificate();
            ctx.Status.CertificateThumbprint = _cert.Thumbprint;
            ctx.Status.CertificateExpiresUtc = _cert.NotAfter.ToUniversalTime();
            _nextCertCheckUtc = DateTime.UtcNow.AddMinutes(10);
        }
        _app = WebApp.Build(ctx, r.Port, r.UseHttps ? _cert : null, r.AllowOutsideLocalNetwork);
        await _app.StartAsync(ct);
        var scheme = r.UseHttps ? "https" : "http";
        ctx.Status.Listening = true;
        ctx.Status.Urls = CertificateManager.HostNames().Where(n => n != "localhost").Take(1)
            .Concat(CertificateManager.LocalAddresses().Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a)).Select(a => a.ToString()))
            .Select(h => $"{scheme}://{h}:{r.Port}/").ToList();
        EngineLog.Info($"Web dashboard listening on port {r.Port} ({scheme.ToUpperInvariant()}{(r.AllowOutsideLocalNetwork ? ", any network" : ", local network only")}): {string.Join("  ", ctx.Status.Urls)}");
    }

    private async Task StopWebAsync()
    {
        if (_app == null) return;
        var app = _app;
        _app = null;
        ctx.Status.Listening = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(cts.Token);
        }
        catch (Exception ex) { EngineLog.Debug("Web dashboard stop: " + ex.Message); }
        try { await app.DisposeAsync(); } catch { /* ignore */ }
        EngineLog.Info("Web dashboard stopped");
    }

    private void WriteStatus()
    {
        ctx.Status.UpdatedUtc = DateTime.UtcNow;
        try { Json.WriteAtomic(WebStatus.FileFor(ctx.Paths), ctx.Status); }
        catch (Exception ex) { EngineLog.Debug("Could not write web status: " + ex.Message); }
    }

    private static string Explain(Exception ex, int port)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is IOException && e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
                return $"Port {port} is already used by another program. Choose a different port in Settings › Remote access.";
            if (e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AccessDenied })
                return $"Windows refused access to port {port}. Choose a different port.";
        }
        return ex.Message;
    }
}

/// <summary>Inbound Windows Firewall rule for the dashboard port.</summary>
public static class Firewall
{
    public const string RuleName = "Ready Data Backup (web dashboard)";

    public static void Apply(bool enabled, int port, bool allowOutside, WebStatus? status = null)
    {
        if (!Elevation.IsElevated)
        {
            EngineLog.Debug("Not elevated; firewall rule left alone");
            return;
        }
        Remove();
        if (!enabled)
        {
            if (status != null) status.FirewallRule = null;
            return;
        }
        var remote = allowOutside ? "any" : "localsubnet";
        var (code, output) = Netsh("advfirewall", "firewall", "add", "rule", $"name={RuleName}", "dir=in", "action=allow",
            "protocol=TCP", $"localport={port}", $"remoteip={remote}", "profile=any", "enable=yes",
            "description=Allows other devices to open the Ready Data Backup web dashboard.");
        if (code == 0)
        {
            EngineLog.Info($"Firewall rule '{RuleName}' allows TCP {port} from {(allowOutside ? "any address" : "the local subnet")}");
            if (status != null) status.FirewallRule = $"TCP {port} from {(allowOutside ? "any address" : "local subnet")}";
        }
        else
        {
            EngineLog.Warn($"Could not add firewall rule (exit {code}): {output.Trim()}");
            if (status != null) status.FirewallRule = "Could not be created: " + output.Trim();
        }
    }

    public static void Remove()
    {
        var (code, output) = Netsh("advfirewall", "firewall", "delete", "rule", $"name={RuleName}");
        if (code == 0) EngineLog.Debug("Removed firewall rule: " + output.Trim());
    }

    private static (int Code, string Output) Netsh(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(20000))
            {
                try { p.Kill(); } catch { /* ignore */ }
                return (-1, "netsh timed out");
            }
            return (p.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
