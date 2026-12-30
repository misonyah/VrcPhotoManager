using System.IO;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.CleanUp;
using VrcPhotoManager.Services.Gallery.Dynamic;

namespace VrcPhotoManager.ViewModels;

/// <summary>Clean up gallery: suggests photos to take out of the dynamic gallery. The user decides about each.</summary>
public partial class MainViewModel
{
    public static string GallerySmallFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VrcdnManager", "gallery-small");

    public bool CanCleanUpGallery => DynamicState.Load(_repo) is { Ready: true };

    public async Task<(IReadOnlyList<CleanUpSuggestion> Found, int Looked, int WithoutPicture)> FindCleanUpAsync(IProgress<(int Done, int Total)> progress, CancellationToken ct) =>
        await Task.Run(() =>
        {
            var settings = GallerySettings.Load(_repo);
            var rows = _repo.GetGalleryCandidates().ToDictionary(p => p.Id);
            var photos = GalleryPhotos.Candidates(_repo, settings.Ratings, _selfUserId).Select(c => rows[c.Photo.PhotoId])
                .Select(p => new CleanUpPhoto(p.Id, CaptureTime.Resolve(p.LocalPath, p.Mtime), p.WorldName, Path.Combine(GallerySmallFolder, DynamicLayout.ShortId(p.RemoteId!) + ".png"), p.LocalPath))
                .ToList();
            var ready = photos.Where(p => File.Exists(p.Small)).ToList();
            int done = 0;
            var looks = ready.AsParallel().WithCancellation(ct).WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 8)).Select(p =>
            {
                var look = CleanUpFinder.Look(p);
                int n = Interlocked.Increment(ref done);
                if (n % 20 == 0) progress.Report((n, ready.Count));
                return (Photo: p, Look: look);
            }).ToList();
            var known = looks.Where(l => l.Look is not null).Select(l => (l.Photo, l.Look!)).ToList();
            return ((IReadOnlyList<CleanUpSuggestion>)CleanUpFinder.Find(known, CleanUpKept()), known.Count, photos.Count - known.Count);
        }, ct);

    private HashSet<long> CleanUpKept() => [.. (_repo.GetStringSetting(SettingsKeys.GalleryCleanUpKept) ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse)];

    public void KeepInGallery(IEnumerable<long> ids) =>
        _repo.SetStringSetting(SettingsKeys.GalleryCleanUpKept, string.Join(',', CleanUpKept().Union(ids).Order()));

    /// <summary>Takes the photos out of the gallery like Remove inside the world does. The files, here and on VRCDN, stay.</summary>
    public void RemoveFromGallery(IReadOnlyCollection<PhotoViewModel> photos)
    {
        var remote = photos.Select(p => p.Model.RemoteId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var all = _allPhotos.Where(p => p.Model.RemoteId is { } id && remote.Contains(id)).Concat(photos).Distinct().ToList();
        var now = DateTime.UtcNow;
        _repo.SetGalleryDecision([.. all.Select(p => p.Model.Id)], GalleryDecision.Remove, now);
        foreach (var p in all) p.ShowGalleryDecision(GalleryDecision.Remove, now);
        bool automatic = !string.IsNullOrEmpty(_repo.GetStringSetting(SettingsKeys.GalleryWorldId));
        if (automatic) _publishDecisionsAt = now + QuietBeforePublish;
        StatusMessage = $"{Count(photos.Count)} taken out of the gallery. " + (automatic ? "It updates in a minute." : "Click Update gallery to publish it.");
    }
}
