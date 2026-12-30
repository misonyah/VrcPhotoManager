namespace VrcPhotoManager.Services.BestPhotos;

/// <summary>Puts photos of the same moment together: same world, minutes apart, looking alike. The
/// limits come from a trials on real photos (2026-12-25).</summary>
public static class MomentGrouper
{
    private const double MaxGapSeconds = 300;

    /// <summary>How many recent groups a photo is compared with, for shots that alternate between two views.</summary>
    private const int Lookback = 6;

    public static List<IReadOnlyList<Candidate>> Group(IEnumerable<Candidate> photos)
    {
        var groups = new List<List<Candidate>>();
        foreach (var photo in photos.OrderBy(p => p.Time).ThenBy(p => p.Id))
        {
            List<Candidate>? home = null;
            for (int i = groups.Count - 1; i >= Math.Max(0, groups.Count - Lookback) && home is null; i--)
            {
                var g = groups[i];
                // Like the first photo, or like both the latest and the middle one: a slow drift from
                // one picture into another doesn't chain a whole evening together.
                if (Alike(g[0], photo) || (Alike(g[^1], photo) && Alike(g[g.Count / 2], photo))) home = g;
            }
            if (home is null) groups.Add([photo]);
            else home.Add(photo);
        }
        return [.. groups];
    }

    private static bool Alike(Candidate a, Candidate b)
    {
        if ((b.Time - a.Time).TotalSeconds > MaxGapSeconds) return false;
        if (a.WorldId is not null && b.WorldId is not null && a.WorldId != b.WorldId) return false;
        double layout = a.LayoutSimilarity(b);
        if (layout >= 0.92) return true;
        double content = a.Tags.Similarity(b.Tags);
        // The same spot with someone else in front of it is a different photo.
        if (layout >= 0.75 && content >= 0.65) return true;
        // Without people the tags only name the scenery, and two different views of a place, or two
        // different cakes, share those.
        if (a.Analysis.Faces == 0 || b.Analysis.Faces == 0) return content >= 0.93 && layout >= 0.6;
        return content >= 0.93 || (layout >= 0.4 && content >= 0.85);
    }
}
