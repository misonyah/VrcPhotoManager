using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>Brightens very dark photos for the gallery, never the file itself. It multiplies light, as a longer exposure would,
/// so colours stay as they were; bright spots are rounded off instead of clipped.</summary>
public static class DarkPhotos
{
    /// <summary>In the names of the gallery files: raise it when the result changes, so they are made again.</summary>
    public const int Version = 1;

    private const float MaxGain = 4;
    /// <summary>Brightness (0-255) that all but the brightest 3% stay under: at Full the photo gets the whole gain, from None on nothing.</summary>
    private const float Full = 50, None = 75, Target = 150;
    private const float Shoulder = 0.6f;

    private static readonly float[] ToLight = [.. Enumerable.Range(0, 256).Select(i => Light(i / 255f))];
    private static readonly byte[] FromLight = [.. Enumerable.Range(0, 16385).Select(i => (byte)(Srgb(i / 16384f) * 255 + 0.5f))];

    private static float Light(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    private static float Srgb(float v) => v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
    private static float Luminance(byte b, byte g, byte r) => 0.0722f * ToLight[b] + 0.7152f * ToLight[g] + 0.2126f * ToLight[r];

    /// <summary>How many times brighter the photo should be; 1 for a photo that is fine as it is.</summary>
    public static float Gain(byte[] bgra)
    {
        int pixels = bgra.Length / 4;
        if (pixels == 0) return 1;
        int step = Math.Max(1, pixels / 60_000);
        var histogram = new int[256];
        int count = 0;
        for (int i = 0; i < pixels; i += step, count++)
            histogram[FromLight[(int)(Luminance(bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2]) * 16384)]]++;
        int bright = 255;
        for (int above = histogram[255]; bright > 0 && above <= count * 0.03; above += histogram[bright]) bright--;
        float strength = Math.Clamp((None - bright) / (None - Full), 0, 1);
        float gain = MathF.Pow(Math.Clamp(Light(Target / 255) / Math.Max(ToLight[bright], 1e-5f), 1, MaxGain), strength);
        return gain < 1.3f ? 1 : gain;
    }

    public static float Gain(BitmapSource photo) => Gain(Pixels(photo));

    /// <summary>The photo itself when it isn't dark.</summary>
    public static BitmapSource Brighten(BitmapSource photo)
    {
        byte[] bgra = Pixels(photo);
        float gain = Gain(bgra);
        if (gain == 1) return photo;
        Parallel.For(0, photo.PixelHeight, y =>
        {
            for (int i = y * photo.PixelWidth * 4, end = i + photo.PixelWidth * 4; i < end; i += 4)
            {
                float light = Luminance(bgra[i], bgra[i + 1], bgra[i + 2]) * gain;
                float scale = light <= Shoulder ? gain : gain * (Shoulder + (1 - Shoulder) * (1 - MathF.Exp(-(light - Shoulder) / (1 - Shoulder)))) / light;
                for (int c = i; c < i + 3; c++) bgra[c] = FromLight[(int)(Math.Min(1, ToLight[bgra[c]] * scale) * 16384)];
            }
        });
        return WpfThread.Run(() =>
        {
            var made = BitmapSource.Create(photo.PixelWidth, photo.PixelHeight, 96, 96, PixelFormats.Bgra32, null, bgra, photo.PixelWidth * 4);
            made.Freeze();
            return made;
        });
    }

    private static byte[] Pixels(BitmapSource photo) => WpfThread.Run(() =>
    {
        BitmapSource bgra = photo.Format == PixelFormats.Bgra32 ? photo : new FormatConvertedBitmap(photo, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[photo.PixelWidth * photo.PixelHeight * 4];
        bgra.CopyPixels(pixels, photo.PixelWidth * 4, 0);
        return pixels;
    });
}
