using Xunit;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Control;

namespace VrcPhotoManager.Tests;

public class WornAvatarsTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static string Img(char c, int version = 1) =>
        $"https://api.vrchat.cloud/api/1/image/file_{new string(c, 8)}-0000-0000-0000-000000000000/{version}/256";

    private static readonly AvatarChange[] Changes =
    [
        new(T0, "Rindo V3", Img('a'), Img('0')),
        new(T0.AddDays(3), "Milltina Key", Img('b'), Img('a', 2)),   // still Rindo until now
        new(T0.AddDays(4), "Fox", Img('c'), Img('d')),               // VRCX missed a change to 'd'
    ];

    [Fact]
    public void Before_the_first_change_nothing_is_known() =>
        Assert.Null(WornAvatars.WornAt(Changes, T0.AddSeconds(-1)));

    [Fact]
    public void An_old_change_counts_when_the_next_one_confirms_it() =>
        Assert.Equal("Rindo V3", WornAvatars.WornAt(Changes, T0.AddDays(2)));

    [Fact]
    public void A_missed_change_gives_no_name_even_shortly_after() =>
        Assert.Null(WornAvatars.WornAt(Changes, T0.AddDays(3).AddMinutes(1)));

    [Fact]
    public void The_latest_change_counts_only_while_recent()
    {
        Assert.Equal("Fox", WornAvatars.WornAt(Changes, T0.AddDays(4)));
        Assert.Equal("Fox", WornAvatars.WornAt(Changes, T0.AddDays(4).AddHours(12)));
        Assert.Null(WornAvatars.WornAt(Changes, T0.AddDays(4).AddHours(13)));
    }

    [Fact]
    public void An_unnamed_avatar_or_unknown_images_give_no_name()
    {
        Assert.Null(WornAvatars.WornAt([new(T0, " ", Img('a'), null)], T0));
        Assert.Null(WornAvatars.WornAt([new(T0, "Loading...", Img('a'), null)], T0));
        Assert.Null(WornAvatars.WornAt([new(T0, "avtr_28931182-c41f-476d-a4d8-93db792857dc", Img('a'), null)], T0));
        Assert.Null(WornAvatars.WornAt([new(T0, "A", null, null), new(T0.AddHours(2), "B", Img('b'), null)], T0.AddHours(1)));
    }

    [Theory]
    [InlineData("MANUKA_Poiyomi Rein", "Manuka")]
    [InlineData("マヌカ ver1.02", "Manuka")]
    [InlineData("Mamoming - Key - Milltina", "Milltina")]
    [InlineData("Moeka", null)]
    [InlineData("Manuka x Rindo", null)]
    [InlineData("foofy", null)]
    public void Base_comes_from_the_avatar_name(string name, string? expected) =>
        Assert.Equal(expected, WornAvatars.BaseOf(name));

    [Theory]
    [InlineData("manuka", true)]
    [InlineData("Manuka Winter", true)]
    [InlineData("Rusk", false)]
    [InlineData("Unclassified", true)] // the classifier never ran; that is a separate question
    public void Criteria_match_worn_avatars_by_name_or_base(string wanted, bool expected)
    {
        var facts = new PhotoFacts(1, "a.png", null, null, null, "NotUploaded", null, 1, null, true, 1, 1, false,
            AvatarClassified: false, WornAvatars: [new("Someone", "Manuka Winter", "Manuka")]);
        Assert.Equal(expected, new PhotoCriteria { Avatar = wanted }.Matches(facts, null, null));
    }

    [Fact]
    public void Only_confirmed_tags_of_people_with_a_VRChat_id_are_looked_up()
    {
        using var db = new TempDb();
        long photo = db.AddUploadedPhoto("r1").Id;
        using (var ctx = db.Context())
        {
            var known = new RegisteredPerson { Name = "Known", VrcUserId = "usr_1" };
            var manual = new RegisteredPerson { Name = "Manual" };
            ctx.AddRange(known, manual);
            ctx.SaveChanges();
            void Face(long person, bool confirmed, bool deleted)
            {
                var face = new DetectedFace { PhotoId = photo, X = 1, Y = 1, Width = 9, Height = 9, Deleted = deleted };
                ctx.Add(face);
                ctx.SaveChanges();
                ctx.Add(new FaceLabel { DetectedFaceId = face.Id, PersonId = person, Confirmed = confirmed, Source = FaceLabelSource.Manual });
                ctx.SaveChanges();
            }
            Face(known.Id, true, false);
            Face(known.Id, true, false); // the same person twice, e.g. in a mirror
            Face(known.Id, false, false);
            Face(known.Id, true, true);
            Face(manual.Id, true, false);
        }
        Assert.Equal([(photo, "usr_1", "Known")], new FaceRepository(db.Path).GetTaggedVrcUsers());
    }
}
