using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.ViewModels;

// Edit Info: the user's corrections to what the gallery says about a photo.
public partial class MainViewModel
{
    public PhotoInfo LoadPhotoInfo() => PhotoInfo.Load(_repo, _selfUserId);

    public PhotographerStats LoadPhotographerStats() =>
        PhotographerStats.Count(PhotosInEnabledLibraries().Select(p => p.Model), LoadPhotoInfo(), _allPhotos.Where(p => p.IsInGallery).Select(p => p.Model.Id).ToHashSet());

    /// <summary>The clicked photo, or the whole selection when it is part of it.</summary>
    public IReadOnlyList<PhotoViewModel> InfoTargets(PhotoViewModel clicked) =>
        clicked.Selected ? _allPhotos.Where(p => p.Selected).ToList() : [clicked];

    public void SavePhotoInfo(IReadOnlyList<PhotoViewModel> photos, PhotoInfoChange change)
    {
        if (change.IsEmpty) return;
        try { _repo.SetInfoOverrides(photos.Select(p => p.Model.Id).ToList(), change); }
        catch (Exception ex) { StatusMessage = $"The photo info was not saved: {ex.Message}"; return; }
        foreach (var m in photos.Select(p => p.Model))
        {
            if (change.Photographer is { } photographer) m.PhotographerOverride = photographer.Value;
            if (change.World is { } world) m.WorldOverride = world.Value;
            if (change.Caption is { } caption) m.Caption = caption.Value;
            if (change.Captured is { } captured) m.CapturedOverride = captured.Value;
        }
        StatusMessage = $"Saved the info of {photos.Count} photo{(photos.Count == 1 ? "" : "s")}. The gallery shows it after the next update.";
    }
}
