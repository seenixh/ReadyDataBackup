using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ReadyDataBackup.Core.Models;

namespace ReadyDataBackup.Infrastructure;

#pragma warning disable WPF0001 // ThemeMode is marked experimental

/// <summary>
/// Desktop colour themes. Light, Dark and "Match Windows" are WPF's Fluent themes as they are. The three grey themes
/// start from Fluent Light or Dark and replace the background, card, border and text brushes (the same palette as
/// the web dashboard's grey themes). Everything in the app uses DynamicResource for these, so a switch is instant.
/// </summary>
public static class ThemeManager
{
    private const string WindowBackgroundKey = "RdbWindowBackgroundBrush";
    private static ResourceDictionary? _overrides;
    private static bool _hooked;

    public static AppTheme Current { get; private set; } = AppTheme.System;

    /// <summary>Raised after a switch, so code-computed colours (status pills) can be refreshed.</summary>
    public static event Action? Changed;

    private sealed record Palette(
        bool Dark, Color Window, Color Layer, Color Card, Color CardAlt, Color Stroke, Color Text, Color Muted, Color Faint,
        Color? Control = null, Color? ControlHover = null, Color? ControlPressed = null, Color? Input = null);

    private static Color C(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Palette? PaletteFor(AppTheme theme) => theme switch
    {
        AppTheme.Grey => new(false,
            Window: C(0xE3E5E8), Layer: C(0xE9EBED), Card: C(0xF3F4F6), CardAlt: C(0xECEEF0), Stroke: C(0xC8CDD3),
            Text: C(0x1B1F24), Muted: C(0x4F5862), Faint: C(0x6F7882)),
        AppTheme.MediumGrey => new(false,
            Window: C(0xA9AEB5), Layer: C(0xB4B9BF), Card: C(0xC4C8CD), CardAlt: C(0xBCC0C6), Stroke: C(0x969BA3),
            Text: C(0x0F1215), Muted: C(0x2F353B), Faint: C(0x464C53),
            Control: C(0xD3D6DA), ControlHover: C(0xDCDEE2), ControlPressed: C(0xC9CCD1), Input: C(0xEDEEF0)),
        AppTheme.DarkGrey => new(true,
            Window: C(0x34373C), Layer: C(0x3B3E44), Card: C(0x44474D), CardAlt: C(0x404349), Stroke: C(0x575C64),
            Text: C(0xEEF0F3), Muted: C(0xB9BFC6), Faint: C(0x959CA4),
            Control: C(0x4C5057), ControlHover: C(0x555960), ControlPressed: C(0x464A50), Input: C(0x2F3236)),
        _ => null,
    };

    public static void Apply(AppTheme theme)
    {
        var app = Application.Current;
        if (app == null) return;
        var palette = PaletteFor(theme);

        app.ThemeMode = theme switch
        {
            AppTheme.Light => ThemeMode.Light,
            AppTheme.Dark => ThemeMode.Dark,
            AppTheme.System => ThemeMode.System,
            _ => palette!.Dark ? ThemeMode.Dark : ThemeMode.Light,
        };

        // Fluent puts its dictionary first; ours goes last so it wins.
        if (_overrides != null) app.Resources.MergedDictionaries.Remove(_overrides);
        _overrides = palette == null ? null : Build(palette);
        if (_overrides != null) app.Resources.MergedDictionaries.Add(_overrides);
        Current = theme;

        if (!_hooked)
        {
            // Windows opened later (preview, hold review) get the background too.
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => ApplyToWindow((Window)s)));
            _hooked = true;
        }
        foreach (Window w in app.Windows) ApplyToWindow(w);
        Changed?.Invoke();
    }

    private static void ApplyToWindow(Window w)
    {
        // A solid background replaces the Fluent (Mica) backdrop only for the grey themes.
        if (_overrides != null) w.SetResourceReference(Control.BackgroundProperty, WindowBackgroundKey);
        else if (w.ReadLocalValue(Control.BackgroundProperty) != DependencyProperty.UnsetValue) w.ClearValue(Control.BackgroundProperty);
    }

    private static ResourceDictionary Build(Palette p)
    {
        var d = new ResourceDictionary();
        void Brush(Color c, params string[] keys)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            foreach (var k in keys) d[k] = b;
        }

        Brush(p.Window, WindowBackgroundKey, "ApplicationBackgroundBrush", "SolidBackgroundFillColorBaseBrush");
        Brush(p.Layer, "LayerFillColorDefaultBrush", "LayerFillColorAltBrush", "SolidBackgroundFillColorSecondaryBrush");
        Brush(p.Card, "CardBackgroundFillColorDefaultBrush", "SolidBackgroundFillColorTertiaryBrush");
        Brush(p.CardAlt, "CardBackgroundFillColorSecondaryBrush");
        Brush(p.Stroke, "CardStrokeColorDefaultBrush", "DividerStrokeColorDefaultBrush", "SurfaceStrokeColorDefaultBrush");
        Brush(p.Text, "TextFillColorPrimaryBrush");
        Brush(p.Muted, "TextFillColorSecondaryBrush");
        Brush(p.Faint, "TextFillColorTertiaryBrush");
        if (p.Control is { } control) Brush(control, "ControlFillColorDefaultBrush");
        if (p.ControlHover is { } hover) Brush(hover, "ControlFillColorSecondaryBrush");
        if (p.ControlPressed is { } pressed) Brush(pressed, "ControlFillColorTertiaryBrush");
        if (p.Input is { } input) Brush(input, "ControlFillColorInputActiveBrush");
        return d;
    }
}
