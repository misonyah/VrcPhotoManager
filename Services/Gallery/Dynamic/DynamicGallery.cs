using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>A numbered file at a fixed address. Key names its content, so the same content is never written twice; Held lists
/// the remote ids it really holds, in entry order (a photo whose original is missing is left out).</summary>
public sealed record DynamicFile(GallerySlot? Slot, int Version, long Bytes, string? Key, IReadOnlyList<string> Held)
{
    public static readonly DynamicFile Empty = new(null, 0, 0, null, []);
}

/// <summary>A photo's place in a room video: pixels from the top left, and whether it lies turned by 90 degrees.</summary>
public sealed record VideoPlace(string RemoteId, int X, int Y, int W, int H, bool Turned);

/// <summary>A room video at a numbered address. LastUsed is the newest revision whose lists named it.</summary>
public sealed record DynamicVideo(int Number, string Key, IReadOnlyList<VideoPlace> Places, int LastUsed);

/// <summary>A photo's place in the overview: the atlas and its pixels there, from the top left.</summary>
public sealed record OverviewTile(string RemoteId, int Atlas, int X, int Y, int W, int H);

/// <summary>Where a photo hangs in one layout and which files show it: numbers of a room file and a video, or null.</summary>
public sealed record HungPhoto(string RemoteId, int Room, int Frame, int? File, int? Video);

/// <summary>A layout some world instance may be showing. Its number never changes; what hangs in it is updated in place.</summary>
public sealed record InstanceLayout(int Number, DateTime CreatedUtc, IReadOnlyList<int?> WingYears, IReadOnlyList<HungPhoto> Photos);

