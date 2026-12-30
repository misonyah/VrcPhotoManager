using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.Services;

/// <summary>
/// Generates small JPEG thumbnails (as bytes, stored as a BLOB in the photos db rather
/// than loose files - SQLite's own docs note blobs under ~100KB read faster than separate
/// files for this exact size/count profile, and it avoids managing thousands of loose
/// cache files). Uses WPF's built-in imaging (BitmapImage/JpegBitmapEncoder) rather than a
/// third-party library - SixLabors.ImageSharp 4.0+ requires a paid commercial license.
/// </summary>
public class ThumbnailService
{
    private const int ThumbnailMaxSide = 512;

    /// <summary>
    /// VRChat's Udon image loader hard-caps at 2048x2048 (creators.vrchat.com/worlds/udon/
    /// image-loading) - matches what the original prepare_upload_batch.py did before any
    /// photo goes to VRCDN. Re-encodes as JPEG q92 regardless of source format. Public so
    /// SettingsWindow's crop-presets reference list can compute the same example max
    /// resolutions from one source of truth instead of a second hardcoded 2048.
    /// </summary>
    public const int UploadMaxSide = 2048;

    public async Task<byte[]> GenerateThumbnailAsync(string localPath, CancellationToken ct = default) =>
        (await ResizeAsync(localPath, ThumbnailMaxSide, quality: 85, cropAspectRatio: null, cropOffsetX: 0, cropOffsetY: 0, format: "jpg", ct)).Bytes;

    /// <summary>cropAspectRatio is Width/Height (e.g. 0.75 for a 3:4 portrait crop) - null
    /// uploads the photo at its original aspect ratio, unchanged from before crop-on-upload
    /// existed. cropOffsetX/Y are -1..1 fractions of the available slack on each axis (0 =
    /// centered - see Photo.CropOffsetX's doc comment for how they get set). format is "jpg"
    /// (default) or "png" - see SettingsKeys.UploadImageFormat's doc comment (Settings' "Upload
    /// Image Format" section). PNG is lossless (larger files, no compression artifacts) but
    /// otherwise behaves identically, including staying just as metadata-free as JPEG (neither
    /// encoder is ever given a BitmapMetadata to attach, regardless of format or whether a crop
    /// is applied). Returns the final pixel dimensions alongside the encoded bytes so the caller
    /// can encode them into the uploaded filename (see
    /// MainViewModel.UploadSelectedAsync) - only meaningful to show for a cropped upload, since
    /// an uncropped one already keeps its original filename verbatim.</summary>
    public Task<(byte[] Bytes, int Width, int Height)> PrepareForUploadAsync(
        string localPath, double? cropAspectRatio, double cropOffsetX = 0, double cropOffsetY = 0,
        string format = "jpg", CancellationToken ct = default) =>
        ResizeAsync(localPath, UploadMaxSide, quality: 92, cropAspectRatio, cropOffsetX, cropOffsetY, format, ct);

    /// <summary>The upload's pixels without encoding: fit to UploadMaxSide, crop, as frozen
    /// Bgra32. The gallery export renders photo packs and preview sheets from this, so they match
    /// the uploaded photo exactly (minus the JPEG step).</summary>
    public BitmapSource RenderUploadPixels(string localPath, double? cropAspectRatio, double cropOffsetX, double cropOffsetY)
    {
        var converted = new FormatConvertedBitmap(Render(localPath, UploadMaxSide, cropAspectRatio, cropOffsetX, cropOffsetY), PixelFormats.Bgra32, null, 0);
        converted.Freeze();
        return converted;
    }

    private static Task<(byte[] Bytes, int Width, int Height)> ResizeAsync(
        string localPath, int maxSide, int quality, double? cropAspectRatio,
        double cropOffsetX, double cropOffsetY, string format, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            BitmapSource final = Render(localPath, maxSide, cropAspectRatio, cropOffsetX, cropOffsetY);

            // PngBitmapEncoder has no quality/compression-level knob to set - PNG compression
            // is always lossless. Neither encoder is ever handed a BitmapMetadata, so both
            // formats come out equally metadata-free.
            BitmapEncoder encoder = format == "png" ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(final));

            using var stream = new MemoryStream();
            encoder.Save(stream);
            return (stream.ToArray(), final.PixelWidth, final.PixelHeight);
        }, ct);
    }

    private static BitmapSource Render(string localPath, int maxSide, double? cropAspectRatio, double cropOffsetX, double cropOffsetY)
    {
        // Peek dimensions without a full decode first, so we constrain whichever axis
        // is larger (matches the original Python script's "fit within maxSide, never
        // upscale" logic) instead of always constraining width, which would distort or
        // upscale portrait images.
        // Read through a stream that is closed right away: a Uri-based decoder with
        // BitmapCacheOption.None keeps the file open until it is garbage collected.
        int origWidth, origHeight;
        using (var probeStream = File.OpenRead(localPath))
        {
            var probe = BitmapDecoder.Create(probeStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            origWidth = probe.Frames[0].PixelWidth;
            origHeight = probe.Frames[0].PixelHeight;
        }

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (origWidth >= origHeight && origWidth > maxSide)
        {
            bmp.DecodePixelWidth = maxSide;
        }
        else if (origHeight > origWidth && origHeight > maxSide)
        {
            bmp.DecodePixelHeight = maxSide;
        }
        // else already within bounds - decode at native size, don't upscale
        bmp.UriSource = new Uri(localPath);
        bmp.EndInit();
        bmp.Freeze();

        // cropOffsetX/Y (-1..1) position the crop within its available slack on each axis
        // instead of always centering it - see UploadGeometry.CropRect. Computed from the
        // decoder's actual output size, so the crop is right even if its rounding ever differs.
        if (cropAspectRatio is null) return bmp;
        var crop = new CroppedBitmap(bmp, UploadGeometry.CropRect(bmp.PixelWidth, bmp.PixelHeight, cropAspectRatio, cropOffsetX, cropOffsetY));
        crop.Freeze();
        return crop;
    }
}
