using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services;

/// <summary>The one rule for what may leave this PC: Upload Selected, the gallery export and the
/// VRCDN index all ask here. The user's own decision always wins over any rating; without one, only
/// a rating known to be safe is let through, so an unrated photo or an unknown value is held back.</summary>
public static class SharePolicy
{
    public const string Ok = "ok";
    public const string Never = "never";

    /// <summary>Scanner score (the higher of questionable and explicit) from which a photo with a
    /// safe rating is still worth a look in the rating review.</summary>
    public const double DoubtScore = 0.1;

    /// <summary>Why the photo may not be shared, or null when it may.</summary>
    public static string? BlockReason(string? rating, string? decision) => (decision, rating) switch
    {
        (Never, _) => "you marked it Never share",
        (Ok, _) => null,
        (not null, _) => "its sharing decision is not recognised",
        (_, "general" or "sensitive") => null,
        (_, null) => "it has no rating yet",
        _ => $"it is rated {rating}",
    };

    /// <summary>True when changing the rating would by itself let a held-back photo out. Claude's
    /// rate_selected refuses that whatever the sharing decision is: unblocking is the user's to do.</summary>
    public static bool RatingUnblocks(string? from, string to) => !IsAllowed(from, null) && IsAllowed(to, null);

    public static bool IsAllowed(string? rating, string? decision) => BlockReason(rating, decision) is null;
    public static string? BlockReason(Photo p) => BlockReason(p.Rating, p.ShareDecision);
    public static bool IsAllowed(Photo p) => IsAllowed(p.Rating, p.ShareDecision);

    /// <summary>Photos worth the user's decision, most urgent first: doubtful ones already on VRCDN,
    /// then blocked by rating, then close calls, then unrated. Decided photos are left out.</summary>
    public static List<Photo> ReviewOrder(IEnumerable<Photo> photos) => photos
        .Where(p => p.ShareDecision is null)
        .Select(p => (Photo: p, Group: Group(p)))
        .Where(x => x.Group is not null)
        .OrderBy(x => x.Group)
        .ThenByDescending(x => x.Photo.UnsafeScore ?? (x.Photo.Rating == "explicit" ? 1 : 0))
        .ThenBy(x => x.Photo.Id)
        .Select(x => x.Photo)
        .ToList();

    private static int? Group(Photo p)
    {
        bool blocked = !IsAllowed(p), doubtful = p.UnsafeScore >= DoubtScore;
        if (p.RemoteStatus == RemoteStatus.Uploaded && (blocked || doubtful)) return 0;
        if (p.Rating is null) return 3;
        if (blocked) return 1;
        return doubtful ? 2 : null;
    }
}
