using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class PhotoDeletionTests
{
    private static Photo Photo(long id, string? path, long library = 1, bool uploaded = false, string? discord = null) => new()
    {
        Id = id, LocalPath = path, LibraryId = library, RemoteSourceId = discord, RemoteStatus = uploaded ? RemoteStatus.Uploaded : default,
    };

    private static PhotoDeletion Plan(params Photo[] photos) => PhotoDeletion.Plan(photos,
        new Dictionary<long, string> { [1] = @"X:\a", [2] = @"Y:\unplugged" }, p => p.Contains("here"), f => f == @"X:\a");

    [Fact]
    public void Plan_KeepsUploadedDiscordAndUnreachablePhotos()
    {
        var plan = Plan(Photo(1, @"X:\a\here.png"), Photo(2, @"X:\a\missing.png"), Photo(3, @"X:\a\here2.png", uploaded: true),
            Photo(4, @"X:\a\here3.png", library: 9, discord: "1_0"), Photo(5, @"Y:\unplugged\b.png", library: 2), Photo(6, null));
        Assert.Equal([1], plan.ToRecycle.Select(p => p.Id));
        Assert.Equal([2], plan.AlreadyGone.Select(p => p.Id));
        Assert.Equal([3], plan.Uploaded.Select(p => p.Id));
        Assert.Equal([4, 5, 6], plan.NotLocal.Select(p => p.Id));
        string question = plan.Question();
        Assert.Contains("here.png", question);
        Assert.Contains("1 photo still on VRCDN will be kept", question);
    }

    [Fact]
    public void Question_NamesTheCount() =>
        Assert.StartsWith("Move 2 photos to the Recycle Bin?", Plan(Photo(1, @"X:\a\here.png"), Photo(2, @"X:\a\here2.png")).Question());

    [Fact]
    public void DeletePhotos_RemovesEverythingAboutThem_AndNothingElse()
    {
        using var db = new TempDb();
        long gone = db.AddUploadedPhoto("r1").Id, stays = db.AddUploadedPhoto("r2").Id;
        using (var ctx = db.Context())
        {
            foreach (long id in new[] { gone, stays })
            {
                var face = new DetectedFace { PhotoId = id, Width = 5, Height = 5 };
                ctx.DetectedFaces.Add(face);
                ctx.SaveChanges();
                ctx.FaceLabels.Add(new FaceLabel { DetectedFaceId = face.Id, Confirmed = true });
                ctx.PhotoPlayers.Add(new PhotoPlayer { PhotoId = id, UserId = "usr_a", DisplayName = "A" });
                ctx.AvatarRegions.Add(new AvatarRegion { PhotoId = id });
                ctx.MomentChoices.Add(new MomentChoice { PhotoId = id });
            }
            ctx.SaveChanges();
        }

        db.Photos.DeletePhotos([gone]);

        using var after = db.Context();
        Assert.Equal([stays], after.Photos.Select(p => p.Id));
        Assert.Equal([stays], after.DetectedFaces.Select(f => f.PhotoId));
        Assert.Equal([stays], after.PhotoPlayers.Select(p => p.PhotoId));
        Assert.Equal([stays], after.AvatarRegions.Select(r => r.PhotoId));
        Assert.Equal([stays], after.MomentChoices.Select(c => c.PhotoId));
        Assert.Single(after.FaceLabels);
    }
}
