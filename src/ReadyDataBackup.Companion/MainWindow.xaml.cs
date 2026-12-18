using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ReadyDataBackup.Companion;

public partial class MainWindow : Window
{
    private readonly Shell _shell;
    private CompanionModel Model => _shell.Model;

    public MainWindow(Shell shell)
    {
        _shell = shell;
        InitializeComponent();
        DataContext = shell.Model;
        VersionText.Text = $"Version {Program.Version} · {Environment.MachineName}";
        ServerBox.Text = Pairing.Load()?.ServerUrl is { Length: > 0 } url ? new Uri(url).Host : "";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_shell.Exiting && !Model.Demo)
        {
            // Keep running next to the clock: the server learns from it when this PC is on.
            e.Cancel = true;
            Hide();
            _shell.MainHidden();
        }
        base.OnClosing(e);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        Model.ShowMessage(null);
        _ = Model.RefreshAsync();
    }

    private void DismissMessage_Click(object sender, RoutedEventArgs e) => Model.ShowMessage(null);

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        await Model.PairAsync(ServerBox.Text, CodeBox.Text);
        if (Model.IsPaired) CodeBox.Clear();
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e) => _shell.PickFolders(this);
    private void AddFiles_Click(object sender, RoutedEventArgs e) => _shell.PickFiles(this);
    private async void RunAll_Click(object sender, RoutedEventArgs e) => await Model.RunNowAsync(null);
    private async void RunItem_Click(object sender, RoutedEventArgs e) => await Model.RunNowAsync((ItemView)((Button)sender).Tag);

    private async void RemoveItem_Click(object sender, RoutedEventArgs e)
    {
        var item = (ItemView)((Button)sender).Tag;
        if (MessageBox.Show(this,
                $"Stop backing up {item.Name}?\n\n{item.What}\n\nIt stops being shared and {Model.ServerName} stops copying it. The backups already made stay on {Model.ServerName}.",
                "Stop backing up", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Model.RemoveAsync(item);
    }

    private async void Repair_Click(object sender, RoutedEventArgs e) => await Model.RepairAsync();
    private async void UpdateSharing_Click(object sender, RoutedEventArgs e) => await Model.UpdateSharingAsync();

    private void SaveLogs_Click(object sender, RoutedEventArgs e) => _shell.SaveLogs(this);

    private async void ServerMoved_Click(object sender, RoutedEventArgs e)
    {
        await Model.MoveToServerAsync(MovedServerBox.Text);
        if (Model.Connected) MovedServerBox.Clear();
    }

    private void SeeUpdate_Click(object sender, RoutedEventArgs e) => ShowUpdatesCard();

    /// <summary>Scrolls the Updates card to the top (See update, and after an update).</summary>
    public void ShowUpdatesCard()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (!UpdatesSection.IsVisible) return;
            var top = UpdatesSection.TransformToAncestor(PageScroller).Transform(new Point(0, 0)).Y;
            PageScroller.ScrollToVerticalOffset(Math.Max(0, PageScroller.VerticalOffset + top - 8));
        });
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        var text = Model.HasItems
            ? $"Disconnect this PC from {Model.ServerName}?\n\nThe {Model.Items.Count} item(s) set up keep being backed up by {Model.ServerName}. To stop that, remove them here first, or remove this PC on {Model.ServerName} (Settings → Companion PCs)."
            : $"Disconnect this PC from {Model.ServerName}?";
        if (MessageBox.Show(this, text, "Disconnect", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            Model.Disconnect();
    }
}
