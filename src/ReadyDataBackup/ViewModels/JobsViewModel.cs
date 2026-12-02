using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ReadyDataBackup.Core.Import;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;
using Microsoft.Win32;

namespace ReadyDataBackup.ViewModels;

public sealed class JobsViewModel : PageViewModel
{
    private readonly AppServices _s;
    private JobEditorViewModel? _selected;
    private string _status = "";

    public JobsViewModel(AppServices services)
    {
        _s = services;
        NewCommand = new RelayCommand(() => AddNew());
        ImportCommand = new RelayCommand(Import);
        SaveCommand = new RelayCommand(Save, () => Selected != null && (Selected.IsDirty || Selected.IsNew));
        RevertCommand = new RelayCommand(Revert, () => Selected is { IsDirty: true });
        DeleteCommand = new RelayCommand(Delete, () => Selected != null);
        DuplicateCommand = new RelayCommand(Duplicate, () => Selected != null);
        Reload();
        // Jobs edited from the web dashboard show up here, unless you are in the middle of editing.
        _s.ConfigChanged += () =>
        {
            if (!_saving && !Editors.Any(e => e.IsDirty || e.IsNew)) Reload(Selected?.OriginalId);
        };
    }

    private bool _saving;

    public override string Title => "Jobs";
    public override string Glyph => "";

    public ObservableCollection<JobEditorViewModel> Editors { get; } = new();

