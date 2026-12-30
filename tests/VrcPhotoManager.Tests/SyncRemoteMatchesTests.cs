using Xunit;

namespace VrcPhotoManager.Tests;

public class SyncRemoteMatchesTests
{
    [Fact]
    public void GalleryObjects_AreNeitherMatchedNorUnresolved()
    {
        using var db = new TempDb();
        var unresolved = db.Photos.SyncRemoteMatches(
        [
            ("gallery_pack_0123456789abcdef.png", "obj-1", "png", 10),
            ("gallery_sheet_0123456789abcdef.png", "obj-2", "png", 10),
            ("other.png", "obj-3", "png", 10),
        ], "example");
        Assert.Equal(new[] { "other.png" }, unresolved);
    }

    [Fact]
    public void ReuploadedPhoto_GetsTheNewCopy_NotTheOldOneWithTheSameName()
    {
        using var db = new TempDb();
        var photo = db.AddUploadedPhoto("old");
        db.Photos.MarkPendingReupload(photo.Id, "old");
        const string name = "vrchat_20240301_211503250_1920x1080.jpg";
        Assert.Empty(db.Photos.SyncRemoteMatches([(name, "old", "png", 10), (name, "new", "png", 10)], "example"));
        Assert.Equal("new", db.Photos.GetRemoteInfo(photo.Id).RemoteId);
    }

    [Theory]
    [InlineData("vrchat_20240301_211503250_1920x1080.jpg")]
    [InlineData("vrchat_20240301_211503250_1920x1080.png")]                // uploaded as PNG (Settings)
    [InlineData("vrchat_20240301_211503250_1920x1080_1536x1152.png")]
    public void AnUpload_IsFoundInEveryUploadFormat(string name)
    {
        using var db = new TempDb();
        var photo = db.AddUploadedPhoto("old");
        db.Photos.MarkPendingReupload(photo.Id, null);
        Assert.Empty(db.Photos.SyncRemoteMatches([(name, "new", "png", 10)], "example"));
        Assert.Equal("new", db.Photos.GetRemoteInfo(photo.Id).RemoteId);
    }
}
