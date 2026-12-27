using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace ReadyDataBackup.Companion;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Log.Write("Unhandled UI error: " + e.Exception);
            MessageBox.Show(e.Exception.Message + "\n\nThis was written to the log. To save the log to a file, use About › Save logs…",
                "Ready Data Backup Companion", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }
}

public sealed class InvertBoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class HasValueToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null || value is string { Length: 0 } ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Server job health ("Good", "Warning", "Error", "Running", ...) to a status colour (not the accent colour).</summary>
public sealed class HealthToBrush : IValueConverter
{
    public bool Background { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var health = value as string;
        if (health is "Running" or "Info")
        {
            // Not the accent colour: with a red or orange accent "running" would read as an error.
            var dark = Application.Current?.TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush t && (t.Color.R + t.Color.G + t.Color.B) / 3 > 128;
            var c = Background
                ? dark ? Color.FromArgb(0x38, 0x60, 0xCD, 0xFF) : Color.FromArgb(0x1C, 0x00, 0x78, 0xD4)
                : dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
        var key = health switch
        {
            "Good" => "SystemFillColorSuccess",
            "Warning" => "SystemFillColorCaution",
            "Error" => "SystemFillColorCritical",
            _ => "SystemFillColorNeutral",
        };
        return Application.Current?.TryFindResource(key + (Background ? "BackgroundBrush" : "Brush")) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
