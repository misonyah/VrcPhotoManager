using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

/// <summary>Real data (2026-11-06): 21 of 1704 photos have a crop mode in the database while VRCDN
/// serves them uncropped, and 3 render 1 px short of the served size because the decoder rounds
/// differently from the upload that was served. Both used to be left out of their pack.</summary>
public class FitToServedTests
{
    private static BitmapSource Solid(int w, int h)
    {
        var bmp = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, new byte[w * h * 4], w * 4); made.Freeze(); return made; });
        bmp.Freeze();
        return bmp;
    }

    // Stand-in for ThumbnailService.RenderUploadPixels on a 3840x2160 source.
    private static BitmapSource Render16By9(double? ratio) => ratio switch
    {
        null => Solid(2048, 1152),
        4.0 / 3.0 => Solid(1536, 1152),
        _ => Solid(864, 1152),
    };

    [Fact]
    public void UsesTheStoredCropWhenItMatchesTheServedSize()
    {
        var calls = new List<double?>();
        var bmp = GalleryPhotos.FitToServed(r => { calls.Add(r); return Render16By9(r); }, 4.0 / 3.0, 1536, 1152);

        Assert.NotNull(bmp);
        Assert.Equal((1536, 1152), (bmp!.PixelWidth, bmp.PixelHeight));
        Assert.Equal([4.0 / 3.0], calls);
    }

    [Fact]
    public void FallsBackToUncroppedWhenVrcdnServesThePhotoUncropped()
    {
        var bmp = GalleryPhotos.FitToServed(Render16By9, 4.0 / 3.0, 2048, 1152);

        Assert.NotNull(bmp);
        Assert.Equal((2048, 1152), (bmp!.PixelWidth, bmp.PixelHeight));
    }

    [Theory]
    [InlineData(2048, 1151, 2048, 1152)]
    [InlineData(2048, 1322, 2048, 1323)]
    [InlineData(1151, 2048, 1152, 2048)]
    public void ScalesAOnePixelRoundingDifferenceToTheServedSize(int renderW, int renderH, int servedW, int servedH)
    {
        var bmp = GalleryPhotos.FitToServed(_ => Solid(renderW, renderH), null, servedW, servedH);

        Assert.NotNull(bmp);
        Assert.Equal((servedW, servedH), (bmp!.PixelWidth, bmp.PixelHeight));
        Assert.Equal(PixelFormats.Bgra32, bmp.Format);
        Assert.True(bmp.IsFrozen);
    }

    [Fact]
    public void ReturnsNullWhenNoRenderMatchesTheServedFraming()
    {
        // Served 1:1 while the database says 4:3: the crop position is unknown, so a pack copy
        // would show different framing than the photo itself.
        Assert.Null(GalleryPhotos.FitToServed(Render16By9, 4.0 / 3.0, 1152, 1152));
        Assert.Null(GalleryPhotos.FitToServed(_ => Solid(2048, 1150), null, 2048, 1152));
    }
}
