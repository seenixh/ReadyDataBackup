using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Input;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Services;
using Microsoft.Win32;

namespace ReadyDataBackup.ViewModels;

public sealed class RestoreViewModel : PageViewModel
{
    private readonly AppServices _s;
    private BackupJob? _job;
    private SnapshotRowViewModel? _snapshot;
    private string _search = "";
    private bool _searchAll;
    private bool _busy;
    private string _summary = "";
    private string _status = "";
    private readonly ObservableCollection<SnapshotItemViewModel> _items = new();

    public RestoreViewModel(AppServices s)
    {
        _s = s;
        ItemsView = CollectionViewSource.GetDefaultView(_items);
        ItemsView.Filter = o => o is SnapshotItemViewModel i && (string.IsNullOrWhiteSpace(Search) || i.Item.Path.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase));
        RestoreOriginalCommand = new AsyncCommand(() => RestoreAsync(toOriginal: true),
            () => _items.Any(i => i.IsChecked) && !IsBusy && SelectedJob?.IsNetworkSource != true);
        RestoreToCommand = new AsyncCommand(() => RestoreAsync(toOriginal: false), () => _items.Any(i => i.IsChecked) && !IsBusy);
        OpenSnapshotCommand = new RelayCommand(() => AppServices.OpenPath(SelectedSnapshot?.Info.Folder), () => SelectedSnapshot != null);
        SelectAllCommand = new RelayCommand(() => SetChecked(true));
        SelectNoneCommand = new RelayCommand(() => SetChecked(false));
        RefreshCommand = new AsyncCommand(LoadSnapshotsAsync);
    }

    public override string Title => "Restore";
    public override string Glyph => "";

    public List<BackupJob> Jobs => _s.Config.Jobs;
    public ObservableCollection<SnapshotRowViewModel> Snapshots { get; } = new();
    public ICollectionView ItemsView { get; }
    public List<KeyValuePair<RestoreConflict, string>> ConflictModes { get; } =
    [
        new(RestoreConflict.KeepBoth, "Keep both"),
        new(RestoreConflict.Overwrite, "Overwrite it"),
        new(RestoreConflict.Skip, "Skip the file"),
    ];
    public RestoreConflict ConflictMode { get; set; } = RestoreConflict.KeepBoth;

    public BackupJob? SelectedJob
    {
        get => _job;
        set { if (Set(ref _job, value)) _ = LoadSnapshotsAsync(); }
    }

    public SnapshotRowViewModel? SelectedSnapshot
    {
        get => _snapshot;
        set { if (Set(ref _snapshot, value) && !SearchAllSnapshots) _ = LoadItemsAsync(); }
    }

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) { ItemsView.Refresh(); OnPropertyChanged(nameof(ItemCountText)); } }
    }

    public bool SearchAllSnapshots
    {
        get => _searchAll;
        set { if (Set(ref _searchAll, value)) _ = LoadItemsAsync(); }
    }

    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool HasSnapshots => Snapshots.Count > 0;
    public string ItemCountText => $"{ItemsView.Cast<object>().Count():N0} of {_items.Count:N0} items · {_items.Count(i => i.IsChecked):N0} selected";
    public string RestoreTargetText => SelectedJob == null ? ""
        : SelectedJob.Network is { } n
            ? $"Original location: {n.LocalPath} on {n.Computer}. That PC only shares it for reading, so restore into a folder here (Restore to…) and copy the files back on {n.Computer}, or open the backup folder from {n.Computer} over the network."
            : $"Original location: {SelectedJob.SourcePath}";

    public ICommand RestoreOriginalCommand { get; }
    public ICommand RestoreToCommand { get; }
    public ICommand OpenSnapshotCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand SelectNoneCommand { get; }
    public ICommand RefreshCommand { get; }

    public override void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(Jobs));
        if (SelectedJob == null || !Jobs.Contains(SelectedJob)) SelectedJob = Jobs.FirstOrDefault();
        else _ = LoadSnapshotsAsync();
    }

    private VersionStore? Store => SelectedJob == null ? null : new VersionStore(_s.ResolveDestination(SelectedJob));

    private async Task LoadSnapshotsAsync()
    {
        Snapshots.Clear();
        _items.Clear();
        OnPropertyChanged(nameof(RestoreTargetText));
        var store = Store;
        if (store == null) { Summary = "Create a job first."; return; }
        IsBusy = true;
        try
        {
            var list = await Task.Run(() => store.ListSnapshots());
            foreach (var s in list.OrderByDescending(x => x.CreatedLocal)) Snapshots.Add(new SnapshotRowViewModel(s));
            var total = list.Where(s => s.TotalBytes > 0).Sum(s => s.TotalBytes);
            Summary = list.Count == 0
                ? Directory.Exists(store.DestRoot)
                    ? "No previous versions yet. They appear here after a backup replaces or removes files."
                    : $"The destination {store.DestRoot} is not reachable right now."
                : $"{list.Count} snapshot{(list.Count == 1 ? "" : "s")} · {Format.Bytes(total)} · oldest {list.Min(s => s.CreatedLocal):MMM d}, newest {list.Max(s => s.CreatedLocal):MMM d}";
            OnPropertyChanged(nameof(HasSnapshots));
            SelectedSnapshot = Snapshots.FirstOrDefault();
            if (SearchAllSnapshots) await LoadItemsAsync();
        }
        finally { IsBusy = false; }
    }

    private async Task LoadItemsAsync()
    {
        _items.Clear();
        var store = Store;
        if (store == null) return;
        var targets = SearchAllSnapshots ? Snapshots.ToList() : SelectedSnapshot != null ? [SelectedSnapshot] : new List<SnapshotRowViewModel>();
        IsBusy = true;
        try
        {
            var loaded = await Task.Run(() => targets.SelectMany(t =>
            {
                var m = store.LoadManifest(t.Info.Name);
                return m.Items.Select(i => new SnapshotItemViewModel(i, t.Info.Name, t.Info.CreatedLocal));
            }).ToList());
            foreach (var i in loaded.Take(200_000))
            {
                i.CheckedChanged += () => OnPropertyChanged(nameof(ItemCountText));
                _items.Add(i);
            }
            ItemsView.Refresh();
            OnPropertyChanged(nameof(ItemCountText));
        }
        finally { IsBusy = false; }
    }

    private void SetChecked(bool on)
    {
        foreach (var i in ItemsView.Cast<SnapshotItemViewModel>()) i.IsChecked = on;
        OnPropertyChanged(nameof(ItemCountText));
    }

    private async Task RestoreAsync(bool toOriginal)
    {
        var store = Store;
        if (store == null || SelectedJob == null) return;
        string target;
        if (toOriginal)
        {
            target = PathUtil.NormalizeDir(SelectedJob.SourcePath);
            if (!Dialogs.Confirm($"Restore the selected items to their original location under {target}?\n\n" +
                                 $"If a file already exists there: {DescribeConflict()}.")) return;
        }
        else
        {
            var dlg = new OpenFolderDialog { Title = "Restore selected items into…" };
            if (dlg.ShowDialog() != true) return;
            target = dlg.FolderName;
        }

        var groups = _items.Where(i => i.IsChecked).GroupBy(i => i.Snapshot).ToList();
        IsBusy = true;
        Status = "Restoring…";
        try
        {
            var mode = ConflictMode;
            var results = await Task.Run(() => groups.Select(g => store.Restore(g.Key, g.Select(i => i.Item.Path).ToList(), target, mode)).ToList());
            var restored = results.Sum(r => r.Restored);
            var skipped = results.Sum(r => r.Skipped);
            var errors = results.SelectMany(r => r.Errors).ToList();
            Status = $"Restored {restored:N0} file(s) to {target}" + (skipped > 0 ? $", skipped {skipped:N0} existing" : "") + (errors.Count > 0 ? $", {errors.Count} error(s)" : "") + ".";
            if (errors.Count > 0) Dialogs.Warn("Some items could not be restored:\n\n" + string.Join("\n", errors.Take(15)));
        }
        finally { IsBusy = false; }
    }

    private string DescribeConflict() => ConflictMode switch
    {
        RestoreConflict.Overwrite => "it will be overwritten",
        RestoreConflict.Skip => "it will be left alone",
        _ => "both are kept (the restored copy gets a \"(restored …)\" suffix)",
    };
}

