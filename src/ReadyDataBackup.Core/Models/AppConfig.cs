using System.Text.Json.Serialization;

namespace ReadyDataBackup.Core.Models;

public enum BackupMode
{
    /// <summary>Destination becomes an exact copy of the source (robocopy /MIR). Removed files are versioned, not lost.</summary>
    Mirror,
    /// <summary>New and changed files are copied; nothing is ever removed from the destination (robocopy /E).</summary>
    Additive,
}

public enum NotifyLevel { Info = 0, Success = 1, Warning = 2, Error = 3 }

public enum WebhookKind { Ntfy, Discord, GenericJson }

/// <summary>Desktop app colour theme. System follows the Windows light/dark setting.</summary>
public enum AppTheme { System, Light, Grey, MediumGrey, DarkGrey, Dark }

public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;
    public List<BackupJob> Jobs { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();
    public MonitorSettings Monitor { get; set; } = new();
    public GeneralSettings General { get; set; } = new();
    public RemoteSettings Remote { get; set; } = new();
    public CompanionSettings Companions { get; set; } = new();

    public AppConfig Clone() => Storage.Json.Clone(this);

    public BackupJob? FindJob(string id) => Jobs.FirstOrDefault(j => string.Equals(j.Id, id, StringComparison.OrdinalIgnoreCase));
}

public sealed class BackupJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "New backup job";
    public bool Enabled { get; set; } = true;

    public string SourcePath { get; set; } = "";
    public string DestinationPath { get; set; } = "";

    /// <summary>File (relative to the source root) that must exist before anything runs. Proves the right drive is mounted.</summary>
    public string? SourceMarker { get; set; }

    /// <summary>File (relative to the destination root) that must exist before anything runs.</summary>
    public string? DestinationMarker { get; set; }

    public BackupMode Mode { get; set; } = BackupMode.Mirror;

    public List<string> ExcludeDirs { get; set; } = ["System Volume Information", "$RECYCLE.BIN"];
    public List<string> ExcludeFiles { get; set; } = ["Thumbs.db"];

    public CopyOptions Copy { get; set; } = new();
    public VersioningOptions Versioning { get; set; } = new();
    public SafetyOptions Safety { get; set; } = new();
    public VerifyOptions Verify { get; set; } = new();
    public ScheduleOptions Schedule { get; set; } = new();
    public AlertOptions Alerts { get; set; } = new();

    /// <summary>Only these files (plain names in the source folder) are backed up. Empty = the whole folder tree.</summary>
    public List<string> IncludeFiles { get; set; } = new();

    /// <summary>Set when the source is a folder shared by Ready Data Backup Companion on another PC.</summary>
    public NetworkSource? Network { get; set; }

    [JsonIgnore] public bool IsNetworkSource => Network != null;

    /// <summary>The source as people know it: "OFFICE-PC: C:\Users\Ann\Documents" for another PC's folder, else the path.</summary>
    [JsonIgnore] public string SourceDisplay => Network != null
        ? $"{Network.Computer}: {Network.LocalPath}" + (IncludeFiles.Count > 0 ? $" ({IncludeFiles.Count} file{(IncludeFiles.Count == 1 ? "" : "s")})" : "")
        : SourcePath;

    public BackupJob Clone() => Storage.Json.Clone(this);

    public override string ToString() => Name;
}

public sealed class CopyOptions
{
    public int Threads { get; set; } = 2;
    public int Retries { get; set; } = 2;
    public int RetryWaitSeconds { get; set; } = 5;
    /// <summary>robocopy /B: read files regardless of permissions (requires admin/SYSTEM).</summary>
    public bool UseBackupMode { get; set; } = true;
    /// <summary>robocopy /COPYALL: also copy NTFS permissions, owner and auditing info.</summary>
    public bool CopySecurity { get; set; } = true;
    /// <summary>robocopy /XJ: skip junctions and symbolic links (prevents loops).</summary>
    public bool SkipJunctions { get; set; } = true;
    public string ExtraArguments { get; set; } = "";
}

public sealed class VersioningOptions
{
    /// <summary>Move files that would be overwritten or deleted into a dated snapshot instead.</summary>
    public bool Enabled { get; set; } = true;
    public int KeepDays { get; set; } = 30;
    /// <summary>Snapshots younger than this are never removed automatically, even to free space (ransomware protection).</summary>
    public int MinimumKeepDays { get; set; } = 7;
    /// <summary>0 = unlimited.</summary>
    public int MaxSizeGB { get; set; } = 0;
    /// <summary>Remove the oldest snapshots (older than MinimumKeepDays) when free space drops below this percentage.</summary>
    public int MinFreeSpacePercent { get; set; } = 5;
}

public sealed class SafetyOptions
{
    public bool Enabled { get; set; } = true;
    public double MaxDeletePercent { get; set; } = 5;
    public double MaxChangePercent { get; set; } = 15;
    /// <summary>Percent thresholds only apply once at least this many files are affected.</summary>
    public int MinAffectedFiles { get; set; } = 250;
    /// <summary>Absolute cap on deletions per run. 0 = off.</summary>
    public int MaxDeletedFiles { get; set; } = 0;
}

public sealed class VerifyOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Random files copied in this run that get a SHA-256 comparison.</summary>
    public int NewFileSamples { get; set; } = 40;
    /// <summary>Random files from the whole backup that get a SHA-256 comparison (detects silent corruption).</summary>
    public int ExistingFileSamples { get; set; } = 20;
    public int MaxGBPerRun { get; set; } = 10;
}

