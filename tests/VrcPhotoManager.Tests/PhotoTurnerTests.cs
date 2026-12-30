using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class PhotoTurnerTests
{
    private static string Sample(bool alpha, out byte[] pixels)
    {
        int bytes = alpha ? 4 : 3;
        pixels = new byte[5 * 3 * bytes];
        new Random(1).NextBytes(pixels);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(5, 3, 96, 96, alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr24, null, pixels, 5 * bytes)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        byte[] png = stream.ToArray();
        // an extra chunk after IHDR (8 + 25 bytes), as VRChat writes its data
        byte[] text = Encoding.ASCII.GetBytes("tEXtnote\0kept");
        byte[] chunk = [0, 0, 0, (byte)(text.Length - 4), .. text, .. new byte[4]];
        uint crc = 0xFFFFFFFF;
        foreach (byte b in text) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1; }
        crc = ~crc;
        for (int i = 0; i < 4; i++) chunk[^(4 - i)] = (byte)(crc >> (24 - 8 * i));
        string path = Path.Combine(Path.GetTempPath(), $"vpm-turn-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [.. png[..33], .. chunk, .. png[33..]]);
        return path;
    }

    private static byte[] Pixels(string path, bool alpha)
    {
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        var frame = new FormatConvertedBitmap(BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0], alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr24, null, 0);
        int stride = 5 * (alpha ? 4 : 3);
        var result = new byte[stride * 3];
        frame.CopyPixels(result, stride, 0);
        return result;
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Turn_KeepsPixelsTextAndDates(bool alpha)
    {
        string path = Sample(alpha, out byte[] pixels);
        try
        {
            var when = new DateTime(2024, 3, 1, 20, 15, 3, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, when);
            PhotoTurner.Turn(path, File.Delete);
            int bytes = alpha ? 4 : 3;
            Assert.Equal(pixels.Chunk(bytes).Reverse().SelectMany(p => p), Pixels(path, alpha));
            Assert.Contains("tEXtnote\0kept", Encoding.Latin1.GetString(File.ReadAllBytes(path)));
            Assert.Equal(when, File.GetLastWriteTimeUtc(path));
            Assert.False(File.Exists(path + ".turned"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Turn_ChangesNothing_WhenTheOriginalCannotBePutAway()
    {
        string path = Sample(false, out _);
        try
        {
            byte[] before = File.ReadAllBytes(path);
            Assert.Throws<IOException>(() => PhotoTurner.Turn(path, _ => { }));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".turned"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SetTurned_MovesTheFaceBoxes()
    {
        using var db = new TempDb();
        var photo = db.AddUploadedPhoto("a");       // 1920 x 1080
        using (var c = db.Context()) { c.DetectedFaces.Add(new DetectedFace { PhotoId = photo.Id, X = 100, Y = 50, Width = 200, Height = 300 }); c.SaveChanges(); }
        db.Photos.SetTurned(photo.Id, 5, [1]);
        using var after = db.Context();
        var f = after.DetectedFaces.Single();
        Assert.Equal((1620, 730), (f.X, f.Y));
    }
}
