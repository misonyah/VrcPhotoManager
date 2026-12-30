using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

[Collection(WpfCollection.Name)]
public class UploadGeometryTests
{
    [Fact]
    public void Compute_8kLandscape_FitsTo2048x1152()
    {
        var f = UploadGeometry.Compute(7680, 4320, 2048, null, 0, 0);
        Assert.Equal((2048, 1152), (f.DecodeWidth, f.DecodeHeight));
        Assert.Equal(new Int32Rect(0, 0, 2048, 1152), f.Crop);
    }

    [Theory]
    [InlineData(1.0, 1152, 1152)]
    [InlineData(4.0 / 3.0, 1536, 1152)]
    [InlineData(3.0 / 4.0, 864, 1152)]
    [InlineData(9.0 / 16.0, 648, 1152)]
    public void Compute_CropPresets_MatchPublishingSpec(double ratio, int w, int h)
    {
        var f = UploadGeometry.Compute(7680, 4320, 2048, ratio, 0, 0);
        Assert.Equal((w, h), (f.Crop.Width, f.Crop.Height));
        Assert.Equal((2048 - w) / 2, f.Crop.X);
    }

    [Fact]
    public void Compute_1080pSource_UncroppedFitsTo2048x1152()
    {
        var f = UploadGeometry.Compute(1920, 1080, 2048, null, 0, 0);
        Assert.Equal(new Int32Rect(0, 0, 1920, 1080), f.Crop);
    }

    [Fact]
    public void Compute_OffsetPinsCropToEdges()
    {
        Assert.Equal(0, UploadGeometry.Compute(7680, 4320, 2048, 1.0, -1, 0).Crop.X);
        Assert.Equal(2048 - 1152, UploadGeometry.Compute(7680, 4320, 2048, 1.0, 1, 0).Crop.X);
        Assert.Equal(0, UploadGeometry.Compute(1080, 1920, 2048, 1.0, 0, -1).Crop.Y);
    }

    [Fact]
    public void Compute_SmallSource_IsNotUpscaled()
    {
        var f = UploadGeometry.Compute(1000, 800, 2048, null, 0, 0);
        Assert.Equal((1000, 800), (f.DecodeWidth, f.DecodeHeight));
    }

    [Fact]
    public void RatioFor_KnownAndUnknownLabels()
    {
        Assert.Equal(1.0, UploadGeometry.RatioFor("1:1 (Square)"));
        Assert.Null(UploadGeometry.RatioFor(null));
        Assert.Null(UploadGeometry.RatioFor("nonsense"));
    }

    [Theory]
    [InlineData(7680, 4320, null)]
    [InlineData(3001, 1999, null)]
    [InlineData(1999, 3001, null)]
    [InlineData(2049, 2049, null)]
    [InlineData(3001, 1999, 0.75)]
    [InlineData(1999, 3001, 16.0 / 9.0)]
    public void RenderUploadPixels_SizeMatchesCompute(int w, int h, double? ratio)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vpm-geom-{Guid.NewGuid():N}.png");
        try
        {
            WriteSolidPng(path, w, h);
            var bmp = new ThumbnailService().RenderUploadPixels(path, ratio, 0, 0);
            var f = UploadGeometry.Compute(w, h, ThumbnailService.UploadMaxSide, ratio, 0, 0);
            Assert.Equal((f.Crop.Width, f.Crop.Height), (bmp.PixelWidth, bmp.PixelHeight));
            Assert.Equal(PixelFormats.Bgra32, bmp.Format);
        }
        finally { File.Delete(path); }
    }

    internal static void WriteSolidPng(string path, int w, int h)
    {
        var pixels = new byte[w * h * 3];
        for (int i = 0; i < pixels.Length; i += 3) { pixels[i] = 200; pixels[i + 1] = 100; pixels[i + 2] = 50; }
        var src = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Rgb24, null, pixels, w * 3); made.Freeze(); return made; });
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
