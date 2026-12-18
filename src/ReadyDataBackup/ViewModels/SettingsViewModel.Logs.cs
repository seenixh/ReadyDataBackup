using System.Diagnostics;
using System.Windows.Input;
using Microsoft.Win32;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;

namespace ReadyDataBackup.ViewModels;

/// <summary>Settings › Logs and problem reports.</summary>
public sealed partial class SettingsViewModel
{
    private bool _savingLogs;

    public ICommand SaveLogsCommand { get; private set; } = null!;

    private void InitLogs()
    {
        SaveLogsCommand = new AsyncCommand(SaveLogsAsync, () => !_savingLogs);
    }

    /// <summary>Saves the logs and what a report needs to one zip file, with personal details masked, and says where.</summary>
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
            if (Dialogs.Confirm($"The logs were saved to:\n\n{file}\n\nPersonal details (names, user names, e-mail and IP addresses, home folders) are masked, " +
                                "and there are no passwords or backed-up files in it. Attach it to your problem report.\n\nShow the file in File Explorer?", "Save logs"))
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + file }, UseShellExecute = false })?.Dispose();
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
