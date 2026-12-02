using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace ReadyDataBackup.Infrastructure;

public enum StatusKind { Neutral, Good, Info, Running, Warning, Error }

/// <summary>Maps a status to the Fluent theme's semantic colours, with fallbacks if a key is missing.</summary>
public static class StatusBrushes
{
    public static Brush Foreground(StatusKind k) => k switch
    {
        StatusKind.Good => Find("SystemFillColorSuccessBrush", Color.FromRgb(0x0F, 0x7B, 0x0F)),
        StatusKind.Warning => Find("SystemFillColorCautionBrush", Color.FromRgb(0x9D, 0x5D, 0x00)),
        StatusKind.Error => Find("SystemFillColorCriticalBrush", Color.FromRgb(0xC4, 0x2B, 0x1C)),
        // Not the accent colour: users with a red/orange accent would read "running" as an error.
        StatusKind.Running or StatusKind.Info => Frozen(IsDark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8)),
        _ => Find("TextFillColorSecondaryBrush", Color.FromRgb(0x60, 0x60, 0x60)),
    };

    public static Brush Background(StatusKind k) => k switch
    {
        StatusKind.Good => Find("SystemFillColorSuccessBackgroundBrush", Color.FromArgb(0x40, 0x6C, 0xCB, 0x5F)),
        StatusKind.Warning => Find("SystemFillColorCautionBackgroundBrush", Color.FromArgb(0x40, 0xFC, 0xE1, 0x00)),
        StatusKind.Error => Find("SystemFillColorCriticalBackgroundBrush", Color.FromArgb(0x40, 0xFF, 0x99, 0xA4)),
        StatusKind.Running or StatusKind.Info => Frozen(IsDark ? Color.FromArgb(0x38, 0x60, 0xCD, 0xFF) : Color.FromArgb(0x1C, 0x00, 0x78, 0xD4)),
        _ => Find("SystemFillColorNeutralBackgroundBrush", Color.FromArgb(0x20, 0x80, 0x80, 0x80)),
    };

    public static string Glyph(StatusKind k) => k switch
    {
        StatusKind.Good => "",     // Completed
        StatusKind.Warning => "",  // Warning
        StatusKind.Error => "",    // ErrorBadge
        StatusKind.Running => "",  // Sync
        StatusKind.Info => "",     // Info
        _ => "",                   // Unknown
    };

    /// <summary>True when the current Fluent theme is dark (primary text is light).</summary>
    public static bool IsDark =>
        Application.Current?.TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush b && (b.Color.R + b.Color.G + b.Color.B) / 3 > 128;

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Brush Find(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
}

public sealed class StatusToBrushConverter : IValueConverter
{
    public bool Background { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var k = value is StatusKind s ? s : StatusKind.Neutral;
        return Background ? StatusBrushes.Background(k) : StatusBrushes.Foreground(k);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class StatusToGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        StatusBrushes.Glyph(value is StatusKind s ? s : StatusKind.Neutral);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var b = value is bool v && v;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && (v == Visibility.Visible) != Invert;
}

/// <summary>Visible when the value is non-null, non-empty and non-zero.</summary>
public sealed class HasValueToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var has = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            int i => i != 0,
            long l => l != 0,
            System.Collections.ICollection c => c.Count > 0,
            _ => true,
        };
        if (Invert) has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => !(value is bool b && b);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => !(value is bool b && b);
}

/// <summary>Binds an enum to a set of RadioButtons: IsChecked="{Binding Mode, Converter={StaticResource EnumEq}, ConverterParameter=Mirror}".</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value?.ToString() == parameter?.ToString();

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true && parameter != null ? Enum.Parse(targetType, parameter.ToString()!) : Binding.DoNothing;
}
