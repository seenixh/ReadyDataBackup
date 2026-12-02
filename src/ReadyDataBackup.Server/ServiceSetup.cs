using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

/// <summary>Installs and controls the "ReadyDataBackup" Windows service (administrator rights required).</summary>
public static class ServiceSetup
{
    private static string Name => ServiceHost.ServiceName;

    /// <summary>Null when the service is not installed.</summary>
    public static ServiceControllerStatus? GetStatus()
    {
        try
        {
            using var sc = new ServiceController(Name);
            return sc.Status;
        }
        catch (InvalidOperationException) { return null; }
    }

    public static string? GetImagePath()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}");
        return key?.GetValue("ImagePath") as string;
    }

    public static string Describe(ServiceControllerStatus? s) => s switch
    {
        null => "Not installed",
        ServiceControllerStatus.Running => "Running",
        ServiceControllerStatus.Stopped => "Stopped",
        ServiceControllerStatus.StartPending => "Starting",
        ServiceControllerStatus.StopPending => "Stopping",
        _ => s.ToString()!,
    };

    /// <summary>Creates the service, or re-points an existing one at <paramref name="exePath"/>; then starts it.</summary>
    public static void Install(string exePath)
    {
        var bin = $"\"{exePath}\" --service";
        if (GetStatus() == null)
        {
            Sc("create", Name, "binPath=", bin, "start=", "delayed-auto", "obj=", "LocalSystem", "DisplayName=", ServiceHost.DisplayName);
            EngineLog.Info($"Installed the {ServiceHost.DisplayName} service ({exePath})");
        }
        else
        {
            Stop();
            Sc("config", Name, "binPath=", bin, "start=", "delayed-auto", "obj=", "LocalSystem", "DisplayName=", ServiceHost.DisplayName);
            EngineLog.Info($"Updated the {ServiceHost.DisplayName} service ({exePath})");
        }
        Sc("description", Name, ServiceHost.Description);
        // Restart automatically after a crash: 10 s, 30 s, then every 60 s; reset the count after a day.
        Sc("failure", Name, "reset=", "86400", "actions=", "restart/10000/restart/30000/restart/60000");
        Sc("failureflag", Name, "1");
        Start();
    }

    public static void Uninstall()
    {
        if (GetStatus() == null) return;
        Stop();
        Sc("delete", Name);
        Firewall.Remove();
        EngineLog.Info($"Removed the {ServiceHost.DisplayName} service");
    }

    public static void Start()
    {
        using var sc = new ServiceController(Name);
        if (sc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending) return;
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }

    public static void Stop()
    {
        using var sc = new ServiceController(Name);
        if (sc.Status is ServiceControllerStatus.Stopped) return;
        if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
    }

    public static void Restart()
    {
        Stop();
        Start();
    }

    private static void Sc(params string[] args)
    {
        var psi = new ProcessStartInfo("sc.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"sc {args[0]} failed (exit {p.ExitCode}): {output.Trim()}");
    }
}
