using System.Text.Json;
using System.Text.RegularExpressions;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Core.Storage;

/// <summary>What "Export settings" writes: every backup job and setting, without passwords.</summary>
public sealed class SettingsFile
{
    public const string FormatName = "ReadyDataBackup.Settings";
    public const int CurrentFormatVersion = 1;

    public string Format { get; set; } = FormatName;
    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public DateTime ExportedUtc { get; set; }
    public string Machine { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string Note { get; set; } = "";
    public AppConfig Config { get; set; } = new();
}

/// <summary>Shown to the user before an import is applied.</summary>
public sealed class ImportSummary
{
    public string Machine { get; set; } = "";
    public DateTime? ExportedUtc { get; set; }
    public string? AppVersion { get; set; }
    public List<string> Jobs { get; set; } = new();
    public List<string> CurrentJobs { get; set; } = new();
    /// <summary>Jobs running now. Jobs can't be replaced until they finish.</summary>
    public List<string> RunningJobs { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Export and import of the whole configuration. Passwords never leave the computer: the e-mail password and the
/// web access password hash are stripped on export, and an import keeps the ones already set. Web access settings
/// (port, HTTPS, network) are exported for reference but never imported, so an import can't lock you out of the
/// dashboard you are using.
/// </summary>
public static class SettingsTransfer
{
    private static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,40}$", RegexOptions.CultureInvariant);
    private const int KeepBackups = 30;

    public static string SuggestedFileName => $"ReadyDataBackup-settings-{Environment.MachineName}-{DateTime.Now:yyyy-MM-dd}.json";

    public static string Export(AppConfig config, string appVersion)
    {
        var copy = config.Clone();
        copy.Notifications.Email.ProtectedPassword = null;
        copy.Remote.PasswordHash = null;
        foreach (var job in copy.Jobs.Where(j => j.Network != null)) job.Network!.ProtectedPassword = null;
        var file = new SettingsFile
        {
            ExportedUtc = DateTime.UtcNow,
            Machine = Environment.MachineName,
            AppVersion = appVersion,
            Note = "Ready Data Backup settings and backup jobs. Passwords are not included: importing keeps the e-mail " +
                   "and web access passwords already set on the computer you import into. Web access settings are not imported.",
            Config = copy,
        };
        return Json.Serialize(file);
    }

    /// <summary>Reads an exported settings file, or a plain config.json (for example one from the config-backups folder).</summary>
    public static SettingsFile Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("The file is empty.");
        SettingsFile file;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException(NotASettingsFile);
            if (Property(doc.RootElement, "Format") is { } format)
            {
                if (format.ValueKind != JsonValueKind.String || format.GetString() != SettingsFile.FormatName)
                    throw new InvalidDataException(NotASettingsFile);
                file = Json.Deserialize<SettingsFile>(text) ?? throw new InvalidDataException(NotASettingsFile);
                if (file.FormatVersion > SettingsFile.CurrentFormatVersion)
                    throw new InvalidDataException("This settings file was made by a newer version of Ready Data Backup. Update this computer first.");
                if (file.Config == null) throw new InvalidDataException(NotASettingsFile);
            }
            else if (Property(doc.RootElement, "Jobs") != null && Property(doc.RootElement, "SchemaVersion") != null)
            {
                file = new SettingsFile { Config = Json.Deserialize<AppConfig>(text) ?? throw new InvalidDataException(NotASettingsFile) };
            }
            else throw new InvalidDataException(NotASettingsFile);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The file could not be read as Ready Data Backup settings: {ex.Message}");
        }

        ConfigStore.Normalize(file.Config);
        // Job ids end up in file names, so only simple ones are accepted; duplicates get a fresh id.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in file.Config.Jobs)
        {
            if (string.IsNullOrWhiteSpace(job.Id) || !SafeId.IsMatch(job.Id) || !seen.Add(job.Id))
            {
                job.Id = new BackupJob().Id;
                seen.Add(job.Id);
            }
        }
        return file;
    }

    private const string NotASettingsFile = "This is not a Ready Data Backup settings file. Use a file made with Export settings.";

