using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

public class DynamicLayoutTests
{
    private static List<LayoutRoom> Rooms(params (int Year, int Count)[] years)
    {
        var list = new List<LayoutRoom>();
        foreach (var (year, count) in years)
            for (int i = 0; i < count; i++)
            {
                int n = list.Count;
                list.Add(new LayoutRoom(n, year, $"{year}", ["Example World"], [new LayoutPhoto(n, $"r{n}", new DateTime(year, 1, 1), "Example World", null, "general")]));
            }
        return list;
    }

    [Fact]
    public void DefaultBuilding_Has153Rooms()
    {
        Assert.Equal(153, GalleryBuilding.Default.Rooms);
        Assert.Equal([0, 9, 27, 45, 81, 117], Enumerable.Range(0, 6).Select(GalleryBuilding.Default.FirstRoom));
    }

    [Fact]
    public void Years_TakeTheWingsInOrder_AndUnusedWingsStayClosed()
    {
        var p = DynamicLayout.Place(Rooms((2022, 3), (2023, 14), (2024, 9), (2025, 27), (2026, 15)), GalleryBuilding.Default);
        Assert.Equal([2022, 2023, 2024, 2025, 2026, null], p.WingYears);
        Assert.Equal(68, p.Rooms.Count);
        Assert.Empty(p.NoRoom);
        Assert.Equal([0, 1, 2], p.Rooms.Where(r => r.Wing == 0).Select(r => r.Room));
        Assert.Equal(45, p.Rooms.First(r => r.Wing == 3).Room);
    }

    [Fact]
    public void ABigYear_SkipsAWingThatIsTooSmall()
    {
        var p = DynamicLayout.Place(Rooms((2022, 12), (2023, 5)), GalleryBuilding.Default);
        Assert.Equal([null, 2022, 2023, null, null, null], p.WingYears);
        Assert.Empty(p.NoRoom);
    }

    [Fact]
    public void ABigYear_DoesNotPushALaterYearOut()
    {
        var p = DynamicLayout.Place(Rooms((2021, 12), (2022, 1), (2023, 1), (2024, 1), (2025, 1), (2026, 1)), GalleryBuilding.Default);
        Assert.Equal([2021, 2022, 2023, 2024, 2025, 2026], p.WingYears);
        Assert.Equal(3, p.NoRoom.Count);
    }

    [Fact]
    public void MoreYearsThanWings_AreReported()
    {
        var p = DynamicLayout.Place(Rooms([.. Enumerable.Range(2020, 7).Select(y => (y, 1))]), GalleryBuilding.Default);
        Assert.Equal(6, p.Rooms.Count);
        Assert.Equal(["r6"], p.NoRoom.Select(x => x.RemoteId));
    }

    [Fact]
    public void NoPhotoIsLostOrShownTwice()
    {
        var rooms = Rooms((2022, 40), (2023, 40), (2024, 2));
        var p = DynamicLayout.Place(rooms, GalleryBuilding.Default);
        var all = p.Rooms.SelectMany(r => r.Photos.Select(f => f.Photo)).Concat(p.NoRoom).Select(x => x.RemoteId).ToList();
        Assert.Equal(82, all.Count);
        Assert.Equal(82, all.Distinct().Count());
        Assert.Equal(p.Rooms.Count, p.Rooms.Select(r => r.Room).Distinct().Count());
    }

    private static LayoutPhoto Photo(int n, int year = 2025, string world = "A") => new(n, $"r{n}", new DateTime(year, 1, 1).AddMinutes(n), world, null, "general");

    private static DynamicPlacement Update(DynamicPlacement p, IEnumerable<LayoutPhoto> photos, int max = 30) =>
        DynamicLayout.Update(p.WingYears, p.Rooms.SelectMany(r => r.Photos.Select(f => new FrameOf(f.Photo.RemoteId, r.Room, f.Frame))), photos, GalleryBuilding.Default, max);

    private static DynamicPlacement First(IEnumerable<LayoutPhoto> photos, int max = 30) => DynamicLayout.Place(GalleryLayout.Build(photos, max), GalleryBuilding.Default);

    private static Dictionary<string, (int Room, int Frame)> Where(DynamicPlacement p) =>
        p.Rooms.SelectMany(r => r.Photos.Select(f => (f.Photo.RemoteId, r.Room, f.Frame))).ToDictionary(x => x.RemoteId, x => (x.Room, x.Frame));

    [Fact]
    public void RemovingAndAdding_NeverMovesAnotherPhoto()
    {
        var all = Enumerable.Range(0, 200).Select(i => Photo(i, 2023 + i % 3, $"W{i % 7}")).ToList();
        var first = First(all);
        var before = Where(first);
        var next = Where(Update(first, all.Where((_, i) => i % 11 != 0).Concat(Enumerable.Range(500, 40).Select(i => Photo(i, 2023, "W1")))));
        Assert.All(all.Where((_, i) => i % 11 != 0), p => Assert.Equal(before[p.RemoteId], next[p.RemoteId]));
        Assert.Equal(next.Count, next.Values.Distinct().Count());
    }

    [Fact]
    public void ARemovedPhoto_LeavesAGap()
    {
        var first = First([Photo(1), Photo(2), Photo(3)]);
        Assert.Equal([0, 2], Update(first, [Photo(1), Photo(3)]).Rooms.Single().Photos.Select(f => f.Frame));
    }

    [Fact]
    public void ANewPhoto_JoinsItsWorld_ElseTheEndOfTheYear()
    {
        var photos = Enumerable.Range(0, 3).Select(i => Photo(i, world: "A")).Concat(Enumerable.Range(10, 4).Select(i => Photo(i, world: "B"))).ToList();
        var first = First(photos, 4);
        var next = Where(Update(first, [.. photos, Photo(20, world: "A"), Photo(21, world: "C")], 4));
        int start = GalleryBuilding.Default.FirstRoom(0);
        Assert.Equal((start, 3), next["r20"]);
        Assert.Equal((start + 2, 0), next["r21"]);
    }

    [Fact]
    public void ANewYear_OpensTheNextWing_AndAnEmptyYearClosesIts()
    {
        var first = First([Photo(1, 2024), Photo(2, 2025)]);
        Assert.Equal([2024, 2025, 2026, null, null, null], Update(first, [Photo(1, 2024), Photo(2, 2025), Photo(3, 2026)]).WingYears);
        Assert.Equal([2024, null, null, null, null, null], Update(first, [Photo(1, 2024)]).WingYears);
    }

    [Fact]
    public void AFullWing_ReportsWhatDoesNotFit()
    {
        var first = First([Photo(0, 2024)], 1);
        var next = Update(first, Enumerable.Range(0, 12).Select(i => Photo(i, 2024)), 1);
        Assert.Equal(9, next.Rooms.Count);
        Assert.Equal(3, next.NoRoom.Count);
    }

    [Fact]
    public void ShortId_IsStable_AndDoesNotShowTheRemoteId()
    {
        Assert.Equal(DynamicLayout.ShortId("abc"), DynamicLayout.ShortId("abc"));
        Assert.NotEqual(DynamicLayout.ShortId("abc"), DynamicLayout.ShortId("abd"));
        Assert.Equal(12, DynamicLayout.ShortId("abc").Length);
    }
}
