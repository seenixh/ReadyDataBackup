using ReadyDataBackup.Core.Models;

namespace ReadyDataBackup.Core.Storage;

public sealed class ConfigStore
{
    private readonly AppPaths _paths;

    public ConfigStore(AppPaths paths) => _paths = paths;

    public bool Exists => File.Exists(_paths.ConfigFile);

    public AppConfig Load()
    {
        try
        {
            var cfg = Json.Read<AppConfig>(_paths.ConfigFile);
            if (cfg != null) return Normalize(cfg);
        }
        catch (Exception ex)
        {
            Util.EngineLog.Error("config.json could not be read; trying the backup copy", ex);
        }

        var backup = Json.TryRead<AppConfig>(_paths.ConfigFile + ".bak");
        return Normalize(backup ?? new AppConfig());
    }

    public void Save(AppConfig config)
    {
        _paths.EnsureCreated();
        List<BackupJob>? before = [];
        if (File.Exists(_paths.ConfigFile))
        {
            before = ReadJobs();
            try { File.Copy(_paths.ConfigFile, _paths.ConfigFile + ".bak", overwrite: true); }
            catch (IOException) { /* best effort */ }
            SettingsTransfer.DailyCopy(_paths);
        }
        Json.WriteAtomic(_paths.ConfigFile, config);
        LogJobChanges(before, config.Jobs);
    }

    private List<BackupJob>? ReadJobs()
    {
        try { return Json.TryRead<AppConfig>(_paths.ConfigFile) is { } old ? Normalize(old).Jobs : null; }
        catch (Exception) { return null; }
    }

    /// <summary>Every job added, changed or deleted goes in the log, whichever app or page did it.</summary>
    private static void LogJobChanges(List<BackupJob>? before, List<BackupJob> after)
    {
        if (before == null) return;
        try
        {
            foreach (var line in JobChanges.Describe(before, after)) Util.EngineLog.Info(line);
        }
        catch (Exception ex) { Util.EngineLog.Warn("Couldn't describe the job changes: " + ex.Message); }
    }

    /// <summary>
    /// Read-modify-write under a cross-process lock: loads the latest config from disk, applies the change and saves.
    /// The desktop app and the background service both edit the config, so neither may save a stale copy.
    /// </summary>
    public AppConfig Update(Action<AppConfig> change)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        Util.FileLock? lck;
        while ((lck = Util.FileLock.TryAcquire(Path.Combine(_paths.LocksDir, "config.lock"))) == null)
        {
            if (DateTime.UtcNow > deadline) throw new IOException("The configuration is locked by another Ready Data Backup process. Try again.");
            Thread.Sleep(50);
        }
        using (lck)
        {
            var cfg = Load();
            change(cfg);
            Save(cfg);
            return cfg;
        }
    }

    public DateTime LastWriteUtc => File.Exists(_paths.ConfigFile) ? File.GetLastWriteTimeUtc(_paths.ConfigFile) : DateTime.MinValue;

    internal static AppConfig Normalize(AppConfig cfg)
    {
        cfg.Jobs ??= new();
        foreach (var j in cfg.Jobs)
        {
            j.ExcludeDirs ??= new();
            j.ExcludeFiles ??= new();
            j.Copy ??= new();
            j.Versioning ??= new();
            j.Safety ??= new();
            j.Verify ??= new();
            j.Schedule ??= new();
            j.Schedule.Times ??= new();
            j.Schedule.Days ??= new();
            j.Alerts ??= new();
            j.IncludeFiles ??= new();
        }
        cfg.Notifications ??= new();
        cfg.Notifications.Email ??= new();
        cfg.Notifications.Webhook ??= new();
        cfg.Monitor ??= new();
        cfg.Monitor.Muted ??= new();
        cfg.General ??= new();
        cfg.Remote ??= new();
        cfg.Companions ??= new();
        return cfg;
    }
}
