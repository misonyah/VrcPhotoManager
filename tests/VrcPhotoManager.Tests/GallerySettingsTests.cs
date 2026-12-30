using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class GallerySettingsTests
{
    [Fact]
    public void Load_Defaults()
    {
        using var db = new TempDb();
        var s = GallerySettings.Load(db.Photos);
        Assert.Equal(GalleryPhotos.AllRatings.ToHashSet(), s.Ratings);
        Assert.Equal((30, false, false, 24), (s.MaxPerRoom, s.Credits, s.Videos, s.VideoCrf));
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        using var db = new TempDb();
        var saved = new GallerySettings(12, new HashSet<string> { "general", "unrated" }, true, true, 22, true, true, true, true);
        GallerySettings.Save(db.Photos, saved);
        var loaded = GallerySettings.Load(db.Photos);
        Assert.Equal(saved with { Ratings = loaded.Ratings }, loaded);
        Assert.Equal(saved.Ratings, loaded.Ratings);
    }

    [Theory]
    [InlineData("1.2", false)]
    [InlineData("2.0", true)]
    [InlineData("2.1", true)]
    public void Credits_FollowTheFormatNumberSavedBefore(string saved, bool credits)
    {
        using var db = new TempDb();
        db.Photos.SetStringSetting(SettingsKeys.GalleryCredits, saved);
        Assert.Equal(credits, GallerySettings.Load(db.Photos).Credits);
    }

    [Fact]
    public void Load_ClampsAndRejectsBadValues()
    {
        using var db = new TempDb();
        db.Photos.SetStringSetting(SettingsKeys.GalleryMaxPerRoom, "99");
        db.Photos.SetStringSetting(SettingsKeys.GalleryVideoCrf, "99");
        db.Photos.SetStringSetting(SettingsKeys.GalleryRatings, "general,bogus");
        var s = GallerySettings.Load(db.Photos);
        Assert.Equal((30, 32), (s.MaxPerRoom, s.VideoCrf));
        Assert.Equal(new HashSet<string> { "general" }, s.Ratings);
    }
}
