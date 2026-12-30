using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>A photo the gallery may show, with the size VRCDN serves.</summary>
public sealed record GalleryCandidate(LayoutPhoto Photo, int Width, int Height);

/// <summary>Which photos the gallery may show, and their pixels.</summary>
public static class GalleryPhotos
{
    public const string UnratedRating = "unrated";
    public static readonly string[] AllRatings = ["general", "sensitive", "questionable", "explicit", UnratedRating];

    /// <summary>Uploaded photos that may be shared, with a chosen rating and a known size. selfUserId: see PhotoInfo.</summary>
    /// <param name="markOwn">Credits the user's own photos to PhotoInfo.OwnerPhotographer, for a reader that knows the sign.</param>
    public static List<GalleryCandidate> Candidates(PhotoRepository photos, IReadOnlySet<string> ratings, string? selfUserId, bool markOwn = false)
    {
        var info = PhotoInfo.Load(photos, selfUserId);
        // Names go online only when the user chose that.
        var settings = GallerySettings.Load(photos);
        bool credits = settings.Credits;
        return photos.GetGalleryCandidates()
            .Where(p => ratings.Contains(p.Rating ?? UnratedRating) && p.UploadedWidth >= 4 && p.UploadedHeight >= 4
                && (!settings.KnownPhotographersOnly || info.PhotographerKnown(p)))
            .GroupBy(p => p.RemoteId!, StringComparer.Ordinal).Select(g => g.MinBy(p => p.Id)!)
            .Select(p => new GalleryCandidate(credits && markOwn && info.IsOwn(p) ? info.ToLayout(p, credits) with { Photographer = PhotoInfo.OwnerPhotographer } : info.ToLayout(p, credits),
                p.UploadedWidth!.Value, p.UploadedHeight!.Value))
            .ToList();
    }

    /// <summary>Renders a photo from its original exactly like its upload (fit + crop), or null
    /// when the original cannot be resolved or read.</summary>
    public static Func<Photo, CancellationToken, Task<BitmapSource?>> RenderFromSource(PhotoSourceResolver resolver, ThumbnailService thumbs) =>
        async (photo, ct) =>
        {
            try
            {
                string path = await resolver.ResolveLocalPathAsync(photo, ct);
                if (photo.UploadedWidth is not int servedW || photo.UploadedHeight is not int servedH) return null;
                return await Task.Run(() => WpfThread.Run(() => FitToServed(
                    ratio => thumbs.RenderUploadPixels(path, ratio, ratio is null ? 0 : photo.UploadedOffsetX, ratio is null ? 0 : photo.UploadedOffsetY),
                    UploadGeometry.RatioFor(photo.UploadCropMode), servedW, servedH)), ct);
            }
            // a refusal by Windows says nothing about the photo: it must not leave the gallery as "not found"
            catch (Exception ex) when (ex is not (OperationCanceledException or System.ComponentModel.Win32Exception))
            {
                return null;
            }
        };

    /// <summary>
    /// The upload's pixels at exactly the size VRCDN serves, or null when no render has the served
    /// framing. The stored crop is tried first; if the served photo is uncropped (real data has crop
    /// modes set after the upload), the uncropped render is used. A render 1 px off on either axis
    /// (the decoder rounds differently from the upload that was served) is scaled to the served size.
    /// </summary>
    public static BitmapSource? FitToServed(Func<double?, BitmapSource> render, double? cropRatio, int servedW, int servedH)
    {
        static bool Close(BitmapSource b, int w, int h) => Math.Abs(b.PixelWidth - w) <= 1 && Math.Abs(b.PixelHeight - h) <= 1;

        var bmp = render(cropRatio);
        if (!Close(bmp, servedW, servedH) && cropRatio is not null) bmp = render(null);
        if (!Close(bmp, servedW, servedH)) return null;
        if (bmp.PixelWidth == servedW && bmp.PixelHeight == servedH) return bmp;

        var scaled = new TransformedBitmap(bmp, new ScaleTransform((double)servedW / bmp.PixelWidth, (double)servedH / bmp.PixelHeight));
        var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        if (converted.PixelWidth != servedW || converted.PixelHeight != servedH) return null;
        converted.Freeze();
        return converted;
    }
}
