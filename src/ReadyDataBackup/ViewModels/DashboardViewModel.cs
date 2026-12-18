using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;
using ReadyDataBackup.Views;

namespace ReadyDataBackup.ViewModels;

public abstract class PageViewModel : ObservableObject
{
    public abstract string Title { get; }
    public abstract string Glyph { get; }
    public virtual void OnNavigatedTo() { }
    public virtual void Tick(int second) { }

    private int _badge;
    public int Badge { get => _badge; set => Set(ref _badge, value); }
}

public sealed class DashboardViewModel : PageViewModel
{
    private readonly AppServices _s;
    private readonly MainViewModel _main;
    private List<MonitorFinding> _findings = new();
    private bool _evaluating;

    public DashboardViewModel(AppServices services, MainViewModel main)
    {
        _s = services;
        _main = main;
        RunAllCommand = new RelayCommand(RunAll, () => Jobs.Any(j => j.Job.Enabled && !j.IsRunning));
        AddJobCommand = new RelayCommand(() => _main.ShowJobs(newJob: true));
        ImportCommand = new RelayCommand(() => _main.ShowJobs(import: true));
        RefreshDrivesCommand = new AsyncCommand(RefreshDrivesAsync);
        OpenDrivesCommand = new RelayCommand(() => _main.Navigate(_main.Drives));
        OpenHistoryCommand = new RelayCommand(() => _main.Navigate(_main.History));
        PauseCommand = new RelayCommand(PauseBackups, _ => !_s.DemoMode);
        ResumeCommand = new RelayCommand(ResumeBackups, () => !_s.DemoMode);
        MuteFindingCommand = new RelayCommand(p => MuteFinding(p as MonitorFinding), _ => !_s.DemoMode);
        _s.ConfigChanged += Rebuild;
        _s.DrivesChanged += () => Application.Current.Dispatcher.Invoke(UpdateDisks);
        Rebuild();
    }

    public override string Title => "Dashboard";
    public override string Glyph => "";

    public ObservableCollection<JobCardViewModel> Jobs { get; } = new();
    public ObservableCollection<DiskCardViewModel> Disks { get; } = new();
    public ObservableCollection<EventItemViewModel> Events { get; } = new();
    public ObservableCollection<MonitorFinding> Findings { get; } = new();

    public ICommand RunAllCommand { get; }
    public ICommand AddJobCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand RefreshDrivesCommand { get; }
    public ICommand OpenDrivesCommand { get; }
    public ICommand OpenHistoryCommand { get; }
    /// <summary>Parameter: hours as text; "0" pauses until resumed.</summary>
    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand MuteFindingCommand { get; }

    private PauseState? _pause;
    public bool IsPaused => _pause != null;
    public string PauseText => _pause == null ? "" :
        $"Scheduled backups are paused {_pause.Describe()}" + (_pause.Reason != null ? $" ({_pause.Reason})" : "") +
        $". Paused by {_pause.PausedBy}. Manual backups still run.";

    private void RefreshPause()
    {
        var pause = _s.Pause;
        if (pause?.PausedUntilUtc == _pause?.PausedUntilUtc && pause?.Reason == _pause?.Reason) return;
        _pause = pause;
        OnPropertiesChanged(nameof(IsPaused), nameof(PauseText));
    }

    private void PauseBackups(object? parameter)
    {
        var hours = double.TryParse(parameter as string, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var h) ? h : 0;
        try
        {
            JobControl.Pause(_s.Paths, hours > 0 ? TimeSpan.FromHours(hours) : null, Elevation.CurrentUser + " (desktop app)");
        }
        catch (Exception ex)
        {
            Dialogs.Error("Could not pause backups: " + ex.Message);
        }
        RefreshStates();
        _ = EvaluateFindingsAsync();
    }

