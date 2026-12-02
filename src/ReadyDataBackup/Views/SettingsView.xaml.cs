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
        DataContextChanged += (_, _) =>
        {
            if (_vm != null) _vm.PasswordsCleared -= ClearPasswordBoxes;
            _vm = DataContext as SettingsViewModel;
            if (_vm != null) _vm.PasswordsCleared += ClearPasswordBoxes;
        };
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
