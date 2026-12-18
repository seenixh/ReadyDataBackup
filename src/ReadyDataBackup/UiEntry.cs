using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Updates;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;
using ReadyDataBackup.ViewModels;
using ReadyDataBackup.Views;

namespace ReadyDataBackup;

#pragma warning disable WPF0001 // ThemeMode is marked experimental

internal static class UiEntry
{
    private const string MutexName = @"Local\ReadyDataBackup.UI";
    private const string ActivateEventName = @"Local\ReadyDataBackup.UI.Activate";

    /// <summary>Desktop app. Only one instance per session; a second launch brings the first to the front.</summary>
    public static int RunGui(bool startHidden, bool afterUpdate = false)
    {
        // A test copy (its own data folder) runs next to the real app.
        var test = ProjectLinks.IsTestCopy ? ".Test" : "";
        using var mutex = new Mutex(true, MutexName + test, out var first);
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName + test);
        if (!first)
        {
            if (!startHidden) activate.Set();
            return 0;
        }

        var paths = AppPaths.Default;
        try
        {
            paths.EnsureCreated();
            EngineLog.Init(paths.LogsDir, "ui");
            if (Elevation.IsElevated && !paths.TryHardenPermissions(out var err))
                EngineLog.Warn("Could not secure the data folder: " + err);
        }
        catch (UnauthorizedAccessException)
        {
            MessageBox.Show($"Ready Data Backup can't open its data folder ({paths.Root}).\n\nRun it as administrator.",
                "Ready Data Backup", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => EngineLog.Error("Unhandled exception", e.ExceptionObject as Exception);

        var app = new App();
        app.InitializeComponent();
        var services = new AppServices(paths);
        ThemeManager.Apply(services.Config.General.Theme);
        var vm = new MainViewModel(services);
        ThemeManager.Changed += vm.RefreshVisuals;
        var window = new MainWindow(vm) { HideOnClose = services.Config.General.CloseToTray };
        app.MainWindow = window;

        var tray = new TrayIcon(services, vm);
        var exiting = false;
        tray.OpenRequested += window.BringToFront;
        tray.RunAllRequested += () =>
        {
            if (vm.Dashboard.RunAllCommand.CanExecute(null)) vm.Dashboard.RunAllCommand.Execute(null);
        };
        tray.ExitRequested += () =>
        {
            if (vm.Jobs.HasUnsaved)
            {
                window.BringToFront();
                if (!vm.ConfirmClose()) return;
            }
            exiting = true;
            window.ReallyClosing = true;
            window.Close();
            app.Shutdown();
        };
        services.ConfigChanged += () =>
        {
            window.HideOnClose = services.Config.General.CloseToTray;
            if (services.Config.General.Theme != ThemeManager.Current) ThemeManager.Apply(services.Config.General.Theme);
            vm.Updates.Model.SettingsChanged();
        };
        window.ConfirmClose = vm.ConfirmClose;
        window.Closed += (_, _) => { exiting = true; app.Shutdown(); };
        // Unsaved jobs are kept for next time, also when Windows signs out or restarts.
        app.SessionEnding += (_, _) =>
        {
            window.ReallyClosing = true; // no questions while Windows shuts down
            vm.Jobs.PersistDrafts();
        };
        // Download and install: Setup has started and asks the app to close; it opens it again when it's done.
        vm.Updates.Model.ExitRequested += () =>
        {
            vm.Jobs.PersistDrafts();
            exiting = true;
            window.ReallyClosing = true;
            window.Close();
            app.Shutdown();
        };
        vm.Updates.Model.ShowRequested += () =>
        {
            vm.ShowUpdates();
            window.BringToFront();
        };

        var listener = new Thread(() =>
        {
            while (activate.WaitOne())
            {
                if (exiting) return;
                app.Dispatcher.BeginInvoke(window.BringToFront);
            }
        }) { IsBackground = true, Name = "Activation listener" };
        listener.Start();

        vm.Start();
        if (!startHidden) window.Show();
        vm.Updates.Model.Start(restartedBySetup: afterUpdate);
        var code = app.Run();
        vm.Stop();
        vm.Jobs.PersistDrafts();
        tray.Dispose();
        return code;
    }

    // ---- Screenshots -------------------------------------------------------------------------

    /// <summary>Renders every page and dialog with demo data, in light and dark themes, to PNG files.</summary>
    public static int RunScreenshots(string dir)
    {
        Directory.CreateDirectory(dir);
        var root = Path.Combine(Path.GetTempPath(), "ReadyDataBackupDemo-" + Guid.NewGuid().ToString("N")[..6]);
        Environment.SetEnvironmentVariable(AppPaths.DataEnvVar, root);
        var paths = new AppPaths(root);
        paths.EnsureCreated();
        EngineLog.Init(paths.LogsDir, "demo");
        var services = DemoData.Create(paths);

        var app = new App();
        app.InitializeComponent();
        var vm = new MainViewModel(services);
        var window = new MainWindow(vm)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000, Top = -32000, Width = 1340, Height = 880,
            ShowActivated = false, ShowInTaskbar = false,
        };
        app.MainWindow = window;
        var exit = 0;
        app.Startup += async (_, _) =>
        {
            try { await CaptureAll(app, window, vm, services, dir); }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString());
                exit = 1;
            }
            finally
            {
                app.Shutdown();
            }
        };
        app.Run();
        try { Directory.Delete(root, true); } catch { /* temp */ }
        return exit;
    }

    private static async Task CaptureAll(App app, MainWindow window, MainViewModel vm, AppServices s, string dir)
    {
        window.Show();
        vm.Start();
        await Task.Delay(800);
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeManager.Apply(theme);
            var t = theme.ToString().ToLowerInvariant();
            await Task.Delay(600);
            vm.RefreshVisuals();
            var n = 1;
            foreach (var page in vm.Pages)
            {
                vm.SelectedPage = page;
                await Task.Delay(page is DashboardViewModel or JobsViewModel ? 900 : 1600);
                window.UpdateLayout();
                Save(Snapshot(window.Root, window.Root.ActualWidth, window.Root.ActualHeight), Path.Combine(dir, $"{t}-{n:00}-{page.Title.ToLowerInvariant()}.png"));
                if (page is DashboardViewModel or JobsViewModel or SettingsViewModel)
                {
                    var sv = FindAll<ScrollViewer>(window.ContentHost).OrderByDescending(x => x.ExtentHeight).FirstOrDefault();
                    if (sv?.Content is FrameworkElement content)
                        Save(Snapshot(content, content.ActualWidth, content.ActualHeight, pad: 24), Path.Combine(dir, $"{t}-{n:00}-{page.Title.ToLowerInvariant()}-full.png"));
                }
                n++;
            }

            // Dialogs
            var inbox = s.Config.Jobs.Last();
            var state = s.History.LoadJobState(inbox.Id);
            if (state.PendingHold != null)
                await CaptureWindow(new HoldReviewWindow(s, inbox, state, state.PendingHold), Path.Combine(dir, $"{t}-{n++:00}-hold-review.png"));
            var main = s.Config.Jobs.First();
            var preview = new RunRecord
            {
                Outcome = RunOutcome.Preview, JobName = main.Name,
                Scan = new ScanStats { NewFiles = 214, NewBytes = 3_400_000_000, ChangedFiles = 18, ChangedBytes = 120_000_000, DeletedFiles = 6, DeletedBytes = 9_000_000, SourceFiles = 412_885, SourceBytes = 7_058_000_000_000, Seconds = 251 },
            };
            await CaptureWindow(new PreviewWindow(s, main, preview), Path.Combine(dir, $"{t}-{n:00}-preview.png"));
        }

        // The grey themes: dashboard and settings only.
        foreach (var theme in new[] { AppTheme.Grey, AppTheme.MediumGrey, AppTheme.DarkGrey })
        {
            ThemeManager.Apply(theme);
            var t = theme switch { AppTheme.MediumGrey => "medium-grey", AppTheme.DarkGrey => "dark-grey", _ => "grey" };
            await Task.Delay(600);
            vm.RefreshVisuals();
            foreach (var page in new PageViewModel[] { vm.Dashboard, vm.Settings })
            {
                vm.SelectedPage = page;
                await Task.Delay(1200);
                window.UpdateLayout();
                Save(Snapshot(window, window.ActualWidth, window.ActualHeight, useWindowBackground: true),
                    Path.Combine(dir, $"theme-{t}-{page.Title.ToLowerInvariant()}.png"));
            }
        }
        // Paused backups banner.
        ThemeManager.Apply(AppTheme.Light);
        Core.Engine.JobControl.Pause(s.Paths, TimeSpan.FromHours(4), "Administrator (desktop app)", "swapping the media drive");
        vm.SelectedPage = vm.Dashboard;
        vm.Dashboard.RefreshStates();
        await Task.Delay(1200);
        window.UpdateLayout();
        Save(Snapshot(window.Root, window.Root.ActualWidth, window.Root.ActualHeight), Path.Combine(dir, "light-paused-dashboard.png"));
        Core.Engine.JobControl.Resume(s.Paths, "demo");
        ThemeManager.Apply(AppTheme.System);
        vm.Stop();
    }

    private static async Task CaptureWindow(Window w, string file)
    {
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -32000;
        w.Top = -32000;
        w.ShowActivated = false;
        w.Show();
        await Task.Delay(500);
        w.UpdateLayout();
        if (w.Content is FrameworkElement fe) Save(Snapshot(fe, fe.ActualWidth, fe.ActualHeight), file);
        w.Close();
    }

    private static BitmapSource Snapshot(FrameworkElement element, double width, double height, double pad = 0, bool useWindowBackground = false)
    {
        if (useWindowBackground && element is Window win && win.Content is FrameworkElement content)
        {
            element = content;
            width = content.ActualWidth;
            height = content.ActualHeight;
        }
        var w = (int)Math.Ceiling(width + pad * 2);
        var h = (int)Math.Ceiling(height + pad * 2);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = Application.Current.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(pad, pad, width, height));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }

    private static void Save(BitmapSource bmp, string file)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(file);
        enc.Save(fs);
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var x in FindAll<T>(child)) yield return x;
        }
    }
}
