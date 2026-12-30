using System.IO;
using System.Net.Http;
using System.Net;
using System.Text;
using ModelContextProtocol.Client;
using VrcPhotoManager.Mcp;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Control;
using Xunit;

namespace VrcPhotoManager.Tests.Control;

public class McpHttpHostTests
{
    private const string Key = "test-key";

    private static async Task<(McpHttpHost Host, ControlPipeServer Pipe)> StartAsync(int port = 0)
    {
        string pipe = "VrcPhotoManager.Test." + Guid.NewGuid().ToString("N");
        var server = new ControlPipeServer(pipe, r => r.Method == "deselect_all"
            ? throw new ControlException("a dialog is open")
            : Task.FromResult(ControlResponse.Success(r.Id, new { echo = r.Method })));
        server.Start();
        return (await McpHttpHost.StartAsync(port, Key, pipe), server);
    }

    private static Task<McpClient> ConnectAsync(int port) =>
        McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = new Uri(McpHttpHost.Url(port)),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Key },
        }));

    private static async Task<HttpStatusCode> PostAsync(int port, string? authorization, string? origin = null, string? host = null)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, McpHttpHost.Url(port))
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (host is not null) request.Headers.Host = host;
        return (await http.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task SeveralClients_ShareOneApp()
    {
        var (host, pipe) = await StartAsync();
        await using var _ = pipe; await using var __ = host;
        await using var a = await ConnectAsync(host.Port);
        await using var b = await ConnectAsync(host.Port);

        Assert.Equal(13, (await a.ListToolsAsync()).Count);
        foreach (var client in new[] { a, b })
        {
            var result = await client.CallToolAsync("get_view");
            Assert.NotEqual(true, result.IsError);
            Assert.Contains("get_view", ((ModelContextProtocol.Protocol.TextContentBlock)result.Content[0]).Text);
        }
    }

    [Fact]
    public async Task AppRefusal_IsAToolErrorWithItsMessage()
    {
        var (host, pipe) = await StartAsync();
        await using var _ = pipe; await using var __ = host;
        await using var client = await ConnectAsync(host.Port);

        var result = await client.CallToolAsync("deselect_all");

        Assert.True(result.IsError);
        Assert.Contains("a dialog is open", ((ModelContextProtocol.Protocol.TextContentBlock)result.Content[0]).Text);
    }

    [Fact]
    public async Task OnlyTheKeyFromThisPcGetsIn()
    {
        var (host, pipe) = await StartAsync();
        await using var _ = pipe; await using var __ = host;

        Assert.Equal(HttpStatusCode.OK, await PostAsync(host.Port, "Bearer " + Key));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(host.Port, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync(host.Port, "Bearer wrong"));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(host.Port, "Bearer " + Key, origin: "https://example.com"));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(host.Port, "Bearer " + Key, host: "example.com"));
    }

    [Fact]
    public async Task AClientCarriesOnAfterTheAppRestarts()
    {
        var (host, pipe) = await StartAsync();
        int port = host.Port;
        await using var client = await ConnectAsync(port);
        await client.CallToolAsync("get_view");
        await host.DisposeAsync(); await pipe.DisposeAsync();

        (host, pipe) = await StartAsync(port);
        await using var _ = pipe; await using var __ = host;
        Assert.NotEqual(true, (await client.CallToolAsync("get_view")).IsError);
    }

    [Fact]
    public async Task ATakenPort_Throws()
    {
        var (host, pipe) = await StartAsync();
        await using var _ = pipe; await using var __ = host;
        await Assert.ThrowsAsync<IOException>(() => McpHttpHost.StartAsync(host.Port, Key, "unused"));
    }

    [Fact]
    public void TheKey_IsKeptAndNotStoredReadable()
    {
        using var db = new TempDb();
        string key = new CredentialStore(db.Photos).GetOrCreateMcpHttpKey();

        Assert.Equal(64, key.Length);
        Assert.Equal(key, new CredentialStore(db.Photos).GetOrCreateMcpHttpKey());
        Assert.DoesNotContain(key, Encoding.UTF8.GetString(db.Photos.GetSetting("mcp_http_key")!));
    }
}
