using System.Collections.ObjectModel;
using System.Diagnostics;
using System.ServiceProcess;
using System.Windows.Input;
using Microsoft.Win32;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Server;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.ViewModels;

/// <summary>What the program itself is doing: its version and state, and its log, live. Like the web dashboard's page.</summary>
public sealed class DiagnosticsViewModel : PageViewModel
{
    /// <summary>The most entries shown at once; the whole file is a click away.</summary>
    public const int MaxEntries = 2000;

    public sealed record LevelOption(string Name, string? Min)
    {
        public override string ToString() => Name; // what screen readers say
    }

    private readonly AppServices _s;
    private bool _saving, _follow = true, _reading;
    private LogViewer.LogFile? _file;
    private LevelOption _level;
    private string _search = "", _logStatus = "", _emptyText = "";
    private string? _shownFile;
    private long _shownLength = -1;
    private int _request;

    public DiagnosticsViewModel(AppServices s)
    {
        _s = s;
        _level = Levels[0];
        SaveLogsCommand = new AsyncCommand(SaveLogsAsync, () => !_saving);
        OpenLogCommand = new RelayCommand(() => AppServices.OpenInNotepad(File?.Path), () => File != null);
        _s.ConfigChanged += () => OnPropertyChanged(nameof(DebugLogging));
    }

    public override string Title => "Diagnostics";
    public override string Glyph => "\uE9D9"; // Diagnostic

    public ICommand SaveLogsCommand { get; }
    public ICommand OpenLogCommand { get; }

    // ---- The program ----------------------------------------------------------------------------

    public ObservableCollection<KeyValuePair<string, string>> Program { get; } = new();
    public ObservableCollection<KeyValuePair<string, string>> ProgramMore { get; } = new();
    public ObservableCollection<KeyValuePair<string, string>> Web { get; } = new();

    private void RefreshDetails()
    {
        var commit = SystemInfo.ProgramCommit();
        using var me = Process.GetCurrentProcess();
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        Update(Program,
        [
            new("Version", SystemInfo.ProgramVersion() + (commit is { Length: >= 7 } ? $" ({commit[..7]})" : "")),
            new("Runtime", SystemInfo.DotNet),
            new("Rights", _s.IsElevated ? "Administrator" : "Not an administrator"),
            new("Memory used", Format.Bytes(me.WorkingSet64)),
            new("PC running for", up.TotalDays >= 1 ? $"{(int)up.TotalDays} d {up.Hours} h" : $"{up.Hours} h {up.Minutes} min"),
        ]);
        Update(ProgramMore,
        [
            new("Windows", SystemInfo.Windows),
            new("App opened", Format.Relative(me.StartTime.ToUniversalTime())),
            new("Settings changed", _s.ConfigStore.LastWriteUtc is { Year: > 2000 } changed ? Format.LocalTime(changed) : "Not yet"),
            new("Program file", _s.DemoMode ? @"C:\Program Files\Ready Data Backup\ReadyDataBackup.exe" : _s.ExePath),
            new("Data folder", _s.DemoMode ? @"C:\ProgramData\ReadyDataBackup" : _s.Paths.Root),
        ]);
        Update(Web, WebDetails());
    }

    private List<KeyValuePair<string, string>> WebDetails()
    {
        if (_s.DemoMode)
            return
            [
                new("Service", "Running"), new("Web access", "On, port 8740 (HTTPS)"), new("Certificate", "Valid until " + DateTime.Now.AddYears(2).ToShortDateString()),
                new("Firewall", "TCP 8740 from local subnet"), new("Problem", "None"),
            ];
        var state = ServiceSetup.GetStatus();
        var web = WebStatus.Read(_s.Paths);
        if (state != ServiceControllerStatus.Running || web == null || !web.IsCurrent()) web = null;
        return
        [
            new("Service", ServiceSetup.Describe(state)),
            new("Web access", web is { Listening: true } ? $"On, port {web.Port} ({(web.Https ? "HTTPS" : "HTTP")})" : _s.Config.Remote.Enabled ? "Not running" : "Turned off"),
            new("Certificate", web?.CertificateExpiresUtc is { } until ? "Valid until " + until.ToLocalTime().ToShortDateString() : "—"),
            new("Firewall", web?.FirewallRule ?? "—"),
            new("Problem", web?.Error ?? "None"),
        ];
    }

