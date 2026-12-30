using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup;

/// <summary>
/// One executable, three roles:
///   (no args)            desktop app
///   --tray               desktop app started hidden in the notification area (used at logon)
///   --after-update       desktop app opened by Setup after Download and install, on Settings › Updates
///   --run-job ID         headless backup run (used by Task Scheduler, runs as SYSTEM)
///   --monitor            headless health check / alerting (used by Task Scheduler)
///   --service            background Windows service hosting the web dashboard
///   --configure-remote   [--enable|--disable] [--port N]; a new password is read from READYDATABACKUP_WEB_PASSWORD
///   --install-service    installs (or updates) and starts the service, and points scheduled tasks at this exe (installer)
///   --uninstall-service  stops and removes the service and its firewall rule
///   --uninstall          removes the service, firewall rule and every scheduled task (uninstaller; data is kept)
///   --export-settings F  writes all jobs and settings (no passwords) to file F
///   --screenshots DIR    renders every page with demo data (development aid)
/// Exit codes for --run-job: 0 success, 1 warning, 2 failed, 3 safety hold, 4 skipped/cancelled.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string? Arg(string name)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        bool Has(string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (Has("--run-job")) return Headless.RunJob(Arg("--run-job") ?? "", Arg("--trigger"));
        if (Has("--monitor")) return Headless.RunMonitor();
        if (Has("--service")) return Headless.RunService();
        if (Has("--configure-remote"))
            return Headless.ConfigureRemote(Has("--enable") ? true : Has("--disable") ? false : null,
                int.TryParse(Arg("--port"), out var port) ? port : null);
        if (Has("--install-service")) return Headless.Setup("install-service");
        if (Has("--uninstall-service")) return Headless.Setup("uninstall-service");
        if (Has("--uninstall")) return Headless.Setup("uninstall");
        if (Has("--export-settings")) return Headless.ExportSettings(Arg("--export-settings"));
        if (Has("--screenshots")) return UiEntry.RunScreenshots(Arg("--screenshots") ?? Path.Combine(Path.GetTempPath(), "ReadyDataBackupShots"));
        // --after-update: Setup opens the app again after Download and install (Settings › Updates says how it went).
        return UiEntry.RunGui(startHidden: Has("--tray"), afterUpdate: Has("--after-update"));
    }
}

internal static class Headless
{
    public static int RunJob(string jobId, string? triggerArg)
    {
        var paths = AppPaths.Default;
        Prepare(paths, "job");
        try
        {
            var config = new ConfigStore(paths).Load();
            var job = config.FindJob(jobId);
            if (job == null)
            {
                EngineLog.Error($"--run-job: no job with id '{jobId}'");
                return 2;
            }
            if (!job.Enabled && triggerArg == null)
            {
                EngineLog.Info($"Job '{job.Name}' is disabled; scheduled run skipped.");
                return 4;
            }

            var trigger = Enum.TryParse<RunTrigger>(triggerArg, true, out var t) ? t
                : ControlFiles.ConsumeTrigger(paths, job.Id) ?? RunTrigger.Scheduled;
            EngineLog.DebugEnabled = config.General.DebugLogging;
            if (trigger == RunTrigger.Scheduled && JobControl.ReadPause(paths) is { } pause)
            {
                EngineLog.Info($"Scheduled run of '{job.Name}' skipped: backups are paused {pause.Describe()}.");
                return 4;
            }
            var run = new BackupRunner(config, job, paths, trigger).RunAsync().GetAwaiter().GetResult();
            return run.Outcome switch
            {
                RunOutcome.Success => 0,
                RunOutcome.Warning => 1,
                RunOutcome.Failed => 2,
                RunOutcome.SafetyHold => 3,
                _ => 4,
            };
        }
        catch (Exception ex)
        {
            EngineLog.Error("Headless run crashed", ex);
            return 2;
        }
    }

    public static int RunMonitor()
    {
        var paths = AppPaths.Default;
        Prepare(paths, "monitor", logStart: false);
        try
        {
            var config = new ConfigStore(paths).Load();
            EngineLog.DebugEnabled = config.General.DebugLogging;
            if (!config.Monitor.Enabled) return 0;
            var report = new MonitorService(config, paths).RunAndAlertAsync().GetAwaiter().GetResult();
            // What is new or resolved is in the log already; this runs every hour, so the rest is only for debug logging.
            EngineLog.Debug($"Monitor: {report.Findings.Count} finding(s)");
            return report.Findings.Any(f => f.Level >= NotifyLevel.Error) ? 2 : report.Findings.Count > 0 ? 1 : 0;
        }
        catch (Exception ex)
        {
            EngineLog.Error("Monitor crashed", ex);
            return 2;
        }
    }

