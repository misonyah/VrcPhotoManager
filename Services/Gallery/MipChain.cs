namespace VrcPhotoManager.Services.Gallery;

/// <summary>Mip levels for photo packs: each level is a 2x2 box average of the previous one,
/// computed in linear light so bright/dark detail keeps its brightness as it shrinks.</summary>
public static class MipChain
{
    private static readonly float[] ToLinear = Enumerable.Range(0, 256).Select(i =>
    {
        double c = i / 255.0;
        return (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
    }).ToArray();

    private static byte ToSrgb(float linear)
    {
        double c = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
        return (byte)Math.Clamp((int)Math.Round(c * 255), 0, 255);
    }

    /// <summary>Next smaller level of a top-down Bgra32 image: max(1, w/2) x max(1, h/2).</summary>
    public static byte[] Next(byte[] bgra, int w, int h)
    {
        int nw = Math.Max(1, w >> 1), nh = Math.Max(1, h >> 1);
        var dst = new byte[nw * nh * 4];
        Parallel.For(0, nh, y =>
        {
            int y0 = Math.Min(2 * y, h - 1), y1 = Math.Min(2 * y + 1, h - 1);
            for (int x = 0; x < nw; x++)
            {
                int x0 = Math.Min(2 * x, w - 1), x1 = Math.Min(2 * x + 1, w - 1);
                int a = (y0 * w + x0) * 4, b = (y0 * w + x1) * 4, c = (y1 * w + x0) * 4, d = (y1 * w + x1) * 4;
                int o = (y * nw + x) * 4;
                for (int ch = 0; ch < 3; ch++)
                {
                    float sum = ToLinear[bgra[a + ch]] + ToLinear[bgra[b + ch]] + ToLinear[bgra[c + ch]] + ToLinear[bgra[d + ch]];
                    dst[o + ch] = ToSrgb(sum * 0.25f);
                }
                dst[o + 3] = 255;
            }
        });
        return dst;
    }
}
