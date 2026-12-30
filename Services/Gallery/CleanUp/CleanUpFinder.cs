using System.IO;
using System.Numerics;
using OpenCvSharp;

namespace VrcPhotoManager.Services.Gallery.CleanUp;

/// <summary>Why a gallery photo may be one to remove.</summary>
public enum CleanUpReason { Repeat, QrCode, Print, FlatBackground, BrokenAvatar, Dark, Blurry }

/// <param name="Small">The photo's 512 px picture, which the gallery made.</param>
/// <param name="Original">Used to read a QR code that is too small in the other one.</param>
public sealed record CleanUpPhoto(long Id, DateTime Time, string? World, string Small, string? Original);

/// <summary>What one picture looks like, in numbers.</summary>
public sealed record PictureLook(ulong Hash, double Aspect, double FlatShare, int FlatColourfulness, int FlatBrightest,
    double WhiteRim, double ErrorPink, double Bright, double Sharpness, bool QrCode);

/// <param name="Photos">One photo, or for Repeat all shots of it, the sharpest first.</param>
public sealed record CleanUpSuggestion(CleanUpReason Reason, IReadOnlyList<long> Photos);

/// <summary>Finds photos like the ones the user removed by hand. The limits come from the first 80 removals and the 1,578 photos
/// that stayed (2026-12-29). It only suggests: a good photo can be dark, or a print.</summary>
public static class CleanUpFinder
{
    private const int MaxHashDistance = 6;
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(60);

    /// <param name="keep">Photos the user looked at and kept: not suggested again, unless a new shot of the same thing turns up.</param>
    public static List<CleanUpSuggestion> Find(IEnumerable<(CleanUpPhoto Photo, PictureLook Look)> photos, IReadOnlySet<long> keep)
    {
        var all = photos.OrderBy(p => p.Photo.Time).ThenBy(p => p.Photo.Id).ToList();
        var sets = new List<List<(CleanUpPhoto Photo, PictureLook Look)>>();
        foreach (var p in all)
        {
            var home = sets.AsEnumerable().Reverse().TakeWhile(s => p.Photo.Time - s[0].Photo.Time <= TimeSpan.FromMinutes(10))
                .FirstOrDefault(s => p.Photo.Time - s[^1].Photo.Time <= MaxGap && s[0].Photo.World == p.Photo.World && (Alike(s[0].Look, p.Look) || Alike(s[^1].Look, p.Look)));
            if (home is null) sets.Add([p]);
            else home.Add(p);
        }
        var repeats = sets.Where(s => s.Count > 1 && !s.All(p => keep.Contains(p.Photo.Id))).ToList();
        var listed = repeats.SelectMany(s => s.Select(p => p.Photo.Id)).ToHashSet();
        return
        [
            .. repeats.Select(s => new CleanUpSuggestion(CleanUpReason.Repeat, [.. s.OrderByDescending(p => p.Look.Sharpness).Select(p => p.Photo.Id)])),
            .. all.Where(p => !listed.Contains(p.Photo.Id) && !keep.Contains(p.Photo.Id))
                .Select(p => (p.Photo.Id, Reason: ReasonOf(p.Look))).Where(p => p.Reason is not null)
                .OrderBy(p => p.Reason).Select(p => new CleanUpSuggestion(p.Reason!.Value, [p.Id])),
        ];
    }

    private static bool Alike(PictureLook a, PictureLook b) =>
        Math.Abs(a.Aspect - b.Aspect) < 0.02 && BitOperations.PopCount(a.Hash ^ b.Hash) <= MaxHashDistance;

