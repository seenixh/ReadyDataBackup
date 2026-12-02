using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;
using ReadyDataBackup.Views;

namespace ReadyDataBackup.ViewModels;

public sealed class HistoryViewModel : PageViewModel
{
    private readonly AppServices _s;
    private List<RunRowViewModel> _all = new();
    private RunRowViewModel? _selected;
    private string _jobFilter = AllJobs;
    private string _outcomeFilter = AllOutcomes;
    private bool _loading;
    private const string AllJobs = "All jobs";
    private const string AllOutcomes = "All results";

    public HistoryViewModel(AppServices s)
    {
        _s = s;
        RefreshCommand = new AsyncCommand(LoadAsync);
        OpenCopyLogCommand = new RelayCommand(() => AppServices.OpenInNotepad(Selected?.Record.CopyLogFile), () => Selected?.Record.CopyLogFile != null);
        OpenScanLogCommand = new RelayCommand(() => AppServices.OpenInNotepad(Selected?.Record.ScanLogFile), () => Selected?.Record.ScanLogFile != null);
        OpenChangesCommand = new RelayCommand(() => AppServices.OpenInNotepad(Selected?.Record.ChangesFile), () => Selected?.Record.ChangesFile != null);
        CopyReportCommand = new RelayCommand(() => Clipboard.SetText(RunReport.Build(Selected!.Record)), () => Selected != null);
        ReviewHoldCommand = new RelayCommand(ReviewHold, () => Selected?.IsPendingHold == true);
    }

    public override string Title => "History";
    public override string Glyph => "";

    public ObservableCollection<RunRowViewModel> Runs { get; } = new();
    public ObservableCollection<string> JobFilters { get; } = new() { AllJobs };
    public List<string> OutcomeFilters { get; } = [AllOutcomes, "Success", "Warning", "Failed", "SafetyHold", "Cancelled", "Skipped"];

    public string JobFilter { get => _jobFilter; set { if (Set(ref _jobFilter, value ?? AllJobs)) ApplyFilter(); } }
    public string OutcomeFilter { get => _outcomeFilter; set { if (Set(ref _outcomeFilter, value ?? AllOutcomes)) ApplyFilter(); } }

    public RunRowViewModel? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) OnPropertyChanged(nameof(HasSelection)); }
    }

    public bool HasSelection => Selected != null;
    public bool IsLoading { get => _loading; private set => Set(ref _loading, value); }
    public string CountText => $"{Runs.Count:N0} run{(Runs.Count == 1 ? "" : "s")}";

    public ICommand RefreshCommand { get; }
    public ICommand OpenCopyLogCommand { get; }
    public ICommand OpenScanLogCommand { get; }
    public ICommand OpenChangesCommand { get; }
    public ICommand CopyReportCommand { get; }
    public ICommand ReviewHoldCommand { get; }

    public override void OnNavigatedTo() => _ = LoadAsync();

    public void FilterToJob(string jobId)
    {
        var name = _s.Config.FindJob(jobId)?.Name;
        if (name != null)
        {
            if (!JobFilters.Contains(name)) JobFilters.Add(name);
            JobFilter = name;
        }
    }

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var selectedId = Selected?.Record.RunId;
            var runs = await Task.Run(() => _s.History.LoadRecentRuns(1000));
            var holds = _s.Config.Jobs.Select(j => _s.History.LoadJobState(j.Id).PendingHoldRunId).Where(x => x != null).ToHashSet();
            _all = runs.Select(r => new RunRowViewModel(r, holds.Contains(r.RunId))).ToList();
            var names = _s.Config.Jobs.Select(j => j.Name).Concat(runs.Select(r => r.JobName)).Distinct().OrderBy(n => n).ToList();
            foreach (var n in names) if (!JobFilters.Contains(n)) JobFilters.Add(n);
            ApplyFilter();
            Selected = Runs.FirstOrDefault(r => r.Record.RunId == selectedId) ?? Runs.FirstOrDefault();
        }
        finally { IsLoading = false; }
    }

    private void ApplyFilter()
    {
        Runs.Clear();
        foreach (var r in _all)
        {
            if (JobFilter != AllJobs && r.Record.JobName != JobFilter) continue;
            if (OutcomeFilter != AllOutcomes && r.Record.Outcome.ToString() != OutcomeFilter) continue;
            Runs.Add(r);
        }
        OnPropertyChanged(nameof(CountText));
    }

    private void ReviewHold()
    {
        var run = Selected?.Record;
        if (run == null) return;
        var job = _s.Config.FindJob(run.JobId);
        if (job == null) return;
        HoldReviewWindow.Show(_s, job, _s.History.LoadJobState(job.Id), null);
        _ = LoadAsync();
    }
}