    public static int RunService()
    {
        var paths = AppPaths.Default;
        Prepare(paths, "service");
        try { EngineLog.DebugEnabled = new ConfigStore(paths).Load().General.DebugLogging; } catch { /* defaults */ }
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ReadyDataBackup.exe");
        return Server.ServiceHost.Run(paths, exe);
    }

    public const string PasswordEnvVar = "READYDATABACKUP_WEB_PASSWORD";

    /// <summary>Used by the installer. The password never appears on a command line.</summary>
    public static int ConfigureRemote(bool? enable, int? port)
    {
        var paths = AppPaths.Default;
        Prepare(paths, "setup");
        var password = Environment.GetEnvironmentVariable(PasswordEnvVar);
        try
        {
            if (port is < 1 or > 65535) throw new ArgumentException("The port must be between 1 and 65535.");
            var hash = string.IsNullOrEmpty(password) ? null : PasswordHasher.Hash(password);
            new ConfigStore(paths).Update(c =>
            {
                if (port is { } p) c.Remote.Port = p;
                if (hash != null) c.Remote.PasswordHash = hash;
                if (enable is { } e) c.Remote.Enabled = e;
            });
            EngineLog.Info($"Web access configured from the command line: enabled={enable?.ToString() ?? "unchanged"}, port={port?.ToString() ?? "unchanged"}, password {(hash != null ? "set" : "unchanged")}");
            return 0;
        }
        catch (Exception ex)
        {
            EngineLog.Error("--configure-remote failed: " + ex.Message);
            return 2;
        }
    }

    /// <summary>Installer and uninstaller steps (need administrator rights). 0 = done, 2 = failed (see the diagnostic log).</summary>
    public static int Setup(string action)
    {
        var paths = AppPaths.Default;
        Prepare(paths, "setup");
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ReadyDataBackup.exe");
        var failed = false;
        void Step(string what, Action step)
        {
            try { step(); }
            catch (Exception ex)
            {
                failed = true;
                EngineLog.Error($"Setup: {what} failed", ex);
                Console.Error.WriteLine($"{what} failed: {ex.Message}");
            }
        }

        switch (action)
        {
            case "install-service":
                Step("Installing the service", () => Server.ServiceSetup.Install(exe));
                // After an upgrade or a move, existing scheduled tasks must run this exe.
                Step("Updating scheduled tasks", () =>
                {
                    var config = new ConfigStore(paths).Load();
                    foreach (var line in Core.Scheduling.TaskSchedulerService.SyncAll(config, exe, trayUser: null).Where(l => l.StartsWith("ERROR")))
                        EngineLog.Warn("Setup: " + line);
                });
                break;
            case "uninstall-service":
                Step("Removing the service", Server.ServiceSetup.Uninstall);
                break;
            case "uninstall":
                Step("Removing the service", Server.ServiceSetup.Uninstall);
                Step("Removing the firewall rule", Server.Firewall.Remove);
                Step("Removing scheduled tasks", Core.Scheduling.TaskSchedulerService.RemoveAll);
                EngineLog.Info($"Uninstall: service, firewall rule and scheduled tasks removed. Data in {paths.Root} was kept.");
                break;
        }
        return failed ? 2 : 0;
    }

    public static int ExportSettings(string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            Console.Error.WriteLine("Usage: ReadyDataBackup.exe --export-settings <file.json>");
            return 2;
        }
        var paths = AppPaths.Default;
        Prepare(paths, "setup");
        try
        {
            var full = Path.GetFullPath(file);
            File.WriteAllText(full, SettingsTransfer.Export(new ConfigStore(paths).Load(), Server.ServiceHost.Version), Json.Utf8NoBom);
            EngineLog.Info($"Settings exported to {full}");
            return 0;
        }
        catch (Exception ex)
        {
            EngineLog.Error("--export-settings failed", ex);
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    internal static void Prepare(AppPaths paths, string role, bool logStart = true)
    {
        paths.EnsureCreated();
        EngineLog.Init(paths.LogsDir, role, logStart);
        if (Elevation.IsElevated && !paths.TryHardenPermissions(out var err))
            EngineLog.Warn("Could not secure the data folder: " + err);
    }
}
