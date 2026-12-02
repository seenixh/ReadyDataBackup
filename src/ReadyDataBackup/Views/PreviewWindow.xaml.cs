using System.Windows;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.Views;

/// <summary>Result of a dry run: what the next backup would copy and remove.</summary>
public partial class PreviewWindow : Window
{
    private readonly AppServices _s;
    private readonly BackupJob _job;
    private readonly RunRecord _run;

    internal PreviewWindow(AppServices s, BackupJob job, RunRecord run)
    {
        InitializeComponent();
        _s = s;
        _job = job;
        _run = run;
        Title = $"Preview — {job.Name}";

        var ok = run.Outcome == RunOutcome.Preview;
        var kind = !ok ? StatusKind.Error : run.Hold != null ? StatusKind.Warning : run.Scan.HasChanges ? StatusKind.Info : StatusKind.Good;
        IconCircle.Background = StatusBrushes.Background(kind);
        IconGlyph.Foreground = StatusBrushes.Foreground(kind);
        IconGlyph.Text = ok ? "" : StatusBrushes.Glyph(kind);

        if (!ok)
        {
            HeaderText.Text = "The preview couldn't finish";
            SubText.Text = run.Summary;
            Tiles.Visibility = Visibility.Collapsed;
        }
        else
        {
            HeaderText.Text = run.Scan.HasChanges ? $"The next backup would copy {Format.Bytes(run.Scan.BytesToCopy)}" : "The backup is already up to date";
            SubText.Text = $"Compared {run.Scan.SourceFiles:N0} files ({Format.Bytes(run.Scan.SourceBytes)}) in {Format.Duration(TimeSpan.FromSeconds(run.Scan.Seconds))}. Nothing was copied.";
            NewText.Text = run.Scan.NewFiles.ToString("N0");
            NewBytes.Text = Format.Bytes(run.Scan.NewBytes);
            ChangedText.Text = run.Scan.ChangedFiles.ToString("N0");
            ChangedBytes.Text = Format.Bytes(run.Scan.ChangedBytes);
            DeletedText.Text = job.Mode == BackupMode.Mirror ? run.Scan.DeletedFiles.ToString("N0") : "0";
            DeletedBytes.Text = job.Mode == BackupMode.Mirror
                ? $"{Format.Bytes(run.Scan.DeletedBytes)}" + (run.Scan.DeletedDirs > 0 ? $" · {run.Scan.DeletedDirs:N0} folders" : "") +
                  (job.Versioning.Enabled && run.Scan.DeletedFiles > 0 ? " · kept as versions" : "")
                : "Additive mode never deletes";
        }

        HoldBox.Visibility = run.Hold != null ? Visibility.Visible : Visibility.Collapsed;
        HoldText.Text = run.Hold == null ? "" : run.Hold.Reason.TrimEnd('.') + ". A scheduled run would stop and wait for your review.";
        MessageList.ItemsSource = run.Errors.Select(e => "Error: " + e).Concat(run.Warnings).ToList();
        OpenListButton.IsEnabled = run.ChangesFile != null && File.Exists(run.ChangesFile) && run.Scan.HasChanges;
        RunButton.IsEnabled = ok && run.Scan.HasChanges && !s.DemoMode;
    }

    public static void Show(AppServices s, BackupJob job, RunRecord run)
    {
        var w = new PreviewWindow(s, job, run) { Owner = Application.Current.MainWindow is { IsVisible: true } m ? m : null };
        if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
    }

    private void OnOpenList(object sender, RoutedEventArgs e)
    {
        try { AppServices.OpenInNotepad(_run.ChangesFile); }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnRun(object sender, RoutedEventArgs e)
    {
        try
        {
            _s.StartJob(_job);
            Close();
        }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }
}
