using System.IO;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services;

/// <summary>What "Delete..." does with the chosen photos.</summary>
/// <param name="ToRecycle">Photos with a file to move to the Recycle Bin.</param>
/// <param name="AlreadyGone">The file is gone already; only the app's entry is left.</param>
/// <param name="Uploaded">Skipped: still on VRCDN, so the app must keep track of them.</param>
/// <param name="NotLocal">Skipped: from Discord, or the library folder can't be reached right now.</param>
public sealed record PhotoDeletion(IReadOnlyList<Photo> ToRecycle, IReadOnlyList<Photo> AlreadyGone, IReadOnlyList<Photo> Uploaded, IReadOnlyList<Photo> NotLocal)
{
    public int Count => ToRecycle.Count + AlreadyGone.Count;

    /// <param name="roots">Folder of every local library.</param>
    public static PhotoDeletion Plan(IEnumerable<Photo> photos, IReadOnlyDictionary<long, string> roots, Func<string, bool> fileExists, Func<string, bool> folderExists)
    {
        List<Photo> recycle = [], gone = [], uploaded = [], notLocal = [];
        var reachable = roots.Where(r => folderExists(r.Value)).Select(r => r.Key).ToHashSet();
        foreach (var p in photos)
        {
            // An unplugged drive looks like missing files: never forget photos because of that.
            if (p.RemoteSourceId is not null || p.LocalPath is null || !reachable.Contains(p.LibraryId)) notLocal.Add(p);
            else if (p.RemoteStatus == RemoteStatus.Uploaded) uploaded.Add(p);
            else if (fileExists(p.LocalPath)) recycle.Add(p);
            else gone.Add(p);
        }
        return new PhotoDeletion(recycle, gone, uploaded, notLocal);
    }

    public string Question()
    {
        var lines = new List<string>();
        if (ToRecycle.Count == 1) lines.Add($"Move this photo to the Recycle Bin?\n\n{Path.GetFileName(ToRecycle[0].LocalPath)}");
        else if (ToRecycle.Count > 1) lines.Add($"Move {ToRecycle.Count} photos to the Recycle Bin?");
        if (AlreadyGone.Count > 0) lines.Add(ToRecycle.Count == 0
            ? $"Remove {Photos(AlreadyGone.Count)} from the app? The {(AlreadyGone.Count == 1 ? "file is" : "files are")} already gone."
            : $"{Photos(AlreadyGone.Count)} whose file is already gone will also be removed from the app.");
        lines.Add("Their rating, tags and info are removed from the app. Restoring a file from the Recycle Bin does not bring those back.");
        lines.AddRange(Skipped());
        return string.Join("\n\n", lines);
    }

    public IEnumerable<string> Skipped()
    {
        if (Uploaded.Count > 0) yield return $"{Photos(Uploaded.Count)} still on VRCDN will be kept. Use \"Remove from VRCDN\" first.";
        if (NotLocal.Count > 0) yield return $"{Photos(NotLocal.Count)} from Discord or an unreachable folder will be kept.";
    }

    private static string Photos(int n) => n == 1 ? "1 photo" : $"{n} photos";
}
