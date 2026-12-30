using System.Text.Json;
using VrcPhotoManager.Services.Control;
using Xunit;

namespace VrcPhotoManager.Tests.Control;

public class ControlMessagesTests
{
    [Fact]
    public void Request_RoundTripsAsOneLine()
    {
        var request = ControlRequest.Create("select_photos", new { mode = "add", criteria = new PhotoCriteria { FacesMin = 2 } });
        string line = JsonSerializer.Serialize(request, ControlJson.Options);
        Assert.DoesNotContain('\n', line);

        var back = JsonSerializer.Deserialize<ControlRequest>(line, ControlJson.Options)!;
        Assert.Equal(request.Id, back.Id);
        Assert.Equal("select_photos", back.Method);
        Assert.Equal(2, back.Params.GetProperty("criteria").GetProperty("faces_min").GetInt32());
    }

    [Fact]
    public void Response_CarriesResultOrError()
    {
        var ok = ControlResponse.Success("1", new { selected = 3 });
        var okBack = JsonSerializer.Deserialize<ControlResponse>(JsonSerializer.Serialize(ok, ControlJson.Options), ControlJson.Options)!;
        Assert.True(okBack.Ok);
        Assert.Equal(3, okBack.Result!.Value.GetProperty("selected").GetInt32());

        var fail = ControlResponse.Failure("2", "nope");
        var failBack = JsonSerializer.Deserialize<ControlResponse>(JsonSerializer.Serialize(fail, ControlJson.Options), ControlJson.Options)!;
        Assert.False(failBack.Ok);
        Assert.Equal("nope", failBack.Error);
    }

    [Fact]
    public void FilterValues_RejectsUnknownValueAndListsAllowed()
    {
        string? error = FilterValues.Validate("faces", "7+", ["Any", "0", "1+", "2+"]);
        Assert.NotNull(error);
        Assert.Contains("7+", error);
        Assert.Contains("Any, 0, 1+, 2+", error);
        Assert.Null(FilterValues.Validate("faces", "2+", ["Any", "0", "1+", "2+"]));
    }
}
