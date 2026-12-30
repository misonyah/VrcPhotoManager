using System.Security.Cryptography;
using System.Text;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>The gallery world's fixed building: its wings, each a number of courtyards of nine rooms. Rooms count through
/// the wings in order. It can't change without uploading the world again; what hangs in it can.</summary>
public sealed record GalleryBuilding(IReadOnlyList<int> Courts)
{
    public const int RoomsPerCourt = 9;
    public const int PhotosPerRoom = 30;

    /// <summary>Six wings, 153 rooms, 4,590 photos.</summary>
    public static readonly GalleryBuilding Default = new([1, 2, 2, 4, 4, 4]);

    public int Rooms => Courts.Sum() * RoomsPerCourt;
    /// <summary>The entrance hall counts as one more room, after all others: two photos beside each wing's door.</summary>
    public int Hall => Rooms;
    public int HallPhotos => Courts.Count * 2;
    public int RoomsIn(int wing) => Courts[wing] * RoomsPerCourt;
    public int FirstRoom(int wing) => Courts.Take(wing).Sum() * RoomsPerCourt;
}

/// <summary>A photo at its frame, 0-based in wall order. There can be gaps between the frames of a room.</summary>
public sealed record FramedPhoto(int Frame, LayoutPhoto Photo);

/// <summary>A room of the building with what hangs in it, by frame.</summary>
public sealed record PlacedRoom(int Room, int Wing, int Year, IReadOnlyList<FramedPhoto> Photos)
{
    public string Title => GalleryLayout.Title(Year, Photos.Select(p => p.Photo.World));
}

/// <summary>WingYears holds the year each wing shows, or null when it stays closed.</summary>
public sealed record DynamicPlacement(IReadOnlyList<int?> WingYears, IReadOnlyList<PlacedRoom> Rooms, IReadOnlyList<LayoutPhoto> NoRoom);

/// <summary>Where a photo hung according to the last list.</summary>
public sealed record FrameOf(string RemoteId, int Room, int Frame);

/// <summary>Puts photos into the building: all of them once by the year-world rule (Place), later only the new ones into
/// free frames (Update), so no photo ever moves while people look at it. Pure and deterministic.</summary>
public static class DynamicLayout
{
    /// <summary>Years go into the wings in order. A year skips wings that are too small for it as long as every later year
    /// still gets a wing; what doesn't fit is reported, never dropped silently.</summary>
    public static DynamicPlacement Place(IReadOnlyList<LayoutRoom> rooms, GalleryBuilding building)
    {
        var years = rooms.GroupBy(r => r.Year).OrderBy(g => g.Key).Select(g => g.OrderBy(r => r.Index).ToList()).ToList();
        var wingYears = new int?[building.Courts.Count];
        var placed = new List<PlacedRoom>();
        var noRoom = new List<LayoutPhoto>();
        int next = 0;
        for (int y = 0; y < years.Count; y++)
        {
            // the last wing this year may take without pushing a later year out
            int last = building.Courts.Count - (years.Count - y);
            if (next >= building.Courts.Count) { noRoom.AddRange(years[y].SelectMany(r => r.Photos)); continue; }
            var choice = Enumerable.Range(next, Math.Max(1, last - next + 1)).ToList();
            int wing = choice.FirstOrDefault(w => building.RoomsIn(w) >= years[y].Count, -1);
            if (wing < 0) wing = choice.MaxBy(building.RoomsIn);
            wingYears[wing] = years[y][0].Year;
            for (int i = 0; i < years[y].Count; i++)
            {
                if (i < building.RoomsIn(wing)) placed.Add(new PlacedRoom(building.FirstRoom(wing) + i, wing, years[y][i].Year, [.. years[y][i].Photos.Select((p, f) => new FramedPhoto(f, p))]));
                else noRoom.AddRange(years[y][i].Photos);
            }
            next = wing + 1;
        }
        return new DynamicPlacement(wingYears, placed, noRoom);
    }