public sealed class ScheduleOptions
{
    public bool Enabled { get; set; } = true;
    public List<string> Times { get; set; } = ["05:30", "17:30"];
    public List<DayOfWeek> Days { get; set; } = [.. Enum.GetValues<DayOfWeek>()];
    public bool WakeComputer { get; set; } = false;
    public bool RunMissedOnStartup { get; set; } = true;
}

public sealed class AlertOptions
{
    /// <summary>Alert when the job has not completed successfully for this long.</summary>
    public int StaleAfterHours { get; set; } = 26;
    public bool AlertWhenDriveMissing { get; set; } = true;
}

public sealed class NotificationSettings
{
    public bool DesktopEnabled { get; set; } = true;
    public NotifyLevel DesktopMinLevel { get; set; } = NotifyLevel.Warning;
    public EmailSettings Email { get; set; } = new();
    public WebhookSettings Webhook { get; set; } = new();
}

public sealed class EmailSettings
{
    public bool Enabled { get; set; }
    public string SmtpHost { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool UseSsl { get; set; } = true;
    public string Username { get; set; } = "";
    /// <summary>DPAPI-protected (machine scope), base64.</summary>
    public string? ProtectedPassword { get; set; }
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public NotifyLevel MinLevel { get; set; } = NotifyLevel.Warning;
}

public sealed class WebhookSettings
{
    public bool Enabled { get; set; }
    public WebhookKind Kind { get; set; } = WebhookKind.Ntfy;
    public string Url { get; set; } = "";
    public NotifyLevel MinLevel { get; set; } = NotifyLevel.Warning;
}

public sealed class MonitorSettings
{
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 60;
    public int DiskTemperatureWarnC { get; set; } = 55;
    public int FreeSpaceWarnPercent { get; set; } = 10;
    public int RemindAfterHours { get; set; } = 24;
    /// <summary>Warnings the user turned off. They come back if the problem gets worse.</summary>
    public List<MutedWarning> Muted { get; set; } = new();
}

/// <summary>A health warning the user turned off.</summary>
public sealed class MutedWarning
{
    public string Key { get; set; } = "";
    /// <summary>For a disk: the problems it had (e.g. hot). A different problem on the same disk still shows.</summary>
    public List<string>? Kinds { get; set; }
    /// <summary>The level it had; it shows again if it becomes worse.</summary>
    public NotifyLevel Level { get; set; }
    public string Title { get; set; } = "";
    public DateTime MutedUtc { get; set; }
}

public sealed class GeneralSettings
{
    /// <summary>Run one job at a time. Jobs that share physical disks thrash when run together.</summary>
    public bool RunJobsSequentially { get; set; } = true;
    public int HistoryRetentionDays { get; set; } = 365;
    public int DetailedLogRetentionDays { get; set; } = 30;
    public bool StartInTrayAtLogon { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    /// <summary>Verbose diagnostic logging (robocopy command lines, web requests, scheduler calls).</summary>
    public bool DebugLogging { get; set; }

    /// <summary>Desktop app theme.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Look for a newer version on GitHub (the desktop app at start and daily, the web dashboard daily).</summary>
    public bool CheckForUpdates { get; set; } = true;
}

/// <summary>
/// A source folder on another PC, shared read-only by Ready Data Backup Companion. The engine signs in to the share
/// with these credentials just before a run and disconnects afterwards.
/// </summary>
public sealed class NetworkSource
{
    public string CompanionId { get; set; } = "";
    /// <summary>The other PC's network name.</summary>
    public string Computer { get; set; } = "";
    /// <summary>Hidden share created by the companion, e.g. RDB-1a2b3c4d$.</summary>
    public string ShareName { get; set; } = "";
    /// <summary>The folder as it is called on the other PC (for display).</summary>
    public string LocalPath { get; set; } = "";
    /// <summary>Local account on the other PC that may read the share, e.g. OFFICE-PC\RDBBackup.</summary>
    public string UserName { get; set; } = "";
    /// <summary>DPAPI-protected (machine scope), base64.</summary>
    public string? ProtectedPassword { get; set; }

    [JsonIgnore] public string UncRoot => $@"\\{Computer}\{ShareName}";
}

/// <summary>Backups of other PCs that run Ready Data Backup Companion.</summary>
public sealed class CompanionSettings
{
    /// <summary>Folder on the backup drive that receives companion backups: &lt;root&gt;\&lt;PC&gt;\&lt;item&gt;.</summary>
    public string DestinationRoot { get; set; } = "";
    /// <summary>Daily time for new companion folders (24-hour HH:mm).</summary>
    public string DefaultTime { get; set; } = "12:30";
    /// <summary>Alert when a companion folder has not been backed up for this long (PCs are often off).</summary>
    public int StaleAfterHours { get; set; } = 72;
}

/// <summary>Web dashboard served by the Ready Data Backup service, for checking and controlling backups from another device.</summary>
public sealed class RemoteSettings
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 8740;
    /// <summary>HTTPS with a self-signed certificate created on first start. Plain HTTP sends the password unencrypted.</summary>
    public bool UseHttps { get; set; } = true;
    /// <summary>By default only private/LAN addresses may connect, even if the port is forwarded by a router.</summary>
    public bool AllowOutsideLocalNetwork { get; set; }
    /// <summary>PBKDF2 hash (see PasswordHasher). Remote access refuses every sign-in until a password is set.</summary>
    public string? PasswordHash { get; set; }
    public int SessionDays { get; set; } = 30;
}
