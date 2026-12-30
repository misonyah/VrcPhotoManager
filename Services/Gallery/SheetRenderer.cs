using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>Renders one 2048x2048 preview sheet: black background, each photo scaled into its rect
/// with high-quality filtering, then a 2 px border that repeats the photo's edge pixels so texture
/// filtering in the world never bleeds a neighbouring photo in.</summary>
public static class SheetRenderer
{
    private const int Size = SheetPlanner.SheetSize;

    /// <summary>Returns top-down RGB24 bytes. Drawn on the gallery's drawing thread when
    /// called from another apartment (WPF rendering needs STA).</summary>
    public static byte[] Render(IReadOnlyList<(SheetTile Tile, BitmapSource Pixels)> tiles)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) return WpfThread.Run(() => Render(tiles));

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(visual, EdgeMode.Aliased);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, Size, Size));
            foreach (var (tile, pixels) in tiles)
                dc.DrawImage(pixels, new Rect(tile.Rect.X, tile.Rect.Y, tile.Rect.Width, tile.Rect.Height));
        }
        var target = new RenderTargetBitmap(Size, Size, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);

        var bgra = new byte[Size * Size * 4];
        target.CopyPixels(bgra, Size * 4, 0);
        foreach (var (tile, _) in tiles) ExtendEdges(bgra, tile.Rect);

        var rgb = new byte[Size * Size * 3];
        for (int i = 0, o = 0; i < bgra.Length; i += 4, o += 3)
        {
            rgb[o] = bgra[i + 2];
            rgb[o + 1] = bgra[i + 1];
            rgb[o + 2] = bgra[i];
        }
        return rgb;
    }

    /// <summary>A small frozen copy of a photo at the tile's size, so a sheet of 112 tiles does not
    /// hold 112 full-size photos in memory. High-quality scaling, drawn on the gallery's drawing thread.</summary>
    public static BitmapSource Downscale(BitmapSource source, int width, int height) => WpfThread.Run(() =>
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen()) dc.DrawImage(source, new Rect(0, 0, width, height));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var pixels = new byte[width * height * 4];
        target.CopyPixels(pixels, width * 4, 0);
        var copy = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        copy.Freeze();
        return copy;
    });

    /// <summary>Fills the padding ring around r with the nearest pixel inside r.</summary>
    private static void ExtendEdges(byte[] bgra, Int32Rect r)
    {
        int pad = SheetPlanner.Padding;
        for (int y = r.Y - pad; y < r.Y + r.Height + pad; y++)
        {
            if (y < 0 || y >= Size) continue;
            int sy = Math.Clamp(y, r.Y, r.Y + r.Height - 1);
            for (int x = r.X - pad; x < r.X + r.Width + pad; x++)
            {
                if (x < 0 || x >= Size) continue;
                bool inside = x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height;
                if (inside) continue;
                int sx = Math.Clamp(x, r.X, r.X + r.Width - 1);
                Buffer.BlockCopy(bgra, (sy * Size + sx) * 4, bgra, (y * Size + x) * 4, 4);
            }
        }
    }
}
