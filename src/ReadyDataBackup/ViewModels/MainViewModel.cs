using System.Collections.ObjectModel;
using System.Windows.Threading;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly AppServices _s;
    private readonly DispatcherTimer _timer;
    private PageViewModel _selected;
    private int _second;
    private StatusKind _statusKind;
    private string _statusText = "";

    public MainViewModel(AppServices services)
    {
        _s = services;
        Dashboard = new DashboardViewModel(services, this);
        Jobs = new JobsViewModel(services);
        History = new HistoryViewModel(services);
        Restore = new RestoreViewModel(services);
        Drives = new DrivesViewModel(services);
        Diagnostics = new DiagnosticsViewModel(services);
        Updates = new UpdateViewModel(services);
        Settings = new SettingsViewModel(services, Updates) { ShowDiagnostics = () => SelectedPage = Diagnostics };
        Updates.UnsavedJobs = () => Jobs.UnsavedNames;
        ShowUpdateCommand = new RelayCommand(ShowUpdates);
        Pages = [Dashboard, Jobs, History, Restore, Drives, Diagnostics, Settings];
        _selected = Dashboard;

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _second++;
            Updates.Tick();
            Dashboard.Tick(_second);
            if (!ReferenceEquals(SelectedPage, Dashboard)) SelectedPage.Tick(_second);
            Jobs.RefreshUnsaved();
            if (_second % 2 == 0) Jobs.PersistDrafts();
            if (_second % 600 == 0) _ = _s.RefreshDrivesAsync();
            // Pick up changes made from the web dashboard.
            if (_second % 3 == 0 && !_s.DemoMode) _s.ReloadIfChangedExternally();
        };
    }

    public AppServices Services => _s;
    public DashboardViewModel Dashboard { get; }
    public JobsViewModel Jobs { get; }
    public HistoryViewModel History { get; }
    public RestoreViewModel Restore { get; }
    public DrivesViewModel Drives { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public SettingsViewModel Settings { get; }
    public UpdateViewModel Updates { get; }
    public System.Windows.Input.ICommand ShowUpdateCommand { get; }
    public ObservableCollection<PageViewModel> Pages { get; }

    public PageViewModel SelectedPage
    {
        get => _selected;
        set
        {
            if (value == null || !Set(ref _selected, value)) return;
            value.OnNavigatedTo();
        }
    }

    public bool IsElevated => _s.IsElevated;
    public bool IsDemo => _s.DemoMode;

    public StatusKind StatusKind { get => _statusKind; private set => Set(ref _statusKind, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public event Action<StatusKind, string>? StatusChanged;

    public void Start()
    {
        _timer.Start();
        _ = _s.RefreshDrivesAsync();
        Dashboard.OnNavigatedTo();
    }

    public void Stop() => _timer.Stop();

    public void UpdateStatus(StatusKind kind, string text)
    {
        if (kind == StatusKind && text == StatusText) return;
        StatusKind = kind;
        StatusText = text;
        StatusChanged?.Invoke(kind, text);
    }

    public void Navigate(PageViewModel page) => SelectedPage = page;

    /// <summary>Before the app closes: asks about unsaved jobs and goes to them if the answer is No. True to close.</summary>
    public bool ConfirmClose()
    {
        if (Jobs.ConfirmClose()) return true;
        SelectedPage = Jobs;
        return false;
    }

    /// <summary>Settings, scrolled to its Updates card.</summary>
    public void ShowUpdates()
    {
        Settings.RequestUpdatesCard();
        SelectedPage = Settings;
    }

    /// <summary>
    /// Status colours are resolved by converters, which don't react to a theme switch. Re-creating the page view
    /// and re-raising the status properties makes every binding pick up the new theme's brushes.
    /// </summary>
    public void RefreshVisuals()
    {
        var page = _selected;
        _selected = null!;
        OnPropertyChanged(nameof(SelectedPage));
        _selected = page;
        OnPropertyChanged(nameof(SelectedPage));
        OnPropertiesChanged(nameof(StatusKind), nameof(StatusText));
    }

    public void ShowJobs(string? jobId = null, bool newJob = false, bool import = false)
    {
        SelectedPage = Jobs;
        if (jobId != null) Jobs.SelectJob(jobId);
        if (newJob) Jobs.AddNew();
        if (import) Jobs.Import();
    }

    public void ShowHistory(string jobId)
    {
        History.FilterToJob(jobId);
        SelectedPage = History;
    }
}