    public static CleanUpReason? ReasonOf(PictureLook p) =>
        p.QrCode ? CleanUpReason.QrCode
        : p.ErrorPink > 0.03 ? CleanUpReason.BrokenAvatar
        : p.WhiteRim > 0.6 || Math.Abs(p.Aspect - 2048.0 / 1440) < 0.02 ? CleanUpReason.Print
        : p.FlatShare > 0.4 && p.FlatColourfulness > 90 || p.FlatShare > 0.8 && p.FlatBrightest <= 24 && p.Bright >= 25 ? CleanUpReason.FlatBackground
        : p.Bright < 25 ? CleanUpReason.Dark
        : p.Sharpness < 40 ? CleanUpReason.Blurry
        : null;

    /// <summary>Null when the picture can't be read.</summary>
    public static PictureLook? Look(CleanUpPhoto photo)
    {
        using var picture = Read(photo.Small);
        if (picture is null) return null;
        using var gray = picture.CvtColor(ColorConversionCodes.BGR2GRAY);
        int w = picture.Width, h = picture.Height;

        using var tiny = gray.Resize(new Size(9, 8), 0, 0, InterpolationFlags.Area);
        ulong hash = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                if (tiny.At<byte>(y, x) > tiny.At<byte>(y, x + 1)) hash |= 1UL << (y * 8 + x);

        picture.GetArray(out Vec3b[] colours);
        gray.GetArray(out byte[] light);
        var histogram = new int[4096];
        int pink = 0;
        foreach (var c in colours)
        {
            histogram[c.Item0 >> 4 << 8 | c.Item1 >> 4 << 4 | c.Item2 >> 4]++;
            if (c.Item2 > 235 && c.Item0 > 235 && c.Item1 < 30) pink++;
        }
        int top = Array.IndexOf(histogram, histogram.Max());
        int b = (top >> 8) * 16 + 8, g = (top >> 4 & 15) * 16 + 8, r = (top & 15) * 16 + 8;
        int flat = colours.Count(c => Math.Abs(c.Item0 - b) < 14 && Math.Abs(c.Item1 - g) < 14 && Math.Abs(c.Item2 - r) < 14);

        // A print's white border: thin at the top and sides, wide at the bottom, where the caption is.
        int rim = 0, white = 0, side = Math.Max(3, w / 60);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (y < 4 || x < side || x >= w - side || y >= h * 0.86 && y < h * 0.91)
                {
                    rim++;
                    if (light[y * w + x] > 235) white++;
                }

        using var edges = gray.Laplacian(MatType.CV_64F);
        Cv2.MeanStdDev(edges, out _, out var deviation);
        var levels = new int[256];
        foreach (byte v in light) levels[v]++;
        int bright = 255;
        for (int above = levels[255]; bright > 0 && above <= light.Length * 0.05; above += levels[bright]) bright--;

        return new PictureLook(hash, (double)w / h, (double)flat / colours.Length, Math.Max(b, Math.Max(g, r)) - Math.Min(b, Math.Min(g, r)),
            Math.Max(b, Math.Max(g, r)), (double)white / rim, (double)pink / colours.Length, bright, deviation.Val0 * deviation.Val0, HasQrCode(picture, photo.Original));
    }

    /// <summary>The detector alone sees codes in one photo of thirty, so only a code that can be read counts.</summary>
    private static bool HasQrCode(Mat small, string? original)
    {
        using var detector = new QRCodeDetector();
        bool Readable(Mat m) => detector.DetectAndDecode(m, out _) is { Length: > 0 };
        try
        {
            if (!detector.Detect(small, out _)) return false;
            using var twice = small.Resize(default, 2, 2, InterpolationFlags.Cubic);
            if (Readable(twice)) return true;
            using var full = original is null ? null : Read(original);
            if (full is null) return false;
            double scale = Math.Min(1, 2048.0 / Math.Max(full.Width, full.Height));
            using var fitted = full.Resize(default, scale, scale, InterpolationFlags.Area);
            return Readable(fitted);
        }
        catch (OpenCVException) { return false; } // some shapes it mistakes for a code upset it
    }

    private static Mat? Read(string path)
    {
        try
        {
            var picture = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            if (!picture.Empty()) return picture;
            picture.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenCVException) { return null; }
    }
}
