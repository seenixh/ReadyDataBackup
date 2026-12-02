using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ReadyDataBackup.Views;

public partial class DashboardView : UserControl
{
    public DashboardView() => InitializeComponent();

    // "Pause backups" opens its menu of durations on a normal click.
    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (PauseButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = PauseButton;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.IsOpen = true;
    }
}