    public JobEditorViewModel? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value)) OnPropertyChanged(nameof(HasSelection));
        }
    }

    public bool HasSelection => Selected != null;
    public bool HasJobs => Editors.Count > 0;

    public string Status { get => _status; set => Set(ref _status, value); }

    public ICommand NewCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand RevertCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DuplicateCommand { get; }

    public override void OnNavigatedTo()
    {
        if (!Editors.Any(e => e.IsDirty || e.IsNew)) Reload(Selected?.OriginalId);
    }

    private void Reload(string? selectId = null)
    {
        Editors.Clear();
        foreach (var job in _s.Config.Jobs) Editors.Add(new JobEditorViewModel(_s, job.Clone(), isNew: false, Siblings));
        Selected = Editors.FirstOrDefault(e => e.OriginalId == selectId) ?? Editors.FirstOrDefault();
        OnPropertyChanged(nameof(HasJobs));
    }

    private IEnumerable<BackupJob> Siblings() => Editors.Select(e => e.Job);

    public void SelectJob(string jobId)
    {
        Selected = Editors.FirstOrDefault(e => e.OriginalId == jobId) ?? Selected;
    }

    public void AddNew(BackupJob? template = null)
    {
        var job = template ?? new BackupJob { Name = UniqueName("New backup") };
        var editor = new JobEditorViewModel(_s, job, isNew: true, Siblings);
        Editors.Add(editor);
        Selected = editor;
        OnPropertyChanged(nameof(HasJobs));
        Status = "New job — fill in the details and save.";
    }

    private string UniqueName(string baseName)
    {
        var name = baseName;
        for (var i = 2; Editors.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); i++) name = $"{baseName} {i}";
        return name;
    }

    public void Import()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import robocopy batch scripts",
            Filter = "Batch scripts (*.bat;*.cmd)|*.bat;*.cmd|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        var notes = new List<string>();
        var count = 0;
        foreach (var file in dlg.FileNames)
        {
            var result = RobocopyScriptImporter.ImportFile(file);
            foreach (var job in result.Jobs)
            {
                job.Name = UniqueName(job.Name);
                AddNew(job);
                count++;
            }
            notes.AddRange(result.Notes.Select(n => $"{Path.GetFileName(file)}: {n}"));
        }
        Status = $"Imported {count} job(s). Review the settings, then Save each one.";
        Dialogs.Info($"Imported {count} job(s) from {dlg.FileNames.Length} script(s).\n\n" +
                     (notes.Count > 0 ? string.Join("\n\n", notes) + "\n\n" : "") +
                     "Imported jobs start with versioning and the safety guard ON. Review each job and click Save. " +
                     "Remember to disable the old Task Scheduler entries (Settings › Scheduled tasks) so backups don't run twice.");
    }

    private void Save()
    {
        var ed = Selected;
        if (ed == null) return;
        ed.Revalidate();
        if (ed.Errors.Count > 0)
        {
            Dialogs.Warn("Please fix these first:\n\n• " + string.Join("\n• ", ed.Errors));
            return;
        }
        ed.Job.SourcePath = PathUtil.NormalizeDir(ed.Job.SourcePath);
        ed.Job.DestinationPath = PathUtil.NormalizeDir(ed.Job.DestinationPath);
        var saved = ed.Job.Clone();
        _saving = true;
        try
        {
            _s.UpdateConfig(config =>
            {
                var idx = config.Jobs.FindIndex(j => j.Id == saved.Id);
                // The other PC's share and sign-in belong to its companion app (it may have renewed them meanwhile).
                saved.Network = idx >= 0 ? config.Jobs[idx].Network : null;
                if (saved.Network != null)
                {
                    saved.SourcePath = saved.Network.UncRoot;
                    saved.SourceMarker = null;
                }
                if (idx >= 0) config.Jobs[idx] = saved;
                else config.Jobs.Add(saved);
            });
        }
        finally { _saving = false; }
        ed.MarkSaved();
        Status = $"Saved '{ed.Name}'.";
        TrySyncSchedules();
    }

    private void TrySyncSchedules()
    {
        try
        {
            var log = _s.SyncSchedules();
            var errors = log.Where(l => l.StartsWith("ERROR")).ToList();
            Status += errors.Count == 0 ? " Schedule updated in Task Scheduler." : " Schedule problem: " + string.Join(" ", errors);
        }
        catch (Exception ex)
        {
            Status += " Schedule not updated: " + ex.Message;
        }
    }

    private void Revert()
    {
        if (Selected == null) return;
        var original = _s.Config.FindJob(Selected.OriginalId);
        if (original == null) return;
        var idx = Editors.IndexOf(Selected);
        var fresh = new JobEditorViewModel(_s, original.Clone(), false, Siblings);
        Editors[idx] = fresh;
        Selected = fresh;
        Status = "Changes discarded.";
    }

    private void Delete()
    {
        var ed = Selected;
        if (ed == null) return;
        if (!ed.IsNew && !Dialogs.Confirm($"Delete the job '{ed.Name}'?\n\nThe backup data and previous versions on the destination are NOT deleted; " +
                                          "only the job and its schedule are removed.")) return;
        Editors.Remove(ed);
        if (!ed.IsNew)
        {
            _saving = true;
            try { _s.UpdateConfig(config => config.Jobs.RemoveAll(j => j.Id == ed.OriginalId)); }
            finally { _saving = false; }
            Status = $"Deleted '{ed.Name}'.";
            TrySyncSchedules();
        }
        Selected = Editors.FirstOrDefault();
        OnPropertyChanged(nameof(HasJobs));
    }

    private void Duplicate()
    {
        if (Selected == null) return;
        var copy = Selected.Job.Clone();
        copy.Id = new BackupJob().Id;
        copy.Name = UniqueName(Selected.Name + " copy");
        AddNew(copy);
    }
}

public sealed class JobEditorViewModel : ObservableObject
{
    private readonly AppServices _s;
    private readonly Func<IEnumerable<BackupJob>> _siblings;
    private bool _dirty;

    public JobEditorViewModel(AppServices s, BackupJob job, bool isNew, Func<IEnumerable<BackupJob>> siblings)
    {
        _s = s;
        Job = job;
        IsNew = isNew;
        _dirty = isNew;
        OriginalId = job.Id;
        _siblings = siblings;
        BrowseSourceCommand = new RelayCommand(() => Browse(true));
        BrowseDestinationCommand = new RelayCommand(() => Browse(false));
        CreateSourceMarkerCommand = new RelayCommand(() => CreateMarker(true));
        CreateDestinationMarkerCommand = new RelayCommand(() => CreateMarker(false));
        Revalidate();
    }

    public BackupJob Job { get; }
    public string OriginalId { get; }
    public bool IsNew { get; private set; }
    public bool IsDirty { get => _dirty; private set { if (Set(ref _dirty, value)) OnPropertyChanged(nameof(ListName)); } }

