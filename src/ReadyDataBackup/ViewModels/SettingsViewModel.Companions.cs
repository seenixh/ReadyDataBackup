using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using ReadyDataBackup.Core.Companions;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Server;

namespace ReadyDataBackup.ViewModels;

/// <summary>One paired companion PC in the Settings list.</summary>
public sealed class CompanionPcRow
{
    public string Id { get; init; } = "";
    public string Computer { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool Online { get; init; }
    public string OnlineText => Online ? "On the network" : "Not seen recently";
    public int JobCount { get; init; }
    public List<string> Items { get; init; } = new();
}

/// <summary>Settings › Companion PCs: where their backups go, pairing codes and the list of paired PCs.</summary>
public sealed partial class SettingsViewModel
{
    private string? _pairingCode;
    private DateTime? _pairingExpiresUtc;
    private string? _companionRootError;
    private string? _companionRootNote;
    private string? _companionWarning;

    public ObservableCollection<CompanionPcRow> CompanionPcs { get; } = new();
    public bool HasCompanionPcs => CompanionPcs.Count > 0;

    public string CompanionRoot
    {
        get => Draft.Companions.DestinationRoot;
        set
        {
            Draft.Companions.DestinationRoot = value ?? "";
            OnPropertyChanged();
            CheckCompanionRoot();
        }
    }

    public string? CompanionRootError { get => _companionRootError; private set => Set(ref _companionRootError, value); }
    public string? CompanionRootNote { get => _companionRootNote; private set => Set(ref _companionRootNote, value); }
    public string SuggestedCompanionRoot => CompanionJobs.SuggestDestinationRoot(_s.Config);
    public bool CanUseSuggestedRoot => string.IsNullOrWhiteSpace(CompanionRoot) && SuggestedCompanionRoot.Length > 0;
    public string? CompanionWarning { get => _companionWarning; private set => Set(ref _companionWarning, value); }

    public string? PairingCode { get => _pairingCode; private set { Set(ref _pairingCode, value); OnPropertiesChanged(nameof(HasPairingCode), nameof(PairingText)); } }
    public bool HasPairingCode => PairingCode != null;
    public string CompanionServerAddress
    {
        get
        {
            var r = _s.Config.Remote;
            return $"{(r.UseHttps ? "https" : "http")}://{Environment.MachineName.ToLowerInvariant()}:{r.Port}";
        }
    }
    public string PairingText => _pairingExpiresUtc is { } t
        ? $"On the other PC, open Ready Data Backup Companion and enter the server address {CompanionServerAddress} and this code. It works once, until {Format.LocalTime(t)}."
        : "";

    public ICommand BrowseCompanionRootCommand { get; private set; } = null!;
    public ICommand UseSuggestedRootCommand { get; private set; } = null!;
    public ICommand CreatePairingCodeCommand { get; private set; } = null!;
    public ICommand CancelPairingCodeCommand { get; private set; } = null!;
    public ICommand CopyPairingCodeCommand { get; private set; } = null!;
    public ICommand RemoveCompanionCommand { get; private set; } = null!;

    private void InitCompanions()
    {
        BrowseCompanionRootCommand = new RelayCommand(() =>
        {
            var dlg = new OpenFolderDialog { Title = "Choose the folder for backups of other PCs" };
            if (Directory.Exists(CompanionRoot)) dlg.InitialDirectory = CompanionRoot;
            if (dlg.ShowDialog() == true) CompanionRoot = PathUtil.NormalizeDir(dlg.FolderName);
        });
        UseSuggestedRootCommand = new RelayCommand(() => CompanionRoot = SuggestedCompanionRoot);
        CreatePairingCodeCommand = new RelayCommand(CreatePairingCode, () => !_s.DemoMode);
        CancelPairingCodeCommand = new RelayCommand(() =>
        {
            CompanionRegistry.CancelPairingCode(_s.Paths);
            PairingCode = null;
        });
        CopyPairingCodeCommand = new RelayCommand(() => { if (PairingCode != null) Clipboard.SetText(PairingCode); });
        RemoveCompanionCommand = new RelayCommand(p => { if (p is CompanionPcRow row) RemoveCompanion(row); }, _ => !_s.DemoMode);
    }

    private void CheckCompanionRoot()
    {
        var (error, note) = CompanionJobs.CheckDestinationRoot(_s.Config, CompanionRoot);
        CompanionRootError = error;
        CompanionRootNote = note;
        OnPropertyChanged(nameof(CanUseSuggestedRoot));
    }

