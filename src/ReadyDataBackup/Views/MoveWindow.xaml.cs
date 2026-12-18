using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ReadyDataBackup.Core.Companions;
using ReadyDataBackup.Core.Engine;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Server;
using ReadyDataBackup.Services;

namespace ReadyDataBackup.Views;

/// <summary>
/// Move to a new PC. On the old PC it makes the move file (locked with a passphrase); on the new PC it opens one,
/// finds the old PC's drives among the ones connected here, and sets everything up.
/// </summary>
public partial class MoveWindow : Window
{
    private readonly AppServices _s;
    private readonly bool _create;
    private readonly string? _fileText;
    private MovePackage? _package;
    private bool _done;

    private MoveWindow(AppServices s, bool create, string? fileText)
    {
        InitializeComponent();
        _s = s;
        _create = create;
        _fileText = fileText;
        CreatePanel.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        OpenPanel.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
        HeaderText.Text = create ? "Make a move file" : "Set up this PC from a move file";
        IntroText.Text = create
            ? "The move file holds what the new PC needs to carry on where this one stops: the backup jobs and settings with their passwords, the web dashboard and its certificate, the paired PCs and the history. Your backed-up files stay on the backup drives; move the drives themselves."
            : "This sets up Ready Data Backup on this PC the way it was on the old one, with the drives in their new places.";
        SetPrimary(create ? "Make move file…" : "Open", create ? "" : "");
        Loaded += async (_, _) =>
        {
            if (_create) await LoadCreateAsync();
            else OpenPass.Focus();
        };
    }

    /// <summary>Settings › Move to a new PC › Make move file.</summary>
    public static void ShowCreate(AppServices s, Window? owner) => ShowWindow(new MoveWindow(s, create: true, null), owner);

