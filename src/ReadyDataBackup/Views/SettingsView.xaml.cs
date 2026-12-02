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

    private void ClearPasswordBoxes()
    {
        Password.Clear();
        WebPassword.Clear();
        WebPassword2.Clear();
    }
}
