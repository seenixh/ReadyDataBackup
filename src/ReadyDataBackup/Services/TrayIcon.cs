using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using ReadyDataBackup.Core.Models;
using ReadyDataBackup.Core.Util;
using ReadyDataBackup.Infrastructure;
using ReadyDataBackup.ViewModels;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ReadyDataBackup.Services;

/// <summary>
/// Notification-area icon: shows overall status as a coloured dot, raises desktop notifications for new
/// events written by background runs (which execute as SYSTEM and can't show UI themselves).
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly AppServices _s;
    private readonly Forms.NotifyIcon _icon;
    private readonly Drawing.Icon _baseIcon;
    private readonly DispatcherTimer _timer;
    private IntPtr _overlayHandle;
    private long _eventsPos;
    private StatusKind _lastKind = (StatusKind)(-1);

    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action? RunAllRequested;

    public TrayIcon(AppServices s, MainViewModel vm)
    {
        _s = s;
        var size = Forms.SystemInformation.SmallIconSize;
        using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))!.Stream)
            _baseIcon = new Drawing.Icon(stream, size.Width * 2, size.Height * 2);

        var menu = new Forms.ContextMenuStrip();
        var open = menu.Items.Add("Open Ready Data Backup", null, (_, _) => OpenRequested?.Invoke());
        open.Font = new Drawing.Font(open.Font, Drawing.FontStyle.Bold);
        menu.Items.Add("Back up all now", null, (_, _) => RunAllRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());

        _icon = new Forms.NotifyIcon
        {
            Icon = _baseIcon,
            Text = "Ready Data Backup",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke(); };
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();

        _eventsPos = s.History.EventsFileLength();
        vm.StatusChanged += UpdateStatus;
        vm.Updates.Found += release =>
        {
            if (_s.Config.Notifications.DesktopEnabled)
                _icon.ShowBalloonTip(10_000, "Update available",
                    $"Ready Data Backup {release.VersionText} is available. Open Settings › Updates to install it.", Forms.ToolTipIcon.Info);
        };
        UpdateStatus(vm.StatusKind, vm.StatusText);

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (_, _) => PollEvents();
        _timer.Start();
    }

    private void PollEvents()
    {
        try
        {
            var fresh = new List<AppEvent>();
            _eventsPos = _s.History.ReadEventsSince(_eventsPos, fresh);
            var n = _s.Config.Notifications;
            if (!n.DesktopEnabled) return;
            var show = fresh.Where(e => e.Level >= n.DesktopMinLevel).ToList();
            if (show.Count == 0) return;
            var top = show.OrderByDescending(e => e.Level).First();
            var icon = top.Level switch
            {
                NotifyLevel.Error => Forms.ToolTipIcon.Error,
                NotifyLevel.Warning => Forms.ToolTipIcon.Warning,
                _ => Forms.ToolTipIcon.Info,
            };
            var text = show.Count == 1 ? top.Message : $"{top.Message}\n(+{show.Count - 1} more)";
            _icon.ShowBalloonTip(10_000, Trim(top.Title, 63), Trim(text, 255), icon);
        }
        catch (Exception ex)
        {
            EngineLog.Warn("Tray event poll failed: " + ex.Message);
        }
    }

    private void UpdateStatus(StatusKind kind, string text)
    {
        _icon.Text = Trim("Ready Data Backup — " + text, 127);
        if (kind == _lastKind) return;
        _lastKind = kind;

        Drawing.Color? dot = kind switch
        {
            StatusKind.Error => Drawing.Color.FromArgb(0xD1, 0x34, 0x38),
            StatusKind.Warning => Drawing.Color.FromArgb(0xF7, 0xA3, 0x00),
            StatusKind.Running => Drawing.Color.FromArgb(0x00, 0x78, 0xD4),
            _ => null,
        };
        var previous = _overlayHandle;
        if (dot == null)
        {
            _icon.Icon = _baseIcon;
            _overlayHandle = IntPtr.Zero;
        }
        else
        {
            var w = _baseIcon.Width;
            using var bmp = new Drawing.Bitmap(w, w);
            using (var g = Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawIcon(_baseIcon, new Drawing.Rectangle(0, 0, w, w));
                var d = w * 0.5f;
                var r = new Drawing.RectangleF(w - d - 0.5f, w - d - 0.5f, d, d);
                using var ring = new Drawing.SolidBrush(Drawing.Color.White);
                g.FillEllipse(ring, Drawing.RectangleF.Inflate(r, w * 0.04f, w * 0.04f));
                using var fill = new Drawing.SolidBrush(dot.Value);
                g.FillEllipse(fill, r);
            }
            _overlayHandle = bmp.GetHicon();
            _icon.Icon = Drawing.Icon.FromHandle(_overlayHandle);
        }
        if (previous != IntPtr.Zero) DestroyIcon(previous);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        if (_overlayHandle != IntPtr.Zero) DestroyIcon(_overlayHandle);
        _baseIcon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
