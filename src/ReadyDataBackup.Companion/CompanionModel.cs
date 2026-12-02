using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace ReadyDataBackup.Companion;

/// <summary>One backed-up item as shown in the window.</summary>
public sealed class ItemView
{
    public ItemStatus Status { get; init; } = new();
    public string JobId => Status.JobId;
    public string Name => Status.Name.Contains(" – ") ? Status.Name[(Status.Name.IndexOf(" – ", StringComparison.Ordinal) + 3)..] : Status.Name;
    public string What => Status.Files.Count == 0 ? Status.LocalPath
        : Status.Files.Count <= 3 ? $"{string.Join(", ", Status.Files)} in {Status.LocalPath}"
        : $"{Status.Files.Count} files in {Status.LocalPath}";
    public string Health => Status.Running ? "Running" : Status.Health;
    public string StatusText => Status.Running ? (Status.Percent is { } p ? $"Backing up {p:0}%" : "Backing up") : Status.StatusText;
    public string When
    {
        get
        {
            var parts = new List<string>();
            parts.Add(Status.LastSuccessUtc is { } t ? "Last backup " + Friendly.Relative(t) : "Not backed up yet");
            if (Status.NextRunUtc is { } n && !Status.Running) parts.Add("next " + Friendly.When(n));
            return string.Join(" · ", parts);
        }
    }
    /// <summary>Why the last run didn't succeed (shown only then).</summary>
    public string? Problem => Status.Running || Status.Health is "Good" or "Neutral" ? null : Status.LastSummary;
    public bool Enabled => Status.Enabled;
}

public static class Friendly
{
    public static string Relative(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        if (d.TotalDays < 2) return "yesterday";
        return $"{(int)d.TotalDays} days ago";
    }

    public static string When(DateTime utc)
    {
        var local = utc.ToLocalTime();
        if (local.Date == DateTime.Today) return "today " + local.ToString("t");
        if (local.Date == DateTime.Today.AddDays(1)) return "tomorrow " + local.ToString("t");
        return local.ToString("ddd t");
    }
}

/// <summary>Everything the window and the tray icon show, and the actions they offer.</summary>
public sealed partial class CompanionModel : INotifyPropertyChanged
{
    private readonly DispatcherTimer _timer;
    private Pairing? _pairing;
    private CachedStatus _cache;
    private string? _connectionError;
    private bool _busy;
    private string? _message;
    private bool _messageIsError;
    private bool _refreshing;
    private DateTime _nextRefresh = DateTime.MinValue;

