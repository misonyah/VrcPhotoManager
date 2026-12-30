using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class PhotographerStatsTests
{
    private static Photo Photo(long id, string? author = null, string? name = null, string folder = "Shared", int day = 1,
        bool uploaded = false, string? credit = null) => new()
    {
        Id = id, LibraryId = 1, LocalPath = $@"X:\Pictures\{folder}\VRChat_2024-03-{day:00}_21-15-03.250_1920x1080.png",
        AuthorId = author, AuthorDisplayName = name, PhotographerOverride = credit,
        RemoteStatus = uploaded ? RemoteStatus.Uploaded : default,
    };

    private static PhotographerStats Count(string? self, HashSet<long> placed, params Photo[] photos) =>
        PhotographerStats.Count(photos, new PhotoInfo(self, new Dictionary<long, string> { [1] = @"X:\Pictures" }), placed);

    [Fact]
    public void CountsLibraryUploadedAndGallery_PerPhotographer()
    {
        var stats = Count("usr_self", [1, 4],
            Photo(1, "usr_self", "Me", uploaded: true), Photo(2, folder: "2024-03"), Photo(3, "usr_self", "Me"),
            Photo(4, "usr_a", "PhotographerA", uploaded: true), Photo(5, "usr_a", "PhotographerA", uploaded: true),
            Photo(6), Photo(7, "usr_a", "PhotographerA", credit: ""));
        Assert.Equal([new("You", 3, 1, 1), new("PhotographerA", 2, 2, 1), new("No credit (your choice)", 1, 0, 0), new("Unknown", 1, 0, 0)], stats.Rows);
        Assert.Equal(new PhotographerCount("Total", 7, 3, 2), stats.Total);
    }

    [Fact]
    public void RenamedPhotographer_IsOneRow_UnderTheNewestName_WithPhotosCreditedByHand()
    {
        var stats = Count("usr_self", [], Photo(1, "usr_a", "NewName", day: 9), Photo(2, "usr_a", "OldName", day: 2), Photo(3, credit: "NewName"));
        Assert.Equal([new("NewName", 3, 0, 0)], stats.Rows);
    }

    [Fact]
    public void PhotographerCalledUnknown_IsNotTheUnknownRow() =>
        Assert.Equal(2, Count("usr_self", [], Photo(1, "usr_a", "Unknown"), Photo(2)).Rows.Count);

    [Fact]
    public void WithoutTheUsersId_RecordedAuthorsAreOneRow() =>
        Assert.Equal([new(PhotographerStats.SelfNotKnown, 2, 0, 0)], Count(null, [], Photo(1, "usr_a", "A"), Photo(2, "usr_b", "B")).Rows);
}
