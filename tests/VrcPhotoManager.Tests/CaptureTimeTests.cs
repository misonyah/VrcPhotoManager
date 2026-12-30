using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class CaptureTimeTests
{
    [Fact]
    public void TryParse_DateFirstName()
    {
        Assert.True(CaptureTime.TryParse("VRChat_2024-03-01_21-15-03.250_1920x1080.png", out var t));
        Assert.Equal(new DateTime(2024, 3, 1, 21, 15, 3, 250), t);
    }

    [Fact]
    public void TryParse_ResolutionFirstName()
    {
        Assert.True(CaptureTime.TryParse("VRChat_1920x1080_2024-03-01_21-15-03.250.png", out var t));
        Assert.Equal(new DateTime(2024, 3, 1, 21, 15, 3, 250), t);
    }

    [Fact]
    public void TryParse_OtherName_False()
    {
        Assert.False(CaptureTime.TryParse("screenshot.png", out _));
    }

    [Fact]
    public void Resolve_NoParsableName_UsesMtimeAsLocalTime()
    {
        var expected = DateTimeOffset.FromUnixTimeSeconds(1709324103).ToLocalTime().DateTime;
        Assert.Equal(expected, CaptureTime.Resolve(null, 1709324103));
    }

    [Fact]
    public void Resolve_ParsableName_WinsOverMtime()
    {
        Assert.Equal(new DateTime(2024, 3, 1, 21, 15, 3, 250),
            CaptureTime.Resolve(@"X:\photos\VRChat_2024-03-01_21-15-03.250_1920x1080.png", 0));
    }
}
