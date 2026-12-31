using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>What the next gallery update would change, by VRCDN id. Waiting: in the review room, for the user to approve there.
/// LeftOut: online photos the gallery doesn't take, with the reason. Moved: photos that stay, in other profiles. ProfilesChanged:
/// the world's board would look different.</summary>
public sealed record GalleryChanges(IReadOnlySet<string> Shown, IReadOnlySet<string> ToAdd, IReadOnlySet<string> ToRemove,
    IReadOnlySet<string> Waiting, IReadOnlyDictionary<string, string> LeftOut, int Moved = 0, bool ProfilesChanged = false)
{
    /// <summary>The reason of a photo whose size VRCDN could not tell: uploads record it, and each gallery update asks again.</summary>
    public const string Unreadable = "VRCDN didn't serve this file when the gallery last asked. If it stays that way, remove it from VRCDN here and upload it again";

    public bool Any => ToAdd.Count + ToRemove.Count + Moved > 0 || ProfilesChanged;

    public bool IsUnreadable(string remoteId) => LeftOut.TryGetValue(remoteId, out string? reason) && reason == Unreadable;

    public int UnreadableCount => LeftOut.Values.Count(r => r == Unreadable);

    /// <summary>Null until the dynamic gallery is set up.</summary>
    public static GalleryChanges? Find(PhotoRepository photos, string? selfUserId)
    {
        if (DynamicState.Load(photos) is not { Ready: true } state) return null;
        var settings = GallerySettings.Load(photos);
        var info = PhotoInfo.Load(photos, selfUserId);
        var profiles = GalleryProfiles.Load(photos);
        var online = photos.GetGalleryCandidates();
        var memberOf = GalleryProfiles.ByRemoteId(online);
        var visible = profiles.Visible.Select(p => p.Slot).Where(p => p < state.ProfileSlots).ToHashSet();
        var inReview = settings.Review ? state.Decidable(GalleryDecision.Approve).ToHashSet(StringComparer.Ordinal) : [];
        var parts = state.Layouts.Select(l => DynamicState.ProfileOf(l.Number)).Union(visible).Select(slot => Compare(
            state.NewestOf(slot)?.Photos.Select(p => p.RemoteId).ToHashSet(StringComparer.Ordinal) ?? [],
            visible.Contains(slot) ? online.Where(p => GalleryProfiles.Has(memberOf[p.RemoteId!], slot)) : [],
            p => WhyNot(p, settings, info), slot == GalleryProfiles.Main ? inReview : new HashSet<string>())).ToList();
        var all = Merge(parts, state.ProfileSlots > 1 && profiles.Look != (state.PublishedProfiles ?? GalleryProfiles.Initial.Look));
        var why = new Dictionary<string, string>(all.LeftOut, StringComparer.Ordinal);
        foreach (var (id, mask) in memberOf)
            if (!visible.Any(slot => GalleryProfiles.Has(mask, slot))) why[id] = mask == 0 ? "you took it out of every gallery" : "its gallery is hidden";
        return all with { LeftOut = why };
    }

    /// <summary>The profiles' changes as one: a photo that is already in the gallery and only changes profile is moved.</summary>
    public static GalleryChanges Merge(IReadOnlyList<GalleryChanges> profiles, bool profilesChanged)
    {
        HashSet<string> All(Func<GalleryChanges, IEnumerable<string>> ids) => profiles.SelectMany(ids).ToHashSet(StringComparer.Ordinal);
        HashSet<string> shown = All(p => p.Shown), after = All(p => p.Shown.Except(p.ToRemove).Concat(p.ToAdd)), add = All(p => p.ToAdd), remove = All(p => p.ToRemove);
        var leftOut = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, reason) in profiles.SelectMany(p => p.LeftOut)) leftOut[id] = reason;
        return new(shown, add.Where(id => !shown.Contains(id)).ToHashSet(StringComparer.Ordinal), remove.Where(id => !after.Contains(id)).ToHashSet(StringComparer.Ordinal),
            All(p => p.Waiting).Where(id => !after.Contains(id)).ToHashSet(StringComparer.Ordinal), leftOut,
            add.Where(shown.Contains).Union(remove.Where(after.Contains)).Count(), profilesChanged);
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
