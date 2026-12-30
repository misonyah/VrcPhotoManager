using System.IO;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.BestPhotos;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.ViewModels;

/// <summary>Everything the Best Photos window shows, worked out in one go.</summary>
public sealed record BestPhotosState(BestPhotosPlan Plan, IReadOnlyList<RankedMoment> CloseCalls, int Photos, int Moments, TrainingResult Training);

/// <summary>Best Photos: measures photos, works out what to upload or drop, and selects those photos in
/// the app. It never uploads or removes anything - Upload Selected and Remove from VRCDN do that.</summary>
public partial class MainViewModel
{
    /// <summary>A 2048 px photo with its share of a gallery pack, when there is nothing to measure it by.</summary>
    private const long TypicalPhotoBytes = 3_500_000;

    /// <summary>False while starting up: photos, the tagger and who the user is load one after the other.</summary>
    public bool CanOpenBestPhotos { get; private set; }

    public bool CanMeasurePhotos => _tagger is not null;

    /// <summary>Camera photos that may be shared and whose file is on this PC.</summary>
    private List<PhotoViewModel> BestPhotoPool()
    {
        var libraries = GetLibrariesById();
        // Crop Print Borders names its result like a normal photo; the Print it came from gives it away.
        var croppedPrints = _allPhotos.Where(p => CropPrintService.LooksLikePrintFormat(p.Model.Width, p.Model.Height))
            .Select(p => p.FileName?.Replace("2048x1440", "1920x1080")).ToHashSet();
        return _allPhotos.Where(p => p.BlockReason is null && p.Model.LocalPath is not null
            && BestPhotosPlanner.IsCameraPhoto(p.FileName, p.Model.Width, p.Model.Height) && !croppedPrints.Contains(p.FileName)
            && libraries.TryGetValue(p.Model.LibraryId, out var library) && library.Enabled).ToList();
    }

    /// <summary>What still needs measuring, and how many photos have to go through Detect Faces first.</summary>
    public async Task<(IReadOnlyList<PhotoViewModel> ToMeasure, int WithoutFaceScan)> GetUnmeasuredPhotosAsync()
    {
        var pool = BestPhotoPool();
        return await Task.Run(() =>
        {
            var known = _bestPhotos.GetAnalyses();
            var faces = _faces.GetFaceCountsByPhoto();
            var toMeasure = pool.Where(p => p.Model.FacesScanned && File.Exists(p.Model.LocalPath)
                && (!known.TryGetValue(p.Model.Id, out var a) || a.Faces != faces.GetValueOrDefault(p.Model.Id).Total)).ToList();
            return ((IReadOnlyList<PhotoViewModel>)toMeasure, pool.Count(p => !p.Model.FacesScanned));
        });
    }