    /// <summary>Validates the companion part of the draft before saving; returns an error to show, or null.</summary>
    private string? ValidateCompanionDraft()
    {
        var c = Draft.Companions;
        if (!string.IsNullOrWhiteSpace(c.DestinationRoot))
        {
            c.DestinationRoot = PathUtil.NormalizeDir(c.DestinationRoot);
            if (CompanionJobs.CheckDestinationRoot(_s.Config, c.DestinationRoot).Error is { } error) return error;
        }
        if (TaskSchedulerService.ParseTime(c.DefaultTime) is not { } t) return "Enter the daily time for other PCs as HH:mm, e.g. 12:30.";
        c.DefaultTime = $"{t.Hours:00}:{t.Minutes:00}";
        if (c.StaleAfterHours is < 0 or > 1440) return "'Alert when not backed up for' must be between 0 (off) and 1440 hours.";
        return null;
    }

    private void RefreshCompanions()
    {
        RefreshMoveState();
        OnPropertiesChanged(nameof(CompanionRoot), nameof(SuggestedCompanionRoot), nameof(CompanionServerAddress));
        CheckCompanionRoot();

        var cfg = _s.Config;
        var web = WebStatus.Read(_s.Paths);
        CompanionWarning = !cfg.Remote.Enabled || string.IsNullOrEmpty(cfg.Remote.PasswordHash)
            ? "Other PCs connect to this one through the web dashboard. Turn on web access above (with a password) and save first."
            : !_s.DemoMode && (web == null || !web.IsCurrent() || !web.Listening)
                ? "The web dashboard is not running, so other PCs can't connect right now (see Web access above)."
                : CompanionJobs.NotReadyReason(cfg);

        if (_pairingExpiresUtc is { } exp && exp <= DateTime.UtcNow)
        {
            _pairingExpiresUtc = null;
            PairingCode = null;
        }
        else if (PairingCode != null && CompanionRegistry.PairingCodeExpiry(_s.Paths) == null)
        {
            // Used (or cancelled from the web dashboard).
            _pairingExpiresUtc = null;
            PairingCode = null;
        }

        var rows = _s.DemoMode ? DemoCompanions() : BuildCompanionRows();
        if (rows.Select(r => r.Computer + r.Detail + string.Join("|", r.Items)).SequenceEqual(CompanionPcs.Select(r => r.Computer + r.Detail + string.Join("|", r.Items))))
            return;
        CompanionPcs.Clear();
        foreach (var r in rows) CompanionPcs.Add(r);
        OnPropertyChanged(nameof(HasCompanionPcs));
    }

    private List<CompanionPcRow> BuildCompanionRows()
    {
        var cfg = _s.Config;
        var history = new Core.Storage.HistoryStore(_s.Paths);
        var rows = new List<CompanionPcRow>();
        foreach (var pc in CompanionRegistry.List(_s.Paths).OrderBy(p => p.Computer))
        {
            var jobs = CompanionJobs.JobsOf(cfg, pc.Id).ToList();
            var online = pc.LastSeenUtc is { } seen && DateTime.UtcNow - seen < TimeSpan.FromMinutes(12);
            rows.Add(new CompanionPcRow
            {
                Id = pc.Id,
                Computer = pc.Computer,
                Online = online,
                JobCount = jobs.Count,
                Detail = $"Paired by {pc.WindowsUser} · last seen {Format.Relative(pc.LastSeenUtc)}" +
                         (pc.Addresses.Count > 0 ? $" · {string.Join(", ", pc.Addresses)}" : "") +
                         (pc.Version.Length > 0 ? $" · companion {pc.Version}" : ""),
                Items = jobs.Count == 0
                    ? ["Nothing added yet. Right-click a folder or file on that PC and choose \"Back up with Ready Data Backup\"."]
                    : jobs.Select(j => DescribeItem(CompanionJobs.Status(j, history))).ToList(),
            });
        }
        return rows;
    }

    private static string DescribeItem(CompanionItemStatus s)
    {
        var what = s.Files.Count > 0 ? $"{s.LocalPath} ({s.Files.Count} file{(s.Files.Count == 1 ? "" : "s")})" : s.LocalPath;
        var when = s.Running ? "backing up now" : s.LastSuccessUtc is { } t ? "last backup " + Format.Relative(t) : "not backed up yet";
        return $"{what} — {s.StatusText}, {when}";
    }

