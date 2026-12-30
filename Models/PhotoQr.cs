namespace VrcPhotoManager.Models;

/// <summary>The QR codes of one photo. A row without codes means the photo was checked and has none,
/// so no photo is ever read twice.</summary>
public class PhotoQr
{
    public long PhotoId { get; set; }

    /// <summary>What the codes say, usually addresses.</summary>
    public List<string> Codes { get; set; } = [];

    public DateTime CheckedAt { get; set; }
}