    /// <summary>Turns a warning off: it isn't shown or sent any more, unless it gets worse (Settings › Health monitor turns it back on).</summary>
    private void MuteFinding(MonitorFinding? f)
    {
        if (f == null) return;
        var comesBack = f.Kinds is { Count: > 0 } ? "It comes back if the disk gets a different problem or gets worse. "
            : f.Level < NotifyLevel.Error ? "It comes back if it gets worse. " : "";
        if (!Dialogs.Confirm($"Turn off this warning?\n\n{f.Title}\n\nIt won't be shown on the dashboards or sent by e-mail or notification any more. " +
                             comesBack + "You can turn it back on in Settings › Health monitor.", "Turn off a warning")) return;
        try
        {
            _s.UpdateConfig(c =>
            {
                c.Monitor.Muted.RemoveAll(m => m.Key == f.Key);
                c.Monitor.Muted.Add(MonitorService.MuteFor(f));
            });
        }
        catch (Exception ex)
        {
            Dialogs.Error("The warning couldn't be turned off: " + ex.Message);
            return;
        }
        EngineLog.Info($"Warning turned off from the desktop app: '{f.Title}'");
        _ = EvaluateFindingsAsync();
    }

    private void ResumeBackups()
    {
        try { JobControl.Resume(_s.Paths, Elevation.CurrentUser + " (desktop app)"); }
        catch (Exception ex) { Dialogs.Error("Could not resume backups: " + ex.Message); }
        RefreshStates();
        _ = EvaluateFindingsAsync();
    }

    public bool HasJobs => Jobs.Count > 0;
    public bool HasFindings => Findings.Count > 0;
    public bool HasEvents => Events.Count > 0;

    private StatusKind _headlineKind;
    public StatusKind HeadlineKind { get => _headlineKind; private set => Set(ref _headlineKind, value); }
    private string _headline = "";
    public string Headline { get => _headline; private set => Set(ref _headline, value); }
    private string _headlineDetail = "";
    public string HeadlineDetail { get => _headlineDetail; private set => Set(ref _headlineDetail, value); }

    private string _lastBackup = "—", _lastBackupCaption = "", _nextBackup = "—", _nextBackupCaption = "",
        _protected = "—", _protectedCaption = "", _driveSummary = "—", _driveCaption = "";
    public string LastBackup { get => _lastBackup; private set => Set(ref _lastBackup, value); }
    public string LastBackupCaption { get => _lastBackupCaption; private set => Set(ref _lastBackupCaption, value); }
    public string NextBackup { get => _nextBackup; private set => Set(ref _nextBackup, value); }
    public string NextBackupCaption { get => _nextBackupCaption; private set => Set(ref _nextBackupCaption, value); }
    public string ProtectedData { get => _protected; private set => Set(ref _protected, value); }
    public string ProtectedCaption { get => _protectedCaption; private set => Set(ref _protectedCaption, value); }
    public string DriveSummary { get => _driveSummary; private set => Set(ref _driveSummary, value); }
    public string DriveCaption { get => _driveCaption; private set => Set(ref _driveCaption, value); }
    private StatusKind _driveKind;
    public StatusKind DriveKind { get => _driveKind; private set => Set(ref _driveKind, value); }

    public override void OnNavigatedTo() => RefreshStates();

    public override void Tick(int second)
    {
        foreach (var card in Jobs) card.RefreshLive();
        if (second % 5 == 0) RefreshStates();
        if (second % 30 == 1) _ = EvaluateFindingsAsync();
    }

    private void Rebuild()
    {
        var existing = Jobs.ToDictionary(j => j.Job.Id);
        Jobs.Clear();
        foreach (var job in _s.Config.Jobs)
            Jobs.Add(existing.TryGetValue(job.Id, out var card) ? card.WithJob(job) : new JobCardViewModel(_s, _main, job));
        OnPropertyChanged(nameof(HasJobs));
        RefreshStates();
        _ = EvaluateFindingsAsync();
    }