    public ICommand BrowseSourceCommand { get; }
    public ICommand BrowseDestinationCommand { get; }
    public ICommand CreateSourceMarkerCommand { get; }
    public ICommand CreateDestinationMarkerCommand { get; }

    public string ListName => Name + (IsDirty || IsNew ? "  •" : "");
    public string ListDetail => $"{Job.SourceDisplay} → {Job.DestinationPath}";
    public bool IsNetworkSource => Job.IsNetworkSource;
    public bool IsLocalSource => !Job.IsNetworkSource;
    public string NetworkSourceText => Job.Network is { } n
        ? $"{n.LocalPath} on {n.Computer}" + (Job.IncludeFiles.Count > 0 ? ": " + string.Join(", ", Job.IncludeFiles) : "")
        : "";
    public string NetworkSourceHelp => Job.Network is { } n
        ? $"Shared by Ready Data Backup Companion on {n.Computer} as {n.UncRoot} (read-only). Change or remove it there; backups sign in with the account the companion created. If {n.Computer} is off at the scheduled time, the run is skipped and catches up when it is back on."
        : "";
    public string ListState => !Job.Enabled ? "Disabled" : Job.Schedule.Enabled ? string.Join(", ", Job.Schedule.Times) : "Manual";

    public void MarkSaved()
    {
        IsNew = false;
        IsDirty = false;
        OnPropertyChanged(nameof(ListName));
    }

    private void Edit(Action apply, [CallerMemberName] string? name = null)
    {
        apply();
        IsDirty = true;
        OnPropertyChanged(name);
        OnPropertiesChanged(nameof(ListName), nameof(ListDetail), nameof(ListState));
        Revalidate();
    }

    // ---- General --------------------------------------------------------------------------
    public string Name { get => Job.Name; set => Edit(() => Job.Name = value); }
    public bool Enabled { get => Job.Enabled; set => Edit(() => Job.Enabled = value); }
    public bool IsMirror { get => Job.Mode == BackupMode.Mirror; set { if (value) Edit(() => Job.Mode = BackupMode.Mirror); OnPropertyChanged(nameof(IsAdditive)); } }
    public bool IsAdditive { get => Job.Mode == BackupMode.Additive; set { if (value) Edit(() => Job.Mode = BackupMode.Additive); OnPropertyChanged(nameof(IsMirror)); } }

    // ---- Locations ------------------------------------------------------------------------
    public string SourcePath { get => Job.SourcePath; set => Edit(() => Job.SourcePath = value); }
    public string DestinationPath { get => Job.DestinationPath; set => Edit(() => Job.DestinationPath = value); }
    public string? SourceMarker { get => Job.SourceMarker; set => Edit(() => Job.SourceMarker = string.IsNullOrWhiteSpace(value) ? null : value.Trim()); }
    public string? DestinationMarker { get => Job.DestinationMarker; set => Edit(() => Job.DestinationMarker = string.IsNullOrWhiteSpace(value) ? null : value.Trim()); }

    // ---- Exclusions -----------------------------------------------------------------------
    public string ExcludeDirsText { get => string.Join(Environment.NewLine, Job.ExcludeDirs); set => Edit(() => Job.ExcludeDirs = Lines(value)); }
    public string ExcludeFilesText { get => string.Join(Environment.NewLine, Job.ExcludeFiles); set => Edit(() => Job.ExcludeFiles = Lines(value)); }

    private static List<string> Lines(string v) =>
        v.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ---- Schedule -------------------------------------------------------------------------
    public bool ScheduleEnabled { get => Job.Schedule.Enabled; set => Edit(() => Job.Schedule.Enabled = value); }
    public string TimesText
    {
        get => string.Join(", ", Job.Schedule.Times);
        set => Edit(() => Job.Schedule.Times = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList());
    }
    public bool WakeComputer { get => Job.Schedule.WakeComputer; set => Edit(() => Job.Schedule.WakeComputer = value); }
    public bool RunMissed { get => Job.Schedule.RunMissedOnStartup; set => Edit(() => Job.Schedule.RunMissedOnStartup = value); }
    public bool Monday { get => Day(DayOfWeek.Monday); set => Day(DayOfWeek.Monday, value); }
    public bool Tuesday { get => Day(DayOfWeek.Tuesday); set => Day(DayOfWeek.Tuesday, value); }
    public bool Wednesday { get => Day(DayOfWeek.Wednesday); set => Day(DayOfWeek.Wednesday, value); }
    public bool Thursday { get => Day(DayOfWeek.Thursday); set => Day(DayOfWeek.Thursday, value); }
    public bool Friday { get => Day(DayOfWeek.Friday); set => Day(DayOfWeek.Friday, value); }
    public bool Saturday { get => Day(DayOfWeek.Saturday); set => Day(DayOfWeek.Saturday, value); }
    public bool Sunday { get => Day(DayOfWeek.Sunday); set => Day(DayOfWeek.Sunday, value); }

