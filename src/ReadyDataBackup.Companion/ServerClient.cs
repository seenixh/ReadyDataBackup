using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace ReadyDataBackup.Companion;

public sealed class ServerException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    /// <summary>The server doesn't know this PC any more (removed, or paired again elsewhere).</summary>
    public bool NotPaired => Status == 401;
}

/// <summary>
/// Talks to the backup server's web service. HTTPS uses the server's own certificate authority, which is pinned when
/// pairing (trust on first use): afterwards only a certificate issued by that authority is accepted.
/// </summary>
public sealed class ServerClient : IDisposable
{
    public const int DefaultPort = 8740;
    private readonly HttpClient _http;

    public ServerClient(string baseUrl, string? caCertificateBase64, string? token)
    {
        X509Certificate2? ca = null;
        if (!string.IsNullOrEmpty(caCertificateBase64)) ca = LoadCertificate(Convert.FromBase64String(caCertificateBase64));
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) => Validate(cert, errors, ca),
            },
        };
        _http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(40) };
        _http.DefaultRequestHeaders.Add("X-RDB", "1");
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ReadyDataBackupCompanion", Program.Version));
        if (token != null) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static ServerClient For(Pairing p) =>
        new(p.ServerUrl, p.CaCertificate, Secret.Unprotect(p.ProtectedToken) ?? throw new InvalidOperationException("The pairing can't be read on this PC. Connect again with a new code."));

    private static bool Validate(X509Certificate? cert, SslPolicyErrors errors, X509Certificate2? ca)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (cert == null || ca == null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;
        // The server's address may be typed as a name or an IP: the pinned authority is what matters.
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(new X509Certificate2(cert));
    }

    private static X509Certificate2 LoadCertificate(byte[] bytes)
    {
        var text = System.Text.Encoding.ASCII.GetString(bytes);
        return text.Contains("-----BEGIN CERTIFICATE-----") ? X509Certificate2.CreateFromPem(text) : X509CertificateLoader.LoadCertificate(bytes);
    }

    /// <summary>"tserv", "tserv:8740", "https://tserv:8740/" or an IP address → https://tserv:8740.</summary>
    public static string NormalizeUrl(string input)
    {
        var t = (input ?? "").Trim();
        if (t.Length == 0) throw new ArgumentException("Enter the backup server's name or address, e.g. tserv.");
        if (!t.Contains("://")) t = "https://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http") || string.IsNullOrEmpty(u.Host))
            throw new ArgumentException($"'{input}' is not a server address. Use the name of the backup server, e.g. tserv, or the address shown there.");
        var port = u.IsDefaultPort && !t.Contains(":" + u.Port) ? DefaultPort : u.Port;
        return $"{u.Scheme}://{u.Host}:{port}";
    }

    /// <summary>
    /// First contact: downloads the server's certificate authority and checks that the certificate the server presents
    /// was issued by it. Returns the authority (DER, base64), or null for plain HTTP.
    /// </summary>
    public static async Task<string?> FetchCertificateAuthorityAsync(string baseUrl, CancellationToken ct = default)
    {
        if (baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;
        X509Certificate2? presented = null;
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(8),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert != null) presented = new X509Certificate2(cert);
                    return true;
                },
            },
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        byte[] bytes;
        try { bytes = await http.GetByteArrayAsync(baseUrl.TrimEnd('/') + "/ca.cer", ct); }
        catch (HttpRequestException ex) { throw Unreachable(baseUrl, ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw Unreachable(baseUrl, ex); }

        X509Certificate2 ca;
        try { ca = LoadCertificate(bytes); }
        catch { throw new ServerException(0, $"{baseUrl} answered, but it doesn't look like a Ready Data Backup server."); }
        if (presented == null || !Validate(presented, SslPolicyErrors.RemoteCertificateChainErrors, ca))
            throw new ServerException(0, $"The certificate of {baseUrl} was not issued by its own Ready Data Backup certificate authority. Check the address.");
        return Convert.ToBase64String(ca.Export(X509ContentType.Cert));
    }

    private static ServerException Unreachable(string baseUrl, Exception ex)
    {
        var why = ex.GetBaseException() switch
        {
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => "that name was not found on the network",
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "nothing answered on that port (is web access turned on there?)",
            SocketException or TimeoutException or TaskCanceledException => "it did not answer",
            var e => e.Message.TrimEnd('.'),
        };
        return new ServerException(0, $"Can't reach {baseUrl}: {why}.");
    }

    // ---- API ----

    public Task<PairResponse> PairAsync(string code, CancellationToken ct = default) =>
        SendAsync<PairResponse>(HttpMethod.Post, "api/companion/pair", new
        {
            code,
            computer = Environment.MachineName,
            windowsUser = $"{Environment.UserDomainName}\\{Environment.UserName}",
            version = Program.Version,
        }, ct);

    public Task<ServerStatus> HeartbeatAsync(CancellationToken ct = default) =>
        SendAsync<ServerStatus>(HttpMethod.Post, "api/companion/heartbeat", new { addresses = LocalAddresses(), version = Program.Version }, ct);

    public Task<AddItemResponse> AddItemAsync(ItemRequest item, CancellationToken ct = default) =>
        SendAsync<AddItemResponse>(HttpMethod.Post, "api/companion/items", item, ct);

    public Task RemoveItemAsync(string jobId, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Delete, $"api/companion/items/{Uri.EscapeDataString(jobId)}", null, ct);

    public Task RunItemAsync(string jobId, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, $"api/companion/items/{Uri.EscapeDataString(jobId)}/run", new { }, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body != null) req.Content = JsonContent.Create(body, body.GetType(), options: Json.Options);
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw Unreachable(_http.BaseAddress!.ToString().TrimEnd('/'), ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw Unreachable(_http.BaseAddress!.ToString().TrimEnd('/'), ex); }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                string message;
                try { message = (await resp.Content.ReadFromJsonAsync<ErrorBody>(Json.Options, ct))?.Error ?? resp.ReasonPhrase ?? "error"; }
                catch { message = $"{(int)resp.StatusCode} {resp.ReasonPhrase}"; }
                throw new ServerException((int)resp.StatusCode, message);
            }
            if (typeof(T) == typeof(object)) return default!;
            return (await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct))!;
        }
    }

    private sealed class ErrorBody
    {
        public string? Error { get; set; }
    }

    /// <summary>This PC's IPv4 addresses, so the server can reach it when its name doesn't resolve.</summary>
    public static List<string> LocalAddresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address) &&
                        !ua.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        list.Add(ua.Address.ToString());
            }
        }
        catch { /* ignore */ }
        return list.Distinct().ToList();
    }

    public void Dispose() => _http.Dispose();
}
