using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VrcPhotoManager.Services.GooglePhotos;

/// <summary>A phone saves a turned photo as it came from the sensor, with a note how to hold it. The app and VRCDN don't read
/// that note, so such a photo is stored turned.</summary>
public static class UprightJpeg
{
    private const string Orientation = "/app1/ifd/{ushort=274}";

    /// <summary>The same bytes when nothing has to be turned. A turned photo keeps no other data of the camera.</summary>
    public static byte[] Turn(byte[] file)
    {
        if (file is not [0xFF, 0xD8, ..]) return file;
        BitmapFrame frame = BitmapDecoder.Create(new MemoryStream(file), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        int how;
        try { how = Convert.ToInt32((frame.Metadata as BitmapMetadata)?.GetQuery(Orientation) ?? 1); }
        catch (Exception ex) when (ex is NotSupportedException or FormatException or OverflowException or InvalidCastException) { return file; }
        if (Upright(how) is not { } transform) return file;

        var encoder = new JpegBitmapEncoder { QualityLevel = 95, Frames = { BitmapFrame.Create(new TransformedBitmap(frame, transform), null, null, frame.ColorContexts) } };
        using var result = new MemoryStream();
        encoder.Save(result);
        return result.ToArray();
    }

    private static Transform? Upright(int orientation)
    {
        // The eight ways of the EXIF standard: mirrored or not, then a quarter turn to the right as often as needed.
        (bool mirror, int turn) = orientation switch { 2 => (true, 0), 3 => (false, 180), 4 => (true, 180), 5 => (true, 270), 6 => (false, 90), 7 => (true, 90), 8 => (false, 270), _ => (false, -1) };
        if (turn < 0) return null;
        var group = new TransformGroup();
        if (mirror) group.Children.Add(new ScaleTransform(-1, 1));
        if (turn > 0) group.Children.Add(new RotateTransform(turn));
        group.Freeze();
        return group;
    }
}