/// <summary>Everything the app remembers about the dynamic gallery, kept as one setting. The addresses are built into the
/// world: losing this means uploading the world again. Layouts holds those still in use, oldest first. FirstShown: when (UTC) each
/// photo, by its id in this app, hung for the first time; the earliest date for those from before this was kept.</summary>
public sealed record DynamicState(
    string BuildingId, IReadOnlyList<int> Courts, GallerySlot? Newest, IReadOnlyList<GallerySlot?> Lists, IReadOnlyList<DynamicFile> Overviews,
    IReadOnlyList<DynamicFile> Files, string VideoPrefix, int NextVideo, IReadOnlyList<DynamicVideo> Videos,
    int Revision, IReadOnlyList<InstanceLayout> Layouts, GallerySlot? ReviewList, IReadOnlyList<DynamicFile> ReviewFiles,
    IReadOnlyDictionary<long, DateTime>? FirstShown = null, GallerySlot? ProfileList = null, string? PublishedProfiles = null,
    IReadOnlyDictionary<int, int>? LastNumbers = null, IReadOnlyDictionary<int, string>? ListKeys = null)
{
    /// <summary>List and overview addresses of one profile.</summary>
    public const int ListSlots = 16;
    public const int OverviewSlots = 4;
    /// <summary>A layout's number says whose it is: profile slot * NumberStep + a number that counts up. So the main gallery
    /// (slot 0) keeps the numbers and addresses it had before there were profiles.</summary>
    public const int NumberStep = 1_000_000;
    public const int FileSlots = 600;
    /// <summary>Two files with the photos waiting for approval, written in turn.</summary>
    public const int ReviewSlots = 2;
    /// <summary>Numbered video addresses built into the world.</summary>
    public const int VideoNumbers = 1000;
    public static readonly TimeSpan LayoutLife = TimeSpan.FromDays(7);

    [JsonIgnore] public GalleryBuilding Building => new(Courts);
    [JsonIgnore] public int MissingSlots => (Newest is null ? 1 : 0) + (ReviewList is null ? 1 : 0) + (ProfileSlots > 1 && ProfileList is null ? 1 : 0) + Lists.Count(l => l is null)
        + Overviews.Concat(Files).Concat(ReviewFiles).Count(f => f.Slot is null);
    [JsonIgnore] public bool Ready => MissingSlots == 0;
    /// <summary>How many profiles the addresses are enough for: one in a gallery set up before there were profiles.</summary>
    [JsonIgnore] public int ProfileSlots => Lists.Count / ListSlots;
    [JsonIgnore] public int FilesInUse => Layouts.SelectMany(l => l.Photos).Select(p => p.File).OfType<int>().Distinct().Count();

    public static DynamicState Create(GalleryBuilding building, string buildingId, string videoPrefix) => new(
        buildingId, building.Courts, null, new GallerySlot?[ListSlots * GalleryProfiles.Slots], [.. Enumerable.Repeat(DynamicFile.Empty, OverviewSlots * GalleryProfiles.Slots)],
        [.. Enumerable.Repeat(DynamicFile.Empty, FileSlots)], videoPrefix, 0, [], 0, [],
        null, [.. Enumerable.Repeat(DynamicFile.Empty, ReviewSlots)]);

    /// <summary>With empty places for the addresses that profiles need. What is there keeps its place. SetUpAsync fills them;
    /// the world has to be uploaded once afterwards.</summary>
    public DynamicState Grown() => this with
    {
        Lists = [.. Lists, .. new GallerySlot?[Math.Max(0, ListSlots * GalleryProfiles.Slots - Lists.Count)]],
        Overviews = [.. Overviews, .. Enumerable.Repeat(DynamicFile.Empty, Math.Max(0, OverviewSlots * GalleryProfiles.Slots - Overviews.Count))],
        Files = [.. Files, .. Enumerable.Repeat(DynamicFile.Empty, Math.Max(0, FileSlots - Files.Count))],
    };

    public static int ProfileOf(int layout) => layout / NumberStep;

    /// <summary>The list address of a layout. A later layout of its profile takes it over after ListSlots publishes.</summary>
    public static int ListSlot(int layout) => ProfileOf(layout) * ListSlots + layout % NumberStep % ListSlots;

    /// <summary>What new instances see of a profile, or null.</summary>
    public InstanceLayout? NewestOf(int profile) => Layouts.Where(l => ProfileOf(l.Number) == profile).MaxBy(l => l.Number);

    /// <summary>The remote ids the gallery shows now, in any profile.</summary>
    public HashSet<string> ShownNow() => Layouts.GroupBy(l => ProfileOf(l.Number)).SelectMany(g => g.MaxBy(l => l.Number)!.Photos)
        .Select(p => p.RemoteId).ToHashSet(StringComparer.Ordinal);

    /// <summary>A profile's next layout number. Numbers are never used again, also after the profile was hidden or replaced.</summary>
    public int NextNumber(int profile) => Math.Max(Math.Max(NewestOf(profile)?.Number ?? 0, LastNumbers?.GetValueOrDefault(profile) ?? 0), profile * NumberStep) + 1;

    public string VideoName(int number) => $"{VideoPrefix}-{number:0000}.mp4";

    /// <summary>A profile's layouts to keep up to date when a new one is added: young enough, and few enough that each keeps
    /// its own list address.</summary>
    public IReadOnlyList<InstanceLayout> StillInUse(DateTime utcNow, int profile = GalleryProfiles.Main) =>
        [.. Layouts.Where(l => ProfileOf(l.Number) == profile && utcNow - l.CreatedUtc < LayoutLife).OrderBy(l => l.Number).TakeLast(ListSlots - 1)];

    /// <summary>The photos a decision from the world may be about: removing needs one that hangs in a layout, approving or
    /// rejecting one that waits in the review room.</summary>
    public IEnumerable<string> Decidable(GalleryDecision decision) => decision == GalleryDecision.Remove
        ? Layouts.SelectMany(l => l.Photos).Select(p => p.RemoteId).Distinct()
        : decision == GalleryDecision.Default ? [] : ReviewFiles.SelectMany(f => f.Held);

    /// <summary>A room file nobody shows any more, or null.</summary>
    public int? FreeFile(IEnumerable<InstanceLayout> inUse, IReadOnlySet<int> taken)
    {
        var busy = inUse.SelectMany(l => l.Photos).Select(p => p.File).OfType<int>().ToHashSet();
        return Files.Index().Where(f => !busy.Contains(f.Index) && !taken.Contains(f.Index)).OrderBy(f => f.Item.Version).Select(f => (int?)f.Index).FirstOrDefault();
    }

    /// <summary>The number for a new video: never used ones first, since a cache can't hold those; then the one unused for
    /// longest, or null.</summary>
    public int? FreeVideo(IEnumerable<InstanceLayout> inUse)
    {
        if (NextVideo < VideoNumbers) return NextVideo;
        var busy = inUse.SelectMany(l => l.Photos).Select(p => p.Video).OfType<int>().ToHashSet();
        return Videos.Where(v => !busy.Contains(v.Number)).OrderBy(v => v.LastUsed).ThenBy(v => v.Number).Select(v => (int?)v.Number).FirstOrDefault();
    }

    public static DynamicState? Load(PhotoRepository repo) =>
        repo.GetStringSetting(SettingsKeys.GalleryDynamicState) is { Length: > 0 } json ? JsonSerializer.Deserialize<DynamicState>(json) : null;

    public void Save(PhotoRepository repo) => repo.SetStringSetting(SettingsKeys.GalleryDynamicState, JsonSerializer.Serialize(this));
}

/// <summary>The list one layout's instances read, format 2.0. Never add avatars, paths, ratings, VRCDN
/// ids or any person except the photographer's display name.</summary>
public static class DynamicList
{
    public const string FormatName = "vrc-photo-gallery-live";
    public const string FormatVersion = "2.0";

