using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

public class GalleryChangesTests
{
    private static Photo Online(string id, bool approved = false, string rating = "general") =>
        new() { RemoteId = id, Rating = rating, GalleryApprovedAt = approved ? DateTime.UtcNow : null };

    private static GalleryChanges Compare(string[] shown, Photo[] online, params string[] inReview) =>
        GalleryChanges.Compare(shown.ToHashSet(), online, p => p.Rating == "general" ? null : "rating", inReview.ToHashSet());

    [Fact]
    public void NothingToDo_WhenTheGalleryShowsWhatIsOnline() => Assert.False(Compare(["a", "b"], [Online("a"), Online("b")]).Any);

    [Fact]
    public void FindsNewPhotosAndPhotosThatLeft()
    {
        var c = Compare(["gone", "rerated", "stays"], [Online("stays"), Online("new"), Online("rerated", rating: "explicit")]);
        Assert.Equal(["new"], c.ToAdd);
        Assert.Equal(["gone", "rerated"], c.ToRemove.Order());
        Assert.Equal("rating", c.LeftOut["rerated"]);
    }

    [Fact]
    public void APhotoInTheReviewRoom_WaitsForTheUser_AndIsNoChange()
    {
        var c = Compare([], [Online("w")], "w");
        Assert.False(c.Any);
        Assert.Equal(["w"], c.Waiting);
    }

    [Fact]
    public void AnApprovedPhoto_AndOneNotYetInTheReviewRoom_NeedAnUpdate() =>
        Assert.Equal(["approved", "unseen"], Compare([], [Online("approved", approved: true), Online("unseen")], "approved").ToAdd.Order());

    [Fact]
    public void ASharedFile_HangsWhenOneOfItsPhotosMay() =>
        Assert.Empty(Compare(["a"], [Online("a", rating: "explicit"), Online("a")]).LeftOut);
}
