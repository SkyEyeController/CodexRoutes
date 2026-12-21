using System;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Build-time only. The executable carries its own native Windows icon group.
internal static class BuildIcon
{
    [STAThread]
    private static void Main()
    {
        DrawingImage art;
        using (var stream = File.OpenRead(@"assets\RouteIcon.xaml"))
            art = (DrawingImage)XamlReader.Load(stream);
        art.Freeze();
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        byte[][] frames = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++)
        {
            int size = sizes[i];
            var pixels = Render(art, size);
            frames[i] = size <= 64 ? Dib(pixels, size) : Png(pixels, size);
        }
        using (var output = new BinaryWriter(File.Create(@"assets\CodexRoutes.ico")))
        {
            output.Write((ushort)0);
            output.Write((ushort)1);
            output.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                output.Write((byte)(sizes[i] % 256));
                output.Write((byte)(sizes[i] % 256));
                output.Write((ushort)0);
                output.Write((ushort)1);
                output.Write((ushort)32);
                output.Write(frames[i].Length);
                output.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var frame in frames) output.Write(frame);
        }
    }

    private static byte[] Render(DrawingImage art, int size)
    {
        int scale = size < 64 ? 12 : 4;
        int side = size * scale;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawImage(art, new Rect(0, 0, side, side));
        var bitmap = new RenderTargetBitmap(side, side, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        byte[] raw = new byte[side * side * 4];
        bitmap.CopyPixels(raw, side * 4, 0);
        // Average premultiplied pixels before converting back to straight BGRA.
        byte[] pixels = new byte[size * size * 4];
        int[] sums = new int[4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            Array.Clear(sums, 0, 4);
            for (int dy = 0; dy < scale; dy++)
            for (int dx = 0; dx < scale; dx++)
            {
                int p = ((y * scale + dy) * side + x * scale + dx) * 4;
                for (int c = 0; c < 4; c++) sums[c] += raw[p+c];
            }
            if (sums[3] == 0) continue;
            int j = (y * size + x) * 4;
            for (int c = 0; c < 3; c++)
                pixels[j+c] = (byte)Math.Min(255, (sums[c]*255 + sums[3]/2) / sums[3]);
            pixels[j+3] = (byte)Math.Round(sums[3] / (double)(scale*scale));
        }
        return pixels;
    }

    private static byte[] Png(byte[] pixels, int size)
    {
        var image = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var memory = new MemoryStream()) { encoder.Save(memory); return memory.ToArray(); }
    }

    private static byte[] Dib(byte[] pixels, int size)
    {
        int stride = ((size + 31) / 32) * 4;
        using (var memory = new MemoryStream())
        using (var output = new BinaryWriter(memory))
        {
            output.Write(40);
            output.Write(size);
            output.Write(size * 2);
            output.Write((ushort)1);
            output.Write((ushort)32);
            output.Write(0);
            output.Write(pixels.Length);
            for (int i = 0; i < 4; i++) output.Write(0);
            for (int y = size - 1; y >= 0; y--)
                output.Write(pixels, y * size * 4, size * 4);
            for (int y = size - 1; y >= 0; y--)
            {
                var row = new byte[stride];
                for (int x = 0; x < size; x++)
                    if (pixels[(y * size + x) * 4 + 3] == 0) row[x/8] |= (byte)(128 >> (x%8));
                output.Write(row);
            }
            return memory.ToArray();
        }
    }
}
