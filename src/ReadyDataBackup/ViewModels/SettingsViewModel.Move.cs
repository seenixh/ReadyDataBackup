using System.Windows;
using System.Windows.Input;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.Views;

namespace ReadyDataBackup.ViewModels;

/// <summary>Settings › Move to a new PC.</summary>
public sealed partial class SettingsViewModel
{
    private string _moveNewPcName = "";
    private string? _movedToText;

    public ICommand MakeMoveFileCommand { get; private set; } = null!;
    public ICommand OpenMoveFileCommand { get; private set; } = null!;
    public ICommand TellCompanionsCommand { get; private set; } = null!;
    public ICommand StopTellingCommand { get; private set; } = null!;

    /// <summary>The new PC's name, typed on the old PC so the paired PCs can be sent there.</summary>
    public string MoveNewPcName { get => _moveNewPcName; set => Set(ref _moveNewPcName, value); }

    /// <summary>Shown while the paired PCs are being told to use another server.</summary>
    public string? MovedToText { get => _movedToText; private set => Set(ref _movedToText, value); }

    private void InitMove()
    {
        MakeMoveFileCommand = new RelayCommand(() => MoveWindow.ShowCreate(_s, Dialogs.Owner), () => !_s.DemoMode);
        OpenMoveFileCommand = new RelayCommand(OpenMoveFile, () => !_s.DemoMode);
        TellCompanionsCommand = new RelayCommand(TellCompanions, () => !_s.DemoMode && MoveNewPcName.Trim().Length > 0);
        StopTellingCommand = new RelayCommand(() =>
        {
            try
            {
                PcMove.ClearMovedTo(_s.Paths);
                Status = "The paired PCs are no longer told to use another server.";
            }
            catch (Exception ex) { Status = "Could not stop it: " + ex.Message; }
            RefreshMoveState();
        });
        RefreshMoveState();
    }

    private void RefreshMoveState()
    {
        var state = _s.DemoMode ? null : PcMove.ReadMovedTo(_s.Paths);
        MovedToText = state == null ? null
            : $"Paired PCs that check in are sent to {state.Url} (since {state.SinceUtc.ToLocalTime():g}). Leave this PC on until they have all checked in.";
    }

    private void TellCompanions()
    {
        try
        {
            var state = PcMove.SetMovedTo(_s.Paths, MoveNewPcName, _s.Config.Remote, Elevation.CurrentUser);
            MoveNewPcName = "";
            Status = $"The paired PCs will switch to {state.Url} when they next check in, once that PC has been set up from the move file.";
        }
        catch (ArgumentException ex) { Dialogs.Warn(ex.Message); }
        catch (Exception ex) { Status = "Could not save it: " + ex.Message; }
        RefreshMoveState();
    }

    private void OpenMoveFile()
    {
        if (!MoveWindow.ShowOpen(_s, Dialogs.Owner)) return;
        var cfg = _s.Config;
        Draft = cfg.Clone();
        ClearPasswords();
        RefreshCompanions();
        ThemeManager.Apply(cfg.General.Theme);
        OnPropertyChanged(nameof(SelectedTheme));
        _ = RefreshTasksAsync();
        Status = $"This PC was set up from the move file: {MoveSummary.Plural(cfg.Jobs.Count, "backup job")}.";
    }
}