    private bool Day(DayOfWeek d) => Job.Schedule.Days.Contains(d);

    private void Day(DayOfWeek d, bool on, [CallerMemberName] string? name = null) => Edit(() =>
    {
        Job.Schedule.Days.Remove(d);
        if (on) Job.Schedule.Days.Add(d);
    }, name);

    // ---- Versioning -----------------------------------------------------------------------
    public bool VersioningEnabled { get => Job.Versioning.Enabled; set => Edit(() => Job.Versioning.Enabled = value); }
    public int KeepDays { get => Job.Versioning.KeepDays; set => Edit(() => Job.Versioning.KeepDays = value); }
    public int MinimumKeepDays { get => Job.Versioning.MinimumKeepDays; set => Edit(() => Job.Versioning.MinimumKeepDays = value); }
    public int MaxSizeGB { get => Job.Versioning.MaxSizeGB; set => Edit(() => Job.Versioning.MaxSizeGB = value); }
    public int MinFreeSpacePercent { get => Job.Versioning.MinFreeSpacePercent; set => Edit(() => Job.Versioning.MinFreeSpacePercent = value); }

    // ---- Safety ---------------------------------------------------------------------------
    public bool SafetyEnabled { get => Job.Safety.Enabled; set => Edit(() => Job.Safety.Enabled = value); }
    public double MaxDeletePercent { get => Job.Safety.MaxDeletePercent; set => Edit(() => Job.Safety.MaxDeletePercent = value); }
    public double MaxChangePercent { get => Job.Safety.MaxChangePercent; set => Edit(() => Job.Safety.MaxChangePercent = value); }
    public int MinAffectedFiles { get => Job.Safety.MinAffectedFiles; set => Edit(() => Job.Safety.MinAffectedFiles = value); }
    public int MaxDeletedFiles { get => Job.Safety.MaxDeletedFiles; set => Edit(() => Job.Safety.MaxDeletedFiles = value); }

    // ---- Verification ---------------------------------------------------------------------
    public bool VerifyEnabled { get => Job.Verify.Enabled; set => Edit(() => Job.Verify.Enabled = value); }
    public int NewFileSamples { get => Job.Verify.NewFileSamples; set => Edit(() => Job.Verify.NewFileSamples = value); }
    public int ExistingFileSamples { get => Job.Verify.ExistingFileSamples; set => Edit(() => Job.Verify.ExistingFileSamples = value); }
    public int MaxGBPerRun { get => Job.Verify.MaxGBPerRun; set => Edit(() => Job.Verify.MaxGBPerRun = value); }

    // ---- Copy engine ----------------------------------------------------------------------
    public int Threads { get => Job.Copy.Threads; set => Edit(() => Job.Copy.Threads = value); }
    public int Retries { get => Job.Copy.Retries; set => Edit(() => Job.Copy.Retries = value); }
    public int RetryWaitSeconds { get => Job.Copy.RetryWaitSeconds; set => Edit(() => Job.Copy.RetryWaitSeconds = value); }
    public bool UseBackupMode { get => Job.Copy.UseBackupMode; set => Edit(() => Job.Copy.UseBackupMode = value); }
    public bool CopySecurity { get => Job.Copy.CopySecurity; set => Edit(() => Job.Copy.CopySecurity = value); }
    public bool SkipJunctions { get => Job.Copy.SkipJunctions; set => Edit(() => Job.Copy.SkipJunctions = value); }
    public string ExtraArguments { get => Job.Copy.ExtraArguments; set => Edit(() => Job.Copy.ExtraArguments = value ?? ""); }