public sealed class RunRowViewModel(RunRecord r, bool isPendingHold)
{
    public RunRecord Record => r;
    public bool IsPendingHold { get; } = isPendingHold;

    public string When => r.StartedUtc.ToLocalTime().ToString("ddd MMM d · h:mm tt");
    public string WhenRelative => Format.Relative(r.StartedUtc);
    public string JobName => r.JobName;
    public string Trigger => r.Trigger.ToString();
    public string Outcome => r.Outcome switch
    {
        RunOutcome.SafetyHold => "Safety hold",
        _ => r.Outcome.ToString(),
    };
    public StatusKind Kind => r.Outcome switch
    {
        RunOutcome.Success => StatusKind.Good,
        RunOutcome.Warning => StatusKind.Warning,
        RunOutcome.Failed or RunOutcome.SafetyHold => StatusKind.Error,
        RunOutcome.Running => StatusKind.Running,
        _ => StatusKind.Neutral,
    };
    public string Duration => r.EndedUtc == null ? "—" : Format.Duration(r.Duration);
    public string Changes => r.Scan.HasChanges
        ? $"+{r.Scan.NewFiles:N0} ~{r.Scan.ChangedFiles:N0} −{r.Scan.DeletedFiles:N0}"
        : r.Scan.SourceFiles > 0 ? "No changes" : "—";
    public string Copied => r.Copy.BytesCopied > 0 ? Format.Bytes(r.Copy.BytesCopied) : "—";
    public string Issues
    {
        get
        {
            var n = r.Errors.Count + r.Warnings.Count;
            return n == 0 ? "" : n.ToString();
        }
    }
    public string Summary => r.Summary;

    // Details
    public string RouteText => $"{r.SourcePath} → {r.DestinationPath}";
    public string StartedText => $"{r.StartedUtc.ToLocalTime():F} · {r.Trigger} · as {r.RunAs}";
    public string ScanText => r.Scan.SourceFiles == 0 && !r.Scan.HasChanges ? "—"
        : $"{r.Scan.SourceFiles:N0} files ({Format.Bytes(r.Scan.SourceBytes)}) compared in {Format.Duration(TimeSpan.FromSeconds(r.Scan.Seconds))}. " +
          $"{r.Scan.NewFiles:N0} new, {r.Scan.ChangedFiles:N0} updated, {r.Scan.DeletedFiles:N0} removed.";
    public string CopyText => r.Copy.ExitCode < 0 ? "Not run"
        : $"{r.Copy.FilesCopied:N0} files, {Format.Bytes(r.Copy.BytesCopied)} in {Format.Duration(TimeSpan.FromSeconds(r.Copy.Seconds))}" +
          (r.Copy.FilesFailed > 0 ? $" — {r.Copy.FilesFailed:N0} failed" : "") +
          $" (robocopy exit {r.Copy.ExitCode}: {Core.Robocopy.RobocopyCommand.DescribeExitCode(r.Copy.ExitCode)})";
    public string VersionText => r.Versions.ItemsVersioned == 0 && r.Versions.SnapshotsPruned == 0 ? "Nothing needed versioning"
        : (r.Versions.ItemsVersioned > 0 ? $"{r.Versions.ItemsVersioned:N0} items ({Format.Bytes(r.Versions.BytesVersioned)}) saved to snapshot {r.Versions.Snapshot}. " : "") +
          (r.Versions.SnapshotsPruned > 0 ? $"{r.Versions.SnapshotsPruned} old snapshot(s) removed ({Format.Bytes(r.Versions.BytesPruned)})." : "");
    public string VerifyText => r.Verify.FilesChecked == 0 ? "Not run"
        : $"{r.Verify.FilesChecked:N0} files ({Format.Bytes(r.Verify.BytesChecked)}) compared by SHA-256 — " +
          (r.Verify.Mismatches == 0 ? "all identical." : $"{r.Verify.Mismatches} MISMATCH(ES): {string.Join(", ", r.Verify.MismatchPaths.Take(5))}");
    public string SpaceText => r.DestFreeBytes.HasValue ? $"{Format.Bytes(r.DestFreeBytes)} free of {Format.Bytes(r.DestTotalBytes)} after the run" : "—";
    public List<string> Messages => r.Errors.Select(e => "Error: " + e).Concat(r.Warnings).Concat(r.Notes.Select(n => "Note: " + n)).ToList();
    public bool HasMessages => Messages.Count > 0;
    public List<string> FileErrors => r.CopyErrors.Select(e => $"{e.Path}\n    {e.Action} failed — {e.Message} (error {e.Code})").ToList();
    public bool HasFileErrors => r.CopyErrors.Count > 0;
    public string? HoldText => r.Hold?.Reason;
}
