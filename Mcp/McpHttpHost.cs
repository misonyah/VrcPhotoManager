using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using VrcPhotoManager.Services.Control;

namespace VrcPhotoManager.Mcp;

/// <summary>Serves the MCP tools from the open app itself, over HTTP on this PC only, so every Claude
/// session shares the one running app instead of starting a <c>--mcp</c> process each. Opt-in
/// (Settings > General > Advanced). A loopback port is reachable by every program and Windows
/// account on the PC, and by web pages in a browser, unlike the control pipe - so each request
/// needs the secret key, and anything a browser sends (an Origin header) or that arrived under
/// another host name (DNS rebinding) is refused.
///
/// Stateless: there are no sessions to lose, so a client carries on after the app restarts.</summary>
public sealed class McpHttpHost : IAsyncDisposable
{
    public const int DefaultPort = 47815;
    public const string Path = "/mcp";

    private readonly WebApplication _app;

    private McpHttpHost(WebApplication app) => _app = app;

    /// <summary>Port 0 picks a free one (tests).</summary>
    public int Port => new Uri(_app.Urls.First()).Port;

    public static string Url(int port) => $"http://127.0.0.1:{port}{Path}";

    public static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>What the user runs once to connect Claude Code. Contains the key.</summary>
    public static string SetupCommand(int port, string key) =>
        $"claude mcp add --scope user --transport http vrc-photo-manager {Url(port)} --header \"Authorization: Bearer {key}\"";

    /// <summary>Throws IOException when the port is taken.</summary>
    public static async Task<McpHttpHost> StartAsync(int port, string key, string pipeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        // Empty builder: no appsettings.json, ASPNETCORE_* variables or console logging that could
        // change where this listens.
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        builder.Services.AddRoutingCore();
        // The app's own pipe, so both ways in share one path to the UI thread and its error texts.
        builder.Services.AddSingleton(new ControlPipeClient(pipeName));
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<PhotoTools>();

        var app = builder.Build();
        byte[] expected = Encoding.UTF8.GetBytes("Bearer " + key);
        app.Use(async (context, next) =>
        {
            int refusal = Check(context.Request, expected);
            if (refusal == 0) await next(context);
            else context.Response.StatusCode = refusal;
        });
        app.MapMcp(Path);
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        return new McpHttpHost(app);
    }

    private static int Check(HttpRequest request, byte[] expected)
    {
        if (request.Host.Host is not ("127.0.0.1" or "localhost") || request.Headers.ContainsKey("Origin"))
            return StatusCodes.Status403Forbidden;
        byte[] given = Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString());
        return CryptographicOperations.FixedTimeEquals(given, expected) ? 0 : StatusCodes.Status401Unauthorized;
    }

    public async ValueTask DisposeAsync()
    {
        // Don't hold up closing the app for a client that keeps its connection open.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await _app.StopAsync(limit.Token); } catch (OperationCanceledException) { }
        await _app.DisposeAsync();
    }
}
