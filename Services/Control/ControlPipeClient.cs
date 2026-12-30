using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace VrcPhotoManager.Services.Control;

/// <summary>The <c>--mcp</c> process's end of the control channel - see ControlPipeServer. Never
/// throws for an absent or vanished app: every failure comes back as an Ok=false response, so a
/// tool call always gets an answer and the MCP process itself never dies on it.</summary>
public sealed class ControlPipeClient(string pipeName)
{
    public const string NotRunningMessage = "VrcPhotoManager isn't running. Open it and try again.";

    /// <summary>replyTimeout null = wait as long as the app takes (an upload).</summary>
    public async Task<ControlResponse> SendAsync(string method, object? @params, TimeSpan connectTimeout,
        TimeSpan? replyTimeout, CancellationToken cancel = default)
    {
        var request = ControlRequest.Create(method, @params);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(connectTimeout, cancel);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            return ControlResponse.Failure(request.Id, NotRunningMessage);
        }
        catch (UnauthorizedAccessException)
        {
            // CurrentUserOnly: the pipe exists but belongs to another user or an elevated copy.
            return ControlResponse.Failure(request.Id,
                "VrcPhotoManager is running as a different user or as administrator, so it can't be controlled from here. Open it normally and try again.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (replyTimeout is TimeSpan t) timeout.CancelAfter(t);
        try
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, ControlJson.Options).AsMemory(), timeout.Token);
            string? line = await reader.ReadLineAsync(timeout.Token);
            return line is null
                ? ControlResponse.Failure(request.Id, "VrcPhotoManager closed the connection without answering (was it closed?).")
                : JsonSerializer.Deserialize<ControlResponse>(line, ControlJson.Options)
                  ?? ControlResponse.Failure(request.Id, "Empty reply from VrcPhotoManager.");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return ControlResponse.Failure(request.Id, "VrcPhotoManager didn't answer in time.");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return ControlResponse.Failure(request.Id, $"Lost the connection to VrcPhotoManager: {ex.Message}");
        }
        catch (System.Text.Json.JsonException ex)
        {
            return ControlResponse.Failure(request.Id, $"VrcPhotoManager sent a reply that couldn't be read: {ex.Message}");
        }
    }
}
