using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class GalleryLayoutTests
{
    private static int _next;

    private static LayoutPhoto P(string? world, int year = 2024, int minute = 0, string? id = null) =>
        new(Interlocked.Increment(ref _next), id ?? $"remote-{Interlocked.Increment(ref _next):D4}",
            new DateTime(year, 3, 1, 12, 0, 0).AddMinutes(minute), world, world is null ? null : "wrld_00000000", "general");

    private static List<LayoutPhoto> World(string name, int count, int year = 2024, int startMinute = 0) =>
        Enumerable.Range(0, count).Select(i => P(name, year, startMinute + i)).ToList();

    private static int[] Sizes(IReadOnlyList<LayoutRoom> rooms) => rooms.Select(r => r.Photos.Count).ToArray();

    [Fact]
    public void Layout_SplitsByYear()
    {
        var rooms = GalleryLayout.Build([.. World("A", 2, 2023), .. World("A", 2, 2024)], 30);
        Assert.Equal(new[] { 2023, 2024 }, rooms.Select(r => r.Year));
        Assert.Equal(new[] { 0, 1 }, rooms.Select(r => r.Index));
    }

    [Fact]
    public void Layout_WorldsOrderedByFirstCapture_TieByRemoteId()
    {
        var b = P("B", minute: 0, id: "b-1");
        var a = P("A", minute: 5, id: "a-1");
        var c = P("C", minute: 5, id: "0-1"); // same time as A, lower remote id -> before A
        var room = GalleryLayout.Build([a, b, c], 30).Single();
        Assert.Equal(new[] { "B", "C", "A" }, room.Worlds);
        Assert.Equal(new[] { "b-1", "0-1", "a-1" }, room.Photos.Select(p => p.RemoteId));
    }

    [Fact]
    public void Layout_PhotosInWorldByCaptureThenRemoteId()
    {
        var p2 = P("A", minute: 2, id: "x");
        var p1b = P("A", minute: 1, id: "b");
        var p1a = P("A", minute: 1, id: "a");
        var room = GalleryLayout.Build([p2, p1b, p1a], 30).Single();
        Assert.Equal(new[] { "a", "b", "x" }, room.Photos.Select(p => p.RemoteId));
    }

    [Fact]
    public void Layout_WholeWorldMovesToNewRoomWhenItFitsEmpty()
    {
        var rooms = GalleryLayout.Build([.. World("A", 3, startMinute: 0), .. World("B", 3, startMinute: 10)], 5);
        Assert.Equal(new[] { 3, 3 }, Sizes(rooms));
    }

    [Fact]
    public void Layout_SmallWorldsShareARoom()
    {
        var rooms = GalleryLayout.Build([.. World("A", 2, startMinute: 0), .. World("B", 3, startMinute: 10)], 5);
        Assert.Equal(new[] { 5 }, Sizes(rooms));
    }

    [Fact]
    public void Layout_OversizedWorldStartsFreshRoom()
    {
        var rooms = GalleryLayout.Build([.. World("A", 2, startMinute: 0), .. World("B", 7, startMinute: 10)], 5);
        Assert.Equal(new[] { 2, 5, 2 }, Sizes(rooms));
    }

    [Fact]
    public void Layout_RoomAfterOversizedWorldTailTakesNextWorldIfItFits()
    {
        var rooms = GalleryLayout.Build([.. World("B", 7, startMinute: 0), .. World("C", 3, startMinute: 20)], 5);
        Assert.Equal(new[] { 5, 5 }, Sizes(rooms));
    }

    [Fact]
    public void Layout_MaxPerRoomOne()
    {
        var rooms = GalleryLayout.Build(World("A", 3), 1);
        Assert.Equal(new[] { 1, 1, 1 }, Sizes(rooms));
    }

    [Fact]
    public void Layout_TitleMostFrequentPlusN()
    {
        var rooms = GalleryLayout.Build([.. World("A", 2, startMinute: 0), .. World("B", 3, startMinute: 10)], 30);
        Assert.Equal("2024 · B +1", rooms.Single().Title);
    }

    [Fact]
    public void Layout_TitleTieGoesToEarlierWorld()
    {
        var rooms = GalleryLayout.Build([.. World("A", 2, startMinute: 0), .. World("B", 2, startMinute: 10)], 30);
        Assert.Equal("2024 · A +1", rooms.Single().Title);
    }

    [Fact]
    public void Layout_WorldNamesTrimmedAndBlankIsUnnamed()
    {
        var rooms = GalleryLayout.Build(
            [P(null, minute: 0), P("", minute: 1), P("  ", minute: 2), P(" A", minute: 3), P("A", minute: 4), P("a", minute: 5)], 30);
        Assert.Equal(new[] { GalleryLayout.UnnamedWorld, "A", "a" }, rooms.Single().Worlds);
        Assert.Equal("2024 · Unnamed world +2", rooms.Single().Title);
    }

    [Fact]
    public void Layout_IsDeterministicUnderInputShuffle()
    {
        var photos = new List<LayoutPhoto>();
        for (int w = 0; w < 12; w++) photos.AddRange(World($"W{w}", 1 + w % 7, 2023 + w % 2, w * 10));
        var expected = GalleryLayout.Build(photos, 6).SelectMany(r => r.Photos.Select(p => (r.Index, p.RemoteId))).ToList();
        var rng = new Random(1);
        for (int i = 0; i < 5; i++)
        {
            var shuffled = photos.OrderBy(_ => rng.Next()).ToList();
            Assert.Equal(expected, GalleryLayout.Build(shuffled, 6).SelectMany(r => r.Photos.Select(p => (r.Index, p.RemoteId))));
        }
    }
}
