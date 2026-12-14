using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ReadyDataBackup.Core.Updates;

namespace ReadyDataBackup.Updates;

/// <summary>The Updates card (see UpdatesCard.xaml); its DataContext is an <see cref="UpdatesModel"/>.</summary>
public partial class UpdatesCard : UserControl
{
    private UpdatesModel? _model;

    public UpdatesCard()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach();
        Loaded += (_, _) =>
        {
            Attach();
            if (_model?.TakePendingRender() is { } file) OnRenderRequested(file);
        };
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        var model = DataContext as UpdatesModel;
        if (ReferenceEquals(model, _model)) return;
        Detach();
        _model = model;
        if (_model != null) _model.RenderRequested += OnRenderRequested;
    }

    private void Detach()
    {
        if (_model != null) _model.RenderRequested -= OnRenderRequested;
        _model = null;
    }

    private UpdatesModel? Model => DataContext as UpdatesModel;

    private void Check_Click(object sender, RoutedEventArgs e) => _ = Model?.CheckAsync(manual: true);
    private void Install_Click(object sender, RoutedEventArgs e) => _ = Model?.InstallOrCancelAsync();
    private void Skip_Click(object sender, RoutedEventArgs e) => Model?.ToggleSkip();
    private void ReleasePage_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(Model?.ReleasePageUrl ?? ProjectLinks.ReleasesUrl);
    private void Repository_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(ProjectLinks.RepositoryUrl);
    private void Releases_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(ProjectLinks.ReleasesUrl);
    private void Issues_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(ProjectLinks.IssuesUrl);

    /// <summary>A test copy's picture of the card, once it's laid out.</summary>
    private void OnRenderRequested(string file)
    {
        if (!IsLoaded) return; // taken when it's loaded
        _model?.TakePendingRender();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => RenderTo(file));
        });
    }

    private void RenderTo(string file)
    {
        UpdateLayout();
        double width = ActualWidth > 0 ? ActualWidth : 640, height = ActualHeight > 0 ? ActualHeight : 900;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var background = TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;
            dc.DrawRectangle(background, null, new Rect(0, 0, width + 24, height + 24));
            dc.DrawRectangle(new VisualBrush(this), null, new Rect(12, 12, width, height));
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width + 24), (int)Math.Ceiling(height + 24), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