    /// <summary>Local time without offset.</summary>
    private static string FormatDate(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Doc(string Format, string FormatVersion, string Building, int Layout, int Revision, IReadOnlyList<int> Wings,
        FileRef? Overview, IReadOnlyList<FileRef> Files, IReadOnlyList<Room> Rooms);
    private sealed record FileRef(int Number, int Version, long Bytes);
    private sealed record Room(int Index, string Title, IReadOnlyList<Photo> Photos);

    /// <summary>File: number, entry. Tile: atlas, x, y, w, h. Video: number, frame, x, y, w, h, turned (0 or 1).</summary>
    private sealed record Photo(int Frame, string Id, int Width, int Height, string World, string Date, string? Added, string? Photographer, string? Caption,
        int[]? File, int[]? Tile, int[]? Video);

    private sealed record ReviewDoc(string Format, string FormatVersion, string Building, int Revision, int Waiting, FileRef? File, IReadOnlyList<ReviewPhoto> Photos);
    private sealed record ReviewPhoto(int Frame, int Entry, string Id, int Width, int Height, string World, string Date, string? Photographer, string? Caption);

    /// <summary>What hangs in the review room, which only the owner's client loads.</summary>
    /// <param name="waiting">How many photos wait in all; the room shows the oldest.</param>
    public static string SerializeReview(DynamicState state, int? file, IReadOnlyDictionary<string, GalleryCandidate> info, int waiting, int revision) =>
        JsonSerializer.Serialize(new ReviewDoc("vrc-photo-gallery-review", FormatVersion, state.BuildingId, revision, waiting,
            file is int n ? new FileRef(n, state.ReviewFiles[n].Version, state.ReviewFiles[n].Bytes) : null,
            file is not int f ? [] : [.. state.ReviewFiles[f].Held.Select((id, i) =>
            {
                var c = info[id];
                return new ReviewPhoto(i, i, DynamicLayout.ShortId(id), c.Width, c.Height, c.Photo.World?.Trim() ?? "", FormatDate(c.Photo.Captured),
                    c.Photo.Photographer, c.Photo.Caption);
            })]), Options);

    /// <param name="info">What is known now about every photo that may be shown, with its full size.</param>
    public static string Serialize(DynamicState state, InstanceLayout layout, IReadOnlyDictionary<string, GalleryCandidate> info,
        int? overview, IReadOnlyList<OverviewTile> tiles, int revision)
    {
        var tileOf = tiles.ToDictionary(t => t.RemoteId, StringComparer.Ordinal);
        var videos = state.Videos.ToDictionary(v => v.Number);
        var wingOf = Enumerable.Range(0, state.Courts.Count).SelectMany(w => Enumerable.Repeat(w, state.Building.RoomsIn(w))).ToArray();
        FileRef Ref(int number, DynamicFile f) => new(number, f.Version, f.Bytes);

        return JsonSerializer.Serialize(new Doc(FormatName, FormatVersion, state.BuildingId, layout.Number, revision,
            [.. layout.WingYears.Select(y => y ?? 0)], overview is int o ? Ref(o, state.Overviews[o]) : null,
            [.. layout.Photos.Select(p => p.File).OfType<int>().Distinct().Order().Select(n => Ref(n, state.Files[n]))],
            [.. layout.Photos.GroupBy(p => p.Room).OrderBy(g => g.Key).Select(g => new Room(g.Key,
                g.Key == state.Building.Hall ? "" : GalleryLayout.Title(layout.WingYears[wingOf[g.Key]] ?? 0, g.OrderBy(p => p.Frame).Select(p => info[p.RemoteId].Photo.World)),
                [.. g.OrderBy(p => p.Frame).Select(p =>
                {
                    var c = info[p.RemoteId];
                    int entry = p.File is int f ? state.Files[f].Held.Index().Where(h => h.Item == p.RemoteId).Select(h => h.Index).FirstOrDefault(-1) : -1;
                    var place = p.Video is int v ? videos[v].Places.Index().FirstOrDefault(x => x.Item.RemoteId == p.RemoteId) : default;
                    return new Photo(p.Frame, DynamicLayout.ShortId(p.RemoteId), c.Width, c.Height, c.Photo.World?.Trim() ?? "",
                        FormatDate(c.Photo.Captured),
                        state.FirstShown is { } first && first.TryGetValue(c.Photo.PhotoId, out var since) && since > DateTime.MinValue ? FormatDate(since) : null,
                        c.Photo.Photographer, c.Photo.Caption,
                        entry < 0 ? null : [p.File!.Value, entry],
                        tileOf.TryGetValue(p.RemoteId, out var t) ? [t.Atlas, t.X, t.Y, t.W, t.H] : null,
                        place.Item is { } at ? [p.Video!.Value, place.Index, at.X, at.Y, at.W, at.H, at.Turned ? 1 : 0] : null);
                })]))]), Options);
    }
}
