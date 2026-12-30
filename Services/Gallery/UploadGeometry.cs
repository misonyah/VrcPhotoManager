using System.Windows;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>Size of the decoded image and the crop rectangle inside it.</summary>
public readonly record struct UploadFrame(int DecodeWidth, int DecodeHeight, Int32Rect Crop);

/// <summary>
/// The fit-then-crop geometry of an uploaded photo, as one pure function. ThumbnailService renders
/// with it, and the gallery export uses it to know a served photo's size and to render pack and
/// sheet pixels identical to the upload, so the two can never drift apart.
/// </summary>
public static class UploadGeometry
{
    public static UploadFrame Compute(int origW, int origH, int maxSide, double? ratio, double offX, double offY)
    {
        var (w, h) = Fit(origW, origH, maxSide);
        return new UploadFrame(w, h, CropRect(w, h, ratio, offX, offY));
    }

    /// <summary>Longest side to maxSide, never upscaled; the other side rounded the way WPF's
    /// decoder rounds it for DecodePixelWidth/Height (pinned by a test against the real decoder).</summary>
    public static (int W, int H) Fit(int origW, int origH, int maxSide)
    {
        if (origW >= origH && origW > maxSide) return (maxSide, Math.Max(1, (int)Math.Round((double)origH * maxSide / origW)));
        if (origH > origW && origH > maxSide) return (Math.Max(1, (int)Math.Round((double)origW * maxSide / origH)), maxSide);
        return (origW, origH);
    }

    /// <summary>cropOffset -1..1 places the crop within its slack on the cut axis (0 = centred).</summary>
    public static Int32Rect CropRect(int w, int h, double? ratio, double offX, double offY)
    {
        if (ratio is not double targetRatio) return new Int32Rect(0, 0, w, h);
        bool cropSides = (double)w / h > targetRatio;
        int cropWidth = cropSides ? Math.Max(1, (int)Math.Round(h * targetRatio)) : w;
        int cropHeight = cropSides ? h : Math.Max(1, (int)Math.Round(w / targetRatio));
        int x = cropSides ? Math.Clamp((int)Math.Round((w - cropWidth) / 2.0 * (1 + offX)), 0, w - cropWidth) : 0;
        int y = cropSides ? 0 : Math.Clamp((int)Math.Round((h - cropHeight) / 2.0 * (1 + offY)), 0, h - cropHeight);
        return new Int32Rect(x, y, cropWidth, cropHeight);
    }

    /// <summary>Width/height ratio of a stored upload_crop_mode label; null for no crop or an unknown label.</summary>
    public static double? RatioFor(string? uploadCropMode) =>
        uploadCropMode is null ? null : CropRatioLabels.ParseRatio(uploadCropMode);
}