    public void RefreshStates()
    {
        RefreshPause();
        foreach (var card in Jobs) card.RefreshState(_findings);
        var events = _s.History.ReadEvents(8);
        Events.Clear();
        foreach (var e in events) Events.Add(new EventItemViewModel(e));
        OnPropertyChanged(nameof(HasEvents));
        UpdateStats();
    }

    private async Task EvaluateFindingsAsync()
    {
        if (_evaluating) return;
        _evaluating = true;
        try
        {
            var checkTasks = _s.IsElevated && !_s.DemoMode;
            var drives = _s.Drives ?? new DriveHealthReport();
            var config = _s.Config;
            var report = _s.DemoFindings != null
                ? new MonitorReport { Findings = _s.DemoFindings }
                : await Task.Run(() => new MonitorService(config, _s.Paths).EvaluateAsync(checkTasks, drives));
            _findings = report.Findings.OrderByDescending(f => f.Level).ToList();
            Findings.Clear();
            foreach (var f in _findings.Where(f => f.Level >= NotifyLevel.Warning)) Findings.Add(f);
            OnPropertyChanged(nameof(HasFindings));
            Badge = Findings.Count;
            RefreshStates();
        }
        catch (Exception ex)
        {
            EngineLog.Warn("Dashboard evaluation failed: " + ex.Message);
        }
        finally { _evaluating = false; }
    }

    private void UpdateStats()
    {
        var enabled = Jobs.Where(j => j.Job.Enabled).ToList();
        var running = Jobs.Where(j => j.IsRunning).ToList();
        var lastSuccess = enabled.Where(j => j.State.LastSuccessUtc != null).OrderByDescending(j => j.State.LastSuccessUtc).FirstOrDefault();
        LastBackup = lastSuccess == null ? "Never" : Format.Relative(lastSuccess.State.LastSuccessUtc);
        LastBackupCaption = lastSuccess == null ? "No successful backup yet" : lastSuccess.Job.Name;

        var next = enabled.Select(j => (j, at: TaskSchedulerService.NextRunLocal(j.Job))).Where(x => x.at != null).OrderBy(x => x.at).FirstOrDefault();
        NextBackup = next.at is { } at ? at.ToString("t") : "Not scheduled";
        NextBackupCaption = next.at is { } at2 ? $"{(at2.Date == DateTime.Today ? "Today" : at2.Date == DateTime.Today.AddDays(1) ? "Tomorrow" : at2.ToString("ddd"))} · {next.j.Job.Name}" : "Set a schedule on the Jobs page";

        var bytes = enabled.Sum(j => j.State.LastSourceBytes ?? 0);
        var files = enabled.Sum(j => j.State.LastSourceFiles ?? 0);
        ProtectedData = bytes > 0 ? Format.Bytes(bytes) : "—";
        ProtectedCaption = bytes > 0 ? $"{files:N0} files in {enabled.Count} job{(enabled.Count == 1 ? "" : "s")}" : "Run a backup to measure";

        if (running.Count > 0)
        {
            HeadlineKind = StatusKind.Running;
            Headline = running.Count == 1 ? $"Backing up {running[0].Job.Name}…" : $"{running.Count} backups running…";
            HeadlineDetail = running[0].PhaseText;
        }
        else if (enabled.Count == 0)
        {
            HeadlineKind = StatusKind.Neutral;
            Headline = Jobs.Count == 0 ? "Let's protect your data" : "All jobs are disabled";
            HeadlineDetail = Jobs.Count == 0 ? "Create a backup job or import your existing robocopy scripts." : "Enable a job on the Jobs page.";
        }
        else
        {
            var errors = _findings.Count(f => f.Level >= NotifyLevel.Error) + enabled.Count(j => j.Kind == StatusKind.Error);
            var warnings = _findings.Count(f => f.Level == NotifyLevel.Warning) + enabled.Count(j => j.Kind == StatusKind.Warning);
            if (errors > 0)
            {
                HeadlineKind = StatusKind.Error;
                Headline = "Your backups need attention";
                HeadlineDetail = _findings.FirstOrDefault(f => f.Level >= NotifyLevel.Error)?.Title
                                 ?? enabled.First(j => j.Kind == StatusKind.Error).Job.Name + ": " + enabled.First(j => j.Kind == StatusKind.Error).StatusText;
            }
            else if (warnings > 0)
            {
                HeadlineKind = StatusKind.Warning;
                Headline = "Protected, with warnings";
                HeadlineDetail = _findings.FirstOrDefault()?.Title ?? enabled.First(j => j.Kind == StatusKind.Warning).LastSummary ?? "";
            }
            else if (enabled.All(j => j.State.LastSuccessUtc != null))
            {
                HeadlineKind = StatusKind.Good;
                Headline = "Your data is protected";
                HeadlineDetail = $"All {enabled.Count} backup job{(enabled.Count == 1 ? " is" : "s are")} healthy. Last backup {LastBackup}; next at {NextBackup}.";
            }
            else
            {
                HeadlineKind = StatusKind.Info;
                Headline = "Waiting for the first backup";
                HeadlineDetail = "Run a job now or wait for its schedule.";
            }
        }
        _main.UpdateStatus(HeadlineKind, Headline);
    }

