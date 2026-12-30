using System.IO;
using System.Windows;
using System.Windows.Interop;
using VrcPhotoManager.Services;

namespace VrcPhotoManager.ViewModels;

// Delete: photo files to the Recycle Bin, and the app's data about them.
public partial class MainViewModel
{
    public async Task DeletePhotosAsync(IReadOnlyList<PhotoViewModel> photos, Window owner)
    {
        if (_vrcdnBusy || _galleryExportRunning) { StatusMessage = "Wait until the upload or export is finished, then delete."; return; }

        var plan = PhotoDeletion.Plan(photos.Select(p => p.Model), _repo.GetLocalLibraryRoots(), File.Exists, Directory.Exists);
        if (plan.Count == 0)
        {
            MessageBox.Show(owner, string.Join("\n\n", plan.Skipped()), "Delete photos", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(owner, plan.Question(), "Delete photos", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            StatusMessage = "Delete cancelled.";
            return;
        }

        string? problem = null;
        nint handle = new WindowInteropHelper(owner).Handle;
        try { await Task.Run(() => RecycleBin.Send(plan.ToRecycle.Select(p => Path.GetFullPath(p.LocalPath!)).ToList(), handle)); }
        catch (Exception ex) { problem = ex.Message; }

        // Only forget photos whose file is really gone.
        var gone = plan.ToRecycle.Where(p => !File.Exists(p.LocalPath)).Concat(plan.AlreadyGone).Select(p => p.Id).ToHashSet();
        try { _repo.DeletePhotos(gone); }
        catch (Exception ex) { StatusMessage = $"The files are in the Recycle Bin, but the app could not forget them: {ex.Message}"; return; }

        foreach (var vm in photos.Where(p => gone.Contains(p.Model.Id))) vm.Selected = false;
        _allPhotos.RemoveAll(p => gone.Contains(p.Model.Id));
        RebuildRows();
        RaiseSelectionDependentCommands();

        int kept = plan.Count - gone.Count;
        StatusMessage = $"Deleted {gone.Count} photo{(gone.Count == 1 ? "" : "s")}."
            + (kept > 0 ? $" {kept} could not be deleted{(problem is null ? "." : $": {problem}")}" : "");
    }
}
