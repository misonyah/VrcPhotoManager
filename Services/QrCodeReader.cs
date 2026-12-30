using System.IO;
using OpenCvSharp;
using ZXingCpp;

namespace VrcPhotoManager.Services;

/// <summary>Reads the QR codes in a photo. At full size: a poster in the background of an 8K photo can't be read any smaller,
/// and decoding the PNG takes longer than looking for codes anyway.</summary>
public static class QrCodeReader
{
    /// <summary>What the codes say, each once; empty when there are none; null when the file can't be read.</summary>
    public static IReadOnlyList<string>? Read(string path)
    {
        try
        {
            using var picture = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
            if (picture.Empty()) return null;
            using var reader = new BarcodeReader { Formats = BarcodeFormat.QRCode };
            int stride = (int)picture.Step();
            var found = reader.Read(picture.Data, stride * picture.Height, picture.Width, picture.Height, ImageFormat.Lum, stride, 1);
            var texts = found.Select(b => b.Text.Trim()).Where(t => t.Length > 0).Distinct().ToList();
            foreach (var barcode in found) barcode.Dispose();
            return texts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenCVException or ArgumentException) { return null; } // the last one: an empty file
    }

    /// <summary>The address to open, or null when the code holds something else. A code can hold anything, so only web addresses count.</summary>
    public static Uri? WebAddress(string code) =>
        Uri.TryCreate(code, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : null;
}