public sealed class SnapshotRowViewModel(SnapshotInfo info)
{
    public SnapshotInfo Info => info;
    public string DateText => info.CreatedLocal.ToString("ddd MMM d, yyyy · h:mm tt");
    public string AgeText => Format.Relative(info.CreatedLocal.ToUniversalTime());
    public string DetailText => info.ItemCount >= 0 ? $"{info.ItemCount:N0} files · {Format.Bytes(info.TotalBytes)}" : "No manifest";
}

public sealed class SnapshotItemViewModel(SnapshotItem item, string snapshot, DateTime snapshotTime) : ObservableObject
{
    private bool _checked;
    public event Action? CheckedChanged;

    public SnapshotItem Item => item;
    public string Snapshot { get; } = snapshot;
    public string SnapshotText => snapshotTime.ToString("MMM d, h:mm tt");
    public bool IsChecked { get => _checked; set { if (Set(ref _checked, value)) CheckedChanged?.Invoke(); } }
    public string Name => Path.GetFileName(item.Path.TrimEnd('\\'));
    public string Folder => Path.GetDirectoryName(item.Path) is { Length: > 0 } d ? d : "(root)";
    public string Glyph => item.IsDir ? "" : "";
    public string KindText => item.IsDir ? "Folder removed" : item.Kind == SnapshotItemKind.Changed ? "Replaced" : "Removed";
    public StatusKind Kind => item.Kind == SnapshotItemKind.Changed ? StatusKind.Info : StatusKind.Warning;
    public string SizeText => item.IsDir ? "" : Format.Bytes(item.Size);
    public string ModifiedText => item.LastWriteUtc?.ToLocalTime().ToString("g") ?? "";
}