    private static List<CompanionPcRow> DemoCompanions() =>
    [
        new()
        {
            Id = "demo1", Computer = "OFFICE-PC", Online = true, JobCount = 2,
            Detail = "Paired by OFFICE-PC\\Ann · last seen 2 min ago · 192.168.1.42 · companion 1.0.0",
            Items =
            [
                @"C:\Users\Ann\Documents — Healthy, last backup 3 h ago",
                @"C:\Users\Ann\AppData\Roaming\Thunderbird — Healthy, last backup 3 h ago",
            ],
        },
        new()
        {
            Id = "demo2", Computer = "KIDS-LAPTOP", Online = false, JobCount = 1,
            Detail = "Paired by KIDS-LAPTOP\\Sam · last seen 2 days ago · 192.168.1.57 · companion 1.0.0",
            Items = [@"C:\Users\Sam\Pictures — Skipped, last backup 2 days ago"],
        },
    ];

    private void CreatePairingCode()
    {
        if (!PathUtil.SamePath(Draft.Companions.DestinationRoot.Length == 0 ? "?" : Draft.Companions.DestinationRoot,
                               _s.Config.Companions.DestinationRoot.Length == 0 ? "?" : _s.Config.Companions.DestinationRoot))
        {
            Status = "Save settings first, so the folder for other PCs' backups is set.";
            return;
        }
        if (CompanionJobs.NotReadyReason(_s.Config) is { } reason)
        {
            Status = reason;
            return;
        }
        try
        {
            var (code, expires) = CompanionRegistry.CreatePairingCode(_s.Paths, Elevation.CurrentUser + " (desktop app)");
            _pairingExpiresUtc = expires;
            PairingCode = code;
            RefreshCompanions();
        }
        catch (Exception ex) { Status = "Could not create a pairing code: " + ex.Message; }
    }

    private void RemoveCompanion(CompanionPcRow row)
    {
        string question;
        if (row.JobCount > 0)
        {
            question = $"Remove {row.Computer}?\n\n" +
                       $"Yes: also remove its {row.JobCount} backup job(s). The files already backed up stay on the backup drive.\n" +
                       $"No: remove the PC only. Its backup jobs keep running until you delete them.\n\n" +
                       $"Either way, {row.Computer} can no longer add folders until it is paired again. To stop sharing its folders, " +
                       "uninstall Ready Data Backup Companion on that PC (or remove the items there first).";
        }
        else question = $"Remove {row.Computer}? It can be paired again later with a new code.";

        var owner = Dialogs.Owner;
        var buttons = row.JobCount > 0 ? MessageBoxButton.YesNoCancel : MessageBoxButton.OKCancel;
        var answer = owner is { IsVisible: true }
            ? MessageBox.Show(owner, question, "Ready Data Backup", buttons, MessageBoxImage.Question)
            : MessageBox.Show(question, "Ready Data Backup", buttons, MessageBoxImage.Question);
        if (answer is MessageBoxResult.Cancel or MessageBoxResult.None) return;
        var deleteJobs = answer == MessageBoxResult.Yes;

        try
        {
            var cfg = _s.Config;
            var history = new Core.Storage.HistoryStore(_s.Paths);
            if (deleteJobs && CompanionJobs.JobsOf(cfg, row.Id).FirstOrDefault(j => history.ReadActiveStatus(j.Id) != null) is { } running)
            {
                Dialogs.Warn($"'{running.Name}' is running. Stop it first, then remove {row.Computer}.");
                return;
            }
            CompanionRegistry.Remove(_s.Paths, row.Id);
            if (deleteJobs)
            {
                var removed = new List<Core.Models.BackupJob>();
                _s.UpdateConfig(c => removed = CompanionJobs.RemoveJobs(c, row.Id));
                _s.SyncSchedules();
                Status = $"Removed {row.Computer} and {removed.Count} backup job(s). The backed-up files were kept.";
            }
            else Status = $"Removed {row.Computer}. Its backup jobs were kept.";
            EngineLog.Info($"Companion PC {row.Computer} removed in the desktop app (jobs {(deleteJobs ? "removed" : "kept")})");
        }
        catch (Exception ex) { Status = $"Could not remove {row.Computer}: {ex.Message}"; }
        RefreshCompanions();
    }
}