    private void UpdateDisks()
    {
        Disks.Clear();
        var report = _s.Drives;
        if (report == null) return;
        foreach (var d in report.Disks.OrderBy(d => d.Number)) Disks.Add(new DiskCardViewModel(d, report));
        var bad = report.Disks.Count(d => d.Level >= HealthLevel.Warning);
        DriveKind = report.Disks.Any(d => d.Level == HealthLevel.Critical) ? StatusKind.Error : bad > 0 ? StatusKind.Warning : StatusKind.Good;
        DriveSummary = report.Error != null ? "Unavailable" : bad == 0 ? "Healthy" : $"{bad} need{(bad == 1 ? "s" : "")} attention";
        DriveCaption = report.Error ?? $"{report.Disks.Count} disk{(report.Disks.Count == 1 ? "" : "s")} · checked {Format.Relative(report.CollectedUtc)}";
        _ = EvaluateFindingsAsync();
    }

    private async Task RefreshDrivesAsync()
    {
        DriveCaption = "Checking…";
        await _s.RefreshDrivesAsync();
    }

    private void RunAll()
    {
        var errors = new List<string>();
        foreach (var j in Jobs.Where(j => j.Job.Enabled && !j.IsRunning))
        {
            try { _s.StartJob(j.Job); }
            catch (Exception ex) { errors.Add($"{j.Job.Name}: {ex.Message}"); }
        }
        if (errors.Count > 0) Dialogs.Error(string.Join("\n", errors));
    }
}

public sealed class JobCardViewModel : ObservableObject
{
    private readonly AppServices _s;
    private readonly MainViewModel _main;
    private LiveStatus? _previewLive;
    private List<MonitorFinding> _findings = new();

    public JobCardViewModel(AppServices s, MainViewModel main, BackupJob job)
    {
        _s = s;
        _main = main;
        Job = job;
        State = s.History.LoadJobState(job.Id);
        RunCommand = new RelayCommand(() => { _s.StartJob(Job); RefreshLive(); }, () => !IsBusy && Job.Enabled);
        StopCommand = new RelayCommand(() => _s.CancelJob(Job.Id), () => Live != null);
        PreviewCommand = new AsyncCommand(PreviewAsync, () => !IsBusy);
        ReviewCommand = new RelayCommand(() => HoldReviewWindow.Show(_s, Job, State, this), () => State.PendingHold != null);
        OpenDestinationCommand = new RelayCommand(() => AppServices.OpenPath(_s.ResolveDestination(Job)));
        EditCommand = new RelayCommand(() => _main.ShowJobs(jobId: Job.Id));
        HistoryCommand = new RelayCommand(() => _main.ShowHistory(Job.Id));
    }

    public BackupJob Job { get; private set; }
    public JobState State { get; private set; }
    public LiveStatus? Live { get; private set; }

