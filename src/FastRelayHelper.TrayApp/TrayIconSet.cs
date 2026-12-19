using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using FastRelayHelper.Core.Models;

namespace FastRelayHelper.TrayApp;

public sealed class TrayIconSet : IDisposable
{
    private readonly Dictionary<TrayHealthState, (Icon Icon, IntPtr Handle)> _icons;
    private bool _disposed;

    public TrayIconSet()
    {
        _icons = new Dictionary<TrayHealthState, (Icon, IntPtr)>
        {
            [TrayHealthState.Active] = CreateBadgeIcon(Color.FromArgb(34, 197, 94), Color.FromArgb(21, 128, 61)),
            [TrayHealthState.Warning] = CreateBadgeIcon(Color.FromArgb(250, 204, 21), Color.FromArgb(180, 83, 9)),
            [TrayHealthState.Error] = CreateBadgeIcon(Color.FromArgb(239, 68, 68), Color.FromArgb(153, 27, 27)),
            [TrayHealthState.Paused] = CreateBadgeIcon(Color.FromArgb(156, 163, 175), Color.FromArgb(75, 85, 99))
        };
    }

    public Icon GetIcon(TrayHealthState state)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _icons.TryGetValue(state, out var entry)
            ? entry.Icon
            : _icons[TrayHealthState.Active].Icon;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var (_, (icon, handle)) in _icons)
        {
            icon.Dispose();
            if (handle != IntPtr.Zero)
            {
                _ = DestroyIcon(handle);
            }
        }

        _icons.Clear();
    }

    private static (Icon Icon, IntPtr Handle) CreateBadgeIcon(Color fillColor, Color borderColor)
    {
        using var bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            var circleRect = new RectangleF(2.5f, 2.5f, 27f, 27f);

            using (var fillBrush = new SolidBrush(fillColor))
            {
                g.FillEllipse(fillBrush, circleRect);
            }

            using (var borderPen = new Pen(borderColor, 2.2f))
            {
                g.DrawEllipse(borderPen, circleRect);
            }

            PointF[] glyphPoints =
            [
                new(18.0f, 7.5f),
                new(10.5f, 17.0f),
                new(15.5f, 17.0f),
                new(13.5f, 24.5f),
                new(21.5f, 14.5f),
                new(16.5f, 14.5f)
            ];

            using var glyphBrush = new SolidBrush(Color.White);
            g.FillPolygon(glyphBrush, glyphPoints);
        }

        var hIcon = bitmap.GetHicon();
        var icon = Icon.FromHandle(hIcon);
        return (icon, hIcon);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
