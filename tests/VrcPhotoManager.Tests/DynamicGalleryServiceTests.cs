using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

[Collection(WpfCollection.Name)]
public sealed class DynamicGalleryServiceTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly FakeSlotHost _host = new();
    private readonly Videos _videos = new();
    private readonly string _small = Path.Combine(Path.GetTempPath(), $"vpm-small-{Guid.NewGuid():N}");
    private readonly HashSet<string> _noSource = [], _light = [];
    private DateTime _now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
    private int _renders;

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_small)) Directory.Delete(_small, true);
    }

    private sealed class Videos : IVideoHost, IVideoEncoder
    {
        public List<string> Names { get; } = [];
        public bool Fail { get; set; }
        public string BaseUrl => "https://photos.example.com";
        public Task CheckAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<PublishedFile> PublishAsync(string name, string path, CancellationToken ct)
        {
            if (Fail) throw new GalleryPublishException("no");
            Names.Add(name);
            return Task.FromResult(new PublishedFile(name, $"{BaseUrl}/{name}", 3));
        }
        public Task DeleteAsync(string remoteId, CancellationToken ct) => Task.CompletedTask;
        public async Task EncodeAsync(IAsyncEnumerable<byte[]> frames, int crf, string path, CancellationToken ct)
        {
            await foreach (var _ in frames.WithCancellation(ct)) { }
            File.WriteAllBytes(path, [1, 2, 3]);
        }
    }

    private Task<BitmapSource?> Render(Photo photo, CancellationToken ct)
    {
        _renders++;
        if (_noSource.Contains(photo.RemoteId!)) return Task.FromResult<BitmapSource?>(null);
        int w = photo.UploadedWidth!.Value, h = photo.UploadedHeight!.Value;
        var pixels = new byte[w * h * 4];
        Array.Fill(pixels, _light.Contains(photo.RemoteId!) ? (byte)200 : (byte)0);
        var bmp = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4); made.Freeze(); return made; });
        bmp.Freeze();
        return Task.FromResult<BitmapSource?>(bmp);
    }

    private DynamicGalleryService Service() => new(_db.Photos, _host, Render, new VideoOutput(_videos, _videos), _small, TimeSpan.Zero, () => _now);

    private void Add(string id, int minute, int year = 2024) =>
        _db.AddUploadedPhoto(id, $"VRChat_{year}-03-01_12-{minute:D2}-00.000_1920x1080.png", rating: "general", uploadedW: 1024, uploadedH: 576);

    [Fact]
    public async Task APhotoVrcdnCannotServe_IsNotCountedAsNew()
    {
        await SetUp();
        Add("shown", 1);
        await Publish();
        _db.AddUploadedPhoto("lost", uploadedW: null, uploadedH: null);
        var changes = GalleryChanges.Find(_db.Photos, "usr_self")!;
        Assert.False(changes.Any);
        Assert.Equal(1, changes.UnreadableCount);
        Assert.Equal(GalleryChanges.Unreadable, changes.LeftOut["lost"]);
    }

    private async Task SetUp() => await Service().SetUpAsync(DynamicState.Create(GalleryBuilding.Default, "b", "p"), new Progress<string>(), default);

    private Task<DynamicPublishResult> Publish(int max = 2, params string[] hide) =>
        Service().PublishAsync(new(GalleryPhotos.AllRatings.ToHashSet(), max, "usr_self", 24, hide.ToHashSet()), new Progress<string>(), default);

    private DynamicState State => DynamicState.Load(_db.Photos)!;
    private JsonElement List(int layout) => JsonDocument.Parse(_host.Files[$"gallery_list_{DynamicState.ListSlot(layout):00}.json"]).RootElement;
    private int Newest => JsonDocument.Parse(_host.Files[DynamicGalleryService.NewestFileName]).RootElement.GetProperty("layout").GetInt32();

    /// <summary>Photo id to room and frame, the hall left out.</summary>
    private Dictionary<string, (int, int)> Shown(int layout) => List(layout).GetProperty("rooms").EnumerateArray()
        .Where(r => r.GetProperty("index").GetInt32() != 153)
        .SelectMany(r => r.GetProperty("photos").EnumerateArray().Select(p => (p.GetProperty("id").GetString()!, r.GetProperty("index").GetInt32(), p.GetProperty("frame").GetInt32())))
        .ToDictionary(x => x.Item1, x => (x.Item2, x.Item3));

    private static string Id(string remote) => DynamicLayout.ShortId(remote);

    [Fact]
    public async Task First_WritesFilesBeforeLists_AndTheNewestLast()
    {
        await SetUp();
        for (int i = 0; i < 4; i++) Add($"r{i}", i);
        var result = await Publish();
        Assert.Equal((4, 4, 0, 0, true), (result.Photos, result.Added, result.Removed, result.WithoutFile, result.NewLayout));
        Assert.Equal(DynamicGalleryService.NewestFileName, _host.Writes[^1]);
        Assert.Equal(["gallery_list_01.json", "gallery_review.json"], _host.Writes.SkipLast(1).TakeLast(2));
        Assert.All(_host.Writes.SkipLast(3), w => Assert.EndsWith(".bin", w));
        Assert.Equal(1, Newest);
        Assert.Equal(3, _videos.Names.Count); // two rooms and the hall
        foreach (var f in List(1).GetProperty("files").EnumerateArray())
        {
            byte[] file = _host.Files[$"photos_{f.GetProperty("number").GetInt32():000}.bin"];
            Assert.Equal((f.GetProperty("version").GetInt32(), f.GetProperty("bytes").GetInt64()), (RoomFile.Version(file)!.Value, (long)file.Length));
        }
    }

    [Fact]
    public async Task AChange_SortsANewLayout_AndMovesNothingInTheOldOne()
    {
        await SetUp();
        for (int i = 0; i < 6; i++) Add($"r{i}", i);
        await Publish();
        var before = Shown(1);
        Add("new", 0);                                  // the earliest: every later photo shifts in the sorted layout
        await Publish(2, "r3");

        Assert.Equal(2, Newest);
        var old = Shown(1);
        Assert.DoesNotContain(Id("r3"), old.Keys);
        Assert.Equal(before[Id("r3")], old[Id("new")]);   // the gap in a room of its world
        foreach (string id in new[] { "r0", "r1", "r2", "r4", "r5" }) Assert.Equal(before[Id(id)], old[Id(id)]);
        Assert.NotEqual(before, Shown(2));
        Assert.All(List(1).GetProperty("rooms").EnumerateArray().SelectMany(r => r.GetProperty("photos").EnumerateArray()),
            p => Assert.True(p.TryGetProperty("file", out _) && p.TryGetProperty("video", out _)));
    }

    [Fact]
    public async Task ANewPhoto_KeepsTheTimeItCame_TheFirstOnesHaveNone()
    {
        await SetUp();
        for (int i = 0; i < 4; i++) Add($"r{i}", i);
        await Publish();
        Dictionary<string, string?> Added() => List(Newest).GetProperty("rooms").EnumerateArray().SelectMany(r => r.GetProperty("photos").EnumerateArray())
            .GroupBy(p => p.GetProperty("id").GetString()!).ToDictionary(g => g.Key, g => g.First().TryGetProperty("added", out var a) ? a.GetString() : null);
        Assert.All(Added().Values, Assert.Null);

        _now = _now.AddDays(1);
        Add("new", 30);
        await Publish();
        _now = _now.AddDays(1);
        Add("newer", 31);
        await Publish();
        var added = Added();
        Assert.Equal(("2026-12-29T12:00:00", "2026-12-30T12:00:00", null), (added[Id("new")], added[Id("newer")], added[Id("r0")]));

        await Publish(2, "new");                        // taken out, and back later: seen before
        _now = _now.AddDays(1);
        await Publish();
        Assert.Equal("2026-12-29T12:00:00", Added()[Id("new")]);

        // r0 is cropped and uploaded again: another remote id, the same photo
        long photo = _db.Photos.GetGalleryCandidates().Single(p => p.RemoteId == "r0").Id;
        _db.Photos.MarkPendingReupload(photo, "r0");
        await Publish();
        _db.Photos.SyncRemoteMatches([("vrchat_20240301_120000000_1920x1080.png", "r0b", "png", 10), ("x", "r0", "png", 10)], "example");
        await Publish();
        added = Added();
        Assert.True(added.ContainsKey(Id("r0b")));
        Assert.Null(added[Id("r0b")]);
    }

    [Fact]
    public async Task Unchanged_KeepsTheLayoutAndTheFiles()
    {
        await SetUp();
        for (int i = 0; i < 4; i++) Add($"r{i}", i);
        await Publish();
        _host.Writes.Clear();
        var result = await Publish();
        Assert.False(result.NewLayout);
        Assert.Equal((0, 0), (result.FilesWritten, result.VideosWritten));
        Assert.Equal(["gallery_list_01.json", "gallery_review.json", DynamicGalleryService.NewestFileName], _host.Writes);
        Assert.Equal(1, Newest);
    }

    [Fact]
    public async Task AFileInAnyLiveList_IsNotOverwritten_UntilTheLayoutIsAWeekOld()
    {
        await SetUp();
        for (int i = 0; i < 4; i++) Add($"r{i}", i);
        await Publish();
        var first = State.Layouts[0].Photos.Select(p => p.File!.Value).ToHashSet();
        Add("new", 0);
        await Publish();
        Assert.All(first, f => Assert.Equal(1, State.Files[f].Version));
        _now = _now.AddDays(8);
        Add("newer", 30);
        await Publish();
        Assert.Equal([3], State.Layouts.Select(l => l.Number));
    }

    [Fact]
    public async Task SmallPhotos_AreKept_SoAnUpdateOpensOnlyNewOriginals()
    {
        await SetUp();
        for (int i = 0; i < 4; i++) Add($"r{i}", i);
        _videos.Fail = true;                            // videos do open every original of their room
        await Publish();
        Assert.Equal(4, Directory.GetFiles(_small, "*.png").Length);
        _noSource.UnionWith(["r0", "r1", "r2", "r3"]);
        Add("r9", 40);
        Assert.Equal(0, (await Publish()).WithoutFile);
    }

    [Fact]
    public async Task Brightening_MakesOnlyTheFilesOfDarkPhotosAgain()
    {
        await SetUp();
        for (int i = 0; i < 4; i++) Add($"r{i}", i);
        _light.UnionWith(["r2", "r3"]);
        await Publish(2);
        Task<DynamicPublishResult> Bright() => Service().PublishAsync(new(GalleryPhotos.AllRatings.ToHashSet(), 2, "usr_self", 24, new HashSet<string>(), BrightenDark: true), new Progress<string>(), default);
        var result = await Bright();
        Assert.False(result.NewLayout);
        Assert.InRange(result.FilesWritten, 1, 2); // the room of r0 and r1, and the hall when one of them hangs there
        Assert.Equal(result.FilesWritten, result.VideosWritten);
        Assert.Equal((0, 0), ((await Bright()) is var again ? (again.FilesWritten, again.VideosWritten) : default));
    }

    [Fact]
    public async Task FailedVideos_LeaveTheSmallPhotos()
    {
        await SetUp();
        Add("r0", 0);
        _videos.Fail = true;
        var result = await Publish();
        Assert.Equal((2, 0), (result.VideosFailed, result.VideosWritten));
        var photo = List(1).GetProperty("rooms")[0].GetProperty("photos")[0];
        Assert.True(photo.TryGetProperty("file", out _));
        Assert.False(photo.TryGetProperty("video", out _));
    }

    [Fact]
    public async Task ListWriteFails_TheNextRunFinishes_WithoutNewFiles()
    {
        await SetUp();
        Add("r0", 0);
        _host.FailWrite = "gallery_list_01.json";
        await Assert.ThrowsAsync<GalleryPublishException>(() => Publish());
        _host.FailWrite = null;
        var result = await Publish();
        Assert.Equal((0, 0), (result.FilesWritten, result.VideosWritten));
        Assert.Equal(1, Newest);
        Assert.Single(Shown(1));
    }

    [Fact]
    public async Task RemovedInVrChat_LeavesTheGallery_UntilPutBack()
    {
        await SetUp();
        for (int i = 0; i < 3; i++) Add($"r{i}", i);
        await Publish();
        long id = _db.Photos.GetGalleryCandidates().Single(p => p.RemoteId == "r1").Id;
        _db.Photos.SetGalleryDecision([id], GalleryDecision.Remove, _now);
        Assert.Equal(1, (await Publish()).Removed);
        Assert.All(new[] { 1, Newest }, n => Assert.DoesNotContain(Id("r1"), Shown(n).Keys));
        _db.Photos.SetGalleryDecision([id], GalleryDecision.Approve, _now);
        await Publish();
        Assert.Contains(Id("r1"), Shown(Newest).Keys);
    }

    [Fact]
    public async Task BuildingFile_HasEveryAddress()
    {
        await SetUp();
        var root = JsonDocument.Parse(GalleryBuildingFile.Serialize(State, "https://photos.example.com", "Owner")).RootElement;
        int Count(string name) => root.GetProperty(name).GetArrayLength();
        Assert.Equal((16, 4, 300, 1000, 6), (Count("lists"), Count("overviews"), Count("files"), Count("videos"), Count("courts")));
        Assert.Equal("https://photos.example.com/p-0007.mp4", root.GetProperty("videos")[7].GetString());
        Assert.Equal("Owner", root.GetProperty("owner").GetString());
    }

    private Task<DynamicPublishResult> PublishWithReview() =>
        Service().PublishAsync(new(GalleryPhotos.AllRatings.ToHashSet(), 30, "usr_self", null, new HashSet<string>(), Review: true), new Progress<string>(), default);

    [Fact]
    public async Task Review_NewPhotosWait_UntilApprovedOrRejected()
    {
        await SetUp();
        Add("old", 0);
        Assert.Equal((1, 0), ((await PublishWithReview()) is var first ? (first.Photos, first.Waiting) : default)); // nothing to compare with yet
        Add("yes", 1); Add("no", 2);
        Assert.Equal(2, (await PublishWithReview()).Waiting);

        JsonElement Review() => JsonDocument.Parse(_host.Files["gallery_review.json"]).RootElement;
        Assert.Equal([Id("yes"), Id("no")], Review().GetProperty("photos").EnumerateArray().Select(p => p.GetProperty("id").GetString()));
        for (int n = 1; n <= Newest; n++) Assert.Equal([Id("old")], Shown(n).Keys);
        string file = $"review_{Review().GetProperty("file").GetProperty("number").GetInt32()}.bin";
        long waitingBytes = _host.Files[file].Length;

        long Row(string id) => _db.Photos.GetGalleryCandidates().Single(p => p.RemoteId == id).Id;
        _db.Photos.SetGalleryDecision([Row("yes")], GalleryDecision.Approve, _now);
        _db.Photos.SetGalleryDecision([Row("no")], GalleryDecision.Reject, _now);
        Assert.Equal(0, (await PublishWithReview()).Waiting);
        Assert.Equal(new HashSet<string> { Id("old"), Id("yes") }, Shown(Newest).Keys.ToHashSet());
        Assert.Empty(Review().GetProperty("photos").EnumerateArray());
        Assert.True(_host.Files[file].Length < waitingBytes / 100); // the rejected photo is not online any more
    }

    [Fact]
    public async Task KnownPhotographersOnly_LeavesOutTheRest()
    {
        await SetUp();
        Add("unknown", 0); Add("named", 1);
        _db.Photos.SetInfoOverrides([_db.Photos.GetGalleryCandidates().Single(p => p.RemoteId == "named").Id], new(Photographer: new("PhotographerA")));
        GallerySettings.Save(_db.Photos, GallerySettings.Default with { KnownPhotographersOnly = true });
        await Publish();
        Assert.Equal([Id("named")], Shown(Newest).Keys);
    }
}
