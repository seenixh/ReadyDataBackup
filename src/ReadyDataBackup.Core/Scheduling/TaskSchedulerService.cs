using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Xml.Linq;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Scheduling;

public sealed class ScheduledTaskInfo
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool Enabled { get; init; }
    public string State { get; init; } = "";
    public DateTime? LastRun { get; init; }
    public int LastResult { get; init; }
    public DateTime? NextRun { get; init; }
    public string Action { get; init; } = "";
    public string RunAs { get; init; } = "";

    public string LastResultText => LastRun == null ? "—" : LastResult switch
    {
        0 => "OK",
        0x41301 => "Running",
        0x41303 => "Not yet run",
        1 => "Warning (1)",
        2 => "Failed (2)",
        3 => "Safety hold (3)",
        _ => $"0x{LastResult:X}",
    };
}

/// <summary>
/// Windows Task Scheduler integration. Tasks are registered with schtasks.exe from generated XML (SYSTEM principal,
/// highest privileges, runs whether or not anyone is logged on) and read back through the Task Scheduler COM API.
/// </summary>
public static class TaskSchedulerService
{
    public const string FolderName = "Ready Data Backup";
    public const string MonitorTaskName = "Health monitor";
    private const string TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static string JobTaskName(BackupJob job) => $"Backup - {Sanitize(job.Name)} [{job.Id}]";
    public static string TrayTaskName(string user) => $"Tray app ({Sanitize(user.Split('\\').Last())})";
    public static string FullPath(string name) => $"\\{FolderName}\\{name}";

