using VrcPhotoManager.Models;
using VrcPhotoManager.Services.BestPhotos;
using Xunit;

namespace VrcPhotoManager.Tests.BestPhotos;

public class BestPhotosTests
{
    private static readonly DateTime T0 = new(2025, 5, 1, 21, 0, 0);
    private static readonly Dictionary<long, bool> None = [];

    /// <summary>look = which picture it is: photos with the same number look the same.</summary>
    private static Candidate C(long id, double seconds = 0, int look = 1, string? world = "w1", double smile = 0.5, bool uploaded = false,
        double camera = 0.5, double closed = 0, double cut = 0, int faces = 2, double sharp = 3, string[]? people = null)
    {
        var rng = new Random(look);
        var layout = new byte[PhotoAnalysis.LayoutSize];
        rng.NextBytes(layout);
        var tags = new TagVector([.. Enumerable.Range(0, 20).Select(i => ((ushort)(look * 100 + i), (byte)200))]);
        return new Candidate(id, T0.AddSeconds(seconds), world, uploaded, people ?? [], new PhotoAnalysis
        {
            PhotoId = id, Faces = faces, Smile = smile, EyesClosed = closed, Camera = camera, CutOff = cut,
            Sharpness = sharp, Brightness = 100, Layout = layout, Tags = tags.ToBytes(),
        });
    }

    private static long[][] Ids(IEnumerable<IReadOnlyList<Candidate>> groups) => [.. groups.Select(g => g.Select(c => c.Id).ToArray())];

    [Fact]
    public void TinyFacesDontMakeAPhotoOfPeople()
    {
        Assert.False(BestPhotosPlanner.IsVisibleFace(60, 7680, 4320));
        Assert.True(BestPhotosPlanner.IsVisibleFace(80, 4320, 7680));
        var p = BestPhotosPlanner.WithVisibleFaces(C(1, faces: 8, smile: 0.9, camera: 0.9), [60, 50], 7680, 4320);
        Assert.Equal((0, 0.0, 0.0, 0.0), (p.Analysis.Faces, p.Analysis.Smile, p.Analysis.Camera, p.Presence));
        Assert.Equal(1, BestPhotosPlanner.WithVisibleFaces(C(1), [400], 7680, 4320).Presence);
        Assert.InRange(BestPhotosPlanner.WithVisibleFaces(C(1), [100], 7680, 4320).Presence, 0.3, 0.35);
    }

    [Fact]
    public void DifferentSceneryWithTheSameThingsInIt_IsNotARepeat()
    {
        static Candidate Look(Candidate c, int layout) => new(c.Id, c.Time, c.WorldId, false, [],
            new PhotoAnalysis { Faces = c.Analysis.Faces, Tags = c.Analysis.Tags, Layout = C(9, look: layout).Analysis.Layout });
        Assert.Equal(2, MomentGrouper.Group([Look(C(1, faces: 0), 1), Look(C(2, 5, faces: 0), 2)]).Count);
        Assert.Single(MomentGrouper.Group([Look(C(1), 1), Look(C(2, 5), 2)]));
        Assert.Single(MomentGrouper.Group([C(1, faces: 0), C(2, 5, faces: 0)]));
    }

    [Theory]
    [InlineData("VRChat_2025-03-02_05-56-21.979_7680x4320.png", 7680, 4320, true)]
    [InlineData("VRChat_3840x2160_2021-11-13_03-34-02.094.png", 3840, 2160, true)]
    [InlineData("VRChat_2025-03-02_05-56-21.979_2048x1440.png", 2048, 1440, false)] // a Print
    [InlineData("VRChat_2025-03-02_05-56-21.979_2048x1440_print_cropped.png", 1920, 1080, false)]
    [InlineData("VRChat_2025-03-02_05-56-21.979_320x320.png", 320, 320, false)]
    [InlineData("SomeName_2024-12-21_05-27-37.919_prnt_76db0ea5-997c-4e9e-981b-e2ba11c5fd20.png", 1920, 1080, false)] // a saved Print
    [InlineData("image-71.png", 1920, 1080, false)]
    [InlineData(null, 1920, 1080, false)]
    public void OnlyCameraPhotosTakePart(string? fileName, int width, int height, bool expected) =>
        Assert.Equal(expected, BestPhotosPlanner.IsCameraPhoto(fileName, width, height));

