using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Notify;

/// <summary>
/// Fans an event out to the desktop feed (picked up by the tray app), e-mail and a webhook (ntfy / Discord / generic).
/// Never throws: a broken mail server must not break a backup.
/// </summary>
public sealed class Notifier
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly AppConfig _config;
    private readonly HistoryStore _history;

    public Notifier(AppConfig config, HistoryStore history)
    {
        _config = config;
        _history = history;
    }

    public async Task PublishAsync(AppEvent ev, string? details = null)
    {
        _history.AppendEvent(ev);
        var n = _config.Notifications;
        var subject = $"[Ready Data Backup] {ev.Title}";
        var body = $"{ev.Message}\n\n{details}".Trim() + $"\n\n— Ready Data Backup on {Environment.MachineName}, {ev.TimeUtc.ToLocalTime():g}";

        if (n.Email.Enabled && ev.Level >= n.Email.MinLevel)
        {
            try { await SendEmailAsync(n.Email, subject, body); }
            catch (Exception ex) { EngineLog.Error("E-mail notification failed", ex); }
        }
        if (n.Webhook.Enabled && ev.Level >= n.Webhook.MinLevel)
        {
            try { await SendWebhookAsync(n.Webhook, ev.Title, ev.Message, ev.Level); }
            catch (Exception ex) { EngineLog.Error("Webhook notification failed", ex); }
        }
    }

    public static async Task SendEmailAsync(EmailSettings s, string subject, string body)
    {
        if (string.IsNullOrWhiteSpace(s.SmtpHost) || string.IsNullOrWhiteSpace(s.To))
            throw new InvalidOperationException("SMTP server and recipient are required.");
        using var client = new SmtpClient(s.SmtpHost.Trim(), s.Port)
        {
            EnableSsl = s.UseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 30_000,
        };
        if (!string.IsNullOrWhiteSpace(s.Username))
            client.Credentials = new NetworkCredential(s.Username.Trim(), SecretProtector.Unprotect(s.ProtectedPassword) ?? "");
        var from = string.IsNullOrWhiteSpace(s.From) ? s.Username.Trim() : s.From.Trim();
        using var msg = new MailMessage { From = new MailAddress(from, "Ready Data Backup"), Subject = subject, Body = body, BodyEncoding = Encoding.UTF8 };
        foreach (var to in s.To.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            msg.To.Add(to);
        await client.SendMailAsync(msg);
    }

    public static async Task SendWebhookAsync(WebhookSettings s, string title, string message, NotifyLevel level)
    {
        if (string.IsNullOrWhiteSpace(s.Url)) throw new InvalidOperationException("Webhook URL is required.");
        using var req = new HttpRequestMessage(HttpMethod.Post, s.Url.Trim());
        switch (s.Kind)
        {
            case WebhookKind.Ntfy:
                req.Content = new StringContent(message, Encoding.UTF8, "text/plain");
                req.Headers.TryAddWithoutValidation("Title", AsciiOnly(title));
                req.Headers.TryAddWithoutValidation("Priority", level switch { NotifyLevel.Error => "high", NotifyLevel.Warning => "default", _ => "low" });
                req.Headers.TryAddWithoutValidation("Tags", level switch
                {
                    NotifyLevel.Error => "rotating_light",
                    NotifyLevel.Warning => "warning",
                    NotifyLevel.Success => "white_check_mark",
                    _ => "information_source",
                });
                break;
            case WebhookKind.Discord:
                var content = $"**{title}**\n{message}";
                if (content.Length > 1900) content = content[..1900] + "…";
                req.Content = new StringContent(JsonSerializer.Serialize(new { content, username = "Ready Data Backup" }), Encoding.UTF8, "application/json");
                break;
            default:
                req.Content = new StringContent(JsonSerializer.Serialize(new
                {
                    source = "ReadyDataBackup",
                    machine = Environment.MachineName,
                    level = level.ToString(),
                    title,
                    message,
                    timeUtc = DateTime.UtcNow,
                }), Encoding.UTF8, "application/json");
                break;
        }
        using var resp = await Http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Webhook returned {(int)resp.StatusCode} {resp.ReasonPhrase}");
    }

    private static string AsciiOnly(string s) => new(s.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
}

/// <summary>DPAPI (machine scope) so both the SYSTEM-run engine and the elevated desktop app can read the secret.
/// The data folder ACL keeps ordinary users from reading the protected blob.</summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ReadyDataBackup.v1");

    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(bytes);
    }

    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedValue), Entropy, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            EngineLog.Warn("Could not decrypt stored secret: " + ex.Message);
            return null;
        }
    }
}
