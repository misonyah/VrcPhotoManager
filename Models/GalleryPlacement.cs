namespace VrcPhotoManager.Models;

/// <summary>Where the last successful gallery export put a photo. Replaced wholesale on every
/// export.</summary>
public class GalleryPlacement
{
    public long PhotoId { get; set; }
    public int RoomIndex { get; set; }
    public int Slot { get; set; }
    public required string RoomTitle { get; set; }
    public long? SheetUploadId { get; set; }
    public int? TileX { get; set; }
    public int? TileY { get; set; }
    public int? TileW { get; set; }
    public int? TileH { get; set; }
    public long? PackUploadId { get; set; }
    public int? PackEntry { get; set; }
    public required string ExportedAt { get; set; }
}
