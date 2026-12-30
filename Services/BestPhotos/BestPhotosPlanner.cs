using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.Services.BestPhotos;

/// <summary>Photos: best first. Keep: the photos to have on VRCDN. CloseCall: worth asking the user.
/// Decided: the user chose for every photo in it.</summary>
public sealed record Moment(IReadOnlyList<ScoredPhoto> Photos, IReadOnlyList<Candidate> Keep, bool CloseCall, bool Decided);

/// <summary>A photo on VRCDN that can go. KeptInstead is null when the user kept none of the moment.</summary>
public sealed record RepeatPhoto(Candidate Photo, Candidate? KeptInstead);

public sealed record UploadPick(Candidate Photo, RankedMoment From);

/// <summary>Uploads: most worthwhile first; the first UploadsThatFit fit in the free space.</summary>
public sealed record BestPhotosPlan(IReadOnlyList<UploadPick> Uploads, int UploadsThatFit, IReadOnlyList<RepeatPhoto> Repeats);

public static class BestPhotosPlanner
{
    /// <summary>A score difference smaller than this is a coin toss.</summary>
    public const double CloseMargin = 0.12;

    /// <summary>Taken with the VRChat camera. Prints, stickers and downloaded pictures land in the same
    /// folder, but they are often other people's memes, not something to suggest for upload.</summary>
    public static bool IsCameraPhoto(string? fileName, int? width, int? height) =>
        fileName is not null && CaptureTime.TryParse(fileName, out _)
        && !fileName.Contains("print", StringComparison.OrdinalIgnoreCase)
        && !CropPrintService.LooksLikePrintFormat(width, height)
        && Math.Min(width ?? 0, height ?? 0) >= 600;

    /// <summary>Smaller faces are people too far away to see, or profile pictures and posters.</summary>
    public static bool IsVisibleFace(int faceWidth, int photoWidth, int photoHeight) =>
        faceWidth >= 0.01 * Math.Max(photoWidth, photoHeight);

    /// <summary>The photo as it counts for choosing: only visible faces make it a photo of people.</summary>
    public static Candidate WithVisibleFaces(Candidate photo, IEnumerable<int> faceWidths, int photoWidth, int photoHeight)
    {
        var visible = faceWidths.Where(w => IsVisibleFace(w, photoWidth, photoHeight)).ToList();
        var a = photo.Analysis;
        a.Faces = visible.Count;
        if (visible.Count == 0) a.Smile = a.EyesClosed = a.Camera = a.CutOff = 0;
        return photo with { Presence = Math.Min(1, visible.Sum() / (0.04 * Math.Max(photoWidth, photoHeight))) };
    }

    /// <summary>choices: photo id -> kept, from the user.</summary>
    public static List<Moment> PickAll(IEnumerable<IReadOnlyList<Candidate>> groups, IReadOnlyDictionary<long, bool> choices, double[] weights) =>
        [.. groups.Select(g => Pick(g, choices, weights))];

    private static Moment Pick(IReadOnlyList<Candidate> group, IReadOnlyDictionary<long, bool> choices, double[] weights)
    {
        var ranked = PhotoScorer.Rank(group, weights);
        if (group.Any(p => choices.ContainsKey(p.Id)))
        {
            bool all = group.All(p => choices.ContainsKey(p.Id));
            List<Candidate> kept = [.. ranked.Select(s => s.Photo).Where(p => choices.GetValueOrDefault(p.Id))];
            return new Moment(ranked, kept, CloseCall: !all, Decided: all);
        }

        var close = ranked.Where(s => ranked[0].Score - s.Score < CloseMargin).Select(s => s.Photo).ToList();
        // Staying with what is already online saves an upload and keeps its link working.
        var best = close.Where(p => p.Uploaded).FirstOrDefault(ranked[0].Photo);
        return new Moment(ranked, [best], CloseCall: close.Any(p => p != best && !p.LooksIdentical(best)), Decided: false);
    }

    public static BestPhotosPlan Plan(IReadOnlyList<RankedMoment> ranked, long bytesFree, long bytesPerPhoto)
    {
        List<UploadPick> uploads = [.. ranked.SelectMany(r => r.Moment.Keep.Where(p => !p.Uploaded).Select(p => new UploadPick(p, r)))];
        List<RepeatPhoto> repeats = [.. ranked.SelectMany(r => r.Moment.Photos.Select(s => s.Photo)
            .Where(p => p.Uploaded && !r.Moment.Keep.Contains(p))
            .Select(p => new RepeatPhoto(p, r.Moment.Keep.FirstOrDefault())))];
        long fit = bytesPerPhoto <= 0 ? uploads.Count : Math.Max(0, bytesFree) / bytesPerPhoto;
        return new BestPhotosPlan(uploads, (int)Math.Min(fit, uploads.Count), [.. repeats.OrderBy(r => r.Photo.Time)]);
    }
}
