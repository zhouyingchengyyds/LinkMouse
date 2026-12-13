using System.Drawing;
using System.Drawing.Imaging;

namespace LinkMouse.App;

/// <summary>开发期用来渲染主界面截图，方便检查排版。</summary>
internal static class UiShot
{
    public static int Run(string path)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var form = new MainForm(preview: true);

        if (path.Contains("host", StringComparison.OrdinalIgnoreCase))
            form.PreviewHostMode();
        else if (path.Contains("client", StringComparison.OrdinalIgnoreCase))
            form.PreviewClientMode();

        form.Show();
        Application.DoEvents();
        Thread.Sleep(500);
        Application.DoEvents();

        using (var bitmap = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(bitmap, new Rectangle(0, 0, form.Width, form.Height));
            bitmap.Save(path, ImageFormat.Png);
        }

        form.RequestExit();
        return 0;
    }
}
