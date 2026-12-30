using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class PhotoInfoTests
{
    private const string Root = @"X:\Pictures\VRChat";
    private const string Name = "VRChat_2024-03-01_21-15-03.250_1920x1080.png";
    private static PhotoInfo Info(string? self = "usr_self") => new(self, new Dictionary<long, string> { [1] = Root });

    private static Photo Photo(string path = Root + @"\" + Name, string? author = null, string? authorName = null, long library = 1) => new()
    {
        LibraryId = library, LocalPath = path, RemoteId = "r", AuthorId = author, AuthorDisplayName = authorName,
        WorldName = "Example World", WorldId = "wrld_00000000",
    };

    [Theory]
    [InlineData("usr_self", "Me", null)]
    [InlineData("usr_other", " PhotographerA ", "PhotographerA")]
    [InlineData("usr_other", null, "?")]
    [InlineData("usr_other", " ", "?")]
    public void RecordedAuthor_IsCredited_UnlessItIsTheUser(string id, string? name, string? credit) =>
        Assert.Equal(credit, Info().Photographer(Photo(author: id, authorName: name)));

    [Theory]
    [InlineData(Root + @"\2024-03\" + Name, 1, null)]
    [InlineData(Root + @"\2024-13\" + Name, 1, "?")]
    [InlineData(Root + @"\" + Name, 1, "?")]
    [InlineData(Root + @"\Shared\2024-03\" + Name, 1, "?")]
    [InlineData(@"X:\Pictures\Other\2024-03\" + Name, 1, "?")]
    [InlineData(Root + @"\2024-03\" + Name, 2, "?")]
    [InlineData(null, 2, "?")]
    public void WithoutAuthor_OnlyTheUsersMonthFoldersNeedNoCredit(string? path, long library, string? credit) =>
        Assert.Equal(credit, Info().Photographer(Photo(path!, library: library)));

    [Fact]
    public void IsOwn_OnlyWhenSomethingSaysSo_AndNoCreditWasSet()
    {
        var mine = Photo(author: "usr_self", authorName: "Me");
        Assert.True(Info().IsOwn(mine));
        Assert.True(Info().IsOwn(Photo(Root + @"\2024-03\" + Name)));
        Assert.False(Info().IsOwn(Photo(author: "usr_other", authorName: "PhotographerA")));
        Assert.False(Info().IsOwn(Photo()));
        var print = Photo(Root + @"\2024-03\" + Name);
        (print.Width, print.Height) = (2048, 1440);
        Assert.False(Info().IsOwn(print));
        Assert.False(Info(self: null).IsOwn(mine));        // could be anybody's
        mine.PhotographerOverride = "";
        Assert.False(Info().IsOwn(mine));
    }

    [Fact]
    public void PhotographerKnown_ForOwnNamedAndCorrectedPhotos()
    {
        Assert.True(Info().PhotographerKnown(Photo(author: "usr_self", authorName: "Me")));
        Assert.True(Info().PhotographerKnown(Photo(Root + @"\2024-03\" + Name)));
        Assert.True(Info().PhotographerKnown(Photo(author: "usr_other", authorName: "PhotographerA")));
        var p = Photo();
        Assert.False(Info().PhotographerKnown(p));
        p.PhotographerOverride = "";                       // "no credit line" doesn't say who took it
        Assert.False(Info().PhotographerKnown(p));
        p.PhotographerOverride = "PhotographerA";
        Assert.True(Info().PhotographerKnown(p));
    }

    [Fact]
    public void MonthFolder_IgnoresCaseAndTrailingSlashOfTheLibrary() =>
        Assert.Null(new PhotoInfo("usr_self", new Dictionary<long, string> { [1] = @"x:\pictures\vrchat\" }).Photographer(Photo(Root + @"\2024-03\" + Name)));

    [Fact]
    public void UnknownSelf_CreditsNobodyFromMetadata_AndSaysSo()
    {
        var photo = Photo(author: "usr_other", authorName: "PhotographerA");
        Assert.Null(Info(self: null).Photographer(photo));
        Assert.True(Info(self: null).CreditSkipped(photo));
        Assert.False(Info().CreditSkipped(photo));
        photo.PhotographerOverride = "PhotographerB";
        Assert.Equal("PhotographerB", Info(self: null).Photographer(photo));
        Assert.False(Info(self: null).CreditSkipped(photo));
    }

    [Fact]
    public void Overrides_Win_AndEmptyPhotographerMeansNoCredit()
    {
        var p = Photo(author: "usr_other", authorName: "PhotographerA");
        p.PhotographerOverride = "";
        (p.WorldOverride, p.Caption, p.CapturedOverride) = ("Better Name", " A title ", "2023-12-31T23:59:58.5");
        var layout = Info().ToLayout(p, credits: true);
        Assert.Equal(("Better Name", null, null, "A title"), (layout.World, layout.WorldId, layout.Photographer, layout.Caption));
        Assert.Equal(new DateTime(2023, 12, 31, 23, 59, 58, 500), layout.Captured);
        Assert.Null(Info().ToLayout(p, credits: false).Caption);
    }

    [Theory]
    [InlineData("2024-03-01", "2024-03-01T00:00:00")]
    [InlineData(" 2024-03-01 21:15 ", "2024-03-01T21:15:00")]
    [InlineData("2024-03-01T21:15:03.25", "2024-03-01T21:15:03.25")]
    [InlineData("01-03-2024", null)]
    [InlineData("2024-02-30", null)]
    [InlineData("0224-03-01", null)]
    [InlineData("", null)]
    public void Date_ParsesWhatUsersType(string text, string? stored) =>
        Assert.Equal(stored, PhotoDate.TryParse(text, out var d) ? PhotoDate.Store(d) : null);

    [Fact]
    public void Field_SameValue_ChangesOnlyWhenItDiffers()
    {
        var f = new PhotoInfoField(["A", "A"]);
        Assert.Equal((false, "A", null), (f.Mixed, f.Text, f.Change));
        f.Text = "B";
        Assert.Equal(new InfoValue("B"), f.Change);
        f.Text = " ";
        Assert.Equal(new InfoValue(null), f.Change);
        f.Text = "A";
        Assert.Null(f.Change);
    }

    [Fact]
    public void Field_Mixed_IsNeverClearedByAccident()
    {
        var f = new PhotoInfoField(["A", null]);
        Assert.Equal((true, "", null), (f.Mixed, f.Text, f.Change));
        f.Text = "typed"; f.Text = "";
        f.NoCredit = true; f.NoCredit = false;
        Assert.Null(f.Change);
        Assert.True(f.KeepsMixed);
        f.Reset();
        Assert.Equal(new InfoValue(null), f.Change);
    }

    [Fact]
    public void Field_NoCredit_IsNotTheSameAsUnset()
    {
        var f = new PhotoInfoField([""]);
        Assert.True(f.NoCredit);
        Assert.Null(f.Change);
        f.NoCredit = false;
        Assert.Equal(new InfoValue(null), f.Change);
        var unset = new PhotoInfoField([null]) { NoCredit = true };
        Assert.Equal(new InfoValue(""), unset.Change);
    }

    [Fact]
    public void Repository_SavesOnlyTheGivenFields_ForTheGivenPhotos()
    {
        using var db = new TempDb();
        long a = db.AddUploadedPhoto("a").Id, b = db.AddUploadedPhoto("b").Id, c = db.AddUploadedPhoto("c").Id;
        db.Photos.SetInfoOverrides([a, b], new(World: new("Better Name"), Caption: new("Title")));
        db.Photos.SetInfoOverrides([b], new(Photographer: new(""), World: new(null), Captured: new("2023-01-02T00:00:00")));

        var all = db.Photos.GetAll().ToDictionary(p => p.Id);
        Assert.Equal((null, "Better Name", "Title", null), (all[a].PhotographerOverride, all[a].WorldOverride, all[a].Caption, all[a].CapturedOverride));
        Assert.Equal(("", null, "Title", "2023-01-02T00:00:00"), (all[b].PhotographerOverride, all[b].WorldOverride, all[b].Caption, all[b].CapturedOverride));
        Assert.Null(all[c].Caption);
        Assert.Equal("Title", db.Photos.GetGalleryCandidates().Single(p => p.Id == b).Caption);
    }
}
