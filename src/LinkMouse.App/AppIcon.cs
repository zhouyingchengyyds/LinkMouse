using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LinkMouse.App;

/// <summary>运行时画的托盘/窗口图标，和 exe 里嵌的 app.ico 同一套设计。</summary>
internal static class AppIcon
{
    private static Icon? _cached;

    public static Icon Create()
    {
        if (_cached != null)
            return _cached;

        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using (var badge = Rounded(new Rectangle(0, 0, 32, 32), 7))
            using (var badgeBrush = new SolidBrush(Color.FromArgb(37, 99, 235)))
            {
                g.FillPath(badgeBrush, badge);
            }

            using var white = new SolidBrush(Color.White);
            using (var left = Rounded(new Rectangle(5, 7, 9, 18), 2))
            using (var right = Rounded(new Rectangle(18, 7, 9, 18), 2))
            {
                g.FillPath(white, left);
                g.FillPath(white, right);
            }

            using var link = new SolidBrush(Color.FromArgb(191, 219, 254));
            g.FillRectangle(link, 13.5f, 15f, 5f, 2f);
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            _cached = (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }

        return _cached;
    }

    private static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
