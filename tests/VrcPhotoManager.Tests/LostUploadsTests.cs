using Xunit;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;

namespace VrcPhotoManager.Tests;

public class LostUploadsTests
{
    private static readonly DateTime Now = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    private static Photo Sent(int minutesAgo, string? remoteId = null) => new()
    {
        LocalPath = @"C:\p\a.png", RemoteStatus = RemoteStatus.Uploaded, RemoteId = remoteId, UploadedAt = Now.AddMinutes(-minutesAgo).ToString("o"),
    };

    [Fact]
    public void LongAgoWithoutAddress_IsLost()
    {
        var lost = Sent(11);
        Assert.Equal([lost], LostUploads.Find([lost, Sent(11, "id"), Sent(5)], [new ActiveJob("1", "x.png", "Failed")], Now));
    }

    [Fact]
    public void WhileVrcdnIsWorking_NothingIsLost() =>
        Assert.Empty(LostUploads.Find([Sent(60)], [new ActiveJob("1", "x.png", "Processing")], Now));
}
