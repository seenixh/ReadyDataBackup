using System.ComponentModel;
using System.Windows;
using ReadyDataBackup.ViewModels;

namespace ReadyDataBackup.Views;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        MachineText.Text = Environment.MachineName;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    // Light/dark switch in Windows settings: give the Fluent theme a moment to swap, then rebuild bindings.
    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color)) return;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(400);
            ((MainViewModel)DataContext).RefreshVisuals();
        });
    }

    /// <summary>When true, closing the window hides it to the tray instead of exiting.</summary>
    public bool HideOnClose { get; set; }

    public bool ReallyClosing { get; set; }

    /// <summary>Asked before the window closes the app (not when it only hides to the tray). False keeps it open.</summary>
    public Func<bool>? ConfirmClose { get; set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (HideOnClose && !ReallyClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (!ReallyClosing && ConfirmClose?.Invoke() == false)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    public void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }
}
