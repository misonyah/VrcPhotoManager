using VrcPhotoManager.Data;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class RescanSuggestionTests
{
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    private static PhotoRepository RepoWithLastScan(TempDb db, TimeSpan? age)
    {
        var repo = new PhotoRepository(db.Path);
        if (age is TimeSpan a) SetLastScan(repo, Now - a);
        return repo;
    }

    // Same key and format as PhotoRepository.RecordActionSuccess, which always writes "now".
    private static void SetLastScan(PhotoRepository repo, DateTime utc) =>
        repo.SetStringSetting("last_success_ScanLibrary", utc.ToString("o"));

    [Fact]
    public void JustUnderThreshold_NoSuggestion()
    {
        using var db = new TempDb();
        var suggestion = new RescanSuggestion(RepoWithLastScan(db, TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1)));
        Assert.Null(suggestion.GetMessage(Now));
    }

    [Fact]
    public void ExactlyAtThreshold_Suggests()
    {
        using var db = new TempDb();
        var suggestion = new RescanSuggestion(RepoWithLastScan(db, TimeSpan.FromDays(7)));
        Assert.Contains("7 days ago", suggestion.GetMessage(Now));
    }

    [Fact]
    public void JustOverThreshold_Suggests()
    {
        using var db = new TempDb();
        var suggestion = new RescanSuggestion(RepoWithLastScan(db, TimeSpan.FromDays(7) + TimeSpan.FromSeconds(1)));
        Assert.Contains("7 days ago", suggestion.GetMessage(Now));
    }

    [Fact]
    public void NoRecordedScan_Suggests()
    {
        using var db = new TempDb();
        var suggestion = new RescanSuggestion(RepoWithLastScan(db, null));
        Assert.Contains("No library scan", suggestion.GetMessage(Now));
    }

    [Fact]
    public void RecordedSuccess_ClearsSuggestion()
    {
        using var db = new TempDb();
        var repo = RepoWithLastScan(db, TimeSpan.FromDays(3650));
        var suggestion = new RescanSuggestion(repo);
        Assert.NotNull(suggestion.GetMessage(DateTime.UtcNow));
        repo.RecordActionSuccess(RescanSuggestion.ScanActionKey);
        Assert.Null(suggestion.GetMessage(DateTime.UtcNow));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dismiss_HidesUntilAWeekAfterTheNextScan(bool hasEarlierScan)
    {
        using var db = new TempDb();
        var repo = RepoWithLastScan(db, hasEarlierScan ? TimeSpan.FromDays(30) : null);
        var suggestion = new RescanSuggestion(repo);
        suggestion.Dismiss();
        Assert.Null(suggestion.GetMessage(Now));

        SetLastScan(repo, Now);
        Assert.Null(suggestion.GetMessage(Now));
        Assert.NotNull(suggestion.GetMessage(Now.AddDays(8)));
    }

    [Fact]
    public void Dismiss_IsNotRememberedByTheNextSession()
    {
        using var db = new TempDb();
        var repo = RepoWithLastScan(db, TimeSpan.FromDays(30));
        new RescanSuggestion(repo).Dismiss();
        Assert.NotNull(new RescanSuggestion(repo).GetMessage(Now));
    }
}
