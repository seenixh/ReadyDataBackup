using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Windows;

namespace ReadyDataBackup.Companion;

/// <summary>
/// Modes:
///   (none)                 open the window (and the tray icon)
///   --tray                 start in the notification area only (Windows sign-in)
///   --after-update         opened by Setup after Download and install, on the Updates card
///   --add "path" ...       File Explorer's "Back up with Ready Data Backup" (handed to the running copy if there is one)
///   --apply req res        the elevated administrator step (no window)
///   --cleanup              uninstall: stop sharing, remove the account and firewall rule (elevated)
///   --screenshots dir      render the windows with demo data
/// </summary>
public static class Program
{
    public static string Version { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>A test copy: a data folder of its own (READYDATABACKUPCOMPANION_DATA), next to the real companion.</summary>
    public static bool IsTestCopy { get; } = Environment.GetEnvironmentVariable(CompanionPaths.DataEnvVar) is { Length: > 0 };

    private static readonly string InstanceName =
        $"ReadyDataBackupCompanion-{System.Diagnostics.Process.GetCurrentProcess().SessionId}-{UserKey()}" + (IsTestCopy ? "-Test" : "");

    [STAThread]
    public static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (mode != "--screenshots")
        {
            Log.Write($"Started{(mode.Length > 0 ? $" ({mode})" : "")}: " +
                      ReadyDataBackup.Core.Util.SystemInfo.Describe(CompanionLogs.Program, typeof(Program).Assembly));
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Unhandled ({mode}): {e.ExceptionObject}");
            TaskScheduler.UnobservedTaskException += (_, e) => Log.Write($"Unobserved task error ({mode}): {e.Exception}");
        }
        try
        {
            switch (mode)
            {
                case "--apply" when args.Length >= 3:
                    return ElevatedHelper.MainAsync(args[1], args[2]).GetAwaiter().GetResult();
                case "--cleanup":
                    return Cleanup();
                case "--screenshots" when args.Length >= 2:
                    return Screenshots.Run(args[1]);
            }

            var addPaths = mode == "--add" ? args.Skip(1).ToList() : [];
            var startHidden = mode == "--tray";
            using var mutex = new Mutex(true, @"Local\" + InstanceName, out var first);
            if (!first)
            {
                // Already running for this user: hand over what was right-clicked (or just show the window).
                if (SendToRunningCopy(mode == "--add" ? "add" : startHidden ? "tray" : "show", addPaths, out var denied)) return 0;
                if (startHidden) return 0;
                MessageBox.Show(denied
                        ? "Ready Data Backup Companion is already running as administrator, so it can't be reached from here. " +
                          "Close it with its icon next to the clock (right-click › Exit), then try again."
                        : "Ready Data Backup Companion is already running but didn't respond. Try again in a moment.",
                    "Ready Data Backup Companion", MessageBoxButton.OK, MessageBoxImage.Information);
                return 1;
            }

            // (A test copy leaves the right-click menu to the real companion.)
            if (!IsTestCopy) MenuPackage.SyncClassicMenu();
            var app = new App();
            app.InitializeComponent();
            var shell = new Shell(app);
            app.Startup += (_, _) =>
            {
                shell.Start(showWindow: !startHidden && mode != "--add", afterUpdate: mode == "--after-update");
                StartListening(shell);
                if (addPaths.Count > 0) shell.QueueAdd(addPaths);
            };
            app.Run();
            GC.KeepAlive(mutex);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write($"Unhandled ({mode}): {ex}");
            if (mode is not ("--apply" or "--tray"))
                MessageBox.Show(ex.Message + "\n\nThis was written to the log. To save the log to a file, open Ready Data Backup Companion again and use About › Save logs…",
                    "Ready Data Backup Companion", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static int Cleanup()
    {
        if (!Elevation.IsElevated)
        {
            // The uninstaller runs elevated; started by hand, ask once.
            var result = ElevatedHelper.RunAsync(new ApplyRequest { Action = "cleanup" }).GetAwaiter().GetResult();
            return result.Ok ? 0 : 1;
        }
        try { MenuPackage.RestoreClassicMenu(); } catch (Exception ex) { Log.Write("Cleanup: right-click menu: " + ex.Message); }
        var r = ElevatedHelper.ApplyAsync(new ApplyRequest { Action = "cleanup" }).GetAwaiter().GetResult();
        foreach (var m in r.Errors.Concat(r.Messages)) Log.Write("Cleanup: " + m);
        return r.Ok ? 0 : 1;
    }

    private static string UserKey()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value ?? Environment.UserName;
        }
        catch { return Environment.UserName; }
    }

    // ---- Talking to the running copy (one per signed-in user) ----

    /// <param name="denied">The running copy was started as administrator, so Windows doesn't let this one talk to it.</param>
    private static bool SendToRunningCopy(string command, List<string> paths, out bool denied)
    {
        denied = false;
        // Several Explorer selections start several copies at once; the first may still be starting.
        Shell.AllowSetForegroundWindow(-1); // let the running copy bring its window to the front
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", InstanceName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(1000);
                using var w = new StreamWriter(pipe);
                w.WriteLine(command);
                foreach (var p in paths) w.WriteLine(p);
                w.Flush();
                return true;
            }
            catch (TimeoutException) { }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException)
            {
                Log.Write("The running copy was started as administrator, so it can't be reached from this one.");
                denied = true;
                return false;
            }
        }
        return false;
    }

    private static void StartListening(Shell shell)
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(InstanceName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    pipe.WaitForConnection();
                    using var r = new StreamReader(pipe);
                    var command = r.ReadLine() ?? "";
                    var paths = new List<string>();
                    while (r.ReadLine() is { } line) if (line.Length > 0) paths.Add(line);
                    shell.Dispatcher.BeginInvoke(() =>
                    {
                        if (command == "add") shell.QueueAdd(paths);
                        else if (command == "show") shell.ShowMain();
                    });
                }
                catch (Exception ex)
                {
                    Log.Write("Pipe: " + ex.Message);
                    Thread.Sleep(500);
                }
            }
        }) { IsBackground = true, Name = "Companion pipe" };
        thread.Start();
    }
}
