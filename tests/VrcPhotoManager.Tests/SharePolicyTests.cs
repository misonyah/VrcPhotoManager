using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class SharePolicyTests
{
    [Theory]
    [InlineData("general", null, true)]
    [InlineData("sensitive", null, true)]
    [InlineData("questionable", null, false)]
    [InlineData("explicit", null, false)]
    [InlineData(null, null, false)]
    [InlineData("something-new", null, false)]
    [InlineData("explicit", SharePolicy.Ok, true)]
    [InlineData(null, SharePolicy.Ok, true)]
    [InlineData("general", SharePolicy.Never, false)]
    [InlineData("general", "unknown-decision", false)]
    public void Rule(string? rating, string? decision, bool allowed)
    {
        Assert.Equal(allowed, SharePolicy.IsAllowed(rating, decision));
        Assert.Equal(allowed, SharePolicy.BlockReason(rating, decision) is null);
    }

    [Theory]
    [InlineData("explicit", "general", true)]
    [InlineData("questionable", "sensitive", true)]
    [InlineData(null, "general", true)]
    [InlineData("something-new", "general", true)]
    [InlineData("explicit", "questionable", false)]
    [InlineData(null, "explicit", false)]
    [InlineData("general", "explicit", false)]
    [InlineData("general", "sensitive", false)]
    public void RatingUnblocks(string? from, string to, bool unblocks) =>
        Assert.Equal(unblocks, SharePolicy.RatingUnblocks(from, to));

    private static Photo P(long id, string? rating, double? score = null, bool uploaded = false, string? decision = null) => new()
    {
        Id = id, Rating = rating, UnsafeScore = score, ShareDecision = decision,
        RemoteStatus = uploaded ? RemoteStatus.Uploaded : RemoteStatus.NotUploaded,
    };

    [Fact]
    public void ReviewOrder_UploadedDoubtsFirst_ThenBlocked_ThenCloseCalls_ThenUnrated()
    {
        var order = SharePolicy.ReviewOrder([
            P(1, null), P(2, "sensitive", 0.2), P(3, "questionable", 0.6), P(4, "explicit", 0.9),
            P(5, "general", 0.3, uploaded: true), P(6, "explicit", 0.75, uploaded: true),
            P(7, "general", 0.01), P(8, "sensitive"), P(9, "sensitive", 0.4),
            P(10, "explicit", 0.99, decision: SharePolicy.Never), P(11, "explicit", 0.99, uploaded: true, decision: SharePolicy.Ok),
        ]).Select(p => p.Id);
        Assert.Equal([6, 5, 4, 3, 9, 2, 1], order);
    }

    [Fact]
    public void DecisionAndScore_ArePersisted_AndSurviveARatingChange()
    {
        using var db = new TempDb();
        long id = db.AddUploadedPhoto("a").Id;
        db.Photos.SetShareDecision(id, SharePolicy.Never);
        db.Photos.SetScannerRating(id, "general", 0.02);
        var p = db.Photos.GetById(id)!;
        Assert.Equal((SharePolicy.Never, "general", 0.02, false), (p.ShareDecision, p.Rating, p.UnsafeScore, p.RatingByUser));
        Assert.False(SharePolicy.IsAllowed(p));
        db.Photos.SetShareDecision(id, null);
        Assert.Null(db.Photos.GetAll().Single().ShareDecision);
    }

    [Fact]
    public void ScannerNeverOverwritesAnExistingRating()
    {
        using var db = new TempDb();
        long id = db.AddUploadedPhoto("a", rating: null).Id;
        db.Photos.SetRating(id, "explicit");
        db.Photos.SetScannerRating(id, "general", 0.02);
        var p = db.Photos.GetById(id)!;
        Assert.Equal(("explicit", true, 0.02), (p.Rating, p.RatingByUser, p.UnsafeScore));
        db.Photos.SetRating(id, null);
        Assert.False(db.Photos.GetById(id)!.RatingByUser);
    }

    [Fact]
    public void GalleryAndIndex_LeaveBlockedPhotosOut()
    {
        using var db = new TempDb();
        db.AddUploadedPhoto("fine");
        db.AddUploadedPhoto("explicit", rating: "explicit");
        db.AddUploadedPhoto("unrated", rating: null);
        db.Photos.SetShareDecision(db.AddUploadedPhoto("never").Id, SharePolicy.Never);
        db.Photos.SetShareDecision(db.AddUploadedPhoto("okayed", rating: "explicit").Id, SharePolicy.Ok);
        string[] expected = ["fine", "okayed"];
        Assert.Equal(expected, db.Photos.GetGalleryCandidates().Select(p => p.RemoteId));
        Assert.Equal(expected, db.Photos.GetUploadedPhotoUrlsForIndex().Select(p => p.Url.Split('/')[^1].Replace(".png", "")));
    }
}
