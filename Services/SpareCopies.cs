using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services;

/// <summary>A file on VRCDN that no photo uses, although it is a copy of <paramref name="Photo"/>, which has another file there.</summary>
public sealed record SpareCopy(RemoteObject File, Photo Photo);

/// <summary>Finds photos that are on VRCDN more than once. They take storage and nothing points to them.</summary>
public static class SpareCopies
{
    public static List<SpareCopy> Find(IEnumerable<RemoteObject> files, IReadOnlyCollection<Photo> photos)
    {
        var inUse = photos.SelectMany(p => new[] { p.RemoteId, p.PendingRemovalRemoteId }).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var byKey = photos.Where(p => p.LocalPath is not null).ToLookup(p => PhotoRepository.LocalNameKey(p.LocalPath!));
        var spare = new List<SpareCopy>();
        foreach (var file in files.Where(f => !inUse.Contains(f.Id) && !PhotoRepository.IsGalleryObject(f.Original)))
        {
            if (PhotoRepository.UploadedNameKey(file.Original) is not { } key) continue;
            // A photo of that name without an address may be the one this file belongs to: the next sync decides.
            var same = byKey[key].ToList();
            if (same.Count > 0 && same.All(p => p.RemoteId is not null)) spare.Add(new SpareCopy(file, same[0]));
        }
        return spare;
    }
}
