using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ReadyDataBackup.Core.Import;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Robocopy;
using ReadyDataBackup.Core.Storage;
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
        SaveAllCommand = new RelayCommand(SaveAll, () => HasUnsaved);
        RevertCommand = new RelayCommand(Revert, () => Selected is { IsDirty: true });
        DeleteCommand = new RelayCommand(Delete, () => Selected != null);
        DuplicateCommand = new RelayCommand(Duplicate, () => Selected != null);
        Reload();
        RestoreDrafts();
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
    public ICommand SaveAllCommand { get; }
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
        RefreshUnsaved();
    }

    // ---- Unsaved jobs -----------------------------------------------------------------------
    // A job that was added or imported but not saved doesn't run. They're kept on disk (state/job-drafts.json),
    // shown again when the app opens, flagged on the page and its menu badge, and the health check warns about them.

    private string? _draftsWritten;

    public List<JobEditorViewModel> Unsaved => Editors.Where(e => e.IsDirty || e.IsNew).ToList();
    public IReadOnlyList<string> UnsavedNames => Unsaved.Select(e => e.Name).ToList();
    public bool HasUnsaved { get; private set; }
    public bool CanSaveAll { get; private set; }
    public string UnsavedText { get; private set; } = "";

    /// <summary>Updates the banner and the menu badge. Called every second and after each change.</summary>
    public void RefreshUnsaved()
    {
        var list = Unsaved;
        var text = list.Count switch
        {
            0 => "",
            1 when list[0].IsNew => $"'{list[0].Name}' isn't saved, so it doesn't run yet.",
            1 => $"Changes to '{list[0].Name}' aren't saved yet.",
            _ => $"{list.Count} jobs aren't saved: {Quoted(list)}." + (list.Any(e => e.IsNew) ? " New jobs don't run until they're saved." : ""),
        };
        if (text == UnsavedText && HasUnsaved == list.Count > 0) return;
        UnsavedText = text;
        HasUnsaved = list.Count > 0;
        CanSaveAll = list.Count > 1;
        Badge = list.Count;
        OnPropertiesChanged(nameof(UnsavedText), nameof(HasUnsaved), nameof(CanSaveAll));
    }

    private static string Quoted(IEnumerable<JobEditorViewModel> editors) => string.Join(", ", editors.Select(e => $"'{e.Name}'"));

    /// <summary>Keeps the unsaved jobs on disk, so closing the app, an update or a restart doesn't lose them.</summary>
    public void PersistDrafts()
    {
        if (_s.DemoMode) return;
        var drafts = Unsaved.Select(e => new JobDraft { OriginalId = e.IsNew ? null : e.OriginalId, SinceUtc = e.DirtySinceUtc, Job = e.Job }).ToList();
        string json;
        try { json = Json.Serialize(drafts, indented: false); }
        catch (Exception ex)
        {
            EngineLog.Debug("Unsaved jobs couldn't be read for keeping: " + ex.Message);
            return;
        }
        if (json == _draftsWritten) return;
        _draftsWritten = json;
        JobDrafts.Write(_s.Paths, drafts);
    }

    /// <summary>Shows the jobs that weren't saved when the app last closed.</summary>
    private void RestoreDrafts()
    {
        if (_s.DemoMode) return;
        List<JobDraft> drafts;
        try { drafts = JobDrafts.Read(_s.Paths); }
        catch (Exception ex)
        {
            EngineLog.Warn("The unsaved jobs from last time couldn't be read: " + ex.Message);
            return;
        }
        var restored = new List<JobEditorViewModel>();
        foreach (var d in drafts)
        {
            var job = d.Job;
            var existing = d.OriginalId == null ? null : Editors.FirstOrDefault(e => e.OriginalId == d.OriginalId);
            JobEditorViewModel ed;
            if (existing != null)
            {
                job.Id = existing.OriginalId;
                job.Network = existing.Job.Network; // the other PC's share and sign-in stay as saved
                ed = new JobEditorViewModel(_s, job, isNew: false, Siblings, dirtySince: d.SinceUtc);
                Editors[Editors.IndexOf(existing)] = ed;
            }
            else
            {
                if (d.OriginalId == null && _s.Config.FindJob(job.Id) != null) continue; // it was saved after all
                if (job.Network != null) continue; // the other PC's folder was removed meanwhile
                ed = new JobEditorViewModel(_s, job, isNew: true, Siblings, dirtySince: d.SinceUtc);
                Editors.Add(ed);
            }
            restored.Add(ed);
        }
        if (restored.Count == 0) return;
        Selected = restored[0];
        OnPropertyChanged(nameof(HasJobs));
        Status = restored.Count == 1
            ? $"'{restored[0].Name}' wasn't saved last time, so it's shown again. Check it and click Save, or delete it."
            : $"{restored.Count} jobs weren't saved last time, so they're shown again. Check them and click Save all.";
        EngineLog.Info($"Unsaved jobs from last time shown again: {Quoted(restored)}");
        RefreshUnsaved();
    }

    /// <summary>Before the app closes. Unsaved jobs are kept for next time, but don't run until they're saved. True to close.</summary>
    public bool ConfirmClose()
    {
        PersistDrafts();
        var list = Unsaved;
        if (list.Count == 0) return true;
        var lines = string.Join("\n", list.Select(e => e.IsNew
            ? $"• {e.Name} — new: it doesn't run until it's saved"
            : $"• {e.Name} — changed: it runs with its old settings until it's saved"));
        var one = list.Count == 1;
        if (!Dialogs.Confirm($"{(one ? "This job isn't" : "These jobs aren't")} saved:\n\n{lines}\n\n" +
                             $"{(one ? "It's" : "They're")} kept and shown again the next time Ready Data Backup opens.\n\n" +
                             $"Close anyway? Choose No to go back and save {(one ? "it" : "them")}.", "Unsaved jobs"))
        {
            Selected = list[0];
            return false;
        }
        EngineLog.Info($"Closed with unsaved jobs, kept for next time: {Quoted(list)}");
        return true;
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
        var imported = new List<string>();
        foreach (var file in dlg.FileNames)
        {
            var result = RobocopyScriptImporter.ImportFile(file);
            foreach (var job in result.Jobs)
            {
                job.Name = UniqueName(job.Name);
                AddNew(job);
                imported.Add($"'{job.Name}' ({job.SourcePath} → {job.DestinationPath})");
            }
            notes.AddRange(result.Notes.Select(n => $"{Path.GetFileName(file)}: {n}"));
        }
        var count = imported.Count;
        var jobs = count == 1 ? "1 job" : $"{count} jobs";
        var scripts = dlg.FileNames.Length == 1 ? "1 script" : $"{dlg.FileNames.Length} scripts";
        if (count > 0)
            EngineLog.Info($"Imported {jobs} from {string.Join(", ", dlg.FileNames.Select(Path.GetFileName))}, not saved yet: {string.Join(", ", imported)}");
        Status = count == 0 ? "No robocopy command was found." :
            $"Imported {jobs}. {(count == 1 ? "It doesn't" : "They don't")} run until saved: check {(count == 1 ? "it and click Save" : "each one and click Save, or Save all")}.";
        RefreshUnsaved();
        Dialogs.Info($"Imported {jobs} from {scripts}.\n\n" +
                     (notes.Count > 0 ? string.Join("\n\n", notes) + "\n\n" : "") +
                     (count == 0 ? "" :
                         $"Imported jobs don't run until you save them: check {(count == 1 ? "the job and click Save" : "each job and click Save, or click Save all")}. " +
                         "They start with versioning and the safety guard on. ") +
                     "Turn off the old tasks (Settings › Scheduled tasks) only after the new jobs have run, so backups don't run twice.");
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
        SaveEditors([ed]);
    }

    /// <summary>Saves every unsaved job that has no problems; the others are listed.</summary>
    private void SaveAll()
    {
        var pending = Unsaved;
        if (pending.Count == 0) return;
        foreach (var ed in pending) ed.Revalidate();
        var bad = pending.Where(e => e.Errors.Count > 0).ToList();
        var good = pending.Except(bad).ToList();
        if (good.Count > 0) SaveEditors(good);
        if (bad.Count == 0) return;
        Selected = bad[0];
        Dialogs.Warn((good.Count > 0 ? $"Saved {Quoted(good)}.\n\n" : "") +
                     string.Join("\n\n", bad.Select(e => $"'{e.Name}' isn't saved yet. Please fix these first:\n• " + string.Join("\n• ", e.Errors))));
    }

    private void SaveEditors(IReadOnlyList<JobEditorViewModel> editors)
    {
        var jobs = new List<BackupJob>();
        foreach (var ed in editors)
        {
            ed.Job.SourcePath = PathUtil.NormalizeDir(ed.Job.SourcePath);
            ed.Job.DestinationPath = PathUtil.NormalizeDir(ed.Job.DestinationPath);
            jobs.Add(ed.Job.Clone());
        }
        _saving = true;
        try
        {
            _s.UpdateConfig(config =>
            {
                foreach (var saved in jobs)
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
                }
            });
        }
        finally { _saving = false; }
        foreach (var ed in editors) ed.MarkSaved();
        Status = editors.Count == 1 ? $"Saved '{editors[0].Name}'." : $"Saved {editors.Count} jobs.";
        RefreshUnsaved();
        PersistDrafts();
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
        EngineLog.Info($"Unsaved changes to '{original.Name}' discarded");
        RefreshUnsaved();
        PersistDrafts();
    }

    private void Delete()
    {
        var ed = Selected;
        if (ed == null) return;
        if (!ed.IsNew && !Dialogs.Confirm($"Delete the job '{ed.Name}'?\n\nThe backup data and previous versions on the destination are NOT deleted; " +
                                          "only the job and its schedule are removed.")) return;
        if (ed.IsNew && !Dialogs.Confirm($"Discard the new job '{ed.Name}'? It was never saved.")) return;
        Editors.Remove(ed);
        if (ed.IsNew) EngineLog.Info($"Unsaved job '{ed.Name}' discarded");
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
        RefreshUnsaved();
        PersistDrafts();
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

    public JobEditorViewModel(AppServices s, BackupJob job, bool isNew, Func<IEnumerable<BackupJob>> siblings, DateTime? dirtySince = null)
    {
        _s = s;
        Job = job;
        IsNew = isNew;
        _dirty = isNew || dirtySince != null;
        DirtySinceUtc = dirtySince ?? DateTime.UtcNow;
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
    public bool IsDirty
    {
        get => _dirty;
        private set
        {
            if (value && !_dirty) DirtySinceUtc = DateTime.UtcNow;
            if (Set(ref _dirty, value)) OnPropertyChanged(nameof(ListName));
        }
    }

    /// <summary>When the job was added or first changed without being saved.</summary>
    public DateTime DirtySinceUtc { get; private set; }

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
