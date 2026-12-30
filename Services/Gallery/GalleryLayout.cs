namespace VrcPhotoManager.Services.Gallery;

public sealed record LayoutPhoto(long PhotoId, string RemoteId, DateTime Captured, string? World, string? WorldId, string Rating,
    string? Photographer = null, string? Caption = null);

public sealed record LayoutRoom(int Index, int Year, string Title, IReadOnlyList<string> Worlds, IReadOnlyList<LayoutPhoto> Photos);

/// <summary>
/// The "year-world" room rule (manifest format, section 7): rooms by capture year; inside a year,
/// worlds in order of their first photo; a room takes whole worlds; a world that does not fit the
/// rest of a room but fits an empty one starts a new room; a world larger than a room starts a
/// fresh room and continues over consecutive rooms. Pure and deterministic.
/// </summary>
public static class GalleryLayout
{
    public const string Rule = "year-world";
    public const string UnnamedWorld = "Unnamed world";

    public static string WorldKey(string? world) => string.IsNullOrWhiteSpace(world) ? UnnamedWorld : world.Trim();

    public static IReadOnlyList<LayoutRoom> Build(IEnumerable<LayoutPhoto> photos, int maxPerRoom)
    {
        if (maxPerRoom < 1) throw new ArgumentOutOfRangeException(nameof(maxPerRoom));
        var rooms = new List<LayoutRoom>();

        foreach (var year in photos.GroupBy(p => p.Captured.Year).OrderBy(g => g.Key))
        {
            var worlds = year
                .GroupBy(p => WorldKey(p.World), StringComparer.Ordinal)
                .Select(g => g.OrderBy(p => p.Captured).ThenBy(p => p.RemoteId, StringComparer.Ordinal).ToList())
                .OrderBy(w => w[0].Captured).ThenBy(w => w[0].RemoteId, StringComparer.Ordinal);

            var current = new List<LayoutPhoto>();
            void Close()
            {
                if (current.Count == 0) return;
                rooms.Add(MakeRoom(rooms.Count, year.Key, current));
                current = [];
            }

            foreach (var world in worlds)
            {
                if (world.Count <= maxPerRoom - current.Count)
                {
                    current.AddRange(world);
                    continue;
                }
                Close();
                if (world.Count <= maxPerRoom)
                {
                    current.AddRange(world);
                    continue;
                }
                // Larger than a room: full rooms, then the tail stays open for the next world.
                int i = 0;
                for (; world.Count - i > maxPerRoom; i += maxPerRoom)
                {
                    current.AddRange(world.GetRange(i, maxPerRoom));
                    Close();
                }
                current.AddRange(world.GetRange(i, world.Count - i));
            }
            Close();
        }
        return rooms;
    }

    private static LayoutRoom MakeRoom(int index, int year, List<LayoutPhoto> photos)
    {
        var worlds = photos.Select(p => WorldKey(p.World)).Distinct(StringComparer.Ordinal).ToList();
        return new LayoutRoom(index, year, Title(year, photos.Select(p => p.World)), worlds, photos);
    }

    /// <summary>The year and the most frequent world (on a tie the first one in the room), plus how many more there are.</summary>
    public static string Title(int year, IEnumerable<string?> photoWorlds)
    {
        var worlds = photoWorlds.GroupBy(WorldKey, StringComparer.Ordinal).ToList();
        string top = worlds.MaxBy(g => g.Count())!.Key;
        return worlds.Count > 1 ? $"{year} · {top} +{worlds.Count - 1}" : $"{year} · {top}";
    }
}
