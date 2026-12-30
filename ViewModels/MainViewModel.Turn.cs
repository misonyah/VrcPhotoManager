using System.IO;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.ViewModels;

// Turn Upside Down: for photos that VRChat saved the wrong way up.
public partial class MainViewModel
{
    private bool _turning;

    /// <summary>The originals go to the Recycle Bin. Photos that are on VRCDN get selected, so the next upload replaces them there.</summary>
    /// <returns>How many were turned, how many of those need a new upload, and what went wrong.</returns>
    public async Task<(int Turned, int ToUpload, List<string> Problems)> TurnPhotosAsync(IReadOnlyList<PhotoViewModel> photos, nint window)
    {
        var problems = new List<string>();
        if (_vrcdnBusy || _galleryExportRunning || _turning)
        {
            StatusMessage = "Wait until the upload or export is finished, then turn the photo.";
            return (0, 0, [StatusMessage]);
        }
        _turning = true;
        int turned = 0, toUpload = 0;
        try
        {
            var latest = Services.Gallery.Dynamic.DynamicState.Load(_repo)?.Layouts.MaxBy(l => l.Number)?.Photos.Select(p => p.RemoteId).ToHashSet() ?? [];
            foreach (var vm in photos)
            {
                var m = vm.Model;
                if (m.RemoteSourceId is not null || m.LocalPath is not { } path || !File.Exists(path)) { problems.Add($"{vm.FileName}: no file on this PC"); continue; }
                StatusMessage = $"Turning {vm.FileName}…";
                byte[] thumbnail;
                try
                {
                    await Task.Run(() => PhotoTurner.Turn(path, p => RecycleBin.Send([Path.GetFullPath(p)], window)));
                    thumbnail = await _thumbnails.GenerateThumbnailAsync(path);
                }
                catch (Exception ex) { problems.Add($"{vm.FileName}: {ex.Message}"); continue; }

                m.FileSize = new FileInfo(path).Length;
                m.FileHash = null;
                (m.CropOffsetX, m.CropOffsetY) = (-m.CropOffsetX, -m.CropOffsetY);
                _repo.SetTurned(m.Id, m.FileSize, thumbnail);
                vm.NotifyThumbnailReady();
                turned++;
                if (m.RemoteStatus != RemoteStatus.Uploaded) continue;

                // It hangs in the gallery already: the new copy needs no second review.
                if (m.RemoteId is { } id && latest.Contains(id) && vm.OutOfGalleryText is null)
                {
                    var now = DateTime.UtcNow;
                    _repo.SetGalleryDecision([m.Id], GalleryDecision.Approve, now);
                    vm.ShowGalleryDecision(GalleryDecision.Approve, now);
                }
                vm.PrepareForReupload();
                vm.Selected = true;
                toUpload++;
            }
        }
        finally { _turning = false; RaiseSelectionDependentCommands(); }
        StatusMessage = $"Turned {turned} photo{(turned == 1 ? "" : "s")}."
            + (toUpload > 0 ? $" Click Upload Selected to replace {toUpload} on VRCDN." : "")
            + (problems.Count > 0 ? $" Not turned: {problems[0]}" : "");
        return (turned, toUpload, problems);
    }
}
