using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class DarkPhotosTests
{
    private static byte[] Flat(byte b, byte g, byte r) => [.. Enumerable.Range(0, 64 * 64).SelectMany(_ => new byte[] { b, g, r, 255 })];

    private static byte[] Brightened(byte[] bgra)
    {
        var photo = WpfThread.Run(() => { var p = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, bgra, 256); p.Freeze(); return p; });
        var made = DarkPhotos.Brighten(photo);
        var pixels = new byte[64 * 64 * 4];
        WpfThread.Run(() => { made.CopyPixels(pixels, 256, 0); return true; });
        return pixels;
    }

    [Fact]
    public void OnlyDarkPhotosChange()
    {
        Assert.Equal(1, DarkPhotos.Gain(Flat(120, 120, 120)));
        Assert.Equal(4, DarkPhotos.Gain(Flat(20, 20, 20)));
        Assert.InRange(DarkPhotos.Gain(Flat(62, 62, 62)), 1.5f, 3f);
        Assert.Equal(1, DarkPhotos.Gain(Flat(80, 80, 80)));
        Assert.Equal(Flat(120, 120, 120), Brightened(Flat(120, 120, 120)));
    }

    [Fact]
    public void ColoursStay_AndLightSpotsKeepTheirDetail()
    {
        byte[] dark = Flat(40, 20, 20);
        (dark[0], dark[1], dark[2]) = (130, 130, 130);
        (dark[4], dark[5], dark[6]) = (170, 170, 170);
        byte[] made = Brightened(dark);
        Assert.True(made[40] > 70 && made[40] > made[41] && made[41] == made[42]);
        Assert.True(made[0] < made[4] && made[4] < 255);
    }
}
