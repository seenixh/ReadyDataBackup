using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using ReadyDataBackup.Core.Health;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.ViewModels;

public sealed class DrivesViewModel : PageViewModel
{
    private readonly AppServices _s;
    private bool _busy;

    public DrivesViewModel(AppServices s)
    {
        _s = s;
        RefreshCommand = new AsyncCommand(RefreshAsync, () => !IsBusy);
        _s.DrivesChanged += () => Application.Current.Dispatcher.Invoke(Populate);
    }

    public override string Title => "Drives";
    public override string Glyph => "";

    public ObservableCollection<DiskDetailViewModel> Disks { get; } = new();
    public ICommand RefreshCommand { get; }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }
    public string UpdatedText => _s.Drives == null ? "Not checked yet" : $"Checked {Format.Relative(_s.Drives.CollectedUtc)}" + (_s.Drives.Error != null ? $" — {_s.Drives.Error}" : "");
    public bool ShowElevationNote => _s.Drives is { Elevated: false };

    public override void OnNavigatedTo()
    {
        if (_s.Drives == null || DateTime.UtcNow - _s.Drives.CollectedUtc > TimeSpan.FromMinutes(5)) _ = RefreshAsync();
        else Populate();
    }

    private async Task RefreshAsync()
    {
        IsBusy = true;
        try { await _s.RefreshDrivesAsync(); }
        finally { IsBusy = false; }
    }

    private void Populate()
    {
        Disks.Clear();
        if (_s.Drives == null) return;
        foreach (var d in _s.Drives.Disks.OrderBy(d => d.Number)) Disks.Add(new DiskDetailViewModel(d, _s.Drives, _s));
        OnPropertiesChanged(nameof(UpdatedText), nameof(ShowElevationNote));
    }
}

public sealed class DiskDetailViewModel
{
    public DiskDetailViewModel(DiskHealth d, DriveHealthReport report, AppServices s)
    {
        Disk = d;
        Card = new DiskCardViewModel(d, report);
        var used = d.Letters.Select(l => l.ToUpperInvariant() + ":").ToHashSet();
        var roles = s.Config.Jobs.SelectMany(j => new[]
        {
            (Path.GetPathRoot(j.SourcePath)?.TrimEnd('\\').ToUpperInvariant(), $"source of '{j.Name}'"),
            (Path.GetPathRoot(j.DestinationPath)?.TrimEnd('\\').ToUpperInvariant(), $"backup for '{j.Name}'"),
        }).Where(x => x.Item1 != null && used.Contains(x.Item1)).Select(x => x.Item2).Distinct().ToList();
        RoleText = roles.Count == 0 ? "Not used by any job" : "Used as " + string.Join(", ", roles);

        string N(long? v) => v.HasValue ? v.Value.ToString("N0") : "—";
        Attributes =
        [
            new("Windows health", d.Health ?? "—"),
            new("Temperature", d.EffectiveTemperature is { } t ? $"{t} °C" + (d.TemperatureMax is > 0 ? $" (max {d.TemperatureMax} °C)" : "") : "—"),
            new("Power-on time", Card.PowerOnText),
            new("Reallocated sectors", N(d.ReallocatedSectors)),
            new("Pending sectors", N(d.PendingSectors)),
            new("Uncorrectable sectors", N(d.OfflineUncorrectable)),
            new("Uncorrected read errors", N(d.ReadErrorsUncorrected)),
            new("Uncorrected write errors", N(d.WriteErrorsUncorrected)),
            new("Start/stop cycles", N(d.StartStopCycles)),
            new("Load/unload cycles", N(d.LoadUnloadCycles)),
            new("SSD wear", d.Wear.HasValue ? $"{d.Wear}%" : "—"),
            new("Serial number", string.IsNullOrWhiteSpace(d.Serial) ? "—" : d.Serial!),
        ];
    }

    public DiskHealth Disk { get; }
    public DiskCardViewModel Card { get; }
    public string RoleText { get; }
    public List<KeyValuePair<string, string>> Attributes { get; }
    public List<string> Issues => Disk.Issues;
}
