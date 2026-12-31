using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;

namespace VrcPhotoManager.ViewModels;

/// <summary>The Publish panel: choose, upload, remove, update the gallery - with what is waiting at each step.</summary>
public partial class MainViewModel
{
    private GalleryChanges? _galleryChanges;
    private bool _refreshingPublish;
    private int _selectedToUpload, _selectedOnline;

    public string UploadButtonText => _selectedToUpload > 0 ? $"2  Upload {Count(_selectedToUpload)}" : "2  Upload selected";
    public string RemoveButtonText => _selectedOnline > 0 ? $"Remove {_selectedOnline} from VRCDN…" : "Remove from VRCDN…";
    public string DynamicGalleryButtonText => _galleryChanges is not { } c ? "Set up gallery…"
        : c.Any ? $"3  Update gallery ({ChangeText(c)})" : "3  Update gallery";

    /// <summary>One sentence: what to do next, or that nothing is left.</summary>
    public string NextStep
    {
        get
        {
            if (_vrcdnBusy) return "Uploading or removing. The status bar below shows how far it is.";
            if (_galleryExportRunning) return "The gallery is being updated. The status bar below shows how far it is.";
            if (_api is null || IsSessionExpired) return "Log in to VRCDN first.";
            if (_selectedToUpload > 0 && _selectedOnline > 0) return $"Selected: {_selectedToUpload} to upload, {_selectedOnline} on VRCDN already.";
            if (_selectedToUpload > 0) return $"Next: upload the {Count(_selectedToUpload)} you selected.";
            if (_selectedOnline > 0) return $"The {Count(_selectedOnline)} you selected {(_selectedOnline == 1 ? "is" : "are")} on VRCDN already. Remove or deselect.";
            if (_galleryChanges is not { } c) return "Choose photos, then upload them.";
            string waiting = c.Waiting.Count > 0 ? $" {Count(c.Waiting.Count)} wait for your approval in the review room." : "";
            if (!c.Any) return $"All done: the gallery shows {Count(c.Shown.Count)}.{waiting}";
            return (_publishDecisionsAt is not null && _publishUploads ? $"The gallery updates by itself in a minute: {ChangeText(c)}."
                : $"Next: update the gallery ({ChangeText(c)}).") + waiting;
        }
    }

    public string LoginButtonText => IsSessionExpired ? "Log in to VRCDN again…" : _api is null ? "Log in to VRCDN…" : "Logged in to VRCDN";

    /// <summary>For a button that shows them: photos the app thinks are uploaded but VRCDN doesn't serve. Null when there are none.</summary>
    public string? UnreadableText => _galleryChanges?.UnreadableCount is int n and > 0 ? $"{Count(n)} can't be loaded: show" : null;

    /// <summary>Shows only the photos UnreadableText counts, whatever was filtered before.</summary>
    public System.Windows.Input.ICommand ShowUnreadableCommand => field ??= new RelayCommand(() =>
    {
        _applyingFilterState = true;
        try
        {
            ResetFiltersToDefaults();
            StatusFilter = StatusUnreadable;
        }
        finally { _applyingFilterState = false; }
        OnUserFilterChanged();
        StatusMessage = "VRCDN doesn't serve these files. Select them, remove them from VRCDN, then upload them again. Clear the filters to see everything.";
        return Task.CompletedTask;
    });

    /// <summary>Also in Settings. Uploads and removals reach the gallery without a click.</summary>
    public bool UpdateGalleryByItself
    {
        get => GallerySettings.Load(_repo).UpdateAfterUploads;
        set
        {
            GallerySettings.Save(_repo, GallerySettings.Load(_repo) with { UpdateAfterUploads = value });
            OnPropertyChanged();
        }
    }

    /// <summary>What the scans still have to do, or null.</summary>
    public string? ScanHint { get; private set; }

    /// <summary>Logged in, and nothing is being uploaded or removed.</summary>
    public bool CanUseVrcdn => _api is not null && !_vrcdnBusy;

    private static string Count(int n) => n == 1 ? "1 photo" : $"{n} photos";

    private static string ChangeText(GalleryChanges c) => string.Join(", ",
        new[] { c.ToAdd.Count > 0 ? $"{c.ToAdd.Count} new" : null, c.ToRemove.Count > 0 ? $"{c.ToRemove.Count} out" : null, c.Moved > 0 ? $"{c.Moved} moved" : null,
            c.ProfilesChanged ? "the list of galleries" : null }.OfType<string>());

    private void NotifyPublishPanel()
    {
        _selectedToUpload = _allPhotos.Count(p => p.Selected && (p.RemoteStatus != RemoteStatus.Uploaded || p.HasPendingCropEdit));
        _selectedOnline = _allPhotos.Count(p => p.Selected && p.RemoteStatus == RemoteStatus.Uploaded && !p.HasPendingCropEdit);
        OnPropertyChanged(nameof(UploadButtonText));
        OnPropertyChanged(nameof(RemoveButtonText));
        OnPropertyChanged(nameof(DynamicGalleryButtonText));
        OnPropertyChanged(nameof(NextStep));
        OnPropertyChanged(nameof(LoginButtonText));
        OnPropertyChanged(nameof(UnreadableText));
    }

    /// <summary>Compares the gallery with the photos and marks each photo. Runs every half minute, and when something was published.</summary>
    private async Task RefreshPublishAsync()
    {
        if (_refreshingPublish) return;
        _refreshingPublish = true;
        try
        {
            var changes = await Task.Run(() => GalleryChanges.Find(_repo, _selfUserId));
            _galleryChanges = changes;
            foreach (var vm in _allPhotos) vm.ShowGalleryPlace(changes);
            var mine = PhotosInEnabledLibraries().ToList();
            int faces = mine.Count(p => !p.Model.FacesScanned), unrated = mine.Count(p => p.Model.Rating is null);
            string hint = string.Join("\n", new[]
            {
                faces > 0 ? $"{Count(faces)} not checked for faces yet" : null, unrated > 0 ? $"{Count(unrated)} not rated yet" : null,
            }.OfType<string>());
            ScanHint = hint.Length > 0 ? hint : null;
            OnPropertyChanged(nameof(ScanHint));
            NotifyPublishPanel();
        }
        catch (Exception ex) { StatusMessage = $"Couldn't compare the gallery with your photos: {ex.Message}"; }
        finally { _refreshingPublish = false; }
    }
}
