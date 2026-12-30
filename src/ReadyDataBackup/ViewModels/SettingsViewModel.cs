using System.Collections.ObjectModel;
using System.ServiceProcess;
using System.Text;
using System.Windows.Input;
using Microsoft.Win32;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Notify;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Server;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly AppServices _s;
    private AppConfig _draft;
    private string _status = "";
    private bool _busy;

    public SettingsViewModel(AppServices s, UpdateViewModel updates)
    {
        _s = s;
        Updates = updates;
        _draft = s.Config.Clone();
        SaveCommand = new RelayCommand(Save);
        TestEmailCommand = new AsyncCommand(TestEmailAsync);
        TestWebhookCommand = new AsyncCommand(TestWebhookAsync);
        InstallTasksCommand = new AsyncCommand(InstallTasksAsync, () => !_busy);
        RemoveTasksCommand = new AsyncCommand(RemoveTasksAsync, () => !_busy);
        RefreshTasksCommand = new AsyncCommand(RefreshTasksAsync, () => !_busy);
        DisableLegacyCommand = new AsyncCommand(DisableLegacyAsync);
        RunMonitorCommand = new AsyncCommand(RunMonitorAsync, () => !_busy);
        OpenDataFolderCommand = new RelayCommand(() => AppServices.OpenPath(_s.Paths.Root));
        OpenDiagnosticsCommand = new RelayCommand(() => ShowDiagnostics?.Invoke());
        OpenUrlCommand = new RelayCommand(p => { if (p is string url) AppServices.OpenUrl(url); });
        ServiceActionCommand = new AsyncCommand(ServiceActionAsync, () => !_busy && _s.IsElevated && !_s.DemoMode);
        SaveCertificateCommand = new RelayCommand(SaveCertificate, () => !_s.DemoMode);
        ExportSettingsCommand = new RelayCommand(ExportSettings);
        ImportSettingsCommand = new RelayCommand(ImportSettings, () => !_s.DemoMode);
        OpenConfigBackupsCommand = new RelayCommand(() =>
        {
            Directory.CreateDirectory(_s.Paths.ConfigBackupsDir);
            AppServices.OpenPath(_s.Paths.ConfigBackupsDir);
        });
        InitCompanions();
        InitMove();
        InitWarnings();
    }

    public override string Title => "Settings";
    public override string Glyph => ""; // Settings

    public AppConfig Draft { get => _draft; private set => Set(ref _draft, value); }
    public string? PendingPassword { get; set; }
    public bool HasSavedPassword => !string.IsNullOrEmpty(Draft.Notifications.Email.ProtectedPassword);
    public NotifyLevel[] Levels { get; } = Enum.GetValues<NotifyLevel>();
    public WebhookKind[] WebhookKinds { get; } = Enum.GetValues<WebhookKind>();

    public ObservableCollection<ScheduledTaskInfo> Tasks { get; } = new();
    public ObservableCollection<LegacyTaskItem> LegacyTasks { get; } = new();
    public bool HasLegacyTasks => LegacyTasks.Count > 0;
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }

    public UpdateViewModel Updates { get; }

    /// <summary>Goes to the Diagnostics page, which has the logs.</summary>
    public Action? ShowDiagnostics { get; init; }

    private bool _showUpdates;

    /// <summary>The view scrolls to the Updates card (now, or when it's shown next).</summary>
    public event Action? UpdatesCardRequested;

    public void RequestUpdatesCard()
    {
        _showUpdates = true;
        UpdatesCardRequested?.Invoke();
    }

    public bool TakeUpdatesCardRequest()
    {
        var r = _showUpdates;
        _showUpdates = false;
        return r;
    }
    public string DataFolder => _s.Paths.Root;
    public string ExePath => _s.ExePath;
    public string VersionText => $"Ready Data Backup {ServiceHost.Version} · .NET {Environment.Version} · {(_s.IsElevated ? "running as administrator" : "NOT running as administrator")}";

    public ICommand SaveCommand { get; }
    public ICommand TestEmailCommand { get; }
    public ICommand TestWebhookCommand { get; }
    public ICommand InstallTasksCommand { get; }
    public ICommand RemoveTasksCommand { get; }
    public ICommand RefreshTasksCommand { get; }
    public ICommand DisableLegacyCommand { get; }
    public ICommand RunMonitorCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand OpenDiagnosticsCommand { get; }
    public ICommand OpenUrlCommand { get; }
    public ICommand ServiceActionCommand { get; }
    public ICommand SaveCertificateCommand { get; }
    public ICommand ExportSettingsCommand { get; }
    public ICommand ImportSettingsCommand { get; }
    public ICommand OpenConfigBackupsCommand { get; }

    public override void OnNavigatedTo()
    {
        Draft = _s.Config.Clone();
        ClearPasswords();
        OnPropertyChanged(nameof(SelectedTheme));
        RefreshService();
        RefreshCompanions();
        _ = RefreshTasksAsync();
    }

    public override void Tick(int second)
    {
        if (second % 5 != 0) return;
        RefreshService();
        RefreshCompanions();
    }

    // ---- Appearance ---------------------------------------------------------------------------

    public sealed record ThemeOption(AppTheme Value, string Name);

    public IReadOnlyList<ThemeOption> ThemeOptions { get; } =
    [
        new(AppTheme.System, "Match Windows"),
        new(AppTheme.Light, "Light"),
        new(AppTheme.Grey, "Grey"),
        new(AppTheme.MediumGrey, "Medium grey"),
        new(AppTheme.DarkGrey, "Dark grey"),
        new(AppTheme.Dark, "Dark"),
    ];

    /// <summary>Applied and saved as soon as it is picked.</summary>
    public AppTheme SelectedTheme
    {
        get => _s.Config.General.Theme;
        set
        {
            if (value == _s.Config.General.Theme) return;
            if (_s.DemoMode) _s.Config.General.Theme = value;
            else _s.UpdateConfig(c => c.General.Theme = value);
            Draft.General.Theme = value;
            ThemeManager.Apply(value);
            OnPropertyChanged();
        }
    }

    // ---- Web access ---------------------------------------------------------------------------

    public string? PendingWebPassword { get; set; }
    public string? PendingWebPassword2 { get; set; }

    /// <summary>Raised when the PasswordBoxes (which can't be bound) should be emptied.</summary>
    public event Action? PasswordsCleared;

    public bool HasWebPassword => !string.IsNullOrEmpty(_s.Config.Remote.PasswordHash);

    public string WebPasswordHint => HasWebPassword
        ? "A password is set. To change it, type a new one in both boxes."
        : $"No password yet: web access stays off until you choose one (at least {PasswordHasher.MinimumLength} characters).";

    private string _serviceStatus = "";
    private string? _webError;
    private string _serviceActionText = "Install service";
    public string ServiceStatus { get => _serviceStatus; private set => Set(ref _serviceStatus, value); }
    public string? WebError { get => _webError; private set => Set(ref _webError, value); }
    public string ServiceActionText { get => _serviceActionText; private set => Set(ref _serviceActionText, value); }
    public ObservableCollection<string> WebUrls { get; } = new();
    public bool HasWebUrls => WebUrls.Count > 0;

    private void ClearPasswords()
    {
        PendingPassword = null;
        PendingWebPassword = PendingWebPassword2 = null;
        PasswordsCleared?.Invoke();
        OnPropertyChanged(nameof(HasSavedPassword));
        OnPropertyChanged(nameof(HasWebPassword));
        OnPropertyChanged(nameof(WebPasswordHint));
    }

    private void RefreshService()
    {
        if (_s.DemoMode)
        {
            ServiceStatus = "Running · listening on port 8740 (HTTPS, local network only)";
            ServiceActionText = "Restart service";
            WebError = null;
            if (WebUrls.Count == 0)
            {
                WebUrls.Add("https://tserv:8740/");
                WebUrls.Add("https://192.168.1.20:8740/");
                OnPropertyChanged(nameof(HasWebUrls));
            }
            return;
        }

        var state = ServiceSetup.GetStatus();
        var web = WebStatus.Read(_s.Paths);
        var current = state == ServiceControllerStatus.Running && web != null && web.IsCurrent();
        ServiceActionText = state == null ? "Install service" : "Restart service";

        var text = ServiceSetup.Describe(state);
        if (state == null) text += ". The installer sets it up, or click Install service.";
        else if (current && web!.Listening)
            text += $" · listening on port {web.Port} ({(web.Https ? "HTTPS" : "HTTP")}, {(_s.Config.Remote.AllowOutsideLocalNetwork ? "any network" : "local network only")})";
        else if (current)
            text += _s.Config.Remote.Enabled ? " · web access is not running (see the message below)" : " · web access is turned off";
        ServiceStatus = text;
        WebError = current ? web!.Error : null;

        var urls = current && web!.Listening ? web.Urls : [];
        if (!urls.SequenceEqual(WebUrls))
        {
            WebUrls.Clear();
            foreach (var u in urls) WebUrls.Add(u);
            OnPropertyChanged(nameof(HasWebUrls));
        }
    }

    private async Task ServiceActionAsync()
    {
        IsBusy = true;
        var installed = ServiceSetup.GetStatus() != null;
        try
        {
            Status = installed ? "Restarting the service…" : "Installing the service…";
            await Task.Run(() =>
            {
                if (installed) ServiceSetup.Restart();
                else ServiceSetup.Install(_s.ExePath);
            });
            Status = installed ? "Service restarted." : "Service installed and started.";
        }
        catch (Exception ex)
        {
            Status = "Service: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            RefreshService();
        }
    }

    private void SaveCertificate()
    {
        try
        {
            var der = new CertificateManager(_s.Paths).ExportCaCertificate();
            var dlg = new SaveFileDialog
            {
                FileName = $"ReadyDataBackup-CA-{Environment.MachineName}.cer",
                Filter = "Certificate (*.cer)|*.cer",
                Title = "Save the web dashboard certificate",
            };
            if (dlg.ShowDialog() != true) return;
            File.WriteAllBytes(dlg.FileName, der);
            Status = $"Certificate saved to {dlg.FileName}. Install it on your phone or PC as a trusted root certificate so the browser trusts the dashboard.";
        }
        catch (Exception ex)
        {
            Status = "Could not save the certificate: " + ex.Message;
        }
    }

    // ---- Export / import ----------------------------------------------------------------------

    private void ExportSettings()
    {
        try
        {
            var dlg = new SaveFileDialog
            {
                FileName = SettingsTransfer.SuggestedFileName,
                Filter = "Ready Data Backup settings (*.json)|*.json",
                Title = "Export settings",
            };
            if (dlg.ShowDialog() != true) return;
            File.WriteAllText(dlg.FileName, SettingsTransfer.Export(_s.Config, ServiceHost.Version), Json.Utf8NoBom);
            EngineLog.Info($"Settings exported to {dlg.FileName}");
            Status = $"Settings exported to {dlg.FileName} ({_s.Config.Jobs.Count} job(s)). Passwords are not included.";
        }
        catch (Exception ex)
        {
            Status = "Export failed: " + ex.Message;
        }
    }

    private void ImportSettings()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Ready Data Backup settings (*.json)|*.json|All files (*.*)|*.*",
            Title = "Import settings",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var file = SettingsTransfer.Parse(File.ReadAllText(dlg.FileName));
            var summary = SettingsTransfer.Preview(file, _s.Config, _s.Paths);
            if (summary.RunningJobs.Count > 0)
            {
                Dialogs.Warn($"Wait until these backups finish, then import again:\n\n{string.Join("\n", summary.RunningJobs)}");
                return;
            }
            if (!Dialogs.Confirm(DescribeImport(Path.GetFileName(dlg.FileName), summary), "Import settings")) return;

            var copy = SettingsTransfer.SaveSafetyCopy(_s.Paths, "before-import");
            var cfg = _s.UpdateConfig(c => SettingsTransfer.Apply(c, file, jobs: true, settings: true));
            EngineLog.Info($"Settings imported from {dlg.FileName} ({cfg.Jobs.Count} job(s)); previous configuration saved as {copy}");
            Draft = cfg.Clone();
            ClearPasswords();
            RefreshCompanions();
            ThemeManager.Apply(cfg.General.Theme);
            OnPropertyChanged(nameof(SelectedTheme));

            Status = $"Imported {cfg.Jobs.Count} job(s) and the settings from {Path.GetFileName(dlg.FileName)}.";
            if (copy != null) Status += $" The previous configuration was saved as {Path.GetFileName(copy)}.";
            try
            {
                var errors = _s.SyncSchedules().Where(l => l.StartsWith("ERROR")).ToList();
                Status += errors.Count == 0 ? " Scheduled tasks updated." : " " + string.Join(" ", errors);
            }
            catch (Exception ex) { Status += " Scheduled tasks not updated: " + ex.Message; }
            _ = RefreshTasksAsync();
        }
        catch (Exception ex)
        {
            Status = "Import failed: " + ex.Message;
        }
    }

    private static string DescribeImport(string fileName, ImportSummary s)
    {
        var sb = new StringBuilder();
        sb.Append($"Import settings from {fileName}?");
        if (!string.IsNullOrEmpty(s.Machine) || s.ExportedUtc != null)
            sb.Append($"\nExported{(string.IsNullOrEmpty(s.Machine) ? "" : " from " + s.Machine)}{(s.ExportedUtc is { } t ? " on " + t.ToLocalTime().ToString("g") : "")}.");
        sb.Append("\n\nBackup jobs: ");
        sb.Append(s.CurrentJobs.Count == 0 ? "" : $"your {s.CurrentJobs.Count} current job(s) will be replaced by ");
        sb.Append(s.Jobs.Count == 0 ? "no jobs (the file has none)." : $"{s.Jobs.Count} job(s): {string.Join(", ", s.Jobs)}.");
        sb.Append("\nSettings: notifications, health monitor and general settings will be replaced.");
        sb.Append("\nNot changed: web access settings and all passwords.");
        if (s.Warnings.Count > 0)
        {
            sb.Append("\n\nCheck after importing:");
            foreach (var w in s.Warnings.Take(12)) sb.Append("\n• ").Append(w);
            if (s.Warnings.Count > 12) sb.Append($"\n• …and {s.Warnings.Count - 12} more");
        }
        sb.Append("\n\nA copy of the current configuration is saved first, so this can be undone by importing that copy.");
        return sb.ToString();
    }

    // ---- Save ---------------------------------------------------------------------------------

    private AppConfig BuildTestConfig()
    {
        var cfg = _s.Config.Clone();
        cfg.Notifications = Json.Clone(Draft.Notifications);
        if (!string.IsNullOrEmpty(PendingPassword))
            cfg.Notifications.Email.ProtectedPassword = SecretProtector.Protect(PendingPassword);
        return cfg;
    }

    private void Save()
    {
        string? newWebHash = null;
        if (!string.IsNullOrEmpty(PendingWebPassword) || !string.IsNullOrEmpty(PendingWebPassword2))
        {
            if (PendingWebPassword != PendingWebPassword2)
            {
                Status = "The two web access passwords are different. Nothing was saved.";
                return;
            }
            if (PendingWebPassword!.Length < PasswordHasher.MinimumLength)
            {
                Status = $"The web access password needs at least {PasswordHasher.MinimumLength} characters. Nothing was saved.";
                return;
            }
            newWebHash = PasswordHasher.Hash(PendingWebPassword);
        }
        if (Draft.Remote.Port is < 1 or > 65535)
        {
            Status = "The web access port must be between 1 and 65535. Nothing was saved.";
            return;
        }
        if (ValidateCompanionDraft() is { } companionError)
        {
            Status = companionError + " Nothing was saved.";
            return;
        }

        var draft = Draft;
        var emailPassword = string.IsNullOrEmpty(PendingPassword) ? null : SecretProtector.Protect(PendingPassword);
        // Read-modify-write: the web dashboard may have changed jobs or settings since this page was opened.
        var cfg = _s.UpdateConfig(c =>
        {
            var keepEmailPassword = c.Notifications.Email.ProtectedPassword;
            c.Notifications = Json.Clone(draft.Notifications);
            c.Notifications.Email.ProtectedPassword = emailPassword ?? keepEmailPassword;
            var muted = c.Monitor.Muted; // turned on and off as you go, not with Save
            c.Monitor = Json.Clone(draft.Monitor);
            c.Monitor.Muted = muted;
            // The theme, "Check for updates automatically" and debug logging are saved as soon as they're changed.
            var theme = c.General.Theme;
            var checkForUpdates = c.General.CheckForUpdates;
            var debugLogging = c.General.DebugLogging;
            c.General = Json.Clone(draft.General);
            c.General.Theme = theme;
            c.General.CheckForUpdates = checkForUpdates;
            c.General.DebugLogging = debugLogging;
            c.Remote.Enabled = draft.Remote.Enabled;
            c.Remote.Port = draft.Remote.Port;
            c.Remote.UseHttps = draft.Remote.UseHttps;
            c.Remote.AllowOutsideLocalNetwork = draft.Remote.AllowOutsideLocalNetwork;
            if (newWebHash != null) c.Remote.PasswordHash = newWebHash;
            c.Companions = Json.Clone(draft.Companions);
        });
        Draft = cfg.Clone();
        ClearPasswords();
        RefreshCompanions();

        Status = "Settings saved." + (newWebHash != null ? " Web access password changed." : "");
        if (cfg.Remote.Enabled && string.IsNullOrEmpty(cfg.Remote.PasswordHash))
            Status += " Web access stays off until you choose a password.";
        else if (cfg.Remote.Enabled && !_s.DemoMode && ServiceSetup.GetStatus() == null)
            Status += " Web access needs the Ready Data Backup service: click Install service.";
        try
        {
            var errors = _s.SyncSchedules().Where(l => l.StartsWith("ERROR")).ToList();
            Status += errors.Count == 0 ? " Scheduled tasks updated." : " " + string.Join(" ", errors);
        }
        catch (Exception ex) { Status += " Scheduled tasks not updated: " + ex.Message; }
        _ = RefreshTasksAsync();
        RefreshService();
    }

    private async Task TestEmailAsync()
    {
        var cfg = BuildTestConfig();
        Status = "Sending test e-mail…";
        try
        {
            await Notifier.SendEmailAsync(cfg.Notifications.Email, "[Ready Data Backup] Test message",
                $"This is a test from Ready Data Backup on {Environment.MachineName}. If you can read this, e-mail alerts work.");
            Status = "Test e-mail sent. Check your inbox (and spam folder).";
        }
        catch (Exception ex) { Status = "E-mail failed: " + ex.Message; }
    }

    private async Task TestWebhookAsync()
    {
        var cfg = BuildTestConfig();
        Status = "Sending test notification…";
        try
        {
            await Notifier.SendWebhookAsync(cfg.Notifications.Webhook, "Ready Data Backup test",
                $"Test notification from {Environment.MachineName}. Alerts will arrive here.", NotifyLevel.Warning);
            Status = "Test notification sent.";
        }
        catch (Exception ex) { Status = "Notification failed: " + ex.Message; }
    }

    // ---- Scheduled tasks and health check -----------------------------------------------------

    private async Task RefreshTasksAsync()
    {
        if (_s.DemoMode) return;
        IsBusy = true;
        try
        {
            var jobs = _s.Config.Jobs;
            var (ours, legacy) = await Task.Run(() => (TaskSchedulerService.ListOurTasks(), DescribeLegacy(LegacyCoverage.LegacyTasks(refresh: true), jobs)));
            Tasks.Clear();
            foreach (var t in ours) Tasks.Add(t);
            LegacyTasks.Clear();
            foreach (var t in legacy) LegacyTasks.Add(t);
            OnPropertyChanged(nameof(HasLegacyTasks));
        }
        finally { IsBusy = false; }
    }

    private async Task InstallTasksAsync()
    {
        IsBusy = true;
        try
        {
            var log = await Task.Run(_s.SyncSchedules);
            Status = string.Join(" ", log);
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsBusy = false; }
        await RefreshTasksAsync();
    }

    private async Task RemoveTasksAsync()
    {
        if (!Dialogs.Confirm("Remove all Ready Data Backup scheduled tasks? Backups will no longer run automatically until you install them again.")) return;
        IsBusy = true;
        try
        {
            await Task.Run(TaskSchedulerService.RemoveAll);
            Status = "All Ready Data Backup scheduled tasks removed.";
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { IsBusy = false; }
        await RefreshTasksAsync();
    }

    private async Task DisableLegacyAsync(object? parameter)
    {
        if (parameter is not LegacyTaskItem t) return;
        var gap = t.Uncovered.Count == 0 ? "" :
            $"\n\nNo job here backs up {string.Join(" or ", t.Uncovered)} yet, so once this task is disabled, {(t.Uncovered.Count == 1 ? "it isn't" : "they aren't")} backed up at all. " +
            "Import the task's script on the Jobs page and save the job first.";
        if (!Dialogs.Confirm($"Disable the scheduled task '{t.Path}'?{gap}\n\nAction: {t.Action}\n\nIt is only disabled, not deleted — you can re-enable it in Task Scheduler.")) return;
        try
        {
            await Task.Run(() => TaskSchedulerService.SetEnabled(t.Path, false));
            LegacyCoverage.Invalidate();
            EngineLog.Info($"Old robocopy task '{t.Path}' disabled from the desktop app" +
                           (t.Uncovered.Count > 0 ? $"; no job backs up {string.Join(", ", t.Uncovered)}" : ""));
            Status = $"Disabled '{t.Path}'.";
        }
        catch (Exception ex) { Status = $"Could not disable '{t.Path}': {ex.Message}"; }
        await RefreshTasksAsync();
    }

    private async Task RunMonitorAsync()
    {
        IsBusy = true;
        Status = "Running health check…";
        try
        {
            var cfg = _s.Config;
            var report = await Task.Run(() => new MonitorService(cfg, _s.Paths).RunAndAlertAsync());
            Status = report.Findings.Count == 0 ? "Health check passed — nothing needs attention." :
                $"Health check found {report.Findings.Count} issue(s): " + string.Join("; ", report.Findings.Select(f => f.Title));
        }
        catch (Exception ex) { Status = "Health check failed: " + ex.Message; }
        finally { IsBusy = false; }
    }
}