    /// <summary>Returns the number of photos that couldn't be measured. Results are saved as it goes, so
    /// stopping halfway loses nothing.</summary>
    public async Task<int> MeasurePhotosAsync(IReadOnlyList<PhotoViewModel> photos, IProgress<int> progress, CancellationToken ct)
    {
        if (_tagger is null) return photos.Count;
        var analyser = new PhotoAnalyser(_tagger);
        int done = 0, failed = 0;
        foreach (var batch in photos.Select(p => p.Model).Chunk(32))
        {
            ct.ThrowIfCancellationRequested();
            var results = await Task.Run(() =>
            {
                var faces = _bestPhotos.GetFaces([.. batch.Select(p => p.Id)]);
                // Each photo is decoded at up to 3840 px, so a few at a time.
                return batch.AsParallel().WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 6)).Select(p =>
                {
                    try
                    {
                        int width = p.Width ?? 0, height = p.Height ?? 0;
                        if (width <= 0 || height <= 0) return null;
                        return analyser.Analyse(p.Id, p.LocalPath!, width, height, faces.GetValueOrDefault(p.Id) ?? []);
                    }
                    catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException
                        or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
                    {
                        return null; // a missing or damaged file
                    }
                }).ToList();
            }, ct);
            var good = results.OfType<PhotoAnalysis>().ToList();
            await Task.Run(() => _bestPhotos.SaveAnalyses(good), CancellationToken.None);
            failed += batch.Length - good.Count;
            done += batch.Length;
            progress.Report(done);
        }
        return failed;
    }

    public async Task<BestPhotosState> GetBestPhotosAsync()
    {
        // Values that the UI thread may change are read here, the rest is worked out in the background.
        var pool = BestPhotoPool().Select(p => (p.Model.Id, Time: CaptureTime.Resolve(p.Model.LocalPath, p.Model.Mtime),
            p.Model.WorldId, Uploaded: p.RemoteStatus == RemoteStatus.Uploaded,
            Width: p.Model.Width ?? 0, Height: p.Model.Height ?? 0)).ToList();
        int uploaded = _allPhotos.Count(p => p.RemoteStatus == RemoteStatus.Uploaded);
        bool measured = _hasQuota && uploaded >= 20;
        long perPhoto = measured ? _quotaUsed / uploaded : TypicalPhotoBytes;
        long free = _hasQuota ? _quotaTotal - _quotaUsed : long.MaxValue;
        string? self = _selfUserId;

        return await Task.Run(() =>
        {
            var analyses = _bestPhotos.GetAnalyses();
            var faces = _bestPhotos.GetFaces();
            var people = _bestPhotos.GetPeopleByPhoto();
            var candidates = pool.Where(p => analyses.ContainsKey(p.Id))
                .Select(p => BestPhotosPlanner.WithVisibleFaces(
                    new Candidate(p.Id, p.Time, p.WorldId, p.Uploaded, people.GetValueOrDefault(p.Id) ?? [], analyses[p.Id]),
                    (faces.GetValueOrDefault(p.Id) ?? []).Select(f => f.Width), p.Width, p.Height))
                .ToDictionary(c => c.Id);
            var choices = _bestPhotos.GetChoices();
            var labelled = choices.GroupBy(c => c.ChoiceId)
                .Select(g => (Photos: g.Where(c => candidates.ContainsKey(c.PhotoId)).ToList(), All: g.Count()))
                .Where(g => g.Photos.Count == g.All)
                .Select(g => new LabelledMoment([.. g.Photos.Select(c => candidates[c.PhotoId])], [.. g.Photos.Where(c => c.Kept).Select(c => c.PhotoId)]))
                .ToList();
            var training = PickTrainer.Train(labelled);
            var moments = BestPhotosPlanner.PickAll(MomentGrouper.Group(candidates.Values),
                choices.ToDictionary(c => c.PhotoId, c => c.Kept), training.Weights);
            var ranked = MomentRanker.Rank(moments, self);
            return new BestPhotosState(BestPhotosPlanner.Plan(ranked, free, perPhoto), [.. ranked.Where(r => r.Moment.CloseCall)],
                candidates.Count, moments.Count, training);
        });
    }

    public IReadOnlyDictionary<long, PhotoViewModel> PhotosById() => _allPhotos.ToDictionary(p => p.Model.Id);

    /// <summary>Saves which photos of a moment to keep. Returns what was chosen before, for UndoMomentChoice.</summary>
    public IReadOnlyCollection<MomentChoice> SaveMomentChoice(IReadOnlyCollection<long> photoIds, IReadOnlyCollection<long> keptIds)
    {
        var earlier = _bestPhotos.GetChoices().Where(c => photoIds.Contains(c.PhotoId)).ToList();
        _bestPhotos.SaveChoice(photoIds, keptIds);
        return earlier;
    }

    public void UndoMomentChoice(IReadOnlyCollection<long> photoIds, IReadOnlyCollection<MomentChoice> earlier) =>
        _bestPhotos.RestoreChoices(photoIds, earlier);

    /// <summary>Photos the user clicked away in the upload or repeats list, remembered between runs.</summary>
    public HashSet<string> GetBestPhotosLeftOut() =>
        [.. (_repo.GetStringSetting(SettingsKeys.BestPhotosLeftOut) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)];

    public void SaveBestPhotosLeftOut(IEnumerable<string> keys) => _repo.SetStringSetting(SettingsKeys.BestPhotosLeftOut, string.Join(',', keys));

    /// <summary>Makes these photos the selection and shows only them.</summary>
    public void SelectOnly(IReadOnlyCollection<long> photoIds)
    {
        foreach (var photo in _allPhotos.Where(p => p.Selected && !photoIds.Contains(p.Model.Id)).ToList()) photo.Selected = false;
        // Filters first: a photo must never be selected while a filter hides it.
        _applyingFilterState = true;
        try { ResetFiltersToDefaults(); }
        finally { _applyingFilterState = false; }
        GuardFilterChange(_ => true, deferRestore: false);
        foreach (var photo in _allPhotos.Where(p => photoIds.Contains(p.Model.Id))) photo.Selected = true;
        SelectedOnlyFilter = true;
        StatusMessage = $"{SelectedCount} photo(s) selected.";
    }
}
