namespace VrcPhotoManager.Models;

/// <summary>
/// A file the removed "Export gallery layout" put online: a photo pack, a preview sheet or a room video. Nothing adds
/// rows any more; they are kept so the files can still be found and deleted.
/// </summary>
public class GalleryUpload
{
    public long Id { get; set; }

    /// <summary>"pack", "sheet", "video" or "other".</summary>
    public required string Kind { get; set; }

    /// <summary>Hash of what the file contains. Null for unknown files found on VRCDN.</summary>
    public string? ContentKey { get; set; }

    public required string RemoteId { get; set; }
    public required string RemoteUrl { get; set; }
    public required string OriginalName { get; set; }
    public long SizeBytes { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }

    /// <summary>The latest export generation that used this file.</summary>
    public long? LastExportGeneration { get; set; }

    /// <summary>"live", "superseded" or "unknown".</summary>
    public required string Status { get; set; }

    public required string CreatedAt { get; set; }

    /// <summary>JSON description of the content: a pack's entry table, a sheet's tile rects or a video's frames.</summary>
    public string? PayloadJson { get; set; }
}
