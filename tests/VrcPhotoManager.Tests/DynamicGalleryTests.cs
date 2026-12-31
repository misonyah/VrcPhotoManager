using System.Text.Json;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

public class DynamicGalleryTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    private static DynamicState State() => DynamicState.Create(GalleryBuilding.Default, "building", "prefix");

    private static InstanceLayout Layout(int number, double daysOld, params HungPhoto[] photos) =>
        new(number, Now.AddDays(-daysOld), [2026, null, null, null, null, null], photos);

    [Fact]
    public void LayoutsInUse_AreYoung_AndKeepTheirOwnListAddress()
    {
        var state = State() with { Layouts = [.. Enumerable.Range(1, 20).Select(n => Layout(n, n < 3 ? 8 : 1))] };
        var inUse = state.StillInUse(Now);
        Assert.Equal(Enumerable.Range(6, 15), inUse.Select(l => l.Number));
        Assert.Equal(16, inUse.Select(l => l.Number).Append(21).Select(DynamicState.ListSlot).Distinct().Count());
    }

    [Fact]
    public void AFileInUse_IsNeverOverwritten()
    {
        var inUse = new[] { Layout(1, 1, new HungPhoto("a", 0, 0, 0, null)) };
        Assert.Equal(2, State().FreeFile(inUse, new HashSet<int> { 1 }));
        Assert.Null(State().FreeFile(inUse, Enumerable.Range(1, DynamicState.FileSlots - 1).ToHashSet()));
    }

    [Fact]
    public void VideoNumbers_AreFresh_ThenTheLongestUnused()
    {
        var state = State();
        Assert.Equal(0, state.FreeVideo([]));
        var full = state with { NextVideo = 1000, Videos = [new(4, "k", [], 9), new(5, "k", [], 2), new(6, "k", [], 1)] };
        Assert.Equal(5, full.FreeVideo([Layout(1, 1, new HungPhoto("a", 0, 0, null, 6))]));
    }

    [Fact]
    public void List_NamesFileTileAndVideo_AndNothingPrivate()
    {
        var files = State().Files.ToArray();
        files[7] = new DynamicFile(null, 3, 1234, "k", ["x", "remote-a"]);
        var state = State() with { Files = files, Videos = [new(12, "k", [new("remote-a", 1, 2, 3, 4, true)], 1)] };
        var layout = Layout(5, 0, new HungPhoto("remote-a", 1, 4, 7, 12));
        var info = new Dictionary<string, GalleryCandidate>
        {
            ["remote-a"] = new(new LayoutPhoto(1, "remote-a", new DateTime(2026, 5, 6, 7, 8, 9), "Example World", "wrld_x", "general", "Someone"), 2048, 1152),
        };
        string json = DynamicList.Serialize(state, layout, info, null, [new OverviewTile("remote-a", 1, 10, 20, 124, 70)], 9);
        Assert.DoesNotContain("remote-a", json);
        Assert.DoesNotContain("wrld_", json);
        Assert.DoesNotContain("general", json);
        var root = JsonDocument.Parse(json).RootElement;
        Assert.Equal((5, 9), (root.GetProperty("layout").GetInt32(), root.GetProperty("revision").GetInt32()));
        Assert.Equal(3, root.GetProperty("files")[0].GetProperty("version").GetInt32());
        var room = root.GetProperty("rooms")[0];
        Assert.Equal("2026 · Example World", room.GetProperty("title").GetString());
        var photo = room.GetProperty("photos")[0];
        int[] Ints(string name) => [.. photo.GetProperty(name).EnumerateArray().Select(e => e.GetInt32())];
        Assert.Equal(4, photo.GetProperty("frame").GetInt32());
        Assert.Equal([7, 1], Ints("file"));
        Assert.Equal([1, 10, 20, 124, 70], Ints("tile"));
        Assert.Equal([12, 0, 1, 2, 3, 4, 1], Ints("video"));
    }

    [Fact]
    public void State_SurvivesSaving()
    {
        var state = State() with { Layouts = [Layout(1, 0, new HungPhoto("a", 0, 0, 0, null))], Newest = new GallerySlot("id", "https://example.com/newest.txt") };
        var again = JsonSerializer.Deserialize<DynamicState>(JsonSerializer.Serialize(state))!;
        Assert.Equal(state.MissingSlots, again.MissingSlots);
        Assert.Equal([2026, null, null, null, null, null], again.Layouts[0].WingYears);
        Assert.Equal(state.Layouts[0].Photos, again.Layouts[0].Photos);
    }
}
