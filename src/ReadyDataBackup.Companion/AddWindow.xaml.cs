using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace ReadyDataBackup.Companion;

/// <summary>"Back up with Ready Data Backup": what was right-clicked (or picked), as folders to tick and name.</summary>
public partial class AddWindow : Window, INotifyPropertyChanged
{
    private readonly Shell? _shell;
    private string? _error;

    public AddWindow(Shell? shell, IEnumerable<Candidate> candidates, CompanionModel? model = null)
    {
        _shell = shell;
        Model = model ?? shell!.Model;
        InitializeComponent();
        DataContext = this;
        IntroText.Text = $"Choose what to back up from {Environment.MachineName} to {Model.ServerName}. " +
                         $"{Model.ServerName} copies it every day while this PC is on, and keeps earlier versions of changed files.";
        Merge(candidates);
        // The list of backups may arrive or change while the window is open.
        NotifyCollectionChangedEventHandler refresh = (_, _) => FindOverlaps();
        Model.Items.CollectionChanged += refresh;
        Closed += (_, _) => Model.Items.CollectionChanged -= refresh;
    }

    public CompanionModel Model { get; }
    public ObservableCollection<Candidate> Items { get; } = new();
    public string? Error { get => _error; private set { _error = value; Changed(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>More right-clicks while the window is open add to the list.</summary>
    public void Merge(IEnumerable<Candidate> candidates)
    {
        var added = new List<Candidate>();
        foreach (var c in candidates)
        {
            if (Items.Any(i => SamePath(i.Path, c.Path) && i.Files.SequenceEqual(c.Files, StringComparer.OrdinalIgnoreCase))) continue;
            var existing = Model.Items.FirstOrDefault(i => SamePath(i.Status.LocalPath, c.Path));
            if (existing != null && c.Problem == null)
            {
                c.Note = existing.Status.Files.Count == 0
                    ? $"Already backed up as \"{existing.Name}\"." + (c.Files.Count > 0 ? " The whole folder is already included." : " Backing it up again only updates its name.")
                    : c.Files.Count > 0 ? $"Other files of this folder are backed up as \"{existing.Name}\"; these are added to it."
                    : $"Some files of this folder are backed up as \"{existing.Name}\"; this backs up the whole folder instead.";
                if (existing.Status.Files.Count == 0) c.Name = existing.Name;
            }
            Items.Add(c);
            added.Add(c);
        }
        FindOverlaps();
        // Already backed up as part of another folder: a second copy only when it's asked for.
        foreach (var c in added.Where(c => c.Covered)) c.Selected = false;
        foreach (var c in added)
            c.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(Candidate.Selected) or nameof(Candidate.Name)) FindOverlaps(); };
        FindOverlaps();
    }

    /// <summary>Says which items would be stored twice, for what is ticked now.</summary>
    private void FindOverlaps()
    {
        var backedUp = Model.Items.Where(i => i.Enabled).Select(i => new BackupScope(i.Name, i.Status.LocalPath, i.Status.Files)).ToList();
        foreach (var c in Items.Where(c => c.CanSelect))
        {
            var found = Overlaps.Find(c.Scope, backedUp, Items.Where(o => o != c && o.Selected).Select(o => o.Scope), Model.ServerName);
            c.Covered = found.Covered;
            c.Warning = found.Warning;
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private async void BackUp_Click(object sender, RoutedEventArgs e)
    {
        Error = null;
        var chosen = Items.Where(i => i.Selected).ToList();
        if (chosen.Count == 0)
        {
            Error = Items.Any(i => i.CanSelect) && Items.Where(i => i.CanSelect).All(i => i.Covered)
                ? "Nothing is ticked, because this is already backed up. Tick it if you want a second copy, or click Cancel."
                : "Tick at least one item to back up.";
            return;
        }
        foreach (var c in chosen.Where(c => string.IsNullOrWhiteSpace(c.Name))) c.Name = Candidates.FolderName(c.Path);
        var ok = await Model.AddAsync(chosen.Select(c => c.ToSpec()).ToList());
        if (ok)
        {
            Close();
            _shell?.ShowMain();
            return;
        }
        Error = Model.Message;
        Model.ShowMessage(null);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
