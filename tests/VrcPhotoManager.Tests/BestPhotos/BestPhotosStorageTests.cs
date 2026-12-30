using VrcPhotoManager.Services.Gallery;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services.BestPhotos;
using Xunit;

namespace VrcPhotoManager.Tests.BestPhotos;

public class BestPhotosStorageTests
{
    [Fact]
    public void Analyses_RoundTrip_Replace_AndIgnoreOldVersions()
    {
        using var db = new TempDb();
        var repo = new BestPhotosRepository(db.Path);
        long a = db.AddUploadedPhoto("a").Id, b = db.AddUploadedPhoto("b").Id;
        repo.SaveAnalyses([new() { PhotoId = a, Smile = 0.2, Tags = [1, 0, 9] }, new() { PhotoId = b, Version = 0 }]);
        repo.SaveAnalyses([new() { PhotoId = a, Smile = 0.7, Tags = [1, 0, 9] }]);
        var only = Assert.Single(repo.GetAnalyses());
        Assert.Equal((a, 0.7), (only.Key, only.Value.Smile));
        Assert.Equal([1, 0, 9], only.Value.Tags);
    }

    [Fact]
    public void Choices_Save_Replace_AndRestore()
    {
        using var db = new TempDb();
        var repo = new BestPhotosRepository(db.Path);
        long[] ids = [db.AddUploadedPhoto("a").Id, db.AddUploadedPhoto("b").Id];
        repo.SaveChoice(ids, [ids[0]]);
        var first = repo.GetChoices();
        Assert.Equal([ids[0]], first.Where(c => c.Kept).Select(c => c.PhotoId));
        repo.SaveChoice(ids, []);
        Assert.DoesNotContain(repo.GetChoices(), c => c.Kept);
        repo.RestoreChoices(ids, first);
        Assert.Equal([ids[0]], repo.GetChoices().Where(c => c.Kept).Select(c => c.PhotoId));
        repo.RestoreChoices(ids, []);
        Assert.Empty(repo.GetChoices());
    }

    private static BitmapSource Picture(Func<int, int, byte> grey)
    {
        const int w = 512, h = 288;
        var px = new byte[w * h];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = grey(x, y);
        var b = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, px, w); made.Freeze(); return made; });
        b.Freeze();
        return b;
    }

    [Fact]
    public void Light_LayoutIsTopRowFirst_AndDetailCountsAsSharp() => StaRunner.Run(() =>
    {
        var (layout, _, brightness) = PhotoAnalyser.MeasureLight(Picture((_, y) => (byte)(y < 32 ? 200 : 0)));
        Assert.All(layout.Take(PhotoAnalysis.LayoutWidth), v => Assert.InRange(v, 195, 205));
        Assert.All(layout.Skip(PhotoAnalysis.LayoutWidth), v => Assert.InRange(v, 0, 5));
        Assert.InRange(brightness, 20, 25);
        double flat = PhotoAnalyser.MeasureLight(Picture((_, _) => 100)).Sharpness;
        double busy = PhotoAnalyser.MeasureLight(Picture((x, y) => (byte)((x / 4 + y / 4) % 2 * 200))).Sharpness;
        Assert.True(busy > flat + 1);
        return true;
    });
}