    public ICommand RunCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand PreviewCommand { get; }
    public ICommand ReviewCommand { get; }
    public ICommand OpenDestinationCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand HistoryCommand { get; }

    public JobCardViewModel WithJob(BackupJob job)
    {
        Job = job;
        OnPropertyChanged(string.Empty);
        return this;
    }

    public void RefreshState(List<MonitorFinding> findings)
    {
        State = _s.History.LoadJobState(Job.Id);
        _findings = findings.Where(f => f.JobId == Job.Id).ToList();
        OnPropertyChanged(string.Empty);
    }

    public void RefreshLive()
    {
        var live = _s.History.ReadActiveStatus(Job.Id) ?? _previewLive;
        var was = Live != null;
        Live = live;
        if (was && live == null) State = _s.History.LoadJobState(Job.Id);
        OnPropertyChanged(string.Empty);
    }

    public bool IsRunning => Live != null && Live.Phase != RunPhase.Finished;
    public bool IsBusy => IsRunning;
    public bool IsIdle => !IsRunning;

    public string Name => Job.Name;
    public string Route => $"{Job.SourceDisplay}   →   {Job.DestinationPath}";
    public string ModeText => !Job.Enabled ? "Disabled"
        : Job.Mode == BackupMode.Mirror
            ? Job.Versioning.Enabled ? $"Mirror · versions kept {Job.Versioning.KeepDays} days" : "Mirror · no versioning"
            : "Additive · never deletes";

    private (JobHealth Health, string Text) Status => JobStatus.Describe(Job, State, Live, _findings);
    public StatusKind Kind => (StatusKind)(int)Status.Health;
    public string StatusText => Status.Text;

    public string LastRunText => State.LastRunUtc == null ? "Never" : Format.Relative(State.LastRunUtc);
    public string LastSuccessText => State.LastSuccessUtc == null ? "Never" : Format.Relative(State.LastSuccessUtc);
    public string NextRunText => TaskSchedulerService.NextRunLocal(Job) is { } n ? Format.LocalTime(n.ToUniversalTime()) : Job.Schedule.Enabled ? "—" : "Manual only";
    public string LastSummary => State.PendingHold != null && !IsRunning
        ? "Paused by the safety guard — nothing was changed. Review below."
        : State.LastSummary ?? "This job hasn't run yet.";
    public string ProtectedText => State.LastSourceBytes is { } b ? $"{Format.Bytes(b)}" : "—";
    public string ProtectedFiles => State.LastSourceFiles is { } f ? $"{f:N0} files" : "";

    public string? IssueText => _findings.OrderByDescending(f => f.Level).FirstOrDefault() is { } f ? f.Title : null;
    public bool HasIssue => !IsRunning && State.PendingHold == null && IssueText != null;

    public bool HasHold => State.PendingHold != null && !IsRunning;
    public string HoldText => State.PendingHold?.Reason ?? "";

    public double Progress => Live?.Percent ?? 0;
    public bool IsIndeterminate => Live != null && Live.Percent == null;
    public string PhaseText => Live?.PhaseText ?? "";
    public string CurrentItem => Live?.CurrentItem ?? "";

    public string EtaText
    {
        get
        {
            if (Live == null) return "";
            var elapsed = DateTime.UtcNow - Live.StartedUtc;
            var text = $"Elapsed {Format.Duration(elapsed)}";
            if (Live.Phase == RunPhase.Copying && Live.BytesTotal > 0 && Live.BytesDone > 0)
            {
                var phaseElapsed = (DateTime.UtcNow - Live.PhaseStartedUtc).TotalSeconds;
                var rate = Live.BytesDone / Math.Max(1, phaseElapsed);
                var remaining = TimeSpan.FromSeconds((Live.BytesTotal - Live.BytesDone) / Math.Max(1, rate));
                text += $" · {Format.Bytes(Live.BytesDone)} of {Format.Bytes(Live.BytesTotal)} · {Format.Bytes((long)rate)}/s · ~{Format.Duration(remaining)} left";
            }
            return text;
        }
    }

