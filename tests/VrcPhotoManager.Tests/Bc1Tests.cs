using System.Diagnostics;
using VrcPhotoManager.Services.Gallery;
using Xunit;
using Xunit.Abstractions;

namespace VrcPhotoManager.Tests;

public class Bc1Tests(ITestOutputHelper output)
{
    /// <summary>Top-down Bgra32 buffer filled by f(x, y) -> (r, g, b).</summary>
    internal static byte[] Image(int w, int h, Func<int, int, (int R, int G, int B)> f)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = f(x, y);
                int i = (y * w + x) * 4;
                px[i] = (byte)b; px[i + 1] = (byte)g; px[i + 2] = (byte)r; px[i + 3] = 255;
            }
        return px;
    }

    internal static double MeanAbsError(byte[] a, byte[] b)
    {
        long sum = 0, n = 0;
        for (int i = 0; i < a.Length; i += 4)
            for (int c = 0; c < 3; c++) { sum += Math.Abs(a[i + c] - b[i + c]); n++; }
        return (double)sum / n;
    }

    [Fact]
    public void LengthAndMipCount_For2048x1152_MatchSpec()
    {
        Assert.Equal(1572936, Bc1.TextureLength(2048, 1152));
        Assert.Equal(12, Bc1.MipCount(2048, 1152));
    }

    [Fact]
    public void Encode_SolidColour_DecodesExactlyAfter565()
    {
        var src = Image(8, 8, (_, _) => (255, 0, 0));
        var data = Bc1.EncodeTexture(src, 8, 8, out int mips);
        Assert.Equal(4, mips);
        Assert.Equal(src, Bc1.DecodeTexture(data, 8, 8));
    }

    [Fact]
    public void Encode_Orientation_FirstBlockIsBottomOfImage()
    {
        var src = Image(8, 8, (_, y) => y < 4 ? (255, 0, 0) : (0, 0, 255));
        var data = Bc1.EncodeTexture(src, 8, 8, out _);
        // First block's colour0 must be pure blue in RGB565: 0x001F.
        Assert.Equal(0x001F, data[0] | (data[1] << 8));
        Assert.Equal(src, Bc1.DecodeTexture(data, 8, 8));
    }

    [Fact]
    public void Encode_Gradient_MeanErrorAtMost3()
    {
        var rng = new Random(7);
        var src = Image(256, 144, (x, y) => (Math.Clamp(x + rng.Next(-2, 3), 0, 255),
            Math.Clamp(y * 255 / 143 + rng.Next(-2, 3), 0, 255), Math.Clamp(128 + (x - y) / 3, 0, 255)));
        var decoded = Bc1.DecodeTexture(Bc1.EncodeTexture(src, 256, 144, out _), 256, 144);
        double mae = MeanAbsError(src, decoded);
        output.WriteLine($"MAE {mae:F2}");
        Assert.True(mae <= 3, $"MAE {mae}");
    }

    [Theory]
    [InlineData(2047, 1151)]
    [InlineData(3, 5)]
    [InlineData(1, 1)]
    [InlineData(648, 1152)]
    public void Encode_OddSizes_LengthMatchesFormula(int w, int h)
    {
        var data = Bc1.EncodeTexture(Image(w, h, (x, y) => (x % 256, y % 256, 0)), w, h, out int mips);
        Assert.Equal(Bc1.TextureLength(w, h), data.Length);
        Assert.Equal(Bc1.MipCount(w, h), mips);
    }

    [Fact]
    public void Mip_IsAveragedInLinearLight()
    {
        // Black and white checker: the linear-light average is sRGB ~188, not 128.
        var next = MipChain.Next(Image(2, 2, (x, y) => (x + y) % 2 == 0 ? (0, 0, 0) : (255, 255, 255)), 2, 2);
        Assert.InRange(next[2], 186, 190);
    }

    [Fact]
    public void Encode_FullSizePhoto_Timing()
    {
        var rng = new Random(3);
        var src = Image(2048, 1152, (x, y) => ((x * 7 + rng.Next(8)) % 256, (y * 3) % 256, (x ^ y) % 256));
        var sw = Stopwatch.StartNew();
        var data = Bc1.EncodeTexture(src, 2048, 1152, out _);
        output.WriteLine($"2048x1152 encode: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(1572936, data.Length);
    }
}
