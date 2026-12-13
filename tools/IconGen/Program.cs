using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IconGen;

internal static class Program
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

    private static void Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--extract")
        {
            RunSta(() => Extract(args[1], args[2]));
            return;
        }

        string output = args.Length > 0 ? args[0] : "app.ico";
        RunSta(() => Generate(output));
    }

    private static void RunSta(Action action)
    {
        var thread = new Thread(() => action());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static void Generate(string output)
    {
        var entries = new List<(int Size, byte[] Data)>();
        BitmapSource? preview = null;

        foreach (int size in Sizes)
        {
            BitmapSource source = Render(size);
            if (size == 256)
                preview = source;

            entries.Add((size, size <= 64 ? ToDib(source, size) : ToPng(source)));
        }

        using (var stream = File.Create(output))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)entries.Count);

            int offset = 6 + 16 * entries.Count;

            foreach (var entry in entries)
            {
                byte dimension = (byte)(entry.Size >= 256 ? 0 : entry.Size);
                writer.Write(dimension);
                writer.Write(dimension);
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write((uint)entry.Data.Length);
                writer.Write((uint)offset);
                offset += entry.Data.Length;
            }

            foreach (var entry in entries)
                writer.Write(entry.Data);
        }

        Console.WriteLine($"icon written: {output} ({entries.Count} sizes)");

        if (preview != null)
        {
            string previewPath = Path.ChangeExtension(output, ".png");
            using var file = File.Create(previewPath);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(preview));
            encoder.Save(file);
            Console.WriteLine($"preview written: {previewPath}");
        }
    }

    private static void Extract(string exe, string png)
    {
        int count = ExtractIconEx(exe, 0, out IntPtr large, out IntPtr small, 1);

        if (count <= 0)
        {
            Console.WriteLine("no icon found in " + exe);
            return;
        }

        IntPtr handle = large != IntPtr.Zero ? large : small;
        if (handle == IntPtr.Zero)
        {
            Console.WriteLine("icon handle is null");
            return;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));

            using var file = File.Create(png);
            encoder.Save(file);

            Console.WriteLine($"extracted {source.PixelWidth}x{source.PixelHeight} -> {png}");
        }
        finally
        {
            DestroyIcon(handle);
            if (small != IntPtr.Zero && small != handle)
                DestroyIcon(small);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, int count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static BitmapSource Render(int size)
    {
        double s = size / 256.0;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromRgb(37, 99, 235)), null,
                new Rect(0, 0, size, size), 56 * s, 56 * s);

            var white = new SolidColorBrush(Colors.White);
            dc.DrawRoundedRectangle(white, null, new Rect(40 * s, 52 * s, 72 * s, 152 * s), 14 * s, 14 * s);
            dc.DrawRoundedRectangle(white, null, new Rect(144 * s, 52 * s, 72 * s, 152 * s), 14 * s, 14 * s);

            if (size >= 48)
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(191, 219, 254)), null,
                    new Rect(108 * s, 120 * s, 40 * s, 16 * s));
            }
        }

        var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);

        var converted = new FormatConvertedBitmap(target, PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }

    private static byte[] ToDib(BitmapSource source, int size)
    {
        int stride = size * 4;
        var pixels = new byte[stride * size];
        source.CopyPixels(pixels, stride, 0);

        int maskStride = (size + 31) / 32 * 4;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        writer.Write((uint)40);
        writer.Write(size);
        writer.Write(size * 2);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write((uint)0);
        writer.Write((uint)(stride * size + maskStride * size));
        writer.Write(0);
        writer.Write(0);
        writer.Write((uint)0);
        writer.Write((uint)0);

        for (int y = size - 1; y >= 0; y--)
            writer.Write(pixels, y * stride, stride);

        writer.Write(new byte[maskStride * size]);
        writer.Flush();

        return stream.ToArray();
    }

    private static byte[] ToPng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));

        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
