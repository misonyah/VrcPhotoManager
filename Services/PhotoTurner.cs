using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VrcPhotoManager.Services;

/// <summary>Turns a PNG upside down without losing anything: the same pixels, VRChat's own data and the file's dates.</summary>
public static class PhotoTurner
{
    /// <summary>Writes the turned photo beside the original, checks it, and only then swaps them.</summary>
    /// <param name="putAway">Takes the original away (to the Recycle Bin). The photo stays as it was when the file is still there afterwards.</param>
    public static void Turn(string path, Action<string> putAway)
    {
        if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException("Only PNG photos can be turned.");
        var info = new FileInfo(path);
        DateTime written = info.LastWriteTimeUtc, created = info.CreationTimeUtc;
        byte[] original = File.ReadAllBytes(path);
        string turned = path + ".turned";
        try
        {
            var (pixels, w, h, format, stride) = Decode(original);
            byte[] want = Reverse(pixels, w, h, stride, format.BitsPerPixel / 8);
            byte[] png = Encode(want, w, h, format, stride, original);
            var check = Decode(png);
            if (check.W != w || check.H != h || check.Format != format || !check.Pixels.AsSpan().SequenceEqual(want))
                throw new InvalidDataException("The turned photo did not come out the same, so the original was kept.");

            File.WriteAllBytes(turned, png);
            putAway(path);
            if (File.Exists(path)) throw new IOException("The original could not be moved to the Recycle Bin, so nothing was changed.");
            File.Move(turned, path);
        }
        finally { if (File.Exists(turned) && File.Exists(path)) File.Delete(turned); }
        File.SetCreationTimeUtc(path, created);
        File.SetLastWriteTimeUtc(path, written);
    }

    private static (byte[] Pixels, int W, int H, PixelFormat Format, int Stride) Decode(byte[] png)
    {
        using var stream = new MemoryStream(png);
        BitmapSource frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        if (frame.Format.BitsPerPixel < 8 || frame.Format.BitsPerPixel % 8 != 0 || frame.Palette is not null)
            frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = frame.PixelWidth * (frame.Format.BitsPerPixel / 8);
        var pixels = new byte[stride * frame.PixelHeight];
        frame.CopyPixels(pixels, stride, 0);
        return (pixels, frame.PixelWidth, frame.PixelHeight, frame.Format, stride);
    }

    private static byte[] Reverse(byte[] pixels, int w, int h, int stride, int bytes)
    {
        var result = new byte[pixels.Length];
        Parallel.For(0, h, y =>
        {
            int from = y * stride, to = (h - 1 - y) * stride + (w - 1) * bytes;
            for (int x = 0; x < w; x++, from += bytes, to -= bytes) Buffer.BlockCopy(pixels, from, result, to, bytes);
        });
        return result;
    }

    private static byte[] Encode(byte[] pixels, int w, int h, PixelFormat format, int stride, byte[] original)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, format, null, pixels, stride)));
        using var raw = new MemoryStream();
        encoder.Save(raw);

        // Everything but the picture itself comes from the original: VRChat's and VRCX's texts, colour information.
        byte[] made = raw.ToArray();
        using var result = new MemoryStream();
        result.Write(made, 0, 8);
        bool IsPicture(string t) => t is "IHDR" or "PLTE" or "tRNS" or "IDAT" or "IEND";
        void Copy(byte[] from, Func<string, bool> take) { foreach (var (type, start, length) in Chunks(from)) if (take(type)) result.Write(from, start, length); }
        var seenPicture = false;
        var before = new HashSet<int>();
        foreach (var (type, start, _) in Chunks(original)) { seenPicture |= type == "IDAT"; if (!seenPicture) before.Add(start); }
        void Extras(bool first) { foreach (var (type, start, length) in Chunks(original)) if (!IsPicture(type) && before.Contains(start) == first) result.Write(original, start, length); }
        Copy(made, t => t == "IHDR");
        Extras(true);
        Copy(made, t => t is "PLTE" or "tRNS");
        Copy(made, t => t == "IDAT");
        Extras(false);
        Copy(made, t => t == "IEND");
        return result.ToArray();
    }

    private static IEnumerable<(string Type, int Start, int Length)> Chunks(byte[] png)
    {
        for (int i = 8; i + 12 <= png.Length;)
        {
            long length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(i)) + 12L;
            if (i + length > png.Length) throw new InvalidDataException("The PNG file is damaged.");
            yield return (Encoding.ASCII.GetString(png, i + 4, 4), i, (int)length);
            i += (int)length;
        }
    }
}
