using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services;

/// <summary>VRCDN answers "ok" to an upload and processes it afterwards. A photo that no listed file can be matched to later
/// looked uploaded for ever, without an address. The file may still be there under a name the app does not recognise (PNG
/// names were, until 2026-12-30), so look at the unmatched files before uploading again.</summary>
public static class LostUploads
{
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    /// <summary>Without an address, sent long enough ago, and VRCDN isn't working on anything any more. Call it after a sync.</summary>
    public static List<Photo> Find(IEnumerable<Photo> photos, IEnumerable<ActiveJob> jobs, DateTime utcNow)
    {
        if (jobs.Any(j => !string.Equals(j.Status, "Failed", StringComparison.OrdinalIgnoreCase))) return [];
        return photos.Where(p => p is { RemoteStatus: RemoteStatus.Uploaded, LocalPath: not null, RemoteId: null }
            && DateTime.TryParse(p.UploadedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            && utcNow - at.ToUniversalTime() > Patience).ToList();
    }
}
