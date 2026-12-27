using System.Windows.Input;
using Microsoft.Win32;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;

namespace ReadyDataBackup.ViewModels;

/// <summary>Settings › Logs.</summary>
public sealed partial class SettingsViewModel
{
    private bool _savingLogs;

    public ICommand SaveLogsCommand { get; private set; } = null!;

    private void InitLogs()
    {
        SaveLogsCommand = new AsyncCommand(SaveLogsAsync, () => !_savingLogs);
    }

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
        _savingLogs = true;
        CommandManager.InvalidateRequerySuggested();
        Status = "Saving the logs…";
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
            Status = $"Logs saved to {file}";
            Dialogs.Info($"The logs were saved to:\n\n{file}");
        }
        catch (Exception ex)
        {
            EngineLog.Error("Save logs failed", ex);
            Status = "The logs could not be saved: " + ex.Message;
            Dialogs.Error("The logs could not be saved: " + ex.Message);
        }
        finally
        {
            _savingLogs = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
