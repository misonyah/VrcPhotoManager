using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VrcPhotoManager.Services.Control;

namespace VrcPhotoManager.Mcp;

/// <summary>Hosts the MCP server over stdio, entered from <c>VrcPhotoManager.exe --mcp</c> (see
/// App.Main). It holds no state of its own: every tool forwards to the running app through
/// ControlPipeClient, so what Claude does appears live in the open window.
///
/// stdout carries the MCP JSON-RPC stream, so console logging is pinned to stderr - any stray
/// stdout write would corrupt the protocol.</summary>
public static class McpServerHost
{
    public static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        builder.Services.AddSingleton(new ControlPipeClient(ControlPipeServer.DefaultPipeName));

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<PhotoTools>();

        await builder.Build().RunAsync();
    }
}