    private async Task PreviewAsync()
    {
        var job = Job.Clone();
        var config = _s.Config;
        _previewLive = new LiveStatus { JobId = job.Id, Phase = RunPhase.Scanning, PhaseText = "Previewing changes…", StartedUtc = DateTime.UtcNow, PhaseStartedUtc = DateTime.UtcNow };
        RefreshLive();
        RunRecord result;
        try
        {
            if (_s.DemoMode)
            {
                await Task.Delay(800);
                result = new RunRecord { Outcome = RunOutcome.Preview, JobName = job.Name, Summary = "Demo mode", Scan = new ScanStats { NewFiles = 12, NewBytes = 1 << 30 } };
            }
            else
            {
                result = await Task.Run(() => new BackupRunner(config, job, _s.Paths, RunTrigger.Preview, live =>
                {
                    var copy = Core.Storage.Json.Clone(live);
                    Application.Current.Dispatcher.BeginInvoke(() => { _previewLive = copy; RefreshLive(); });
                }).RunAsync());
            }
        }
        finally
        {
            _previewLive = null;
            RefreshLive();
        }
        PreviewWindow.Show(_s, Job, result);
    }
}

public sealed class DiskCardViewModel
{
    public DiskCardViewModel(DiskHealth d, DriveHealthReport report)
    {
        Disk = d;
        Volumes = d.Letters.Select(l => report.Volumes.FirstOrDefault(v => v.Letter.Equals(l, StringComparison.OrdinalIgnoreCase)))
            .Where(v => v != null).Select(v => new VolumeViewModel(v!)).ToList();
    }

    public DiskHealth Disk { get; }
    public List<VolumeViewModel> Volumes { get; }
    public string Name => string.IsNullOrWhiteSpace(Disk.Name) ? $"Disk {Disk.Number}" : Disk.Name!;
    public string Detail => string.Join(" · ", new[] { Format.Bytes(Disk.Size), Disk.BusType, Disk.MediaType == "Unspecified" ? null : Disk.MediaType }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public StatusKind Kind => Disk.Level switch
    {
        HealthLevel.Critical => StatusKind.Error,
        HealthLevel.Warning => StatusKind.Warning,
        HealthLevel.Info => StatusKind.Good,
        _ => StatusKind.Good,
    };
    public string StatusText => Disk.Level switch
    {
        HealthLevel.Critical => "Critical",
        HealthLevel.Warning => "Warning",
        _ => "Healthy",
    };
    public string TemperatureText => Disk.EffectiveTemperature is { } t ? $"{t} °C" : "—";
    public string PowerOnText => Disk.PowerOnHours is { } h ? h > 24 * 365 ? $"{h / 24.0 / 365:0.0} years" : $"{h:N0} h" : "—";
    public string IssueText => Disk.Level >= HealthLevel.Warning ? string.Join(" ", Disk.Issues) : "";
}

public sealed class VolumeViewModel(VolumeHealth v)
{
    public string Letter => v.Letter + ":";
    public string Label => string.IsNullOrWhiteSpace(v.Label) ? "Local Disk" : v.Label!;
    public double UsedPercent => v.UsedPercent;
    public string FreeText => $"{Format.Bytes(v.Free)} free of {Format.Bytes(v.Size)}";
    public bool IsLow => v.FreePercent < 10;
}

public sealed class EventItemViewModel(AppEvent e)
{
    public string Title => e.Title;
    public string Message => e.Message;
    public string TimeText => Format.Relative(e.TimeUtc);
    public StatusKind Kind => e.Level switch
    {
        NotifyLevel.Error => StatusKind.Error,
        NotifyLevel.Warning => StatusKind.Warning,
        NotifyLevel.Success => StatusKind.Good,
        _ => StatusKind.Info,
    };
}
