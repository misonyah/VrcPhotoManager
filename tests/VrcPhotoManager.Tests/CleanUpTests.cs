using System.IO;
using VrcPhotoManager.Services.Gallery.CleanUp;
using Xunit;

namespace VrcPhotoManager.Tests;

public class CleanUpTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0);
    private static readonly PictureLook Fine = new(0, 16 / 9.0, 0.1, 20, 200, 0, 0, 200, 500, false);

    private static (CleanUpPhoto, PictureLook) Photo(long id, double second, PictureLook look, string world = "w") =>
        (new CleanUpPhoto(id, Start.AddSeconds(second), world, "", null), look);

    private static List<CleanUpSuggestion> Find(IReadOnlySet<long> keep, params (CleanUpPhoto, PictureLook)[] photos) => CleanUpFinder.Find(photos, keep);

    [Fact]
    public void Repeats_AreOneSet_TheSharpestFirst()
    {
        var set = Assert.Single(Find(new HashSet<long>(), Photo(1, 0, Fine), Photo(2, 10, Fine with { Hash = 0b11, Sharpness = 900 }),
            Photo(3, 20, Fine with { Hash = ulong.MaxValue }), Photo(4, 200, Fine), Photo(5, 15, Fine, "elsewhere")));
        Assert.Equal(CleanUpReason.Repeat, set.Reason);
        Assert.Equal([2, 1], set.Photos);
    }

    [Fact]
    public void KeptPhotos_AreNotSuggestedAgain_UntilANewShotJoinsThem()
    {
        var dark = Photo(9, 5000, Fine with { Bright = 10 });
        Assert.Empty(Find(new HashSet<long> { 1, 2, 9 }, Photo(1, 0, Fine), Photo(2, 10, Fine), dark));
        Assert.Equal(3, Assert.Single(Find(new HashSet<long> { 1, 2, 9 }, Photo(1, 0, Fine), Photo(2, 10, Fine), Photo(3, 20, Fine), dark)).Photos.Count);
    }

    [Fact]
    public void Reasons()
    {
        Assert.Null(CleanUpFinder.ReasonOf(Fine));
        Assert.Equal(CleanUpReason.QrCode, CleanUpFinder.ReasonOf(Fine with { QrCode = true }));
        Assert.Equal(CleanUpReason.Print, CleanUpFinder.ReasonOf(Fine with { Aspect = 2048 / 1440.0 }));
        Assert.Equal(CleanUpReason.FlatBackground, CleanUpFinder.ReasonOf(Fine with { FlatShare = 0.7, FlatColourfulness = 240 }));
        Assert.Equal(CleanUpReason.FlatBackground, CleanUpFinder.ReasonOf(Fine with { FlatShare = 0.9, FlatBrightest = 8 }));
        Assert.Equal(CleanUpReason.Dark, CleanUpFinder.ReasonOf(Fine with { FlatShare = 0.95, FlatBrightest = 8, Bright = 12 }));
        Assert.Equal(CleanUpReason.BrokenAvatar, CleanUpFinder.ReasonOf(Fine with { ErrorPink = 0.1 }));
        Assert.Equal(CleanUpReason.Blurry, CleanUpFinder.ReasonOf(Fine with { Sharpness = 10 }));
    }

    [Fact]
    public void AnUnreadablePicture_HasNoLook() =>
        Assert.Null(CleanUpFinder.Look(new CleanUpPhoto(1, Start, null, Path.Combine(Path.GetTempPath(), "not-there.png"), null)));
}
