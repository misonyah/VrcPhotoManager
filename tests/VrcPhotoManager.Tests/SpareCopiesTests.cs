using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class SpareCopiesTests
{
    private static Photo Local(string? remoteId, string? replaced = null) =>
        new() { LocalPath = @"C:\Photos\VRChat_2024-03-01_21-15-03.250_1920x1080.png", RemoteId = remoteId, PendingRemovalRemoteId = replaced };

    private static RemoteObject File(string id, string name) => new(id, "png", name, "image", 10);

    [Theory]
    [InlineData("vrchat_20240301_211503250_1920x1080.png")]
    [InlineData("vrchat_20240301_211503250_1920x1080_1536x1152.jpg")]
    public void ASecondCopy_IsFound_TheOneInUseIsNot(string name)
    {
        var found = SpareCopies.Find([File("used", name), File("spare", name)], [Local("used")]);
        Assert.Equal("spare", Assert.Single(found).File.Id);
    }

    [Fact]
    public void OtherFiles_AreLeftOut()
    {
        const string name = "vrchat_20240301_211503250_1920x1080.png";
        Assert.Empty(SpareCopies.Find([File("a", "holiday.png"), File("b", "gallery_pack_1.png"), File("c", "vrchat_20250301_211503250_1920x1080.png")], [Local("used")]));
        Assert.Empty(SpareCopies.Find([File("new", name)], [Local(null)]));             // its own upload, not matched yet
        Assert.Empty(SpareCopies.Find([File("old", name)], [Local("used", "old")]));    // the sync removes this one itself
    }
}
