using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>What the next gallery update would change, by VRCDN id. Waiting: in the review room, for the user to approve there.
/// LeftOut: online photos the gallery doesn't take, with the reason.</summary>
public sealed record GalleryChanges(IReadOnlySet<string> Shown, IReadOnlySet<string> ToAdd, IReadOnlySet<string> ToRemove,
    IReadOnlySet<string> Waiting, IReadOnlyDictionary<string, string> LeftOut)
{
    /// <summary>The reason of a photo whose size VRCDN could not tell: uploads record it, and each gallery update asks again.</summary>
    public const string Unreadable = "VRCDN didn't serve this file when the gallery last asked. If it stays that way, remove it from VRCDN here and upload it again";

    public bool Any => ToAdd.Count + ToRemove.Count > 0;

    public bool IsUnreadable(string remoteId) => LeftOut.TryGetValue(remoteId, out string? reason) && reason == Unreadable;

    public int UnreadableCount => LeftOut.Values.Count(r => r == Unreadable);

    /// <summary>Null until the dynamic gallery is set up.</summary>
    public static GalleryChanges? Find(PhotoRepository photos, string? selfUserId)
    {
        if (DynamicState.Load(photos) is not { Ready: true } state) return null;
        var settings = GallerySettings.Load(photos);
        var info = PhotoInfo.Load(photos, selfUserId);
        var shown = state.Layouts.MaxBy(l => l.Number)?.Photos.Select(p => p.RemoteId).ToHashSet(StringComparer.Ordinal) ?? [];
        return Compare(shown, photos.GetGalleryCandidates(), p => WhyNot(p, settings, info),
            settings.Review && state.Layouts.Count > 0 ? state.Decidable(GalleryDecision.Approve).ToHashSet(StringComparer.Ordinal) : new HashSet<string>());
    }

    public static GalleryChanges Compare(IReadOnlySet<string> shown, IEnumerable<Photo> online, Func<Photo, string?> whyNot, IReadOnlySet<string> inReview)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        var leftOut = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in online)
        {
            string id = p.RemoteId!;
            if (whyNot(p) is { } reason) leftOut[id] = reason;
            else if (!shown.Contains(id) && p.GalleryApprovedAt is null && inReview.Contains(id)) waiting.Add(id);
            else wanted.Add(id);
        }
        // Two rows can share a file: one that may hang is enough.
        foreach (string id in wanted) leftOut.Remove(id);
        return new(shown, wanted.Where(id => !shown.Contains(id)).ToHashSet(StringComparer.Ordinal),
            shown.Where(id => !wanted.Contains(id)).ToHashSet(StringComparer.Ordinal), waiting, leftOut);
    }

    private static string? WhyNot(Photo p, GallerySettings settings, PhotoInfo info) =>
        p.UploadedWidth is null || p.UploadedHeight is null ? Unreadable
        : !settings.Ratings.Contains(p.Rating ?? GalleryPhotos.UnratedRating)
            ? p.Rating is null ? "it isn't rated yet" : $"it is rated {p.Rating}, and the gallery takes {string.Join(", ", settings.Ratings.Order())}"
        : settings.KnownPhotographersOnly && !info.PhotographerKnown(p) ? "its photographer isn't known"
        : null;
}
