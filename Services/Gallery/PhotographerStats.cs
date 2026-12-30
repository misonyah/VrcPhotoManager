using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>How many photos one photographer has in the library, on VRCDN and in the gallery world.</summary>
public sealed record PhotographerCount(string Name, int Library, int Uploaded, int InGallery);

/// <summary>Photos per photographer, by the same rules as the gallery's credits (PhotoInfo).</summary>
public sealed record PhotographerStats(IReadOnlyList<PhotographerCount> Rows, PhotographerCount Total)
{
    public const string You = "You";
    public const string Unknown = "Unknown";
    public const string NoCredit = "No credit (your choice)";
    public const string SelfNotKnown = "Recorded, but VRCX didn't say which one is you";

    /// <param name="placed">Ids of the photos in the last exported gallery layout.</param>
    public static PhotographerStats Count(IEnumerable<Photo> photos, PhotoInfo info, IReadOnlySet<long> placed)
    {
        var all = photos.ToList();
        // People rename: an id counts once, under the name on its newest photo.
        var latestName = all.Where(p => !string.IsNullOrEmpty(p.AuthorId) && !string.IsNullOrWhiteSpace(p.AuthorDisplayName))
            .GroupBy(p => p.AuthorId!)
            .ToDictionary(g => g.Key, g => g.MaxBy(PhotoInfo.Captured)!.AuthorDisplayName!.Trim());

        // The kind is part of the key, so a photographer called "You" or "Unknown" stays a row of their own.
        (int Kind, string Name) Key(Photo p)
        {
            if (info.CreditSkipped(p)) return (1, SelfNotKnown);
            switch (info.Photographer(p))
            {
                case null: return p.PhotographerOverride is null ? (1, You) : (1, NoCredit);
                case PhotoInfo.UnknownPhotographer: return (1, Unknown);
                case var name:
                    return (0, p.PhotographerOverride is null && latestName.TryGetValue(p.AuthorId!, out string? latest) ? latest : name);
            }
        }

        PhotographerCount Sum(string name, IReadOnlyCollection<Photo> group) => new(name, group.Count,
            group.Count(p => p.RemoteStatus == RemoteStatus.Uploaded), group.Count(p => placed.Contains(p.Id)));

        var rows = all.GroupBy(Key).Select(g => Sum(g.Key.Name, g.ToList()))
            .OrderByDescending(r => r.Library).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new PhotographerStats(rows, Sum("Total", all));
    }
}