    [Fact]
    public void TagVector_RoundTripsAndComparesByContent()
    {
        var a = new TagVector([(3, 200), (9, 100)]);
        Assert.Equal(1, TagVector.FromBytes(a.ToBytes()).Similarity(a), 5);
        Assert.Equal(0, a.Similarity(new TagVector([(4, 200)])), 5);
    }

    [Fact]
    public void Moments_GroupSimilarPhotosCloseInTimeInOneWorld() =>
        Assert.Equal([[1, 2], [3], [4], [5]], Ids(MomentGrouper.Group([
            C(2, 20), C(1), C(3, 30, look: 2), C(4, 40, world: "w2"), C(5, 2000)])));

    [Fact]
    public void Moments_InterleavedPicturesStillFindTheirGroup() =>
        Assert.Equal([[1, 3], [2, 4]], Ids(MomentGrouper.Group([C(1), C(2, 5, look: 2), C(3, 10), C(4, 15, look: 2)])));

    [Fact]
    public void Moments_UnknownWorldMatchesAny() =>
        Assert.Equal([[1, 2]], Ids(MomentGrouper.Group([C(1), C(2, 5, world: null)])));

    private static long Best(params Candidate[] photos) => PhotoScorer.Rank(photos, PhotoScorer.StandardWeights)[0].Photo.Id;

    [Fact]
    public void Best_PrefersSmilesCameraWholeFacesAndSharpness()
    {
        Assert.Equal(2, Best(C(1, smile: 0.1), C(2, smile: 0.9)));
        Assert.Equal(2, Best(C(1, camera: 0.1), C(2, camera: 0.9)));
        Assert.Equal(2, Best(C(1, cut: 1), C(2)));
        Assert.Equal(2, Best(C(1, sharp: 2), C(2, sharp: 3)));
        Assert.Equal(2, Best(C(1, faces: 1), C(2, faces: 5)));
    }

    [Fact]
    public void Best_ClosedEyesOnlyCountAgainstAPhotoWithoutASmile()
    {
        Assert.Equal(2, Best(C(1, smile: 0.1, closed: 0.9), C(2, smile: 0.1)));
        Assert.Equal(1, Best(C(1, smile: 0.8, closed: 0.9, camera: 0.1), C(2, smile: 0.7, camera: 0.6)));
    }

    private static Moment One(IReadOnlyList<Candidate> photos, Dictionary<long, bool>? choices = null) =>
        Assert.Single(BestPhotosPlanner.PickAll([photos], choices ?? [], PhotoScorer.StandardWeights));

    [Fact]
    public void Pick_NearTie_KeepsTheUploadedOne_AndAsks()
    {
        var m = One([C(1, smile: 0.52, look: 1), C(2, smile: 0.50, look: 2, uploaded: true)]);
        Assert.Equal([2], m.Keep.Select(k => k.Id));
        Assert.True(m.CloseCall);
    }

    [Fact]
    public void Pick_PracticallyTheSamePicture_IsNoQuestion() =>
        Assert.False(One([C(1, smile: 0.52), C(2, smile: 0.50)]).CloseCall);

    [Fact]
    public void Pick_ClearWinner_IsNoQuestion_AndBeatsAnUploadedOne()
    {
        var m = One([C(1, smile: 0.95, look: 1), C(2, smile: 0.05, look: 2, uploaded: true)]);
        Assert.Equal([1], m.Keep.Select(k => k.Id));
        Assert.False(m.CloseCall);
    }

    [Fact]
    public void Choice_BeatsTheScore_AndCanKeepSeveralOrNone()
    {
        Candidate[] p = [C(1, smile: 0.9), C(2, smile: 0.1), C(3, smile: 0.1)];
        Assert.Equal([2, 3], One(p, new() { [1] = false, [2] = true, [3] = true }).Keep.Select(k => k.Id).Order());
        var none = One(p, new() { [1] = false, [2] = false, [3] = false });
        Assert.Empty(none.Keep);
        Assert.True(none.Decided);
    }

    [Fact]
    public void Choice_WithANewPhotoAdded_KeepsWhatWasChosen_AndAsksAgain()
    {
        var m = One([C(1, smile: 0.1), C(2, smile: 0.9), C(3, smile: 0.9)], new() { [1] = true, [2] = false });
        Assert.Equal([1], m.Keep.Select(k => k.Id));
        Assert.False(m.Decided);
        Assert.True(m.CloseCall);
    }

