using System.Security.AccessControl;
using System.Security.Principal;

namespace ReadyDataBackup.Core.Storage;

/// <summary>
/// All state lives under %ProgramData%\ReadyDataBackup so the SYSTEM-run scheduled tasks and the
/// (elevated) desktop app share one view. Override with the READYDATABACKUP_DATA environment variable.
/// </summary>
public sealed class AppPaths
{
    public const string DataEnvVar = "READYDATABACKUP_DATA";

    public AppPaths(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public static AppPaths Default
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(DataEnvVar);
            if (!string.IsNullOrWhiteSpace(overridden)) return new AppPaths(overridden);
            return new AppPaths(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReadyDataBackup"));
        }
    }

    public bool IsDefaultLocation => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DataEnvVar));

    public string Root { get; }
    public string ConfigFile => Path.Combine(Root, "config.json");
    /// <summary>Daily copies of config.json and safety copies taken before an import (last 30 kept).</summary>
    public string ConfigBackupsDir => Path.Combine(Root, "config-backups");
    public string RunsDir => Path.Combine(Root, "runs");
    public string StateDir => Path.Combine(Root, "state");
    public string StatusDir => Path.Combine(Root, "status");
    public string ControlDir => Path.Combine(Root, "control");
    public string LocksDir => Path.Combine(Root, "locks");
    public string LogsDir => Path.Combine(Root, "logs");
    public string EventsFile => Path.Combine(Root, "events.jsonl");
    public string AlertsFile => Path.Combine(StateDir, "alerts.json");
    public string MonitorReportFile => Path.Combine(StateDir, "monitor.json");
    /// <summary>Jobs added or changed in the desktop app but not saved yet.</summary>
    public string JobDraftsFile => Path.Combine(StateDir, "job-drafts.json");

    public string JobStateFile(string jobId) => Path.Combine(StateDir, $"job-{jobId}.json");
    public string LiveStatusFile(string jobId) => Path.Combine(StatusDir, $"job-{jobId}.json");
    public string CancelFile(string jobId) => Path.Combine(ControlDir, $"job-{jobId}.cancel");
    public string ApprovalFile(string jobId) => Path.Combine(ControlDir, $"job-{jobId}.approve.json");
    public string ManualMarkerFile(string jobId) => Path.Combine(ControlDir, $"job-{jobId}.manual");
    public string JobLockFile(string jobId) => Path.Combine(LocksDir, $"job-{jobId}.lock");
    public string GlobalLockFile => Path.Combine(LocksDir, "disk-io.lock");
    public string PauseFile => Path.Combine(StateDir, "pause.json");
    public string WebDir => Path.Combine(Root, "web");
    public string CertificateFile => Path.Combine(WebDir, "server.pfx");

    public void EnsureCreated()
    {
        foreach (var d in new[] { Root, RunsDir, StateDir, StatusDir, ControlDir, LocksDir, LogsDir })
            Directory.CreateDirectory(d);
    }

    /// <summary>
    /// Restricts the data folder to Administrators and SYSTEM. The scheduled engine runs as SYSTEM using this
    /// configuration, so ordinary users must not be able to edit it (or read the protected SMTP password).
    /// </summary>
    public bool TryHardenPermissions(out string? error)
    {
        error = null;
        if (!IsDefaultLocation) return true;
        try
        {
            var di = new DirectoryInfo(Root);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            var current = di.GetAccessControl();
            var currentSddl = current.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var wantedSddl = sec.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            if (!string.Equals(currentSddl, wantedSddl, StringComparison.Ordinal))
                di.SetAccessControl(sec);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