    // ---- Alerts ---------------------------------------------------------------------------
    public int StaleAfterHours { get => Job.Alerts.StaleAfterHours; set => Edit(() => Job.Alerts.StaleAfterHours = value); }
    public bool AlertWhenDriveMissing { get => Job.Alerts.AlertWhenDriveMissing; set => Edit(() => Job.Alerts.AlertWhenDriveMissing = value); }

    // ---- Derived --------------------------------------------------------------------------
    public List<string> Errors { get; private set; } = new();
    public List<string> Warnings { get; private set; } = new();
    public string CommandPreview { get; private set; } = "";
    public string SourceStatus { get; private set; } = "";
    public StatusKind SourceStatusKind { get; private set; }
    public string DestinationStatus { get; private set; } = "";
    public StatusKind DestinationStatusKind { get; private set; }

    public void Revalidate()
    {
        var r = JobValidator.Validate(Job, _siblings());
        Errors = r.Errors;
        Warnings = r.Warnings;
        var src = PathUtil.NormalizeDir(Job.SourcePath);
        var dst = PathUtil.NormalizeDir(Job.DestinationPath);
        try
        {
            CommandPreview = RobocopyCommand.ToDisplayString(RobocopyCommand.Build(Job, src.Length > 0 ? src : "<source>", dst.Length > 0 ? dst : "<destination>",
                listOnly: false, unicodeLog: @"<log file>", elevated: true));
        }
        catch { CommandPreview = ""; }
        (SourceStatusKind, SourceStatus) = Job.IsNetworkSource ? (StatusKind.Neutral, "") : DescribeLocation(src, Job.SourceMarker);
        (DestinationStatusKind, DestinationStatus) = DescribeLocation(dst, Job.DestinationMarker);
        OnPropertiesChanged(nameof(Errors), nameof(Warnings), nameof(CommandPreview), nameof(SourceStatus), nameof(SourceStatusKind),
            nameof(DestinationStatus), nameof(DestinationStatusKind));
    }

    private static (StatusKind, string) DescribeLocation(string path, string? marker)
    {
        if (string.IsNullOrWhiteSpace(path)) return (StatusKind.Neutral, "");
        try
        {
            if (!Directory.Exists(path)) return (StatusKind.Warning, "Not reachable right now");
            if (string.IsNullOrWhiteSpace(marker)) return (StatusKind.Warning, "Reachable · no identity marker");
            return File.Exists(Path.Combine(path, marker))
                ? (StatusKind.Good, "Reachable · marker found")
                : (StatusKind.Error, "Reachable · marker NOT found");
        }
        catch (Exception ex) { return (StatusKind.Error, ex.Message); }
    }

    private void Browse(bool source)
    {
        var dlg = new OpenFolderDialog
        {
            Title = source ? "Choose the folder or drive to back up" : "Choose the backup destination",
            InitialDirectory = source ? SourcePath : DestinationPath,
        };
        if (dlg.ShowDialog() != true) return;
        if (source) SourcePath = PathUtil.NormalizeDir(dlg.FolderName);
        else DestinationPath = PathUtil.NormalizeDir(dlg.FolderName);
    }

    private void CreateMarker(bool source)
    {
        var dir = PathUtil.NormalizeDir(source ? SourcePath : DestinationPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            Dialogs.Warn("Choose an existing folder first — the marker file is created inside it.");
            return;
        }
        var existing = source ? SourceMarker : DestinationMarker;
        if (!string.IsNullOrWhiteSpace(existing) && File.Exists(Path.Combine(dir, existing)) &&
            !Dialogs.Confirm($"{existing} already exists there and is in use. Create a new marker and switch to it?")) return;

        var role = source ? "Source" : "Destination";
        var name = $"ReadyDataBackup-{role}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}.id";
        File.WriteAllText(Path.Combine(dir, name),
            $"Ready Data Backup drive identity marker. Please don't delete or move this file:\r\n" +
            $"backups check for it before touching this drive.\r\n\r\nRole: {role}\r\nJob: {Name}\r\nCreated: {DateTime.Now:g} on {Environment.MachineName}\r\n");
        if (source) SourceMarker = name;
        else DestinationMarker = name;
    }
}
