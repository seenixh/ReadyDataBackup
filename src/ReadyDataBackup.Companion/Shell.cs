using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace ReadyDataBackup.Companion;

/// <summary>Holds the model, the tray icon and the windows for the lifetime of the app.</summary>
public sealed class Shell
{
    private readonly App _app;
    private readonly List<string> _pendingAdd = new();
    private readonly DispatcherTimer _addTimer;
    private MainWindow? _main;
    private AddWindow? _addWindow;
    private Tray? _tray;
    private bool _hintShown;

    public Shell(App app, CompanionModel? model = null)
    {
        _app = app;
        Model = model ?? new CompanionModel();
        // Explorer starts one copy per selected item: collect them for a moment, then show one window.
        _addTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _addTimer.Tick += (_, _) =>
        {
            _addTimer.Stop();
            var paths = _pendingAdd.ToList();
            _pendingAdd.Clear();
            OpenAdd(paths);
        };
    }

    public CompanionModel Model { get; }
    public Dispatcher Dispatcher => _app.Dispatcher;
    public bool Exiting { get; private set; }

    /// <param name="afterUpdate">Setup opened the companion again after Download and install.</param>
    public void Start(bool showWindow, bool afterUpdate = false)
    {
        _tray = new Tray(this);
        Model.ProblemAppeared += (title, text) => _tray?.Balloon(title, text, error: true);
        // Download and install: Setup has its administrator rights and asks the companion to close; it opens it again.
        Model.Updates.ExitRequested += Exit;
        Model.Updates.ShowRequested += () =>
        {
            ShowMain();
            _main?.ShowUpdatesCard();
        };
        if (showWindow) ShowMain();
        Model.Updates.Start(restartedBySetup: afterUpdate);
        _ = Model.RefreshAsync();
    }

    public void ShowMain()
    {
        if (_main == null)
        {
            _main = new MainWindow(this);
            _main.IsVisibleChanged += (_, _) =>
            {
                Model.WindowOpen = _main.IsVisible;
                if (_main.IsVisible) Model.RefreshSoon();
            };
        }
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        BringToFront(_main);
    }

    /// <summary>The window was closed: the app keeps running next to the clock.</summary>
    public void MainHidden()
    {
        if (_hintShown || Exiting) return;
        _hintShown = true;
        _tray?.Balloon("Still running", "Ready Data Backup Companion keeps running in the notification area so the backup server knows when this PC is on.");
    }

    public void QueueAdd(IEnumerable<string> paths)
    {
        _pendingAdd.AddRange(paths);
        _addTimer.Stop();
        _addTimer.Start();
    }

    public void OpenAdd(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0) return;
        if (!Model.IsPaired)
        {
            ShowMain();
            Model.ShowMessage("Connect this PC to the backup server first (below), then choose what to back up again.", true);
            return;
        }
        var candidates = Candidates.From(paths);
        if (candidates.Count == 0)
        {
            ShowMain();
            Model.ShowMessage("Nothing that can be backed up was found in what you chose.", true);
            return;
        }
        if (_addWindow is { IsVisible: true })
        {
            _addWindow.Merge(candidates);
            BringToFront(_addWindow);
            return;
        }
        _addWindow = new AddWindow(this, candidates);
        _addWindow.Closed += (_, _) => _addWindow = null;
        _addWindow.Show();
        BringToFront(_addWindow);
    }

    public void PickFolders(Window? owner)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Multiselect = true, Title = "Choose folders to back up" };
        if (owner != null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true) OpenAdd(dlg.FolderNames);
    }

    public void PickFiles(Window? owner)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Choose files to back up", CheckFileExists = true };
        if (owner != null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true) OpenAdd(dlg.FileNames);
    }

    /// <summary>Save logs…: one text file for a problem report, then says where it is.</summary>
    public void SaveLogs(Window? owner)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = CompanionLogs.SuggestedFileName,
            Filter = "Text file (*.txt)|*.txt",
            Title = "Save logs",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if ((owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog()) != true) return;
        try
        {
            CompanionLogs.Save(dlg.FileName, Model);
            var show = MessageBox.Show($"The logs were saved to:\n\n{dlg.FileName}\n\nPersonal details (names, user names, e-mail and IP addresses, home folders) are masked, " +
                                       "and there are no passwords or backed-up files in it. Attach it to your problem report.\n\nShow the file in File Explorer?",
                CompanionLogs.Program, MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (show == MessageBoxResult.Yes)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + dlg.FileName }, UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Write("Save logs failed: " + ex.Message);
            MessageBox.Show("The logs could not be saved: " + ex.Message, CompanionLogs.Program, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void Exit()
    {
        Exiting = true;
        _tray?.Dispose();
        _tray = null;
        _app.Shutdown();
    }

    private static void BringToFront(Window w)
    {
        w.Activate();
        if (w.IsActive) return;
        // Started from another process (Explorer): the topmost toggle gets past the foreground lock.
        w.Topmost = true;
        w.Topmost = false;
        w.Focus();
    }

    [DllImport("user32.dll")]
    internal static extern bool AllowSetForegroundWindow(int processId);
}
