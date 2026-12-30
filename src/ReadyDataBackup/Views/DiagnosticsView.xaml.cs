using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ReadyDataBackup.ViewModels;

namespace ReadyDataBackup.Views;

/// <summary>The Diagnostics page: keeps the log at its newest entry while it is scrolled there, and copies entries.</summary>
public partial class DiagnosticsView : UserControl
{
    private DiagnosticsViewModel? _vm;

    /// <summary>
    /// On the way to the newest entry: the list only estimates the height of entries it hasn't shown yet, so it can take
    /// more than one step to get there.
    /// </summary>
    private bool _goingToEnd;

    public DiagnosticsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Attach(DataContext as DiagnosticsViewModel);
            ToEnd();
        };
        Unloaded += (_, _) => Attach(null);
        Log.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => CopySelected(), (_, e) => e.CanExecute = Log.SelectedItems.Count > 0));
    }

    private void Attach(DiagnosticsViewModel? vm)
    {
        if (_vm != null) _vm.EntriesReplaced -= ToEnd;
        _vm = vm;
        if (_vm != null) _vm.EntriesReplaced += ToEnd;
    }

    private void ToEnd()
    {
        if (_vm != null) _vm.AtEnd = true;
        // After the entries are laid out
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (Log.Items.Count == 0) return;
            _goingToEnd = true;
            Log.ScrollIntoView(Log.Items[^1]);
        });
    }

    private void Log_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_vm == null || e.OriginalSource is not ScrollViewer sv) return;
        bool there = sv.VerticalOffset >= sv.ScrollableHeight - 4;
        if (_goingToEnd)
        {
            if (there) _goingToEnd = false;
            else sv.ScrollToEnd();
        }
        // Someone scrolled (that also changes the estimated height), rather than the window changing size
        else if (e.VerticalChange != 0 && e.ViewportHeightChange == 0 && e.ViewportWidthChange == 0) _vm.AtEnd = there;
        // Entries were added, or the window's size changed: stay at the newest if it was there
        else if (_vm.AtEnd && !there)
        {
            _goingToEnd = true;
            sv.ScrollToEnd();
        }
    }

    private void CopySelected()
    {
        var lines = Log.Items.Cast<object>().Where(Log.SelectedItems.Contains).Select(x => x.ToString());
        try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); }
        catch (System.Runtime.InteropServices.ExternalException) { /* another program has the clipboard open */ }
    }

    private void Search_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || SearchBox.Text.Length == 0) return;
        SearchBox.Clear();
        e.Handled = true;
    }
}