    private static string Sanitize(string s)
    {
        var bad = "\\/:*?\"<>|[]";
        var cleaned = new string(s.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    // ---- Sync --------------------------------------------------------------------------------

    /// <summary>Makes the task folder match the configuration. Returns a human-readable log of what changed.</summary>
    public static List<string> SyncAll(AppConfig cfg, string exePath, string? trayUser)
    {
        var log = new List<string>();
        var desired = new Dictionary<string, (string Xml, bool System)>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in cfg.Jobs.Where(j => j.Enabled && j.Schedule.Enabled && j.Schedule.Times.Count > 0))
            desired[JobTaskName(job)] = (BuildJobXml(job, exePath), true);
        if (cfg.Monitor.Enabled)
            desired[MonitorTaskName] = (BuildMonitorXml(cfg.Monitor, exePath), true);
        if (cfg.General.StartInTrayAtLogon && !string.IsNullOrWhiteSpace(trayUser))
            desired[TrayTaskName(trayUser)] = (BuildTrayXml(trayUser, exePath), false);

        foreach (var (name, (xml, system)) in desired)
        {
            try
            {
                Register(name, xml, system);
                log.Add($"Installed task '{name}'.");
            }
            catch (Exception ex)
            {
                log.Add($"ERROR installing '{name}': {ex.Message}");
            }
        }

        var currentTrayTask = trayUser != null ? TrayTaskName(trayUser) : null;
        foreach (var existing in ListOurTasks())
        {
            if (desired.ContainsKey(existing.Name)) continue;
            // Leave other users' tray tasks alone.
            if (existing.Name.StartsWith("Tray app (", StringComparison.Ordinal) &&
                !string.Equals(existing.Name, currentTrayTask, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                Delete(existing.Name);
                log.Add($"Removed task '{existing.Name}'.");
            }
            catch (Exception ex)
            {
                log.Add($"ERROR removing '{existing.Name}': {ex.Message}");
            }
        }
        return log;
    }

    public static void Register(string name, string xml, bool runAsSystem)
    {
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"bs-task-{Guid.NewGuid():N}.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        try
        {
            var args = new List<string> { "/Create", "/TN", FullPath(name), "/XML", tmp, "/F" };
            if (runAsSystem) args.AddRange(["/RU", "SYSTEM"]);
            RunSchtasks(args);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public static void Delete(string name) => RunSchtasks(["/Delete", "/TN", FullPath(name), "/F"]);

    public static void RemoveAll()
    {
        foreach (var t in ListOurTasks())
            try { Delete(t.Name); } catch (Exception ex) { EngineLog.Warn($"Could not delete task {t.Name}: {ex.Message}"); }
    }

    public static bool RunJobTask(string jobId)
    {
        var task = ListOurTasks().FirstOrDefault(t => t.Name.EndsWith($"[{jobId}]", StringComparison.OrdinalIgnoreCase));
        if (task == null) return false;
        RunSchtasks(["/Run", "/TN", task.Path]);
        return true;
    }

    public static void SetEnabled(string taskPath, bool enabled) =>
        RunSchtasks(["/Change", "/TN", taskPath, enabled ? "/ENABLE" : "/DISABLE"]);

    private static string RunSchtasks(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException((stderr + " " + stdout).Trim().Replace("ERROR: ", ""));
        return stdout;
    }

    // ---- Read --------------------------------------------------------------------------------

    public static List<ScheduledTaskInfo> ListOurTasks()
    {
        var result = new List<ScheduledTaskInfo>();
        try
        {
            dynamic svc = Connect();
            dynamic folder;
            try { folder = svc.GetFolder("\\" + FolderName); }
            catch { return result; }
            List<ScheduledTaskInfo> tasks = ReadTasks((object)folder);
            result.AddRange(tasks);
        }
        catch (Exception ex)
        {
            EngineLog.Warn("Could not list scheduled tasks: " + ex.Message);
        }
        return result;
    }

    public static ScheduledTaskInfo? FindJobTask(string jobId) =>
        ListOurTasks().FirstOrDefault(t => t.Name.EndsWith($"[{jobId}]", StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds pre-existing scheduled tasks that run robocopy directly or through a batch file (e.g. the old scripts).</summary>
    public static List<ScheduledTaskInfo> FindLegacyRobocopyTasks()
    {
        var result = new List<ScheduledTaskInfo>();
        try
        {
            dynamic svc = Connect();
            Walk((object)svc.GetFolder("\\"));
        }
        catch (Exception ex)
        {
            EngineLog.Warn("Legacy task scan failed: " + ex.Message);
        }
        return result;

        void Walk(object folderObj)
        {
            dynamic folder = folderObj;
            string path = folder.Path;
            if (path.StartsWith("\\Microsoft", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("\\" + FolderName, StringComparison.OrdinalIgnoreCase)) return;
            List<ScheduledTaskInfo> tasks = ReadTasks(folderObj);
            foreach (var t in tasks)
                if (LooksLikeRobocopyTask(t.Action)) result.Add(t);
            dynamic subs = folder.GetFolders(0);
            int count = subs.Count;
            for (var i = 1; i <= count; i++) Walk((object)subs[i]);
        }
    }

    private static List<ScheduledTaskInfo> ReadTasks(object folderObj)
    {
        dynamic folder = folderObj;
        var list = new List<ScheduledTaskInfo>();
        dynamic tasks = folder.GetTasks(1); // include hidden
        int count = tasks.Count;
        for (var i = 1; i <= count; i++)
        {
            try
            {
                dynamic t = tasks[i];
                string xml = t.Xml;
                var (action, runAs) = DescribeXml(xml);
                DateTime last = t.LastRunTime;
                DateTime next = t.NextRunTime;
                int state = t.State;
                list.Add(new ScheduledTaskInfo
                {
                    Name = t.Name,
                    Path = t.Path,
                    Enabled = t.Enabled,
                    State = state switch { 1 => "Disabled", 2 => "Queued", 3 => "Ready", 4 => "Running", _ => "Unknown" },
                    LastRun = last.Year < 2000 ? null : last,
                    LastResult = t.LastTaskResult,
                    NextRun = next.Year < 2000 ? null : next,
                    Action = action,
                    RunAs = runAs,
                });
            }
            catch (Exception ex)
            {
                EngineLog.Warn("Could not read a scheduled task: " + ex.Message);
            }
        }
        return list;
    }

    private static (string Action, string RunAs) DescribeXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = TaskNs;
            var actions = doc.Descendants(ns + "Exec")
                .Select(e => $"{e.Element(ns + "Command")?.Value} {e.Element(ns + "Arguments")?.Value}".Trim());
            var user = doc.Descendants(ns + "Principal").FirstOrDefault()?.Element(ns + "UserId")?.Value ?? "";
            if (user == "S-1-5-18") user = "SYSTEM";
            return (string.Join(" && ", actions), user);
        }
        catch { return ("", ""); }
    }

    public static bool LooksLikeRobocopyTask(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return false;
        var expanded = Environment.ExpandEnvironmentVariables(action);
        if (expanded.Contains("robocopy", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var token in RobocopyCommandTokens(expanded))
        {
            if (!(token.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || token.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var fi = new FileInfo(token);
                if (fi.Exists && fi.Length < 1_000_000 && File.ReadAllText(fi.FullName).Contains("robocopy", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static IEnumerable<string> RobocopyCommandTokens(string s)
    {
        foreach (var t in Robocopy.RobocopyCommand.SplitArguments(s)) yield return t;
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler service is not available.");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        return svc;
    }

    /// <summary>Validates task XML against the Task Scheduler schema without registering anything.</summary>
    public static string? ValidateXml(string xml)
    {
        try
        {
            dynamic svc = Connect();
            dynamic def = svc.NewTask(0);
            def.XmlText = xml;
            return null;
        }
        catch (COMException ex) { return ex.Message; }
        catch (Exception ex) { return ex.Message; }
    }

    // ---- XML ---------------------------------------------------------------------------------

    public static string BuildJobXml(BackupJob job, string exePath)
    {
        var triggers = new StringBuilder();
        var days = job.Schedule.Days.Distinct().ToList();
        var everyDay = days.Count == 0 || days.Count == 7;
        foreach (var time in job.Schedule.Times.Select(ParseTime).Where(t => t.HasValue).Select(t => t!.Value).Distinct())
        {
            var start = new DateTime(2024, 1, 1).Add(time).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            triggers.Append("    <CalendarTrigger>\n");
            triggers.Append($"      <StartBoundary>{start}</StartBoundary>\n      <Enabled>true</Enabled>\n");
            if (everyDay)
            {
                triggers.Append("      <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>\n");
            }
            else
            {
                triggers.Append("      <ScheduleByWeek><DaysOfWeek>");
                foreach (var d in days.OrderBy(d => d)) triggers.Append($"<{d}/>");
                triggers.Append("</DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>\n");
            }
            triggers.Append("    </CalendarTrigger>\n");
        }

        return Wrap(
            description: $"Ready Data Backup job '{job.Name}': {job.SourceDisplay} → {job.DestinationPath}",
            triggers: triggers.ToString(),
            principal: SystemPrincipal,
            settings: Settings(startWhenAvailable: job.Schedule.RunMissedOnStartup, wake: job.Schedule.WakeComputer, limit: "PT72H", priority: 5),
            exePath: exePath,
            arguments: $"--run-job {job.Id}");
    }

    public static string BuildMonitorXml(MonitorSettings m, string exePath)
    {
        var minutes = Math.Clamp(m.IntervalMinutes, 5, 1440);
        var triggers =
            "    <TimeTrigger>\n" +
            $"      <Repetition><Interval>PT{minutes}M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>\n" +
            "      <StartBoundary>2024-01-01T00:07:00</StartBoundary>\n      <Enabled>true</Enabled>\n" +
            "    </TimeTrigger>\n" +
            "    <BootTrigger>\n      <Enabled>true</Enabled>\n      <Delay>PT10M</Delay>\n    </BootTrigger>\n";
        return Wrap("Ready Data Backup health monitor: drive health, missing drives and overdue backups.",
            triggers, SystemPrincipal, Settings(startWhenAvailable: true, wake: false, limit: "PT1H", priority: 7),
            exePath, "--monitor");
    }

    public static string BuildTrayXml(string user, string exePath)
    {
        var u = SecurityElement.Escape(user);
        var triggers = $"    <LogonTrigger>\n      <Enabled>true</Enabled>\n      <UserId>{u}</UserId>\n      <Delay>PT20S</Delay>\n    </LogonTrigger>\n";
        var principal = $"    <Principal id=\"Author\">\n      <UserId>{u}</UserId>\n      <LogonType>InteractiveToken</LogonType>\n      <RunLevel>HighestAvailable</RunLevel>\n    </Principal>\n";
        return Wrap("Starts the Ready Data Backup tray icon at logon (status and desktop notifications).",
            triggers, principal, Settings(startWhenAvailable: false, wake: false, limit: "PT0S", priority: 7), exePath, "--tray");
    }

    private const string SystemPrincipal =
        "    <Principal id=\"Author\">\n      <UserId>S-1-5-18</UserId>\n      <RunLevel>HighestAvailable</RunLevel>\n    </Principal>\n";

    private static string Settings(bool startWhenAvailable, bool wake, string limit, int priority) =>
        "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
        "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
        "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
        "    <AllowHardTerminate>true</AllowHardTerminate>\n" +
        $"    <StartWhenAvailable>{B(startWhenAvailable)}</StartWhenAvailable>\n" +
        "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\n" +
        "    <IdleSettings>\n      <StopOnIdleEnd>false</StopOnIdleEnd>\n      <RestartOnIdle>false</RestartOnIdle>\n    </IdleSettings>\n" +
        "    <AllowStartOnDemand>true</AllowStartOnDemand>\n" +
        "    <Enabled>true</Enabled>\n" +
        "    <Hidden>false</Hidden>\n" +
        "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\n" +
        $"    <WakeToRun>{B(wake)}</WakeToRun>\n" +
        $"    <ExecutionTimeLimit>{limit}</ExecutionTimeLimit>\n" +
        $"    <Priority>{priority}</Priority>\n";

    private static string Wrap(string description, string triggers, string principal, string settings, string exePath, string arguments) =>
        "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
        $"<Task version=\"1.4\" xmlns=\"{TaskNs}\">\n" +
        "  <RegistrationInfo>\n" +
        $"    <Author>Ready Data Backup</Author>\n    <Description>{SecurityElement.Escape(description)}</Description>\n" +
        "  </RegistrationInfo>\n" +
        $"  <Triggers>\n{triggers}  </Triggers>\n" +
        $"  <Principals>\n{principal}  </Principals>\n" +
        $"  <Settings>\n{settings}  </Settings>\n" +
        "  <Actions Context=\"Author\">\n    <Exec>\n" +
        $"      <Command>\"{SecurityElement.Escape(exePath)}\"</Command>\n" +
        $"      <Arguments>{SecurityElement.Escape(arguments)}</Arguments>\n" +
        $"      <WorkingDirectory>{SecurityElement.Escape(System.IO.Path.GetDirectoryName(exePath) ?? "")}</WorkingDirectory>\n" +
        "    </Exec>\n  </Actions>\n" +
        "</Task>\n";

    private static string B(bool b) => b ? "true" : "false";

    public static TimeSpan? ParseTime(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string[] formats = ["H:mm", "HH:mm", "h:mm tt", "h:mmtt", "htt", "h tt"];
        if (DateTime.TryParseExact(s.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt.TimeOfDay;
        return null;
    }

    /// <summary>The most recent scheduled time at or before <paramref name="fromLocal"/> (looks back up to 8 days).</summary>
    public static DateTime? PreviousRunLocal(BackupJob job, DateTime? fromLocal = null)
    {
        if (!job.Enabled || !job.Schedule.Enabled) return null;
        var times = job.Schedule.Times.Select(ParseTime).Where(t => t.HasValue).Select(t => t!.Value).OrderByDescending(t => t).ToList();
        if (times.Count == 0) return null;
        var days = job.Schedule.Days.Count == 0 ? Enum.GetValues<DayOfWeek>().ToList() : job.Schedule.Days;
        var now = fromLocal ?? DateTime.Now;
        for (var d = 0; d < 8; d++)
        {
            var date = now.Date.AddDays(-d);
            if (!days.Contains(date.DayOfWeek)) continue;
            foreach (var t in times)
            {
                var candidate = date.Add(t);
                if (candidate <= now) return candidate;
            }
        }
        return null;
    }

    /// <summary>Next scheduled time for a job based on its configuration (independent of Task Scheduler state).</summary>
    public static DateTime? NextRunLocal(BackupJob job, DateTime? fromLocal = null)
    {
        if (!job.Enabled || !job.Schedule.Enabled) return null;
        var times = job.Schedule.Times.Select(ParseTime).Where(t => t.HasValue).Select(t => t!.Value).OrderBy(t => t).ToList();
        if (times.Count == 0) return null;
        var days = job.Schedule.Days.Count == 0 ? Enum.GetValues<DayOfWeek>().ToList() : job.Schedule.Days;
        var now = fromLocal ?? DateTime.Now;
        for (var d = 0; d < 8; d++)
        {
            var date = now.Date.AddDays(d);
            if (!days.Contains(date.DayOfWeek)) continue;
            foreach (var t in times)
            {
                var candidate = date.Add(t);
                if (candidate > now) return candidate;
            }
        }
        return null;
    }
}