    public CompanionModel(bool demo = false)
    {
        Demo = demo;
        _pairing = demo ? DemoPairing() : Pairing.Load();
        _cache = demo ? DemoCache() : CachedStatus.Load();
        RebuildItems();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) =>
        {
            TickUpdates();
            if (DateTime.UtcNow >= _nextRefresh) await RefreshAsync();
        };
        if (!demo)
        {
            _timer.Start();
            NetworkChange.NetworkAddressChanged += (_, _) => _nextRefresh = DateTime.UtcNow.AddSeconds(8);
        }
    }

    public bool Demo { get; }
    public ObservableCollection<ItemView> Items { get; } = new();

    /// <summary>Where Windows shows "Back up with Ready Data Backup" on this PC.</summary>
    public string MenuHint { get; } =
        !MenuPackage.IsWindows11 ? "."
        : MenuPackage.IsRegistered() ? ". It's in the main menu (or under App extensions, if Windows groups them there); for a whole drive, under Show more options."
        : ". On Windows 11 it is under Show more options.";
    /// <summary>Faster refresh while the window is open.</summary>
    public bool WindowOpen { get; set; }

    public bool IsPaired => _pairing != null;
    public bool NotPaired => _pairing == null;
    public string ServerName => _cache.Status?.ServerName is { Length: > 0 } s ? s : _pairing?.ServerName ?? "";
    public string ServerUrl => _pairing?.ServerUrl ?? "";
    public bool HasItems => Items.Count > 0;
    public bool NoItems => IsPaired && Items.Count == 0;
    public bool IsBusy { get => _busy; private set { _busy = value; Changed(); Changed(nameof(NotBusy)); } }
    public bool NotBusy => !_busy;
    public string? Message { get => _message; private set { _message = value; Changed(); } }
    public bool MessageIsError { get => _messageIsError; private set { _messageIsError = value; Changed(); } }

    public bool Connected => IsPaired && _connectionError == null && _cache.LastContactUtc != null;
    public string ConnectionText => !IsPaired ? "Not connected to a backup server"
        : _connectionError != null ? $"Can't reach {ServerName} right now" + (_cache.LastContactUtc is { } t ? $" (last contact {Friendly.Relative(t)})" : "")
        : _cache.LastContactUtc == null ? $"Connecting to {ServerName}…"
        : $"Connected to {ServerName}";
    public string ConnectionDetail => _connectionError ?? (IsPaired ? $"{ServerUrl} · this PC is {Environment.MachineName}" : "");
    public string ConnectionHealth => !IsPaired ? "Neutral" : _connectionError != null ? "Warning" : "Good";
    /// <summary>A problem on the server side (no backup folder set, backups paused).</summary>
    public string? ServerNotice => _cache.Status?.NotReady ?? _cache.Status?.Paused;
    public string DestinationText => Items.FirstOrDefault()?.Status.DestinationPath is { Length: > 0 } d
        ? $"Backups are stored on {ServerName} in {Path.GetDirectoryName(d)}" : "";

    /// <summary>Overall state for the tray icon: Good, Warning, Error, Running or Neutral.</summary>
    public string OverallHealth =>
        !IsPaired ? "Neutral"
        : Items.Any(i => i.Status.Running) ? "Running"
        : Items.Any(i => i.Health == "Error") ? "Error"
        : _connectionError != null || Items.Any(i => i.Health == "Warning") ? "Warning"
        : Items.Count > 0 ? "Good" : "Neutral";

    public string TrayText
    {
        get
        {
            var t = !IsPaired ? "Ready Data Backup Companion: not connected"
                : _connectionError != null ? $"Ready Data Backup Companion: can't reach {ServerName}"
                : Items.Count == 0 ? "Ready Data Backup Companion: nothing added yet"
                : $"Ready Data Backup Companion: {Items.Count(i => i.Health == "Good")} of {Items.Count} backed up";
            return t.Length > 127 ? t[..127] : t;
        }
    }

    public event Action? StatusChanged;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void ChangedAll()
    {
        foreach (var n in new[] { nameof(IsPaired), nameof(NotPaired), nameof(ServerName), nameof(ServerUrl), nameof(HasItems), nameof(NoItems),
                     nameof(Connected), nameof(ConnectionText), nameof(ConnectionDetail), nameof(ConnectionHealth), nameof(ServerNotice),
                     nameof(DestinationText), nameof(OverallHealth), nameof(TrayText) })
            Changed(n);
        StatusChanged?.Invoke();
    }

    public void ShowMessage(string? text, bool error = false)
    {
        Message = text;
        MessageIsError = error;
    }

    // ---- Refresh ----

    public async Task RefreshAsync()
    {
        if (Demo || _refreshing) return;
        _pairing = Pairing.Load();
        if (_pairing == null)
        {
            _nextRefresh = DateTime.UtcNow.AddSeconds(30);
            ChangedAll();
            return;
        }
        _refreshing = true;
        var hadItems = Items.Select(i => (i.JobId, i.Health)).ToList();
        try
        {
            using var client = ServerClient.For(_pairing);
            var status = await client.HeartbeatAsync();
            _cache = new CachedStatus { LastContactUtc = DateTime.UtcNow, Status = status };
            _cache.Save();
            _connectionError = null;
            if (status.ServerName.Length > 0 && status.ServerName != _pairing.ServerName)
            {
                _pairing.ServerName = status.ServerName;
                try { _pairing.Save(); } catch { /* read-only for this user */ }
            }
        }
        catch (ServerException ex) when (ex.NotPaired)
        {
            _connectionError = $"{ServerName} doesn't recognise this PC any more (it was removed there). Connect again with a new pairing code.";
        }
        catch (Exception ex)
        {
            _connectionError = ex.Message;
        }
        finally { _refreshing = false; }

        var anyRunning = _cache.Status?.Items.Any(i => i.Running) == true;
        _nextRefresh = DateTime.UtcNow.AddSeconds(anyRunning || WindowOpen ? 10 : _connectionError != null ? 120 : 300);
        RebuildItems();
        ChangedAll();
        NotifyNewProblems(hadItems);
    }

    public void RefreshSoon() => _nextRefresh = DateTime.MinValue;

    private void RebuildItems()
    {
        Items.Clear();
        foreach (var s in (_cache.Status?.Items ?? []).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)) Items.Add(new ItemView { Status = s });
    }

    /// <summary>Raised for the tray balloon: an item that just turned red.</summary>
    public event Action<string, string>? ProblemAppeared;

    private void NotifyNewProblems(List<(string JobId, string Health)> before)
    {
        foreach (var item in Items.Where(i => i.Health == "Error"))
        {
            var was = before.FirstOrDefault(b => b.JobId == item.JobId);
            if (was.JobId != null && was.Health != "Error") ProblemAppeared?.Invoke($"{item.Name} was not backed up", item.Status.LastSummary ?? item.StatusText);
        }
    }

    // ---- Actions ----

    public async Task PairAsync(string server, string code)
    {
        await RunBusy(async () =>
        {
            var url = ServerClient.NormalizeUrl(server);
            if (new string((code ?? "").Where(char.IsLetterOrDigit).ToArray()).Length != 8)
                throw new ArgumentException("Enter the 8-character pairing code shown on the backup server (like ABCD-2345).");
            var ca = await ServerClient.FetchCertificateAuthorityAsync(url);
            using var client = new ServerClient(url, ca, null);
            var response = await client.PairAsync(code!);
            var pairing = new Pairing
            {
                ServerUrl = url, CaCertificate = ca, ProtectedToken = Secret.Protect(response.Token), CompanionId = response.CompanionId,
                ServerName = response.Status.ServerName, Computer = Environment.MachineName, PairedUtc = DateTime.UtcNow,
            };
            pairing.Save();
            _pairing = pairing;
            _cache = new CachedStatus { LastContactUtc = DateTime.UtcNow, Status = response.Status };
            _cache.Save();
            _connectionError = null;
            Log.Write($"Paired with {url} ({response.Status.ServerName})");
            RebuildItems();
            ChangedAll();
            return response.Status.Items.Count > 0
                ? $"Connected to {response.Status.ServerName}. This PC's earlier backups are listed below."
                : $"Connected to {response.Status.ServerName}. Now add folders: right-click a folder or file in File Explorer and choose \"Back up with Ready Data Backup\", or use Add folder.";
        });
    }

    public void Disconnect()
    {
        Pairing.Delete();
        _pairing = null;
        _cache = new CachedStatus();
        _connectionError = null;
        RebuildItems();
        ChangedAll();
        ShowMessage("Disconnected. Folders stay shared until you remove them; connect again to manage them.");
    }

    /// <summary>Shares the chosen folders/files and adds them on the server (one administrator prompt).</summary>
    public async Task<bool> AddAsync(IReadOnlyList<AddSpec> specs)
    {
        if (specs.Count == 0) return false;
        var ok = false;
        await RunBusy(async () =>
        {
            var addresses = await PrepareAsync();
            var result = await ElevatedHelper.RunAsync(new ApplyRequest { Action = "add", Adds = specs.ToList(), ServerAddresses = addresses });
            ok = result.Ok;
            await RefreshAsync();
            return Describe(result);
        });
        return ok;
    }

    public async Task RemoveAsync(ItemView item)
    {
        await RunBusy(async () =>
        {
            var result = await ElevatedHelper.RunAsync(new ApplyRequest { Action = "remove", JobId = item.JobId, ShareName = item.Status.ShareName });
            if (!result.Ok && result.ServerUnreachable &&
                System.Windows.MessageBox.Show($"{ServerName} can't be reached, so it can't be told to stop backing up {item.Name}.\n\nStop sharing it on this PC anyway? " +
                                               $"(Backups of it will then fail on {ServerName} until you delete that job there.)",
                    "Ready Data Backup Companion", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes)
                result = await ElevatedHelper.RunAsync(new ApplyRequest { Action = "remove", JobId = item.JobId, ShareName = item.Status.ShareName, Force = true });
            await RefreshAsync();
            return Describe(result);
        });
    }

    public async Task RepairAsync()
    {
        await RunBusy(async () =>
        {
            var addresses = await PrepareAsync();
            var result = await ElevatedHelper.RunAsync(new ApplyRequest { Action = "repair", ServerAddresses = addresses, Force = true });
            await RefreshAsync();
            return Describe(result);
        });
    }

    public async Task RunNowAsync(ItemView? item)
    {
        await RunBusy(async () =>
        {
            using var client = ServerClient.For(_pairing ?? throw new InvalidOperationException("Not connected."));
            var items = item != null ? [item] : Items.Where(i => i.Enabled && !i.Status.Running).ToList();
            var errors = new List<string>();
            foreach (var i in items)
            {
                try { await client.RunItemAsync(i.JobId); }
                catch (ServerException ex) { errors.Add($"{i.Name}: {ex.Message}"); }
            }
            await Task.Delay(1500);
            await RefreshAsync();
            if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
            return items.Count == 1 ? $"Backing up {items[0].Name} now." : $"Backing up {items.Count} items now.";
        });
    }

    /// <summary>Server checks before asking for administrator rights; returns the server's addresses for the firewall rule.</summary>
    private async Task<List<string>> PrepareAsync()
    {
        if (_pairing == null) throw new InvalidOperationException("Connect to the backup server first.");
        using var client = ServerClient.For(_pairing);
        ServerStatus status;
        try { status = await client.HeartbeatAsync(); }
        catch (ServerException ex) when (ex.NotPaired) { throw new InvalidOperationException($"{ServerName} doesn't recognise this PC any more. Disconnect and connect again with a new code."); }
        if (status.NotReady != null) throw new InvalidOperationException(status.NotReady);
        return status.ServerAddresses;
    }

    private static string Describe(ApplyResult r)
    {
        var lines = r.Errors.Concat(r.Messages).ToList();
        if (!r.Ok && r.Errors.Count > 0) throw new InvalidOperationException(string.Join("\n", lines));
        return string.Join("\n", lines);
    }

    private async Task RunBusy(Func<Task<string>> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        ShowMessage(null);
        try
        {
            var text = await action();
            ShowMessage(string.IsNullOrWhiteSpace(text) ? null : text);
        }
        catch (OperationCanceledException ex) { ShowMessage(ex.Message == "The operation was canceled." ? "Cancelled." : ex.Message, true); }
        catch (Exception ex)
        {
            Log.Write("Action failed: " + ex.Message);
            ShowMessage(ex.Message, true);
        }
        finally { IsBusy = false; }
    }

    // ---- Demo data (screenshots) ----

    private static Pairing DemoPairing() => new() { ServerUrl = "https://tserv:8740", ServerName = "TSERV", CompanionId = "demo", Computer = "OFFICE-PC" };

    private static CachedStatus DemoCache()
    {
        var now = DateTime.UtcNow;
        var today = DateTime.Today.AddHours(12.5).ToUniversalTime();
        var next = today > now ? today : today.AddDays(1);
        return new CachedStatus
        {
            LastContactUtc = now.AddMinutes(-1),
            Status = new ServerStatus
            {
                ServerName = "TSERV",
                Items =
                [
                    new() { JobId = "a", Name = "OFFICE-PC – Documents", LocalPath = @"C:\Users\Ann\Documents", Enabled = true, Health = "Good", StatusText = "Healthy",
                            LastSuccessUtc = now.AddHours(-3), NextRunUtc = next, DestinationPath = @"E:\Companion PCs\OFFICE-PC\Documents" },
                    new() { JobId = "b", Name = "OFFICE-PC – Thunderbird", LocalPath = @"C:\Users\Ann\AppData\Roaming\Thunderbird", Enabled = true, Health = "Running",
                            StatusText = "Copying", Running = true, Percent = 42, LastSuccessUtc = now.AddDays(-1), DestinationPath = @"E:\Companion PCs\OFFICE-PC\Thunderbird" },
                    new() { JobId = "c", Name = "OFFICE-PC – Taxes (files)", LocalPath = @"D:\Paperwork\Taxes", Files = ["2025 return.pdf", "receipts.xlsx"], Enabled = true,
                            Health = "Good", StatusText = "Healthy", LastSuccessUtc = now.AddHours(-3), NextRunUtc = next, DestinationPath = @"E:\Companion PCs\OFFICE-PC\Taxes (files)" },
                ],
            },
        };
    }

    public void UseDemoUnpaired()
    {
        _pairing = null;
        _cache = new CachedStatus();
        RebuildItems();
        ChangedAll();
    }
}
