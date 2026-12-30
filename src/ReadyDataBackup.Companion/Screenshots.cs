using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ReadyDataBackup.Companion;

/// <summary><c>--screenshots dir</c>: renders the windows with demo data (for the README and for checking the layout).</summary>
public static class Screenshots
{
    public static int Run(string dir)
    {
        Directory.CreateDirectory(dir);
        var root = Path.Combine(Path.GetTempPath(), "ReadyDataBackupCompanionDemo-" + Guid.NewGuid().ToString("N")[..6]);
        Environment.SetEnvironmentVariable(CompanionPaths.DataEnvVar, root);
        var app = new App();
        app.InitializeComponent();
        var exit = 0;
        app.Startup += async (_, _) =>
        {
            try { await CaptureAll(app, dir); }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString());
                exit = 1;
            }
            finally { app.Shutdown(); }
        };
        app.Run();
        try { Directory.Delete(root, true); } catch { /* temp */ }
        return exit;
    }

    private static async Task CaptureAll(App app, string dir)
    {
        foreach (var (mode, name) in new[] { (ThemeMode.Light, "light"), (ThemeMode.Dark, "dark") })
        {
            app.ThemeMode = mode;
            var model = new CompanionModel(demo: true);
            var shell = new Shell(app, model);
            await Capture(new MainWindow(shell), Path.Combine(dir, $"companion-{name}-main.png"));
            await Capture(new AddWindow(shell, DemoCandidates()), Path.Combine(dir, $"companion-{name}-add.png"));
            await Capture(new AddWindow(shell, DemoOverlaps()), Path.Combine(dir, $"companion-{name}-add-twice.png"));
            model.UseDemoUnpaired();
            await Capture(new MainWindow(shell), Path.Combine(dir, $"companion-{name}-connect.png"));
        }
    }

    private static List<Candidate> DemoCandidates() =>
    [
        new() { Path = @"C:\Users\Ann\AppData\Roaming\Thunderbird", Kind = "App data", Name = "Thunderbird", Selected = true, Note = "Thunderbird settings (AppData\\Roaming)" },
        new() { Path = @"C:\Users\Ann\AppData\Local\Thunderbird", Kind = "App data", Name = "Thunderbird data", Note = "Thunderbird data (AppData\\Local)" },
        new() { Path = @"C:\Program Files\Mozilla Thunderbird", Kind = "Program", Name = "Thunderbird program", Note = "The program itself. It can usually be reinstalled, so this is rarely needed." },
        new() { Path = @"D:\Paperwork\Taxes", Files = ["2025 return.pdf", "receipts.xlsx"], Kind = "Files", Name = "Taxes (files)", Selected = true,
                Note = "Only these files. To back up everything in the folder, right-click the folder instead." },
        new() { Path = @"C:\Windows\System32", Kind = "Folder", Name = "System32", Problem = "Windows' own folders can't be shared for backup. Choose your own folders instead." },
    ];

    private static List<Candidate> DemoOverlaps() =>
    [
        new() { Path = @"C:\Users\Ann\Documents\Recipes", Kind = "Folder", Name = "Recipes", Selected = true },
        new() { Path = @"C:\Users\Ann\AppData\Roaming", Kind = "Folder", Name = "Roaming", Selected = true },
        new() { Path = @"D:\Photos", Kind = "Folder", Name = "Photos", Selected = true },
    ];

    private static async Task Capture(Window w, string file)
    {
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -32000;
        w.Top = -32000;
        w.ShowActivated = false;
        w.ShowInTaskbar = false;
        w.Show();
        await Task.Delay(700);
        w.UpdateLayout();
        if (w.Content is FrameworkElement fe) Save(Snapshot(fe), file);
        w.Close();
    }

    private static BitmapSource Snapshot(FrameworkElement element)
    {
        var w = (int)Math.Ceiling(element.ActualWidth);
        var h = (int)Math.Ceiling(element.ActualHeight);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = Application.Current.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            // Absolute viewbox: the element's own layout box, margins included (not just where something is drawn).
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, w, h) },
                null, new Rect(0, 0, w, h));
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
}