    /// <summary>Every photo that is still there keeps its frame. A new one goes to a room that shows its world, else to the
    /// end of its year; a new year gets a free wing. A photo whose year was corrected counts as new.</summary>
    public static DynamicPlacement Update(IReadOnlyList<int?> wingYears, IEnumerable<FrameOf> before, IEnumerable<LayoutPhoto> photos,
        GalleryBuilding building, int maxPerRoom)
    {
        maxPerRoom = Math.Clamp(maxPerRoom, 1, GalleryBuilding.PhotosPerRoom);
        var years = wingYears.ToArray();
        var rooms = Enumerable.Range(0, building.Rooms).Select(_ => new SortedDictionary<int, LayoutPhoto>()).ToArray();
        var wingOf = Enumerable.Range(0, building.Courts.Count).SelectMany(w => Enumerable.Repeat(w, building.RoomsIn(w))).ToArray();
        var was = before.ToDictionary(f => f.RemoteId, StringComparer.Ordinal);
        var added = new List<LayoutPhoto>();
        foreach (var p in photos)
        {
            if (was.TryGetValue(p.RemoteId, out var f) && f.Room < rooms.Length && years[wingOf[f.Room]] == p.Captured.Year && rooms[f.Room].TryAdd(f.Frame, p)) continue;
            added.Add(p);
        }

        // A wing whose last photo is gone is free again, unless a new photo of that year is about to fill it.
        var yearsNow = added.Select(p => p.Captured.Year).ToHashSet();
        for (int w = 0; w < years.Length; w++)
            if (years[w] is int y && !yearsNow.Contains(y) && RoomsOf(w).All(r => rooms[r].Count == 0)) years[w] = null;

        var noRoom = new List<LayoutPhoto>();
        foreach (var p in added.OrderBy(p => p.Captured).ThenBy(p => p.RemoteId, StringComparer.Ordinal))
        {
            int wing = Array.IndexOf(years, p.Captured.Year);
            if (wing < 0) wing = FreeWing(years, p.Captured.Year);
            int room = wing < 0 ? -1 : RoomFor(wing, p);
            if (room < 0) { noRoom.Add(p); continue; }
            years[wing] = p.Captured.Year;
            int frame = Enumerable.Range(0, maxPerRoom).First(f => !rooms[room].ContainsKey(f));
            rooms[room][frame] = p;
        }
        return new DynamicPlacement(years, [.. rooms.Index().Where(r => r.Item.Count > 0).Select(r => new PlacedRoom(r.Index, wingOf[r.Index],
            years[wingOf[r.Index]]!.Value, [.. r.Item.Select(f => new FramedPhoto(f.Key, f.Value))]))], noRoom);

        IEnumerable<int> RoomsOf(int w) => Enumerable.Range(building.FirstRoom(w), building.RoomsIn(w));
        bool Free(int r) => Enumerable.Range(0, maxPerRoom).Any(f => !rooms[r].ContainsKey(f));

        int RoomFor(int w, LayoutPhoto p)
        {
            string world = GalleryLayout.WorldKey(p.World);
            var open = RoomsOf(w).Where(Free).ToList();
            var same = open.Where(r => rooms[r].Values.Any(x => GalleryLayout.WorldKey(x.World) == world)).ToList();
            if (same.Count > 0) return same[^1];
            int last = RoomsOf(w).LastOrDefault(r => rooms[r].Count > 0, -1);
            if (last < 0) return RoomsOf(w).First();
            // the end of the year first, then any gap
            return open.Where(r => r >= last).Concat(open).FirstOrDefault(-1);
        }
    }

    /// <summary>A closed wing between the neighbouring years, else any closed one, else -1.</summary>
    private static int FreeWing(int?[] years, int year)
    {
        int from = -1, to = years.Length;
        for (int w = 0; w < years.Length; w++)
        {
            if (years[w] < year) from = Math.Max(from, w);
            if (years[w] > year) to = Math.Min(to, w);
        }
        var free = Enumerable.Range(0, years.Length).Where(w => years[w] is null).ToList();
        return free.Where(w => w > from && w < to).Concat(free).FirstOrDefault(-1);
    }

    /// <summary>The photos beside the wings' doors in the hall: two of that year, landscape ones when there are any, from a
    /// third and two thirds through the year. Frame 2w and 2w + 1 belong to wing w.</summary>
    public static IReadOnlyList<FramedPhoto> HallPhotos(IReadOnlyList<int?> wingYears, IEnumerable<GalleryCandidate> photos)
    {
        var byYear = photos.ToLookup(p => p.Photo.Captured.Year);
        var result = new List<FramedPhoto>();
        for (int w = 0; w < wingYears.Count; w++)
        {
            if (wingYears[w] is not int year) continue;
            var all = byYear[year].OrderBy(p => p.Photo.Captured).ThenBy(p => p.Photo.RemoteId, StringComparer.Ordinal).ToList();
            var wide = all.Where(p => p.Width * 10 >= p.Height * 13).ToList();
            var from = wide.Count >= 2 ? wide : all;
            foreach (var (side, i) in new[] { from.Count / 3, from.Count * 2 / 3 }.Distinct().Index())
                if (i < from.Count) result.Add(new FramedPhoto(2 * w + side, from[i].Photo));
        }
        return result;
    }

    /// <summary>What the list calls a photo: enough to tell photos apart from one list to the next, without its VRCDN id.</summary>
    public static string ShortId(string remoteId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("gallery-photo|" + remoteId)))[..12];
}
