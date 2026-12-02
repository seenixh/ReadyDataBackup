using System.Windows;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;
using ReadyDataBackup.ViewModels;

namespace ReadyDataBackup.Views;

/// <summary>Shows what a safety hold blocked and lets the user approve one run that makes those changes.</summary>
public partial class HoldReviewWindow : Window
{
    private readonly AppServices _s;
    private readonly BackupJob _job;
    private readonly JobState _state;
    private readonly HoldInfo _hold;

    internal HoldReviewWindow(AppServices s, BackupJob job, JobState state, HoldInfo hold)
    {
        InitializeComponent();
        _s = s;
        _job = job;
        _state = state;
        _hold = hold;

        Title = $"Review held backup — {job.Name}";
        HeaderText.Text = $"The safety guard paused “{job.Name}”";
        ReasonText.Text = hold.Reason.TrimEnd('.') + ". Nothing on the backup has been changed.";
        WhenText.Text = state.LastRunUtc is { } t ? $"Held {Format.Relative(t)} · {job.SourceDisplay} → {job.DestinationPath}" : "";
        DeletesText.Text = $"{hold.Deletes:N0} files  ({hold.DeletePercent:0.##}%)";
        ChangesText.Text = $"{hold.Changes:N0} files  ({hold.ChangePercent:0.##}%)";
        DeletesList.ItemsSource = hold.SampleDeletes;
        ChangesList.ItemsSource = hold.SampleChanges;
        DeletesTab.Header = hold.SampleDeletes.Count < hold.Deletes ? $"Deleted (first {hold.SampleDeletes.Count:N0})" : "Deleted";
        ChangesTab.Header = hold.SampleChanges.Count < hold.Changes ? $"Overwritten (first {hold.SampleChanges.Count:N0})" : "Overwritten";
        if (hold.SampleDeletes.Count == 0 && hold.SampleChanges.Count > 0) ChangesTab.IsSelected = true;
        OpenListButton.IsEnabled = hold.ChangesFile != null && File.Exists(hold.ChangesFile);

        var versions = job.Versioning.Enabled && job.Mode == BackupMode.Mirror
            ? $"If you approve, the replaced and deleted files are first moved into a snapshot and kept for {job.Versioning.KeepDays} days (Restore page)."
            : job.Mode == BackupMode.Mirror
                ? "Versioning is OFF for this job: if you approve, the deleted and overwritten files are gone from the backup for good."
                : "";
        AdviceText.Text =
            "Look through the lists. If you deleted, renamed or reorganised these files on purpose, approve the run.\r\n" +
            "If you didn't — do NOT approve. Check the source drive first: it may be failing, mounted wrong, or the files may have been " +
            "encrypted by ransomware (look for strange new extensions or ransom notes). The backup is your clean copy.\r\n" + versions;
    }

    public static void Show(AppServices s, BackupJob job, JobState state, JobCardViewModel? card)
    {
        if (state.PendingHold is not { } hold)
        {
            Dialogs.Info("This job no longer has a pending safety hold.");
            return;
        }
        var w = new HoldReviewWindow(s, job, state, hold) { Owner = Application.Current.MainWindow is { IsVisible: true } m ? m : null };
        if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (w.ShowDialog() == true) card?.RefreshLive();
    }

    private void OnOpenList(object sender, RoutedEventArgs e)
    {
        try { AppServices.OpenInNotepad(_hold.ChangesFile); }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }

    private void OnKeepPaused(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnApprove(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Confirm($"Run “{_job.Name}” now and allow up to {_hold.Deletes:N0} deletions and {_hold.Changes:N0} overwrites on the backup?\n\n" +
                             "The approval only covers about this many changes. If the source changes much more before the run, it will be held again."))
            return;
        try
        {
            if (!_s.DemoMode) JobControl.ApproveHold(_s.Paths, _job, Elevation.CurrentUser, _s.ExePath);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Dialogs.Error("Could not start the approved run: " + ex.Message);
        }
    }
}
