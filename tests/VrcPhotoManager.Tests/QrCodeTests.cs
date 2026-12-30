using System.IO;
using OpenCvSharp;
using VrcPhotoManager.Data;
using VrcPhotoManager.Services;
using Xunit;
using ZXingCpp;

namespace VrcPhotoManager.Tests;

public class QrCodeTests
{
    private const string Link = "https://example.com/group/abc";

    /// <summary>A picture of the given size with codes of the given width in it.</summary>
    private static string Picture(int width, int height, params (string Text, int X, int Size)[] codes)
    {
        using var picture = new Mat(height, width, MatType.CV_8UC3, new Scalar(120, 90, 160));
        foreach (var (text, x, size) in codes)
        {
            using var code = new Barcode(text, new CreatorOptions(BarcodeFormat.QRCode));
            using var image = code.ToImage(new WriterOptions { Scale = 8, AddQuietZones = true });
            using var gray = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC1, image.ToArray());
            using var fitted = gray.Resize(new Size(size, size), 0, 0, InterpolationFlags.Area);
            using var colour = fitted.CvtColor(ColorConversionCodes.GRAY2BGR);
            using var place = new Mat(picture, new Rect(x, 100, size, size));
            colour.CopyTo(place);
        }
        string path = Path.Combine(Path.GetTempPath(), $"vpm-qr-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, picture.ToBytes(".png"));
        return path;
    }

    private static IReadOnlyList<string>? ReadAndDelete(string path)
    {
        try { return QrCodeReader.Read(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReadsASmallCodeInALargePhoto() =>
        Assert.Equal([Link], ReadAndDelete(Picture(7680, 4320, (Link, 3001, 120))));

    [Fact]
    public void OddWidthsAreFine() =>
        Assert.Equal([Link], ReadAndDelete(Picture(1283, 723, (Link, 101, 200))));

    [Fact]
    public void ReadsEveryCodeOnce() =>
        Assert.Equal([Link, "second"], ReadAndDelete(Picture(1920, 1080, (Link, 100, 250), ("second", 600, 250), (Link, 1200, 250)))!.Order());

    [Fact]
    public void NoCodeIsAnEmptyList() => Assert.Empty(ReadAndDelete(Picture(1920, 1080))!);

    [Fact]
    public void UnreadableFilesAreNull()
    {
        Assert.Null(QrCodeReader.Read(Path.Combine(Path.GetTempPath(), "not-there.png")));
        string text = Path.GetTempFileName();
        File.WriteAllText(text, "not a picture");
        Assert.Null(ReadAndDelete(text));
        Assert.Null(ReadAndDelete(Path.GetTempFileName()));
    }

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("http://example.com", true)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData(@"C:\Windows\System32\calc.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("vrchat://launch?id=1", false)]
    [InlineData("hello", false)]
    public void OnlyWebAddressesCanBeOpened(string code, bool opens) => Assert.Equal(opens, QrCodeReader.WebAddress(code) is not null);

    [Fact]
    public void CheckedPhotosAreRemembered_AlsoWithoutCodes()
    {
        using var db = new TempDb();
        long with = db.AddUploadedPhoto("a").Id, without = db.AddUploadedPhoto("b").Id;
        var repo = new QrCodeRepository(db.Path);
        repo.Save(with, [Link, "two\nlines, and a comma"]);
        repo.Save(without, []);
        repo.Save(without, []);
        repo.Save(999_999, [Link]); // a photo that is gone

        var all = repo.GetAll().ToDictionary(q => q.PhotoId, q => q.Codes);
        Assert.Equal(2, all.Count);
        Assert.Equal([Link, "two\nlines, and a comma"], all[with]);
        Assert.Empty(all[without]);
    }

    [Fact]
    public void DeletingAPhotoForgetsItsCodes()
    {
        using var db = new TempDb();
        var photo = db.AddUploadedPhoto("a");
        var repo = new QrCodeRepository(db.Path);
        repo.Save(photo.Id, [Link]);
        using (var context = db.Context()) { context.Photos.Remove(photo); context.SaveChanges(); }
        Assert.Empty(repo.GetAll());
    }
}
