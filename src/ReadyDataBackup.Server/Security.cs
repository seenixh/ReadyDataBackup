using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

public static class NetworkRules
{
    /// <summary>
    /// True for addresses that can only come from this machine or the local network: loopback, private IPv4 ranges,
    /// link-local, carrier-grade NAT (100.64/10, also used by Tailscale) and IPv6 unique-local / link-local.
    /// </summary>
    public static bool IsLocal(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
        return false;
    }

    public static string Describe(IPAddress? ip) =>
        ip == null ? "?" : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
}

public sealed class WebSession
{
    /// <summary>SHA-256 of the cookie value; the token itself is never stored.</summary>
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public string Address { get; set; } = "";
    public string Device { get; set; } = "";
}

/// <summary>Signed-in browsers. Persisted (hashed) so a service restart or reboot doesn't sign everyone out.</summary>
public sealed class SessionStore
{
    public const string CookieName = "rdb_session";
    private readonly string _file;
    private readonly object _gate = new();
    private Dictionary<string, WebSession> _sessions;

    public SessionStore(AppPaths paths)
    {
        _file = Path.Combine(paths.WebDir, "sessions.json");
        _sessions = (Json.TryRead<List<WebSession>>(_file) ?? [])
            .Where(s => s.ExpiresUtc > DateTime.UtcNow)
            .ToDictionary(s => s.Id);
    }

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public string Create(int days, string address, string device)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            _sessions[HashToken(token)] = new WebSession
            {
                Id = HashToken(token),
                CreatedUtc = now,
                LastSeenUtc = now,
                ExpiresUtc = now.AddDays(Math.Clamp(days, 1, 365)),
                Address = address,
                Device = DescribeDevice(device),
            };
            Save();
        }
        return token;
    }

    public WebSession? Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100) return null;
        var id = HashToken(token);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var s)) return null;
            var now = DateTime.UtcNow;
            if (s.ExpiresUtc <= now)
            {
                _sessions.Remove(id);
                Save();
                return null;
            }
            if (now - s.LastSeenUtc > TimeSpan.FromMinutes(10))
            {
                s.LastSeenUtc = now;
                Save();
            }
            return s;
        }
    }

    public void Remove(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        lock (_gate)
        {
            if (_sessions.Remove(HashToken(token))) Save();
        }
    }

    /// <summary>Signs out every browser except <paramref name="keepId"/> (used after a password change).</summary>
    public int RemoveAll(string? keepId = null)
    {
        lock (_gate)
        {
            var remove = _sessions.Keys.Where(k => k != keepId).ToList();
            foreach (var k in remove) _sessions.Remove(k);
            Save();
            return remove.Count;
        }
    }

    public List<WebSession> List()
    {
        lock (_gate) return _sessions.Values.OrderByDescending(s => s.LastSeenUtc).Select(Json.Clone).ToList();
    }

    public void PruneExpired()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var dead = _sessions.Where(kv => kv.Value.ExpiresUtc <= now).Select(kv => kv.Key).ToList();
            if (dead.Count == 0) return;
            foreach (var k in dead) _sessions.Remove(k);
            Save();
        }
    }

    private void Save()
    {
        try { Json.WriteAtomic(_file, _sessions.Values.ToList()); }
        catch (Exception ex) { EngineLog.Warn("Could not save web sessions: " + ex.Message); }
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string DescribeDevice(string ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Unknown browser";
        string os = ua.Contains("iPhone") ? "iPhone" : ua.Contains("iPad") ? "iPad" : ua.Contains("Android") ? "Android"
            : ua.Contains("Windows") ? "Windows" : ua.Contains("Mac OS") ? "Mac" : ua.Contains("Linux") ? "Linux" : "Unknown OS";
        string br = ua.Contains("Edg/") ? "Edge" : ua.Contains("OPR/") ? "Opera" : ua.Contains("Firefox/") ? "Firefox"
            : ua.Contains("Chrome/") || ua.Contains("CriOS/") ? "Chrome" : ua.Contains("Safari/") ? "Safari" : "Browser";
        return $"{br} on {os}";
    }
}

/// <summary>After 5 wrong passwords from one address, that address must wait 5 minutes.</summary>
public sealed class LoginThrottle
{
    private const int MaxFailures = 5;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<string, (int Failures, DateTime FirstUtc, DateTime LockedUntilUtc)> _state = new();

    public TimeSpan? LockedFor(string address)
    {
        if (!_state.TryGetValue(address, out var s)) return null;
        var left = s.LockedUntilUtc - DateTime.UtcNow;
        return left > TimeSpan.Zero ? left : null;
    }

    public void Failed(string address)
    {
        var now = DateTime.UtcNow;
        var s = _state.AddOrUpdate(address,
            _ => (1, now, DateTime.MinValue),
            (_, old) => now - old.FirstUtc > Window ? (1, now, DateTime.MinValue) : (old.Failures + 1, old.FirstUtc, old.LockedUntilUtc));
        if (s.Failures >= MaxFailures)
        {
            _state[address] = (0, now, now + Lockout);
            EngineLog.Warn(address.StartsWith("pair:", StringComparison.Ordinal)
                ? $"Companion pairing locked for {Lockout.TotalMinutes:0} minutes for {address[5..]} after {MaxFailures} wrong codes"
                : $"Web sign-in locked for {Lockout.TotalMinutes:0} minutes for {address} after {MaxFailures} wrong passwords");
        }
    }

    public void Succeeded(string address) => _state.TryRemove(address, out _);
}
