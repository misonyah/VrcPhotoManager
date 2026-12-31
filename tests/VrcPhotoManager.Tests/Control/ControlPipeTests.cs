using System.Diagnostics;
using VrcPhotoManager.Services.Control;
using Xunit;

namespace VrcPhotoManager.Tests.Control;

public class ControlPipeTests
{
    private static string UniquePipe() => "VrcPhotoManager.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Request_RoundTrips()
    {
        string pipe = UniquePipe();
        await using var server = new ControlPipeServer(pipe, r =>
            Task.FromResult(ControlResponse.Success(r.Id, new { echo = r.Method })));
        server.Start();

        var response = await new ControlPipeClient(pipe).SendAsync("get_view", null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));

        Assert.True(response.Ok);
        Assert.Equal("get_view", response.Result!.Value.GetProperty("echo").GetString());
    }

    [Fact]
    public async Task HandlerException_ComesBackAsFailure()
    {
        string pipe = UniquePipe();
        await using var server = new ControlPipeServer(pipe, _ => throw new ControlException("bad name"));
        server.Start();

        var response = await new ControlPipeClient(pipe).SendAsync("select_photos", null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

        Assert.False(response.Ok);
        Assert.Equal("bad name", response.Error);
    }

    [Fact]
    public async Task NoServer_ReportsNotRunningWithinTimeout()
    {
        var watch = Stopwatch.StartNew();
        var response = await new ControlPipeClient(UniquePipe()).SendAsync("get_view", null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));

        Assert.False(response.Ok);
        Assert.Equal(ControlPipeClient.NotRunningMessage, response.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task SlowRequest_DoesNotBlockAnother()
    {
        string pipe = UniquePipe();
        var release = new TaskCompletionSource();
        await using var server = new ControlPipeServer(pipe, async r =>
        {
            if (r.Method == "slow") await release.Task;
            return ControlResponse.Success(r.Id, new { method = r.Method });
        });
        server.Start();

        var client = new ControlPipeClient(pipe);
        var slow = client.SendAsync("slow", null, TimeSpan.FromSeconds(2), null);
        var fast = await client.SendAsync("fast", null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

        Assert.True(fast.Ok);
        Assert.False(slow.IsCompleted);
        release.SetResult();
        Assert.True((await slow).Ok);
    }
}
