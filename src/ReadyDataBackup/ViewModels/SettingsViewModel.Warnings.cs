using System.Collections.ObjectModel;
using System.Windows.Input;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Monitoring;
using ReadyDataBackup.Core.Scheduling;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;

namespace ReadyDataBackup.ViewModels;

/// <summary>Settings › Health monitor: warnings the user turned off, and the old robocopy tasks with what replaced them.</summary>
public sealed partial class SettingsViewModel
{
    public ObservableCollection<MutedWarningItem> MutedWarnings { get; } = new();
    public bool HasMutedWarnings => MutedWarnings.Count > 0;
    public ICommand UnmuteCommand { get; private set; } = null!;

    private void InitWarnings()
    {
        UnmuteCommand = new RelayCommand(p => Unmute(p as MutedWarningItem), _ => !_s.DemoMode);
        RefreshMuted();
        _s.ConfigChanged += RefreshMuted;
    }

    private void RefreshMuted()
    {
        var items = _s.Config.Monitor.Muted.OrderByDescending(m => m.MutedUtc).Select(m => new MutedWarningItem(m)).ToList();
        if (items.Select(i => i.Key).SequenceEqual(MutedWarnings.Select(i => i.Key))) return;
        MutedWarnings.Clear();
        foreach (var i in items) MutedWarnings.Add(i);
        OnPropertyChanged(nameof(HasMutedWarnings));
    }

    private void Unmute(MutedWarningItem? item)
    {
        if (item == null) return;
        _s.UpdateConfig(c => c.Monitor.Muted.RemoveAll(m => m.Key == item.Key));
        EngineLog.Info($"Warning turned back on from the desktop app: '{item.Title}'");
        Status = $"'{item.Title}' is turned back on. It shows and is sent again while the problem lasts.";
    }

    private static List<LegacyTaskItem> DescribeLegacy(IEnumerable<ScheduledTaskInfo> tasks, IReadOnlyList<BackupJob> jobs) =>
        tasks.Select(t => new LegacyTaskItem(t, jobs)).ToList();
}

public sealed class MutedWarningItem
{
    public MutedWarningItem(MutedWarning m)
    {
        Key = m.Key;
        Title = m.Title;
        Detail = $"Turned off {Format.LocalTime(m.MutedUtc)}. It shows again if it gets worse" +
                 (m.Kinds is { Count: > 0 } ? " or the disk gets a different problem." : ".");
    }

    public string Key { get; }
    public string Title { get; }
    public string Detail { get; }
}

/// <summary>An old robocopy task, and whether a job here backs up what it copied.</summary>
public sealed class LegacyTaskItem
{
    public LegacyTaskItem(ScheduledTaskInfo task, IReadOnlyList<BackupJob> jobs)
    {
        Task = task;
        var copies = LegacyCoverage.Copies(task.Action);
        Uncovered = copies.Where(c => !LegacyCoverage.IsCovered(c.Source, jobs)).Select(c => c.Source).ToList();
        Coverage = string.Join("\n", copies.Select(c => LegacyCoverage.CoveredBy(c.Source, jobs) is { } job
            ? $"{c.Source} → {c.Destination}: backed up by the job '{job.Name}'"
            : $"{c.Source} → {c.Destination}: no job here backs this up"));
        CoverageKind = copies.Count == 0 ? StatusKind.Neutral : Uncovered.Count == 0 ? StatusKind.Good : StatusKind.Warning;
    }

    public ScheduledTaskInfo Task { get; }
    public string Path => Task.Path;
    public string State => Task.State;
    public string Action => Task.Action;
    public bool Enabled => Task.Enabled;
    /// <summary>What it copied that no turned-on job backs up.</summary>
    public List<string> Uncovered { get; }
    public string Coverage { get; }
    public bool HasCoverage => Coverage.Length > 0;
    public StatusKind CoverageKind { get; }
}
