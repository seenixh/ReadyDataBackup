using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ReadyDataBackup.Core.Util;

public enum ShareProblem
{
    None,
    /// <summary>The PC is off, asleep or not on the network. Normal for laptops and desktops; the run is skipped.</summary>
    Unreachable,
    /// <summary>The PC answered but the share is gone (the folder was removed in the companion, or sharing was reset).</summary>
    ShareMissing,
    /// <summary>The PC refused the sign-in (password changed, account removed or disabled).</summary>
    SignInRejected,
    Other,
}

/// <summary>
/// A connection to \\computer\share with explicit credentials (WNetAddConnection2), for the lifetime of a run.
/// Scheduled runs are SYSTEM, which has no credentials of its own that another PC on a home network would accept.
/// </summary>
public sealed class NetworkShare : IDisposable
{
    private readonly string _remote;
    private bool _disposed;

    private NetworkShare(string remote) => _remote = remote;

    /// <summary>The UNC root that is connected, e.g. \\OFFICE-PC\RDB-1a2b$ (or \\192.168.1.50\RDB-1a2b$ after a fallback).</summary>
    public string Root => _remote;

    public sealed class ConnectException(ShareProblem problem, int code, string message) : Exception(message)
    {
        public ShareProblem Problem { get; } = problem;
        public int Code { get; } = code;
    }

    /// <summary>Connects to <paramref name="uncRoot"/>; on "not reachable" tries the same share on each fallback address.</summary>
    public static NetworkShare Connect(string uncRoot, string userName, string password, IEnumerable<string>? fallbackAddresses = null)
    {
        var first = TryConnect(uncRoot, userName, password);
        if (first == 0) return new NetworkShare(uncRoot);
        // "Network name not found" also comes back for a PC that is off or whose name doesn't resolve (from the
        // WebDAV provider); only a PC that answers on the file-sharing port really lacks the share.
        if (first == ERROR_BAD_NET_NAME && SmbPortOpen(HostOf(uncRoot)) != true) first = ERROR_BAD_NETPATH;
        // Not reachable by name (name resolution is flaky on home networks), or this Windows account already talks to that
        // PC with another sign-in (Windows allows one per server name): the same share by IP address avoids both.
        if ((Classify(first) == ShareProblem.Unreachable || first == ERROR_SESSION_CREDENTIAL_CONFLICT) && fallbackAddresses != null)
        {
            var share = ShareOf(uncRoot);
            foreach (var address in fallbackAddresses.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct())
            {
                var alternative = $@"\\{address.Trim()}\{share}";
                var code = TryConnect(alternative, userName, password);
                if (code == ERROR_BAD_NET_NAME && SmbPortOpen(address.Trim()) != true) code = ERROR_BAD_NETPATH;
                if (code == 0)
                {
                    EngineLog.Debug($"{uncRoot} failed ({first}); connected through {alternative}");
                    return new NetworkShare(alternative);
                }
                if (Classify(code) != ShareProblem.Unreachable && code != ERROR_SESSION_CREDENTIAL_CONFLICT) throw Error(alternative, code);
            }
        }
        throw Error(uncRoot, first);
    }

    private static int TryConnect(string remote, string userName, string password)
    {
        var res = new NETRESOURCE { dwType = RESOURCETYPE_DISK, lpRemoteName = remote };
        var code = WNetAddConnection2W(ref res, password, userName, CONNECT_TEMPORARY);
        if (code == ERROR_SESSION_CREDENTIAL_CONFLICT || code == ERROR_ALREADY_ASSIGNED)
        {
            // A leftover connection to this share (e.g. from a run that was killed); drop it and try once more.
            WNetCancelConnection2W(remote, 0, true);
            code = WNetAddConnection2W(ref res, password, userName, CONNECT_TEMPORARY);
        }
        if (code != 0) EngineLog.Debug($"Connecting to {remote} as {userName} failed: {code} {new Win32Exception(code).Message}");
        return code;
    }

    public static ShareProblem Classify(int code) => code switch
    {
        0 => ShareProblem.None,
        53 or 64 or 121 or 1203 or 1222 or 1231 or 1232 or 1311 or 2250 => ShareProblem.Unreachable,
        67 => ShareProblem.ShareMissing,
        5 or 86 or 1326 or 1327 or 1330 or 1331 or 1385 or 1909 => ShareProblem.SignInRejected,
        _ => ShareProblem.Other,
    };

    private static ConnectException Error(string remote, int code)
    {
        var problem = Classify(code);
        var host = HostOf(remote);
        var message = problem switch
        {
            ShareProblem.Unreachable => $"{host} is off, asleep or not on the network.",
            ShareProblem.ShareMissing => $"{host} is on, but the shared folder {ShareOf(remote)} is gone. Add the folder again in Ready Data Backup Companion on {host}.",
            ShareProblem.SignInRejected => $"{host} refused the backup sign-in ({new Win32Exception(code).Message.TrimEnd('.')}). Open Ready Data Backup Companion on {host} and add the folder again to renew it.",
            _ when code == ERROR_SESSION_CREDENTIAL_CONFLICT => $"This Windows account is already connected to {host} with a different sign-in (an open Explorer window or a mapped drive). Scheduled backups run as SYSTEM and are not affected.",
            _ => $"Could not connect to {remote}: {new Win32Exception(code).Message} (error {code}).",
        };
        return new ConnectException(problem, code, message);
    }

    /// <summary>Whether the host accepts connections on TCP 445 (null when its name can't be resolved in time).</summary>
    public static bool? SmbPortOpen(string host, int timeoutMs = 3000)
    {
        try
        {
            var lookup = System.Net.Dns.GetHostAddressesAsync(host);
            if (!lookup.Wait(5000)) return null;
            var addresses = lookup.Result.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Take(3).ToList();
            if (addresses.Count == 0) return null;
            foreach (var address in addresses)
            {
                using var client = new System.Net.Sockets.TcpClient();
                try
                {
                    if (client.ConnectAsync(address, 445).Wait(timeoutMs) && client.Connected) return true;
                }
                catch { /* refused or unreachable */ }
            }
            return false;
        }
        catch (Exception ex)
        {
            EngineLog.Debug($"Checking file sharing on {host}: {ex.GetBaseException().Message}");
            return null;
        }
    }

    public static string HostOf(string unc) => unc.TrimStart('\\').Split('\\', 2)[0];
    public static string ShareOf(string unc) { var p = unc.TrimStart('\\').Split('\\'); return p.Length > 1 ? p[1] : ""; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var code = WNetCancelConnection2W(_remote, 0, true);
        if (code != 0 && code != ERROR_NOT_CONNECTED) EngineLog.Debug($"Disconnecting {_remote}: {code}");
    }

    // ---- Win32 ----

    private const int RESOURCETYPE_DISK = 1;
    private const int CONNECT_TEMPORARY = 0x4;
    private const int ERROR_BAD_NETPATH = 53;
    private const int ERROR_BAD_NET_NAME = 67;
    private const int ERROR_ALREADY_ASSIGNED = 85;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;
    private const int ERROR_NOT_CONNECTED = 2250;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(ref NETRESOURCE netResource, string? password, string? userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, int flags, bool force);
}