    private static JsonElement? Property(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    public static ImportSummary Preview(SettingsFile file, AppConfig current, AppPaths paths)
    {
        var s = new ImportSummary
        {
            Machine = file.Machine,
            ExportedUtc = file.ExportedUtc == default ? null : file.ExportedUtc,
            AppVersion = string.IsNullOrEmpty(file.AppVersion) ? null : file.AppVersion,
            Jobs = file.Config.Jobs.Select(j => j.Name).ToList(),
            CurrentJobs = current.Jobs.Select(j => j.Name).ToList(),
        };
        var history = new HistoryStore(paths);
        foreach (var job in current.Jobs)
            if (history.ReadActiveStatus(job.Id) != null) s.RunningJobs.Add(job.Name);

        if (!string.IsNullOrEmpty(file.Machine) && !string.Equals(file.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            s.Warnings.Add($"These settings come from {file.Machine}. Check the drive letters and folders of every job before the next scheduled run.");
        foreach (var job in file.Config.Jobs)
        {
            foreach (var e in JobValidator.Validate(job, file.Config.Jobs).Errors)
                s.Warnings.Add($"{job.Name}: {e}");
            foreach (var (path, label) in new[] { (job.SourcePath, "source"), (job.DestinationPath, "destination") })
            {
                // Another PC's share is only connected during a run (and checking it can stall while that PC is off).
                if (label == "source" && job.Network != null) continue;
                var dir = PathUtil.NormalizeDir(path);
                if (dir.Length > 0 && Path.IsPathFullyQualified(dir) && !Directory.Exists(dir))
                    s.Warnings.Add($"{job.Name}: the {label} {dir} doesn't exist on this computer right now.");
            }
        }
        return s;
    }

    /// <summary>
    /// Applies an imported file to <paramref name="target"/> (the latest configuration, inside ConfigStore.Update).
    /// </summary>
    public static void Apply(AppConfig target, SettingsFile file, bool jobs, bool settings)
    {
        var src = file.Config.Clone();
        if (jobs)
        {
            // Other PCs' sign-ins aren't in an export; keep the ones this computer already has for the same job.
            foreach (var job in src.Jobs.Where(j => j.Network != null))
            {
                var current = target.Jobs.FirstOrDefault(t => t.Id == job.Id)?.Network;
                if (string.IsNullOrEmpty(job.Network!.ProtectedPassword) || SecretProtector.Unprotect(job.Network.ProtectedPassword) == null)
                    job.Network.ProtectedPassword = current != null && string.Equals(current.Computer, job.Network.Computer, StringComparison.OrdinalIgnoreCase)
                        ? current.ProtectedPassword : null;
            }
            target.Jobs = src.Jobs;
        }
        if (settings)
        {
            var keepPassword = target.Notifications.Email.ProtectedPassword;
            // A plain config.json backup from this computer carries a usable protected password; anything else doesn't.
            var filePassword = src.Notifications.Email.ProtectedPassword;
            target.Notifications = src.Notifications;
            target.Notifications.Email.ProtectedPassword =
                !string.IsNullOrEmpty(filePassword) && SecretProtector.Unprotect(filePassword) != null ? filePassword : keepPassword;
            target.Monitor = src.Monitor;
            target.General = src.General;
            target.Companions = src.Companions;
        }
    }

    /// <summary>Copies the current config.json into the config-backups folder; returns the copy's path (null if there was nothing to copy).</summary>
    public static string? SaveSafetyCopy(AppPaths paths, string reason)
    {
        if (!File.Exists(paths.ConfigFile)) return null;
        Directory.CreateDirectory(paths.ConfigBackupsDir);
        var target = Path.Combine(paths.ConfigBackupsDir, $"config-{reason}-{DateTime.Now:yyyy-MM-dd-HHmmss}.json");
        File.Copy(paths.ConfigFile, target, overwrite: true);
        Prune(paths);
        return target;
    }

    /// <summary>Keeps one copy of the configuration per day (taken before the first change of the day).</summary>
    internal static void DailyCopy(AppPaths paths)
    {
        try
        {
            if (!File.Exists(paths.ConfigFile)) return;
            var daily = Path.Combine(paths.ConfigBackupsDir, $"config-{DateTime.Now:yyyy-MM-dd}.json");
            if (File.Exists(daily)) return;
            Directory.CreateDirectory(paths.ConfigBackupsDir);
            File.Copy(paths.ConfigFile, daily);
            Prune(paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EngineLog.Debug("Daily configuration copy skipped: " + ex.Message);
        }
    }

    private static void Prune(AppPaths paths)
    {
        foreach (var old in new DirectoryInfo(paths.ConfigBackupsDir).GetFiles("config-*.json")
                     .OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepBackups))
        {
            try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
