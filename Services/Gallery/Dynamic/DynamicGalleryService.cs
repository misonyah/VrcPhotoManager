using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

public sealed record DynamicPublishOptions(IReadOnlySet<string> Ratings, int MaxPerRoom, string? SelfUserId, int? VideoCrf, IReadOnlySet<string> Hide, bool Review = false,
    bool BrightenDark = false);

public sealed record DynamicPublishResult(int Photos, int Added, int Removed, int FilesWritten, int VideosWritten, int VideosFailed,
    int ListsWritten, int NoRoom, int WithoutFile, bool NewLayout, int Waiting);

/// <summary>Creates the dynamic gallery's addresses and publishes to them. Files and videos go first and are checked, then the
/// lists, then the number of the newest layout, so nothing ever names a file that isn't there. The state is saved after every
/// step: a stopped run continues where it left off.</summary>
/// <param name="smallFolder">Keeps every photo at 512 px, so an update doesn't open all originals again.</param>
public sealed class DynamicGalleryService(PhotoRepository photos, ISlotHost host, Func<Photo, CancellationToken, Task<BitmapSource?>> renderPhoto,
    VideoOutput? video, string smallFolder, TimeSpan createDelay, Func<DateTime>? utcNow = null)
{
    public const int SmallSide = 512;
    public const int TileWidth = 128;
    public const string NewestFileName = "gallery_newest.json";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, DateTime Written), bool> Dark = new();
    private bool _brighten;
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);

    /// <summary>Creates every address that doesn't exist yet, one at a time.</summary>
    public async Task<DynamicState> SetUpAsync(DynamicState state, IProgress<string> progress, CancellationToken ct)
    {
        int total = state.MissingSlots, done = 0;
        async Task<GallerySlot> Create(string name)
        {
            if (done > 0) await Task.Delay(createDelay, ct); // GitHub limits how fast one account may create things
            progress.Report($"Creating gallery address {++done} of {total}…");
            return await host.CreateAsync(name, ct);
        }

        if (state.Newest is null) { state = state with { Newest = await Create(NewestFileName) }; state.Save(photos); }
        for (int i = 0; i < state.Lists.Count; i++)
            if (state.Lists[i] is null) { state = state with { Lists = With(state.Lists, i, await Create($"gallery_list_{i:00}.json")) }; state.Save(photos); }
        if (state.ReviewList is null) { state = state with { ReviewList = await Create("gallery_review.json") }; state.Save(photos); }
        for (int i = 0; i < state.ReviewFiles.Count; i++)
            if (state.ReviewFiles[i].Slot is null)
            {
                state = state with { ReviewFiles = With(state.ReviewFiles, i, state.ReviewFiles[i] with { Slot = await Create($"review_{i}.bin") }) };
                state.Save(photos);
            }
        for (int i = 0; i < state.Overviews.Count; i++)
            if (state.Overviews[i].Slot is null)
            {
                state = state with { Overviews = With(state.Overviews, i, state.Overviews[i] with { Slot = await Create($"overview_{i}.bin") }) };
                state.Save(photos);
            }
        for (int i = 0; i < state.Files.Count; i++)
            if (state.Files[i].Slot is null)
            {
                state = state with { Files = With(state.Files, i, state.Files[i] with { Slot = await Create($"photos_{i:000}.bin") }) };
                state.Save(photos);
            }
        return state;
    }

    public async Task<DynamicPublishResult> PublishAsync(DynamicPublishOptions o, IProgress<string> progress, CancellationToken ct)
    {
        var state = DynamicState.Load(photos) is { Ready: true } s ? s : throw new InvalidOperationException("Set up the dynamic gallery first.");
        if (o.VideoCrf is not null && video is null) throw new InvalidOperationException("Set up Cloudflare R2 and ffmpeg in Settings first: sharp photos are sent as videos.");
        _brighten = o.BrightenDark;
        var building = state.Building;
        var info = GalleryPhotos.Candidates(photos, o.Ratings, o.SelfUserId, markOwn: true).Where(c => !o.Hide.Contains(c.Photo.RemoteId))
            .ToDictionary(c => c.Photo.RemoteId, StringComparer.Ordinal);
        var rows = photos.GetGalleryCandidates().ToDictionary(p => p.Id);
        var now = _now();
        var inUse = state.StillInUse(now).ToList();
        var last = state.Layouts.MaxBy(l => l.Number);
        var shownBefore = last?.Photos.Select(p => p.RemoteId).ToHashSet(StringComparer.Ordinal) ?? [];

        // With review, a photo the gallery doesn't show yet waits for the user's approval. The first publish shows everything.
        var everything = info;
        var waiting = o.Review && last is not null
            ? info.Values.Where(c => !shownBefore.Contains(c.Photo.RemoteId) && rows[c.Photo.PhotoId].GalleryApprovedAt is null)
                .OrderBy(c => c.Photo.Captured).ThenBy(c => c.Photo.RemoteId, StringComparer.Ordinal).ToList()
            : [];
        if (waiting.Count > 0) info = info.Where(c => !waiting.Contains(c.Value)).ToDictionary(StringComparer.Ordinal);

        // The sorted layout: what a new instance shows.
        var sorted = DynamicLayout.Place(GalleryLayout.Build(info.Values.Select(c => c.Photo), Math.Min(o.MaxPerRoom, GalleryBuilding.PhotosPerRoom)), building);
        var contents = sorted.Rooms.Select(r => (r.Room, r.Photos)).ToList();
        var hall = DynamicLayout.HallPhotos(sorted.WingYears, info.Values);
        if (hall.Count > 0) contents.Add((building.Hall, hall));

        int filesWritten = 0, videosWritten = 0, videosFailed = 0;

        // Room files and videos of the sorted layout, each kept when its content exists already.
        var fileOf = new Dictionary<int, int>();
        var videoOf = new Dictionary<int, int>();
        for (int i = 0; i < contents.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (room, hung) = contents[i];
            string at = $"Room {i + 1} of {contents.Count}";

            var looks = await LooksAsync(hung.Select(p => rows[p.Photo.PhotoId]), ct);
            string key = Key($"small|{SmallSide}|{Bc1.EncoderVersion}|", looks);
            int file = state.Files.ToList().FindIndex(f => f.Key == key);
            if (file < 0)
            {
                progress.Report($"{at}: small photos…");
                while (state.FreeFile(inUse, fileOf.Values.ToHashSet()) is null && inUse.Count > 0) inUse.RemoveAt(0);
                file = state.FreeFile(inUse, fileOf.Values.ToHashSet()) ?? throw new InvalidOperationException("No room file is free.");
                var encoded = await EncodeSmallAsync(hung.Select(p => rows[p.Photo.PhotoId]), progress, ct);
                state = state with { Files = With(state.Files, file, await WriteAsync(state.Files[file], encoded, key, ct)) };
                state.Save(photos);
                filesWritten++;
            }
            fileOf[room] = file;

            if (o.VideoCrf is not int crf) continue;
            string videoKey = Key($"video|{PhotoVideo.LayoutVersion}|{crf}|{video!.Host.BaseUrl}|", looks);
            if (state.Videos.FirstOrDefault(v => v.Key == videoKey) is { } existing) { videoOf[room] = existing.Number; continue; }
            // numbers taken in this run are in no layout yet: keep them out of reach
            var running = new InstanceLayout(0, now, [], [.. videoOf.Values.Select(n => new HungPhoto("", 0, 0, null, n))]);
            if (state.FreeVideo(inUse.Append(running)) is not int number) { videosFailed++; continue; }
            try
            {
                if (await VideoAsync(state.VideoName(number), hung.Select(p => rows[p.Photo.PhotoId]).ToList(), crf, at, progress, ct) is not { } places) continue;
                state = state with
                {
                    NextVideo = Math.Max(state.NextVideo, number + 1),
                    Videos = [.. state.Videos.Where(v => v.Number != number), new DynamicVideo(number, videoKey, places, state.Revision + 1)],
                };
                state.Save(photos);
                videoOf[room] = number;
                videosWritten++;
            }
            catch (GalleryPublishException ex)
            {
                videosFailed++;
                progress.Report($"{at}: the video failed, its photos show in the small size: {ex.Message}");
            }
        }

        (state, int? overview, var tiles) = await OverviewAsync(state, sorted, info, rows, progress, ct);

        // The layouts: the sorted one, unless the newest is the same already, and those in use with nothing moved.
        var hungNow = contents.SelectMany(c => c.Item2.Select(p => new HungPhoto(p.Photo.RemoteId, c.Item1, p.Frame, fileOf[c.Item1],
            videoOf.TryGetValue(c.Item1, out int v) ? v : null))).ToList();
        bool same = last is not null && inUse.Any(l => l.Number == last.Number) && last.WingYears.SequenceEqual(sorted.WingYears)
            && last.Photos.Select(Place).SequenceEqual(hungNow.Select(Place));
        var sources = hungNow.Where(p => p.Room != building.Hall).ToDictionary(p => p.RemoteId, StringComparer.Ordinal);
        var layouts = inUse.Where(l => !same || l.Number != last!.Number).Select(l => Follow(l, info, sources, building, o.MaxPerRoom)).ToList();
        layouts.Add(new InstanceLayout(same ? last!.Number : (last?.Number ?? 0) + 1, same ? last!.CreatedUtc : now, sorted.WingYears, hungNow));

        int revision = state.Revision + 1;
        var used = layouts.SelectMany(l => l.Photos).Select(p => p.Video).OfType<int>().ToHashSet();
        // When each photo first came. By photo, not by remote id: one that is cropped or turned and uploaded again is not new.
        var firstShown = new Dictionary<long, DateTime>(state.FirstShown ?? new Dictionary<long, DateTime>());
        var came = _now();
        foreach (string id in hungNow.Select(p => p.RemoteId).Distinct())
            firstShown.TryAdd(info[id].Photo.PhotoId, last is null || shownBefore.Contains(id) ? DateTime.MinValue : came);
        state = state with { FirstShown = firstShown, Revision = revision, Layouts = layouts, Videos = [.. state.Videos.Select(v => used.Contains(v.Number) ? v with { LastUsed = revision } : v)] };
        state.Save(photos);

        for (int i = 0; i < layouts.Count; i++)
        {
            progress.Report($"Gallery list {i + 1} of {layouts.Count}…");
            int slot = DynamicState.ListSlot(layouts[i].Number);
            byte[] json = Encoding.UTF8.GetBytes(DynamicList.Serialize(state, layouts[i], info, overview, tiles, revision));
            state = state with { Lists = With(state.Lists, slot, await host.ReplaceAsync(state.Lists[slot]!, json, ct)) };
            state.Save(photos);
        }
        state = await WriteReviewAsync(state, waiting, everything, rows, revision, progress, ct);
        byte[] newest = JsonSerializer.SerializeToUtf8Bytes(new { format = DynamicList.FormatName, formatVersion = DynamicList.FormatVersion, building = state.BuildingId, layout = layouts[^1].Number, revision });
        state = state with { Newest = await host.ReplaceAsync(state.Newest!, newest, ct) };
        state.Save(photos);

        var shown = sources.Keys.ToHashSet(StringComparer.Ordinal);
        return new DynamicPublishResult(shown.Count, shown.Count(id => !shownBefore.Contains(id)), shownBefore.Count(id => !shown.Contains(id)),
            filesWritten, videosWritten, videosFailed, layouts.Count, sorted.NoRoom.Count,
            contents.Sum(c => c.Item2.Count(p => !state.Files[fileOf[c.Item1]].Held.Contains(p.Photo.RemoteId))), !same, waiting.Count);

        static (string, int, int) Place(HungPhoto p) => (p.RemoteId, p.Room, p.Frame);
    }

    /// <summary>A layout in use, brought up to date without moving a photo. A photo keeps the files it came with; a new one is
    /// shown from the sorted layout's files.</summary>
    public static InstanceLayout Follow(InstanceLayout layout, IReadOnlyDictionary<string, GalleryCandidate> info,
        IReadOnlyDictionary<string, HungPhoto> sources, GalleryBuilding building, int maxPerRoom)
    {
        var rooms = layout.Photos.Where(p => p.Room != building.Hall).ToList();
        var before = rooms.ToDictionary(p => p.RemoteId, StringComparer.Ordinal);
        var next = DynamicLayout.Update(layout.WingYears, rooms.Select(p => new FrameOf(p.RemoteId, p.Room, p.Frame)), info.Values.Select(c => c.Photo), building, maxPerRoom);
        return layout with
        {
            WingYears = next.WingYears,
            Photos = [.. next.Rooms.SelectMany(r => r.Photos.Select(p =>
                {
                    var from = before.GetValueOrDefault(p.Photo.RemoteId) ?? sources.GetValueOrDefault(p.Photo.RemoteId);
                    return new HungPhoto(p.Photo.RemoteId, r.Room, p.Frame, from?.File, from?.Video);
                })),
                .. layout.Photos.Where(p => p.Room == building.Hall && info.ContainsKey(p.RemoteId))],
        };
    }

    private async Task<(DynamicState, int?, IReadOnlyList<OverviewTile>)> OverviewAsync(DynamicState state, DynamicPlacement sorted,
        IReadOnlyDictionary<string, GalleryCandidate> info, IReadOnlyDictionary<long, Photo> rows, IProgress<string> progress, CancellationToken ct)
    {
        var rooms = sorted.Rooms.Select((r, i) => new LayoutRoom(i, r.Year, "", [], [.. r.Photos.Select(p => p.Photo)])).ToList();
        if (rooms.Count == 0) return (state, null, []);
        var plan = SheetPlanner.Plan(rooms, TileWidth, p => (info[p.RemoteId].Width, info[p.RemoteId].Height));
        string key = Key($"overview|{TileWidth}|{Bc1.EncoderVersion}|", await LooksAsync(plan.Select(t => rows[info[t.RemoteId].Photo.PhotoId]), ct));
        int slot = state.Overviews.ToList().FindIndex(f => f.Key == key);
        if (slot < 0)
        {
            slot = state.Revision % state.Overviews.Count; // the one written longest ago
            var atlases = new List<(string, int, int, int, byte[])>();
            var held = new List<string>();
            foreach (var group in plan.GroupBy(t => t.Sheet).OrderBy(g => g.Key))
            {
                progress.Report($"Overview picture {group.Key + 1}…");
                var drawn = new List<(SheetTile, BitmapSource)>();
                foreach (var t in group)
                {
                    if (await SmallAsync(rows[info[t.RemoteId].Photo.PhotoId], ct) is not { } small) continue;
                    drawn.Add((t, SheetRenderer.Downscale(Shown(small), t.Rect.Width, t.Rect.Height)));
                    held.Add(t.RemoteId);
                }
                var rgb = SheetRenderer.Render(drawn);
                var (data, mips) = await Task.Run(() =>
                {
                    var bgra = new byte[SheetPlanner.SheetSize * SheetPlanner.SheetSize * 4];
                    for (int i = 0, k = 0; i < bgra.Length; i += 4, k += 3) (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = (rgb[k + 2], rgb[k + 1], rgb[k], 255);
                    return (Bc1.EncodeTexture(bgra, SheetPlanner.SheetSize, SheetPlanner.SheetSize, out int m), m);
                }, ct);
                atlases.Add(($"atlas{group.Key}", SheetPlanner.SheetSize, SheetPlanner.SheetSize, mips, data));
            }
            state = state with { Overviews = With(state.Overviews, slot, await WriteAsync(state.Overviews[slot], atlases, key, ct) with { Held = held }) };
            state.Save(photos);
        }
        var has = state.Overviews[slot].Held.ToHashSet(StringComparer.Ordinal);
        return (state, slot, [.. plan.Where(t => has.Contains(t.RemoteId)).Select(t => new OverviewTile(t.RemoteId, t.Sheet, t.Rect.X, t.Rect.Y, t.Rect.Width, t.Rect.Height))]);
    }

    /// <summary>Hangs the oldest waiting photos in the review room, or empties it.</summary>
    private async Task<DynamicState> WriteReviewAsync(DynamicState state, IReadOnlyList<GalleryCandidate> waiting, IReadOnlyDictionary<string, GalleryCandidate> info,
        IReadOnlyDictionary<long, Photo> rows, int revision, IProgress<string> progress, CancellationToken ct)
    {
        int? file = null;
        var shown = waiting.Take(GalleryBuilding.PhotosPerRoom).ToList();
        // Photos nobody waits for any more don't stay online: a file without them is emptied.
        string key = shown.Count == 0 ? "" : Key($"review|{SmallSide}|{Bc1.EncoderVersion}|", await LooksAsync(shown.Select(c => rows[c.Photo.PhotoId]), ct));
        if (shown.Count > 0)
        {
            int n = state.ReviewFiles.ToList().FindIndex(f => f.Key == key);
            if (n < 0)
            {
                progress.Report($"Review room: {shown.Count} photos…");
                n = state.ReviewFiles.Index().MinBy(f => f.Item.Version).Index;
                var encoded = await EncodeSmallAsync(shown.Select(c => rows[c.Photo.PhotoId]), progress, ct);
                state = state with { ReviewFiles = With(state.ReviewFiles, n, await WriteAsync(state.ReviewFiles[n], encoded, key, ct)) };
                state.Save(photos);
            }
            file = n;
        }
        byte[] json = Encoding.UTF8.GetBytes(DynamicList.SerializeReview(state, file, info, waiting.Count, revision));
        state = state with { ReviewList = await host.ReplaceAsync(state.ReviewList!, json, ct) };
        state.Save(photos);
        for (int i = 0; i < state.ReviewFiles.Count; i++)
        {
            if (i == file || state.ReviewFiles[i].Held.Count == 0) continue;
            state = state with { ReviewFiles = With(state.ReviewFiles, i, await WriteAsync(state.ReviewFiles[i], [], "", ct) with { Key = null }) };
            state.Save(photos);
        }
        return state;
    }

    private async Task<IReadOnlyList<(string, int, int, int, byte[])>> EncodeSmallAsync(IEnumerable<Photo> list, IProgress<string> progress, CancellationToken ct)
    {
        var encoded = new List<(string, int, int, int, byte[])>();
        foreach (var photo in list)
        {
            if (await SmallAsync(photo, ct) is not { } made)
            {
                progress.Report($"A photo has no small version: its original was not found ({photo.RemoteId}).");
                continue;
            }
            var small = Shown(made);
            var (data, mips) = await Task.Run(() => (Bc1.EncodeTexture(Bgra(small), small.PixelWidth, small.PixelHeight, out int m), m), ct);
            encoded.Add((photo.RemoteId!, small.PixelWidth, small.PixelHeight, mips, data));
        }
        return encoded;
    }

    private async Task<DynamicFile> WriteAsync(DynamicFile old, IReadOnlyList<(string RemoteId, int W, int H, int Mips, byte[] Bc1)> content, string key, CancellationToken ct)
    {
        int version = old.Version + 1;
        byte[] bytes = RoomFile.Build(content, version);
        var slot = await host.ReplaceAsync(old.Slot!, bytes, ct);
        return new DynamicFile(slot, version, bytes.Length, key, [.. content.Select(c => c.RemoteId)]);
    }

    private BitmapSource Shown(BitmapSource photo) => _brighten ? DarkPhotos.Brighten(photo) : photo;

    /// <summary>The photos' ids for the key of a file, with a mark for those that are brightened: only their files are made again
    /// when the user switches that on or off.</summary>
    private async Task<IReadOnlyList<string>> LooksAsync(IEnumerable<Photo> list, CancellationToken ct)
    {
        var looks = new List<string>();
        foreach (var photo in list)
        {
            bool dark = false;
            if (_brighten && await SmallAsync(photo, ct) is { } small)
            {
                string path = SmallPath(photo);
                dark = Dark.GetOrAdd((path, File.GetLastWriteTimeUtc(path)), _ => DarkPhotos.Gain(small) > 1);
            }
            looks.Add(dark ? $"{photo.RemoteId}+light{DarkPhotos.Version}" : photo.RemoteId!);
        }
        return looks;
    }

    private string SmallPath(Photo photo) => Path.Combine(smallFolder, DynamicLayout.ShortId(photo.RemoteId!) + ".png");

    /// <summary>The photo with its long side at 512 px and both sides multiples of 4, which DXT1 needs; from the folder when it
    /// was made before. Null when the original can't be read.</summary>
    private async Task<BitmapSource?> SmallAsync(Photo photo, CancellationToken ct)
    {
        string path = SmallPath(photo);
        if (File.Exists(path))
        {
            try
            {
                return WpfThread.Run(() =>
                {
                    using var stream = File.OpenRead(path);
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    frame.Freeze();
                    return frame;
                });
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException) { /* made again below */ }
        }
        if (await renderPhoto(photo, ct) is not { } full) return null;
        double scale = Math.Min(1, (double)SmallSide / Math.Max(full.PixelWidth, full.PixelHeight));
        static int Four(double v) => Math.Max(4, (int)Math.Round(v / 4) * 4);
        var small = SheetRenderer.Downscale(full, Four(full.PixelWidth * scale), Four(full.PixelHeight * scale));
        Directory.CreateDirectory(smallFolder);
        string part = path + ".part";
        WpfThread.Run(() =>
        {
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(small) } };
            using var stream = File.Create(part);
            encoder.Save(stream);
            return true;
        });
        File.Move(part, path, overwrite: true);
        return small;
    }

    /// <summary>Encodes and uploads one video; null when no original could be read.</summary>
    private async Task<IReadOnlyList<VideoPlace>?> VideoAsync(string name, IReadOnlyList<Photo> list, int crf, string at, IProgress<string> progress, CancellationToken ct)
    {
        var places = new List<VideoPlace>();
        async IAsyncEnumerable<byte[]> Frames([EnumeratorCancellation] CancellationToken token = default)
        {
            for (int i = 0; i < list.Count; i++)
            {
                progress.Report($"{at}: video, photo {i + 1} of {list.Count}…");
                if (await renderPhoto(list[i], token) is not { } pixels) continue;
                var (bgra, rect, turned) = await Task.Run(() => PhotoVideo.Frame(Shown(pixels), places.Count), token);
                places.Add(new VideoPlace(list[i].RemoteId!, rect.X, rect.Y, rect.Width, rect.Height, turned));
                yield return bgra;
            }
        }

        string file = Path.Combine(Path.GetTempPath(), $"vpm-video-{Guid.NewGuid():N}.mp4");
        try
        {
            await using var source = Frames(ct).GetAsyncEnumerator(ct);
            if (!await source.MoveNextAsync()) return null; // ffmpeg would call an empty video an error
            await video!.Encoder.EncodeAsync(Started(source), crf, file, ct);
            progress.Report($"{at}: uploading the video…");
            await video.Host.PublishAsync(name, file, ct);
            return places;
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>The rest of a sequence whose first item has been read already.</summary>
    private static async IAsyncEnumerable<byte[]> Started(IAsyncEnumerator<byte[]> frames)
    {
        do yield return frames.Current;
        while (await frames.MoveNextAsync());
    }

    private static string Key(string kind, IEnumerable<string> ids) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kind + string.Join(",", ids))));

    private static IReadOnlyList<T> With<T>(IReadOnlyList<T> list, int index, T value) => [.. list.Select((x, i) => i == index ? value : x)];

    private static byte[] Bgra(BitmapSource source) => WpfThread.Run(() =>
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return pixels;
    });
}
