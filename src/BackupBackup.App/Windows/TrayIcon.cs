using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Application = System.Windows.Application;
using Forms = System.Windows.Forms;

namespace BackupBackup.App.Windows;

/// <summary>
/// The icon by the clock. It's how the app is reached while its window is closed, and a small mark on it
/// answers "is my backup all right?" at a glance: a green tick, a blue dot while busy, or yellow when it needs attention.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Icon _plain;
    private readonly Dictionary<TrayLook, Icon> _marked = [];

    public TrayIcon(Action open, Action quit)
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))!.Stream;
        _plain = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Backup Backup", null, (_, _) => open());
        menu.Items.Add("Close completely", null, (_, _) => quit());
        _icon = new Forms.NotifyIcon { Icon = _plain, Text = "Backup Backup", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                open();
            }
        };
        _icon.BalloonTipClicked += (_, _) => open();
    }

    public void Show(TrayStatus status)
    {
        if (!_marked.TryGetValue(status.Look, out var icon))
        {
            _marked[status.Look] = icon = Mark(status.Look);
        }

        _icon.Icon = icon;
        _icon.Text = status.Text.Length > 127 ? status.Text[..127] : status.Text;
    }

    public void Notify(string title, string text) => _icon.ShowBalloonTip(15_000, title, text, Forms.ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var icon in _marked.Values)
        {
            DestroyIcon(icon.Handle);
            icon.Dispose();
        }

        _plain.Dispose();
    }

    /// <summary>Draws the app's icon with a round mark in the bottom corner.</summary>
    private Icon Mark(TrayLook look)
    {
        var size = _plain.Width;
        using var picture = _plain.ToBitmap();
        using var canvas = Graphics.FromImage(picture);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        var mark = size * 0.56f;
        var area = new RectangleF(size - mark, size - mark, mark - 0.5f, mark - 0.5f);
        var (fill, edge) = look switch
        {
            TrayLook.AllGood => (Color.FromArgb(26, 116, 68), Color.White),
            TrayLook.Busy => (Color.FromArgb(0, 113, 144), Color.White),
            _ => (Color.FromArgb(255, 221, 0), Color.FromArgb(6, 50, 63)),
        };
        using (var brush = new SolidBrush(fill))
        using (var outline = new Pen(edge, Math.Max(1, size / 16f)))
        {
            canvas.FillEllipse(brush, area);
            canvas.DrawEllipse(outline, area);
        }

        using var ink = new Pen(look == TrayLook.NeedsYou ? Color.FromArgb(6, 50, 63) : Color.White, Math.Max(1.5f, size / 11f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var (x, y, m) = (area.X, area.Y, area.Width);
        if (look == TrayLook.AllGood)
        {
            canvas.DrawLines(ink, [new PointF(x + m * 0.27f, y + m * 0.52f), new PointF(x + m * 0.44f, y + m * 0.69f), new PointF(x + m * 0.74f, y + m * 0.35f)]);
        }
        else if (look == TrayLook.NeedsYou)
        {
            canvas.DrawLine(ink, x + m / 2, y + m * 0.26f, x + m / 2, y + m * 0.56f);
            canvas.DrawLine(ink, x + m / 2, y + m * 0.74f, x + m / 2, y + m * 0.75f);
        }

        return Icon.FromHandle(picture.GetHicon());
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