    /// <summary>Replaces only what changed, so the page doesn't flicker or lose its place in a screen reader.</summary>
    private static void Update(ObservableCollection<KeyValuePair<string, string>> list, List<KeyValuePair<string, string>> now)
    {
        for (var i = 0; i < now.Count; i++)
        {
            if (i >= list.Count) list.Add(now[i]);
            else if (!list[i].Equals(now[i])) list[i] = now[i];
        }
    }

    // ---- The log --------------------------------------------------------------------------------

    public ObservableCollection<LogViewer.LogFile> Files { get; } = new();
    public ObservableCollection<LogEntryViewModel> Entries { get; } = new();

    public IReadOnlyList<LevelOption> Levels { get; } =
    [
        new("Everything", null),
        new("Information and up", "INFO"),
        new("Warnings and errors", "WARN"),
        new("Errors only", "ERROR"),
    ];

    /// <summary>The view is scrolled to the newest entry, and stays there as more come.</summary>
    public bool AtEnd { get; set; } = true;

    /// <summary>Other entries are shown now: the view goes to the newest.</summary>
    public event Action? EntriesReplaced;

    public LogViewer.LogFile? File
    {
        get => _file;
        set { if (Set(ref _file, value)) _ = LoadAsync(replace: true); }
    }

    public LevelOption Level
    {
        get => _level;
        set { if (value != null && Set(ref _level, value)) _ = LoadAsync(replace: true); }
    }

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) _ = LoadAsync(replace: true); }
    }

    /// <summary>New entries show as they are written.</summary>
    public bool Follow
    {
        get => _follow;
        set { if (Set(ref _follow, value) && value) _ = LoadAsync(replace: true); }
    }

    public string LogStatus { get => _logStatus; private set => Set(ref _logStatus, value); }

    /// <summary>Said in place of the entries when there are none.</summary>
    public string EmptyText { get => _emptyText; private set => Set(ref _emptyText, value); }

    /// <summary>Saved as soon as it's changed. Every part of the program picks it up.</summary>
    public bool DebugLogging
    {
        get => _s.Config.General.DebugLogging;
        set
        {
            if (value == DebugLogging) return;
            try
            {
                if (_s.DemoMode) _s.Config.General.DebugLogging = value;
                else _s.UpdateConfig(c => c.General.DebugLogging = value);
                EngineLog.Info($"Debug logging turned {(value ? "on" : "off")} from the desktop app");
            }
            catch (Exception ex)
            {
                EngineLog.Error("Debug logging could not be changed", ex);
                Dialogs.Error("Debug logging could not be changed: " + ex.Message);
            }
            OnPropertyChanged();
        }
    }

    public override void OnNavigatedTo()
    {
        RefreshDetails();
        AtEnd = true;
        RefreshFiles();
        _ = LoadAsync(replace: true);
    }

    public override void Tick(int second)
    {
        if (second % 5 == 0) RefreshDetails();
        if (second % 2 != 0 || !Follow) return;
        RefreshFiles();
        _ = LoadAsync(replace: false);
    }

    /// <summary>The months to choose from. The newest stays chosen when a new month starts.</summary>
    private void RefreshFiles()
    {
        var now = LogViewer.Files(_s.Paths.LogsDir);
        if (now.SequenceEqual(Files)) return;
        var newest = File == null || Files.Count == 0 || File == Files[0];
        var keep = File;
        for (var i = Files.Count - 1; i >= 0; i--)
            if (!now.Contains(Files[i])) Files.RemoveAt(i);
        for (var i = 0; i < now.Count; i++)
            if (i >= Files.Count || Files[i] != now[i]) Files.Insert(i, now[i]);
        File = !newest && keep != null && now.Contains(keep) ? keep : now.FirstOrDefault();
    }

    /// <summary>Reads the log in the background. Following it only adds the new entries at the end.</summary>
    private async Task LoadAsync(bool replace)
    {
        if (!replace && _reading) return;
        var file = File;
        var request = ++_request;
        if (file == null)
        {
            _reading = false;
            Entries.Clear();
            EmptyText = "Nothing has been written to the log yet.";
            LogStatus = "";
            return;
        }
        var (level, search, unchanged) = (Level.Min, Search.Trim(), replace || _shownFile != file.Path ? -1 : _shownLength);
        _reading = true;
        try
        {
            var (length, read) = await Task.Run(() =>
            {
                var size = new FileInfo(file.Path).Length;
                return (size, size == unchanged ? null : LogViewer.Read(file.Path, MaxEntries, level, search));
            });
            // Something else was chosen meanwhile
            if (request != _request || read == null) return;
            Show(read, replace);
            (_shownFile, _shownLength) = (file.Path, length);
            EmptyText = Entries.Count > 0 ? "" : search.Length > 0 || level != null ? "Nothing in the log matches." : "Nothing has been written to the log yet.";
            LogStatus = $"{(read.Count == MaxEntries ? $"Newest {MaxEntries:N0}" : $"{read.Count:N0}")} {(read.Count == 1 ? "entry" : "entries")} · {Format.Bytes(length)}";
        }
        catch (Exception ex)
        {
            if (request == _request) LogStatus = "The log could not be read: " + ex.Message;
        }
        finally
        {
            if (request == _request) _reading = false;
        }
    }

    private void Show(List<EngineLog.LogEntry> read, bool replace)
    {
        var added = replace ? null : LogViewer.NewSince(Entries.LastOrDefault()?.Entry, read);
        if (added == null)
        {
            Entries.Clear();
            foreach (var e in read) Entries.Add(new LogEntryViewModel(e));
            EntriesReplaced?.Invoke();
            return;
        }
        foreach (var e in added) Entries.Add(new LogEntryViewModel(e));
        // Not while someone reads further up: taking entries away above would move the text under their eyes
        if (AtEnd) while (Entries.Count > MaxEntries) Entries.RemoveAt(0);
    }

    // ---- Save logs ------------------------------------------------------------------------------

    /// <summary>Asks where to save the logs, saves them there as one zip file (personal details masked) and says where it went.</summary>
    private async Task SaveLogsAsync()
    {
        var dlg = new SaveFileDialog
        {
            FileName = LogBundle.SuggestedFileName,
            Filter = "Zip file (*.zip)|*.zip",
            Title = "Save logs",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(Dialogs.Owner) != true) return;
        var file = dlg.FileName;
        _saving = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var drives = _s.Drives;
            await Task.Run(() => LogBundle.WriteAsync(new LogBundleOptions
            {
                Paths = _s.Paths,
                History = _s.History,
                SavedFrom = "the desktop app",
                Extra = _ => Task.FromResult<IReadOnlyList<(string, string)>>(
                    drives == null ? [] : [("drives.json", Json.Serialize(drives))]),
            }, file));
            Dialogs.Info($"The logs were saved to:\n\n{file}");
        }
        catch (Exception ex)
        {
            EngineLog.Error("Save logs failed", ex);
            Dialogs.Error("The logs could not be saved: " + ex.Message);
        }
        finally
        {
            _saving = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}

public sealed class LogEntryViewModel(EngineLog.LogEntry e)
{
    public EngineLog.LogEntry Entry => e;
    public string TimeText => e.Time?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";
    public string Part => e.Role.Length > 0 ? $"{e.Role} {e.ProcessId}" : $"{e.ProcessId}";
    public string Level => e.Level.Trim() switch { "ERROR" => "Error", "WARN" => "Warning", "DEBUG" => "Debug", _ => "Info" };
    public string Message => e.Message;
    public StatusKind Kind => e.Level.Trim() switch { "ERROR" => StatusKind.Error, "WARN" => StatusKind.Warning, _ => StatusKind.Neutral };

    /// <summary>The whole line, for copying and screen readers.</summary>
    public override string ToString() => $"{TimeText} [{Part}] {Level}: {Message}";
}