    [Fact]
    public void Ranking_FriendsAndGroupsBeatAnEmptyRoom_AndOneEveningCannotFillTheList()
    {
        var moments = new List<IReadOnlyList<Candidate>>();
        for (int d = 1; d <= 10; d++) moments.Add([C(100 + d, d * 86400, world: "home", people: ["friend"])]);
        for (int i = 0; i < 6; i++) moments.Add([C(200 + i, 20 * 86400 + i * 600, world: "home", people: ["friend"])]);
        moments.Add([C(300, 30 * 86400, faces: 0, world: "home", smile: 0, camera: 0)]);
        var ranked = MomentRanker.Rank(BestPhotosPlanner.PickAll(moments, None, PhotoScorer.StandardWeights), selfId: null);

        Assert.Equal(17, ranked.Count);
        Assert.Equal(300, ranked[^1].Moment.Keep[0].Id);
        Assert.True(ranked.Take(10).Count(r => r.Moment.Keep[0].Id is >= 200 and < 300) <= 2);
    }

    [Fact]
    public void Ranking_NamesAReunion()
    {
        var moments = new List<IReadOnlyList<Candidate>>();
        foreach (int d in new[] { 0, 1, 2, 3, 200 }) moments.Add([C(d + 1, d * 86400, people: ["friend", "me"])]);
        var last = MomentRanker.Rank(BestPhotosPlanner.PickAll(moments, None, PhotoScorer.StandardWeights), "me").Single(r => r.Moment.Keep[0].Id == 201);
        Assert.Contains(last.Reasons, r => r.Contains("197 days"));
    }

    [Fact]
    public void Plan_SplitsUploadsAndRepeats_AndStopsAtTheSpaceLeft()
    {
        IReadOnlyList<Candidate>[] groups = [
            [C(1, smile: 0.9, uploaded: true), C(2, smile: 0.1, uploaded: true)],
            [C(3, 86400, smile: 0.9)], [C(4, 2 * 86400, smile: 0.9)], [C(5, 3 * 86400, smile: 0.9)]];
        var ranked = MomentRanker.Rank(BestPhotosPlanner.PickAll(groups, None, PhotoScorer.StandardWeights), null);
        var plan = BestPhotosPlanner.Plan(ranked, bytesFree: 25, bytesPerPhoto: 10);
        Assert.Equal([2], plan.Repeats.Select(r => r.Photo.Id));
        Assert.Equal(1, plan.Repeats[0].KeptInstead?.Id);
        Assert.Equal(3, plan.Uploads.Count);
        Assert.Equal(2, plan.UploadsThatFit);
    }

    /// <summary>Someone who dislikes smiles and wants eye contact: the opposite of the standard weights.</summary>
    private static List<LabelledMoment> Choices(int n, bool consistent)
    {
        var rng = new Random(7);
        return [.. Enumerable.Range(0, n).Select(i =>
        {
            Candidate[] p = [.. Enumerable.Range(0, 3).Select(k => C(i * 10 + k, i * 86400 + k, smile: rng.NextDouble(), camera: rng.NextDouble()))];
            long kept = consistent ? p.MaxBy(x => x.Analysis.Camera - x.Analysis.Smile)!.Id : p[rng.Next(3)].Id;
            return new LabelledMoment(p, [kept]);
        })];
    }

    [Fact]
    public void Learning_FollowsAConsistentTaste()
    {
        var r = PickTrainer.Train(Choices(80, consistent: true));
        Assert.True(r.UseLearned);
        Assert.True(r.LearnedAccuracy > r.StandardAccuracy + 0.2);
        Assert.Equal(1, PhotoScorer.Rank([C(1, smile: 0.1, camera: 0.9), C(2, smile: 0.9, camera: 0.1)], r.Weights)[0].Photo.Id);
    }

    [Fact]
    public void Learning_StaysOffForTooFewOrRandomChoices()
    {
        Assert.False(PickTrainer.Train(Choices(10, consistent: true)).UseLearned);
        var random = PickTrainer.Train(Choices(80, consistent: false));
        Assert.False(random.UseLearned);
        Assert.Equal(PhotoScorer.StandardWeights, random.Weights);
        Assert.False(PickTrainer.Train([]).UseLearned);
    }
}
