using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ReadyDataBackup.Companion;

/// <summary>The icon next to the clock: a coloured dot shows problems, the menu offers the common actions.</summary>
public sealed class Tray : IDisposable
{
    private readonly Shell _shell;
    private readonly Forms.NotifyIcon _icon;
    private readonly Drawing.Icon _baseIcon;
    private Drawing.Icon? _current;
    private string _shownHealth = "";
    private readonly Forms.ToolStripMenuItem _runAll;

    public Tray(Shell shell)
    {
        _shell = shell;
        using (var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream)
            _baseIcon = new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);

        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("Open Ready Data Backup Companion", null, (_, _) => _shell.ShowMain()) { Font = new Drawing.Font(menu.Font, Drawing.FontStyle.Bold) };
        _runAll = new Forms.ToolStripMenuItem("Back up everything now", null, async (_, _) => { await _shell.Model.RunNowAsync(null); ShowResult(); });
        menu.Items.Add(open);
        menu.Items.Add(_runAll);
        menu.Items.Add(new Forms.ToolStripMenuItem("Add a folder…", null, (_, _) => _shell.PickFolders(null)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit", null, (_, _) => _shell.Exit()));
        menu.Opening += (_, _) => _runAll.Enabled = _shell.Model.HasItems && _shell.Model.Connected && _shell.Model.NotBusy;

        _icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _shell.ShowMain(); };
        _icon.BalloonTipClicked += (_, _) => _shell.ShowMain();
        _shell.Model.StatusChanged += Update;
        _shell.Model.UpdateFound += release =>
            Balloon("Update available", $"Ready Data Backup Companion {release.VersionText} is available. Open the companion to install it.");
        Update();
    }

    private void ShowResult()
    {
        if (_shell.Model.Message is { Length: > 0 } m) Balloon(_shell.Model.MessageIsError ? "Could not start" : "Backing up", m, _shell.Model.MessageIsError);
    }

    private void Update()
    {
        _icon.Text = _shell.Model.TrayText;
        var health = _shell.Model.OverallHealth;
        if (health == _shownHealth && _current != null) return;
        _shownHealth = health;
        var old = _current;
        _current = Compose(health);
        _icon.Icon = _current;
        old?.Dispose();
    }

    public void Balloon(string title, string text, bool error = false)
    {
        if (text.Length > 250) text = text[..247] + "…";
        _icon.ShowBalloonTip(8000, title, text, error ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    /// <summary>The app icon with a status dot in the corner (none when all is well).</summary>
    private Drawing.Icon Compose(string health)
    {
        Drawing.Color? dot = health switch
        {
            "Error" => Drawing.Color.FromArgb(0xC4, 0x2B, 0x1C),
            "Warning" => Drawing.Color.FromArgb(0xF0, 0xA3, 0x0A),
            "Running" => Drawing.Color.FromArgb(0x00, 0x78, 0xD4),
            _ => null,
        };
        var size = _baseIcon.Size;
        using var bmp = new Drawing.Bitmap(size.Width, size.Height, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.DrawIcon(_baseIcon, new Drawing.Rectangle(0, 0, size.Width, size.Height));
            if (dot is { } c)
            {
                var d = (int)Math.Round(size.Width * 0.56);
                var r = new Drawing.Rectangle(size.Width - d, size.Height - d, d - 1, d - 1);
                using var fill = new Drawing.SolidBrush(c);
                using var ring = new Drawing.Pen(Drawing.Color.White, Math.Max(1f, size.Width / 16f));
                g.FillEllipse(fill, r);
                g.DrawEllipse(ring, r);
            }
        }
        var handle = bmp.GetHicon();
        try { return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        _shell.Model.StatusChanged -= Update;
        _icon.Visible = false;
        _icon.Dispose();
        _current?.Dispose();
        _baseIcon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