    /// <summary>Settings › Move to a new PC › Open move file. Returns true when this PC was set up from it.</summary>
    public static bool ShowOpen(AppServices s, Window? owner)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open move file",
            Filter = $"Ready Data Backup move file (*{PcMove.FileExtension})|*{PcMove.FileExtension}|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(owner) != true) return false;
        string text;
        MoveEnvelope header;
        try
        {
            if (new FileInfo(dlg.FileName).Length > 1_000_000_000) throw new InvalidDataException("This file is too large to be a move file.");
            text = File.ReadAllText(dlg.FileName);
            header = PcMove.ReadHeader(text);
        }
        catch (Exception ex)
        {
            Dialogs.Error("The move file can't be opened: " + ex.Message);
            return false;
        }
        var w = new MoveWindow(s, create: false, text);
        w.FileText.Text = $"{Path.GetFileName(dlg.FileName)}\nMade on {(header.Machine.Length > 0 ? header.Machine : "another PC")}" +
                          (header.ExportedUtc != default ? $" on {header.ExportedUtc.ToLocalTime():f}" : "") +
                          (header.AppVersion.Length > 0 ? $" with Ready Data Backup {header.AppVersion.Split('+')[0]}" : "") + ".";
        ShowWindow(w, owner);
        return w._done;
    }

    private static void ShowWindow(MoveWindow w, Window? owner)
    {
        w.Owner = owner is { IsVisible: true } ? owner : null;
        if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
    }

    // ---- Old PC ------------------------------------------------------------------------------------

    private async Task LoadCreateAsync()
    {
        try
        {
            var cfg = _s.Config;
            var (package, summary) = await Task.Run(() =>
            {
                var p = PcMove.Collect(_s.Paths, cfg, ServiceHost.Version);
                return (p, PcMove.Summarize(p));
            });
            CreateSummaryText.Text = summary.Describe() + ".";
            CreateDrivesList.ItemsSource = package.Drives.Select(d => new
            {
                Title = PcMove.DescribeDrive(d.Letter, d.Label, d.SizeBytes, d.IsSystem) + (d.Serial == null ? "  (not connected now)" : ""),
                Detail = (d.IsSystem ? "This PC's Windows drive: on the new PC, its Windows drive takes its place. " : "") + UsedBy(d),
            }).ToList();
            CreateDrivesTitle.Visibility = package.Drives.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (package.Drives.Any(d => d.Serial == null && !d.IsSystem))
                ShowError("Some drives aren't connected now, so the new PC can't recognise them by their serial number. Connect them and open this window again, or choose them by hand on the new PC.");
            Pass1.Focus();
        }
        catch (Exception ex)
        {
            CreateSummaryText.Text = "This PC's setup could not be read: " + ex.Message;
            PrimaryButton.IsEnabled = false;
        }
    }

    private async Task CreateAsync()
    {
        HideError();
        if (Pass1.Password.Length < PcMove.MinimumPassphraseLength) { ShowError($"Use a passphrase of at least {PcMove.MinimumPassphraseLength} characters."); Pass1.Focus(); return; }
        if (Pass1.Password != Pass2.Password) { ShowError("The two passphrases are different. Type the same one twice."); Pass2.Focus(); return; }

        var dlg = new SaveFileDialog
        {
            Title = "Save move file",
            FileName = PcMove.SuggestedFileName,
            DefaultExt = PcMove.FileExtension,
            Filter = $"Ready Data Backup move file (*{PcMove.FileExtension})|*{PcMove.FileExtension}",
        };
        if (dlg.ShowDialog(this) != true) return;

        var passphrase = Pass1.Password;
        var cfg = _s.Config;
        Busy("Making the move file…");
        try
        {
            var summary = await Task.Run(() =>
            {
                var package = PcMove.Collect(_s.Paths, cfg, ServiceHost.Version);
                File.WriteAllText(dlg.FileName, PcMove.Seal(package, passphrase), Json.Utf8NoBom);
                return PcMove.Summarize(package);
            });
            EngineLog.Info($"Move file saved to {dlg.FileName} ({summary.Describe()})");
            Pass1.Clear();
            Pass2.Clear();

            var paused = false;
            if (PauseCheck.IsChecked == true && !_s.DemoMode && JobControl.ReadPause(_s.Paths) == null)
            {
                try { JobControl.Pause(_s.Paths, null, Elevation.CurrentUser, "Moving to a new PC"); paused = true; }
                catch (Exception ex) { EngineLog.Warn("Could not pause backups after making the move file: " + ex.Message); }
            }

            PassphraseFields.Visibility = Visibility.Collapsed;
            CreatedPanel.Visibility = Visibility.Visible;
            CreatedText.Text = $"Saved {Path.GetFileName(dlg.FileName)}." + (paused ? " Scheduled backups on this PC are paused." : "");
            var pcs = CompanionRegistry.List(_s.Paths).Count;
            NextStepsText.Text =
                "1. Copy the move file to the new PC, for example on a USB stick.\n" +
                "2. Install Ready Data Backup on the new PC and choose The backup server.\n" +
                "3. Move the backup drives to the new PC.\n" +
                "4. On the new PC, open Settings › Move to a new PC › Open move file, and enter the passphrase." +
                (pcs > 0
                    ? pcs == 1
                        ? $"\n\nThe paired PC (companion): if the new PC gets the name {Environment.MachineName}, the paired PC finds it by itself once this PC is off. " +
                          "If the new PC gets another name, enter that name here under Settings › Move to a new PC › Tell the other PCs, and leave this PC on until the paired PC has checked in."
                        : $"\n\nThe {pcs} paired PCs (companions): if the new PC gets the name {Environment.MachineName}, they find it by themselves once this PC is off. " +
                          "If the new PC gets another name, enter that name here under Settings › Move to a new PC › Tell the other PCs, and leave this PC on until they have all checked in."
                    : "");
            SetPrimary(null, null);
            CloseButton.Content = "Close";
        }
        catch (Exception ex)
        {
            ShowError("The move file could not be made: " + ex.Message);
        }
        finally { Busy(null); }
    }

    // ---- New PC ------------------------------------------------------------------------------------

    private async Task UnlockAsync()
    {
        HideError();
        var passphrase = OpenPass.Password;
        if (passphrase.Length == 0) { ShowError("Enter the passphrase."); OpenPass.Focus(); return; }
        Busy("Opening the move file…");
        try
        {
            _package = await Task.Run(() => PcMove.Open(_fileText!, passphrase));
            OpenPass.Clear();
            var p = _package;
            var summary = PcMove.Summarize(p);
            FromText.Text = $"From {(p.Machine.Length > 0 ? p.Machine : "the old PC")}, made {p.ExportedUtc.ToLocalTime():f}";
            OpenSummaryText.Text = summary.Describe() + "." +
                                   (summary.HasCertificateAuthority ? " The web dashboard keeps its certificate authority, so browsers and paired PCs that trust it go on trusting this PC." : "");
            await ShowDrivesAsync();

            var here = _s.Config.Jobs;
            if (here.Count > 0)
            {
                ReplaceNote.Visibility = Visibility.Visible;
                ReplaceText.Text = $"This replaces the {MoveSummary.Plural(here.Count, "backup job")} set up on this PC now ({string.Join(", ", here.Take(6).Select(j => j.Name))}{(here.Count > 6 ? ", …" : "")}) " +
                                   "and its settings. A copy of the current setup is kept with the automatic copies (Settings › Export and import settings › Open automatic copies).";
            }
            UnlockPanel.Visibility = Visibility.Collapsed;
            ReviewPanel.Visibility = Visibility.Visible;
            SetPrimary("Move here", "");
        }
        catch (WrongPassphraseException ex)
        {
            ShowError(ex.Message);
            OpenPass.SelectAll();
            OpenPass.Focus();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally { Busy(null); }
    }

    private async Task ShowDrivesAsync()
    {
        if (_package == null) return;
        var previous = (DriveRows.ItemsSource as IEnumerable<DriveRow>)?.ToDictionary(r => r.Drive.Letter, r => r.Selected?.Letter);
        var volumes = await Task.Run(PcMove.CurrentVolumes);
        var rows = PcMove.MatchDrives(_package.Drives, volumes).Select(m => new DriveRow(m, volumes)).ToList();
        // "Look again" keeps choices made by hand, unless the drive has now been found.
        if (previous != null)
            foreach (var r in rows.Where(r => r.Kind is not (DriveMatchKind.SameDrive or DriveMatchKind.WindowsDrive)))
                if (previous.TryGetValue(r.Drive.Letter, out var chosen) && r.Choices.FirstOrDefault(c => c.Letter == chosen) is { } c)
                    r.Selected = c;
        DriveRows.ItemsSource = rows;
        DrivesHelpText.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (rows.Count == 0) DrivesHelpText.Text = "The backup jobs don't use any drive letters.";
    }

    private async void OnLookAgain(object sender, RoutedEventArgs e)
    {
        try { await ShowDrivesAsync(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async Task ApplyAsync()
    {
        HideError();
        if (_package == null) return;
        var rows = (DriveRows.ItemsSource as IEnumerable<DriveRow>)?.ToList() ?? [];

        var running = _s.Config.Jobs.Where(j => _s.History.ReadActiveStatus(j.Id) != null).Select(j => j.Name).ToList();
        if (running.Count > 0)
        {
            ShowError($"Wait until these backups on this PC finish, then try again: {string.Join(", ", running)}.");
            return;
        }
        var doubtful = rows.Where(r => r.NeedsCheck).ToList();
        if (doubtful.Count > 0 && !Dialogs.Confirm(
                "Check these drives before you go on:\n\n" + string.Join("\n", doubtful.Select(r => $"• {r.Drive.Letter}{(string.IsNullOrEmpty(r.Drive.Label) ? "" : $" ({r.Drive.Label})")} — {r.StatusText}")) +
                "\n\nYou can change a job's folders later on the Backup jobs page. Continue?", "Move to a new PC"))
            return;
        if (_s.Config.Jobs.Count > 0 && !Dialogs.Confirm($"Replace the {MoveSummary.Plural(_s.Config.Jobs.Count, "backup job")} and the settings on this PC with the ones from {_package.Machine}?", "Move to a new PC"))
            return;

        var map = rows.Where(r => r.Selected != null).ToDictionary(r => r.Drive.Letter, r => r.Selected!.Letter, StringComparer.OrdinalIgnoreCase);
        var package = _package;
        Busy("Setting up this PC…");
        try
        {
            var result = await Task.Run(() => PcMove.Apply(_s.Paths, package, map));
            _s.ReloadIfChangedExternally();
            string schedule;
            try
            {
                var errors = _s.SyncSchedules().Where(l => l.StartsWith("ERROR")).ToList();
                schedule = errors.Count == 0 ? "The scheduled tasks are set up." : "Some scheduled tasks could not be set up: " + string.Join(" ", errors);
            }
            catch (Exception ex) { schedule = "The scheduled tasks are not set up yet: " + ex.Message + " Then use Settings › Scheduled tasks › Install."; }

            _done = true;
            _package = null;
            ReviewPanel.Visibility = Visibility.Collapsed;
            DonePanel.Visibility = Visibility.Visible;
            var from = package.Machine.Length > 0 ? package.Machine : "the old PC";
            DoneText.Text = $"Done. {MoveSummary.Plural(result.Jobs, "backup job")} with their settings, passwords and history moved here from {from}.";
            var pcs = PcMove.Summarize(package).CompanionPcs;
            DoneDetailText.Text =
                $"• {schedule}\n" +
                (result.DrivesChanged > 0 ? $"• {MoveSummary.Plural(result.DrivesChanged, "folder")} got a new drive letter.\n" : "") +
                (package.Config.Remote.Enabled
                    ? "• The web dashboard starts again within a few seconds. Sign in with the same password as on the old PC.\n"
                    : "") +
                (pcs > 0
                    ? (string.Equals(from, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                        ? (pcs == 1
                            ? "• The paired PC finds this PC by its name once the old one is off. It asks once for administrator approval so that this PC may read its folders.\n"
                            : $"• The {pcs} paired PCs find this PC by its name once the old one is off. Each asks once for administrator approval so that this PC may read its folders.\n")
                        : (pcs == 1
                            ? $"• The paired PC still looks for {from}. On the old PC, enter {Environment.MachineName} under Settings › Move to a new PC › Tell the other PCs, " +
                              "or on the paired PC choose Server moved? in Ready Data Backup Companion. It then asks once for administrator approval so that this PC may read its folders.\n"
                            : $"• The {pcs} paired PCs still look for {from}. On the old PC, enter {Environment.MachineName} under Settings › Move to a new PC › Tell the other PCs, " +
                              "or on each of them choose Server moved? in Ready Data Backup Companion. Each then asks once for administrator approval so that this PC may read its folders.\n"))
                    : "") +
                (result.SafetyCopy != null ? $"• The setup this PC had before was saved as {Path.GetFileName(result.SafetyCopy)}.\n" : "") +
                "• Have a look at the Dashboard, or run a backup now to check that everything is in place.";
            SetPrimary(null, null);
            CloseButton.Content = "Close";
        }
        catch (Exception ex)
        {
            ShowError("This PC could not be set up from the move file: " + ex.Message);
        }
        finally { Busy(null); }
    }

    // ---- Shared ------------------------------------------------------------------------------------

    private async void OnPrimary(object sender, RoutedEventArgs e)
    {
        if (!PrimaryButton.IsEnabled) return;
        if (_create) await CreateAsync();
        else if (_package == null) await UnlockAsync();
        else await ApplyAsync();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (BusyText.Text.Length > 0) e.Cancel = true; // let the step finish
        base.OnClosing(e);
    }

    private void SetPrimary(string? text, string? glyph)
    {
        PrimaryButton.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        PrimaryButton.IsDefault = text != null;
        PrimaryText.Text = text ?? "";
        PrimaryIcon.Text = glyph ?? "";
        System.Windows.Automation.AutomationProperties.SetName(PrimaryButton, text ?? "");
    }

    private void Busy(string? text)
    {
        BusyText.Text = text ?? "";
        PrimaryButton.IsEnabled = text == null;
        CloseButton.IsEnabled = text == null;
        Cursor = text == null ? null : System.Windows.Input.Cursors.Wait;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorText.Visibility = Visibility.Collapsed;

    internal static string UsedBy(MoveDrive d)
    {
        var shown = d.UsedBy.Take(4).ToList();
        return "Used by " + string.Join(", ", shown) + (d.UsedBy.Count > shown.Count ? $" and {d.UsedBy.Count - shown.Count} more" : "") + ".";
    }
}

/// <summary>A place to put one of the old PC's drives.</summary>
public sealed record DriveChoice(string Letter, string Text, VolumeInfo? Volume)
{
    // What screen readers say for the choice
    public override string ToString() => Text;
}

/// <summary>One of the old PC's drives and where it is here.</summary>
public sealed class DriveRow : INotifyPropertyChanged
{
    private DriveChoice? _selected;

    public DriveRow(DriveMatch match, IReadOnlyList<VolumeInfo> volumes)
    {
        Drive = match.Drive;
        Kind = match.Kind;
        var choices = volumes.Select(v => new DriveChoice(v.Letter,
            v.Describe() + (v.IsSystem ? "" : Drive.Serial != null && string.Equals(v.Serial, Drive.Serial, StringComparison.OrdinalIgnoreCase) ? "  (the same drive)" : ""), v)).ToList();
        if (!volumes.Any(v => string.Equals(v.Letter, Drive.Letter, StringComparison.OrdinalIgnoreCase)))
            choices.Add(new DriveChoice(Drive.Letter, $"{Drive.Letter}  keep this letter", null));
        Choices = choices;
        _selected = choices.FirstOrDefault(c => string.Equals(c.Letter, match.NewLetter, StringComparison.OrdinalIgnoreCase)) ?? choices.LastOrDefault();
        Describe();
    }

    public MoveDrive Drive { get; }
    public DriveMatchKind Kind { get; }
    public List<DriveChoice> Choices { get; }
    public string OldText => "Was " + PcMove.DescribeDrive(Drive.Letter, Drive.Label, Drive.SizeBytes, Drive.IsSystem);
    public string UsedByText => MoveWindow.UsedBy(Drive);
    public string ChoiceName => $"Where drive {Drive.Letter} is on this PC";
    public string StatusText { get; private set; } = "";
    public Brush? StatusBrush { get; private set; }
    /// <summary>Not clearly the same drive: asked about before the move is applied.</summary>
    public bool NeedsCheck { get; private set; }

    public DriveChoice? Selected
    {
        get => _selected;
        set
        {
            if (Equals(value, _selected)) return;
            _selected = value;
            Describe();
            Changed();
        }
    }

    private void Describe()
    {
        var v = _selected?.Volume;
        var letter = _selected?.Letter ?? Drive.Letter;
        string text;
        var ok = false;
        if (v == null)
            text = $"Not connected now, so the jobs keep {letter}. Connect the drive and click Look again, or choose another drive.";
        else if (Drive.IsSystem && v.IsSystem)
        {
            text = "This PC's Windows drive takes the place of the old PC's.";
            ok = true;
        }
        else if (Drive.Serial != null && string.Equals(v.Serial, Drive.Serial, StringComparison.OrdinalIgnoreCase))
        {
            ok = Kind != DriveMatchKind.Several;
            text = !ok ? "Several connected drives have this serial number (copies of one drive). Check that this is the right one."
                : string.Equals(letter, Drive.Letter, StringComparison.OrdinalIgnoreCase) ? "Found: the same drive, with the same letter."
                : $"Found: the same drive, now {letter}.";
        }
        else if (Drive.Serial == null)
            text = "The drive wasn't connected when the move file was made, so it can't be recognised. Check that this is the right one.";
        else if (Drive.Label.Length > 0 && string.Equals(v.Label, Drive.Label, StringComparison.OrdinalIgnoreCase))
            text = "Not the same drive, but it has the same name. Choose it if the backups were copied onto it.";
        else
            text = "A different drive. Check that this is the one you want.";
        StatusText = text;
        NeedsCheck = !ok;
        StatusBrush = Application.Current?.TryFindResource(ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush") as Brush;
        Changed(nameof(StatusText));
        Changed(nameof(StatusBrush));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
