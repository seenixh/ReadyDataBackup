using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using ReadyDataBackup.ViewModels;

namespace ReadyDataBackup.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _vm;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) =>
        {
            Attach();
            ShowUpdatesCard();
        };
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        var vm = DataContext as SettingsViewModel;
        if (ReferenceEquals(vm, _vm)) return;
        Detach();
        _vm = vm;
        if (_vm == null) return;
        _vm.PasswordsCleared += ClearPasswordBoxes;
        _vm.UpdatesCardRequested += ShowUpdatesCard;
    }

    private void Detach()
    {
        if (_vm == null) return;
        _vm.PasswordsCleared -= ClearPasswordBoxes;
        _vm.UpdatesCardRequested -= ShowUpdatesCard;
        _vm = null;
    }

    /// <summary>"See update", and the app opened again after an update: scroll the Updates card to the top.</summary>
    private void ShowUpdatesCard()
    {
        if (!IsLoaded || _vm == null || !_vm.TakeUpdatesCardRequest()) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (!UpdatesSection.IsVisible) return;
            var top = UpdatesSection.TransformToAncestor(PageScroller).Transform(new Point(0, 0)).Y;
            PageScroller.ScrollToVerticalOffset(Math.Max(0, PageScroller.VerticalOffset + top - 8));
        });
    }

    // PasswordBox.Password is deliberately not bindable; hand it to the view model directly.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.PendingPassword = Password.Password;
    }

    private void OnWebPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        _vm.PendingWebPassword = WebPassword.Password;
        _vm.PendingWebPassword2 = WebPassword2.Password;
    }

    // Copies one of the dashboard addresses; the button says "Copied" for a moment.
    private async void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url, Content: StackPanel content }) return;
        try { Clipboard.SetText(url); }
        catch (ExternalException)
        {
            if (_vm != null) _vm.Status = "Couldn't copy the address because another program is using the clipboard. Try again.";
            return;
        }
        var parts = content.Children.OfType<TextBlock>().ToList();
        if (parts.Count != 2) return;
        parts[0].Text = ""; // check mark
        parts[1].Text = "Copied";
        await Task.Delay(TimeSpan.FromSeconds(2));
        parts[0].Text = ""; // copy
        parts[1].Text = "Copy";
    }

    private void ClearPasswordBoxes()
    {
        Password.Clear();
        WebPassword.Clear();
        WebPassword2.Clear();
    }
}
