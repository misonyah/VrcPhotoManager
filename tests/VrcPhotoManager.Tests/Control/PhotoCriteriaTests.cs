using System.Text.Json;
using VrcPhotoManager.Services.Control;
using Xunit;

namespace VrcPhotoManager.Tests.Control;

public class PhotoCriteriaTests
{
    private static PhotoFacts Photo(int faces = 0, string? world = null, DateTime? captured = null, long id = 1, int people = 0) =>
        new(id, "VRChat_test.png", captured, world, null, "NotUploaded", null, 1, "Library", false, faces, people, false);

    private static PhotoFacts Avatar(string? type, bool classified) =>
        Photo() with { AvatarType = type, AvatarClassified = classified };

    [Fact]
    public void Avatar_SpecialValuesMatchTheAppFilter()
    {
        var unclassified = Avatar(null, classified: false);
        var noMatch = Avatar(null, classified: true);
        var rusk = Avatar("Rusk", classified: true);

        var u = new PhotoCriteria { Avatar = "Unclassified" };
        Assert.True(u.Matches(unclassified, null, null));
        Assert.False(u.Matches(noMatch, null, null));
        Assert.False(u.Matches(rusk, null, null));

        var n = new PhotoCriteria { Avatar = "No confident match" };
        Assert.False(n.Matches(unclassified, null, null));
        Assert.True(n.Matches(noMatch, null, null));
        Assert.False(n.Matches(rusk, null, null));

        var r = new PhotoCriteria { Avatar = "rusk" };
        Assert.True(r.Matches(rusk, null, null));
        Assert.False(r.Matches(noMatch, null, null));
    }

    [Fact]
    public void Status_BlockedValuesMatchTheAppFilter()
    {
        var fine = Photo();
        var blocked = Photo() with { Blocked = true };
        var blockedOnline = Photo() with { Blocked = true, Status = "Uploaded" };

        var b = new PhotoCriteria { Status = "Blocked" };
        Assert.False(b.Matches(fine, null, null));
        Assert.True(b.Matches(blocked, null, null));
        Assert.True(b.Matches(blockedOnline, null, null));

        var online = new PhotoCriteria { Status = "Blocked, on VRCDN" };
        Assert.False(online.Matches(blocked, null, null));
        Assert.True(online.Matches(blockedOnline, null, null));
        Assert.False(online.Matches(fine with { Status = "Uploaded" }, null, null));
    }

    [Theory]
    [InlineData("Any", null, null)]
    [InlineData(null, "All", null)]
    [InlineData(null, null, "All")]
    public void AnyAndAll_AreNoCriterion(string? avatar, string? rating, string? status)
    {
        var c = new PhotoCriteria { Avatar = avatar, Rating = rating, Status = status };
        Assert.True(c.IsEmpty);
        Assert.True(c.Matches(Avatar("Rusk", classified: true), null, null));
    }

    [Fact]
    public void Files_MatchByNameOnly()
    {
        var c = new PhotoCriteria { Files = ["vrchat_TEST.png", "other.png"] };
        Assert.False(c.IsEmpty);
        Assert.True(c.Matches(Photo(), null, null));
        Assert.False(c.Matches(Photo() with { FileName = "test.png" }, null, null));
        Assert.True(new PhotoCriteria { Files = [] }.IsEmpty);
    }

    [Fact]
    public void FacesMin_IsAtLeast()
    {
        var c = new PhotoCriteria { FacesMin = 2 };
        Assert.False(c.Matches(Photo(faces: 1), null, null));
        Assert.True(c.Matches(Photo(faces: 2), null, null));
        Assert.True(c.Matches(Photo(faces: 3), null, null));
    }

    [Fact]
    public void FacesMax_IsAtMost()
    {
        var c = new PhotoCriteria { FacesMax = 1 };
        Assert.True(c.Matches(Photo(faces: 1), null, null));
        Assert.False(c.Matches(Photo(faces: 2), null, null));
    }

    [Fact]
    public void PeopleInWorldMin_UsesInstanceCount()
    {
        var c = new PhotoCriteria { PeopleInWorldMin = 5 };
        Assert.False(c.Matches(Photo(people: 4), null, null));
        Assert.True(c.Matches(Photo(people: 5), null, null));
    }

    [Fact]
    public void World_IsCaseInsensitiveSubstring()
    {
        var c = new PhotoCriteria { World = "black cat" };
        Assert.True(c.Matches(Photo(world: "The Black Cat"), null, null));
        Assert.False(c.Matches(Photo(world: "Midnight Rooftop"), null, null));
        Assert.False(c.Matches(Photo(world: null), null, null));
    }

    [Fact]
    public void TakenBounds_AreInclusiveByDate()
    {
        var c = new PhotoCriteria { TakenAfter = new DateOnly(2026, 3, 1), TakenBefore = new DateOnly(2026, 3, 31) };
        Assert.True(c.Matches(Photo(captured: new DateTime(2026, 3, 1, 0, 0, 1)), null, null));
        Assert.True(c.Matches(Photo(captured: new DateTime(2026, 3, 31, 23, 59, 0)), null, null));
        Assert.False(c.Matches(Photo(captured: new DateTime(2026, 2, 28, 23, 59, 0)), null, null));
        Assert.False(c.Matches(Photo(captured: new DateTime(2026, 4, 1)), null, null));
    }

    [Fact]
    public void DateBound_FailsPhotoWithoutCaptureTime()
    {
        var c = new PhotoCriteria { TakenAfter = new DateOnly(2020, 1, 1) };
        Assert.False(c.Matches(Photo(captured: null), null, null));
    }

    [Fact]
    public void PlayerSets_ExcludedBeatsRequired()
    {
        var c = new PhotoCriteria { PlayersRequired = ["a"], PlayersExcluded = ["b"] };
        var required = new HashSet<long> { 1, 2 };
        var excluded = new HashSet<long> { 2 };
        Assert.True(c.Matches(Photo(id: 1), required, excluded));
        Assert.False(c.Matches(Photo(id: 2), required, excluded));
        Assert.False(c.Matches(Photo(id: 3), required, excluded));
    }

    [Fact]
    public void Selected_FiltersOnSelection()
    {
        var c = new PhotoCriteria { Selected = true };
        Assert.False(c.Matches(Photo(), null, null));
        Assert.True(c.Matches(Photo() with { Selected = true }, null, null));
    }

    [Fact]
    public void IsEmpty_OnlyWithoutAnyCriterion()
    {
        Assert.True(new PhotoCriteria().IsEmpty);
        Assert.False(new PhotoCriteria { FacesMin = 2 }.IsEmpty);
        Assert.False(new PhotoCriteria { PlayersRequired = ["x"] }.IsEmpty);
    }

    [Fact]
    public void Json_UsesSnakeCaseNames()
    {
        var c = JsonSerializer.Deserialize<PhotoCriteria>(
            """{"faces_min":2,"people_in_world_min":3,"taken_after":"2026-03-01","players_excluded":["me"]}""",
            ControlJson.Options)!;
        Assert.Equal(2, c.FacesMin);
        Assert.Equal(3, c.PeopleInWorldMin);
        Assert.Equal(new DateOnly(2026, 3, 1), c.TakenAfter);
        Assert.Equal(["me"], c.PlayersExcluded!);
    }
}
