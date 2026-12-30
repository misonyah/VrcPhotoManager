using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Runtime.Versioning;
using System.Text.Json;

namespace VrcPhotoManager.Services.Control;

/// <summary>The running app's end of the control channel used by <c>--mcp</c> mode. One request
/// per connection: the client connects, writes one JSON line, reads one JSON line, and
/// disconnects - so a long upload holds only its own connection and get_view etc. keep
/// answering meanwhile. The pipe's ACL admits only the current Windows user; it's a local-only
/// channel to an app that can upload that user's photos.</summary>
[SupportedOSPlatform("windows")]
public sealed class ControlPipeServer : IAsyncDisposable
{
    /// <summary>Per-user, so two Windows accounts on one machine never reach each other's app.</summary>
    public static string DefaultPipeName =>
        "VrcPhotoManager.Control." + WindowsIdentity.GetCurrent().User!.Value;

    private readonly string _pipeName;
    private readonly Func<ControlRequest, Task<ControlResponse>> _handle;
    private readonly CancellationTokenSource _stop = new();
    private Task? _acceptLoop;

    public ControlPipeServer(string pipeName, Func<ControlRequest, Task<ControlResponse>> handle)
    {
        _pipeName = pipeName;
        _handle = handle;
    }

    public void Start() => _acceptLoop ??= Task.Run(() => AcceptLoopAsync(_stop.Token));

    private NamedPipeServerStream CreateInstance()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            // The ACL above already limits who can connect (CurrentUserOnly can't be combined
            // with an explicit ACL here); the client side passes CurrentUserOnly, which also
            // checks that the server it reached is owned by the same user.
            PipeOptions.Asynchronous, 0, 0, security);
    }

    private async Task AcceptLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = CreateInstance();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The name is held by a process this user can't share it with (e.g. another copy
                // running elevated). Keep the app working without control, and try again later
                // rather than ending the loop for the rest of the session.
                System.Diagnostics.Debug.WriteLine($"Control pipe unavailable: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(10), stop); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(stop);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Stopping, or a client that gave up between connect and accept.
                await pipe.DisposeAsync();
                if (stop.IsCancellationRequested) return;
                continue;
            }
            _ = ServeAsync(pipe, stop);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                string? line = await reader.ReadLineAsync(stop);
                if (line is null) return;

                ControlResponse response;
                ControlRequest? request = null;
                try
                {
                    request = JsonSerializer.Deserialize<ControlRequest>(line, ControlJson.Options)
                              ?? throw new ControlException("Empty request.");
                    response = await _handle(request);
                }
                catch (Exception ex) when (ex is ControlException or JsonException)
                {
                    response = ControlResponse.Failure(request?.Id ?? "", ex.Message);
                }
                catch (Exception ex)
                {
                    response = ControlResponse.Failure(request?.Id ?? "", $"{ex.GetType().Name}: {ex.Message}");
                }

                await writer.WriteLineAsync(JsonSerializer.Serialize(response, ControlJson.Options));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Client went away (e.g. Claude stopped waiting on a long upload) - the work it
                // started keeps running in the app; there is just nobody left to tell.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
        _stop.Dispose();
    }
}
