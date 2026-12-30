using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>A file at a fixed address. Url never changes; Commit names the version that was pushed last.</summary>
public sealed record GallerySlot(string GistId, string Url, string? Commit = null);

public interface ISlotHost
{
    /// <summary>Makes a new, still empty file address.</summary>
    Task<GallerySlot> CreateAsync(string fileName, CancellationToken ct);

    /// <summary>Replaces the file, checks what is served, and returns the slot with its new commit.</summary>
    Task<GallerySlot> ReplaceAsync(GallerySlot slot, byte[] content, CancellationToken ct);

    /// <summary>The bytes pushed last, or null when they can't be fetched.</summary>
    Task<byte[]?> DownloadAsync(GallerySlot slot, CancellationToken ct);

    Task DeleteAsync(GallerySlot slot, CancellationToken ct);
}

/// <summary>
/// One secret gist per file. Its address without a commit always serves the newest version (cached for about
/// 5 minutes), which is what a world can bake. Every write replaces the gist's whole history. An older version still
/// opens for someone who has its commit address until the gist is deleted; that address is never published.
/// </summary>
public sealed class GistSlotHost(string token, HttpClient http, GistSlotHost.GitRunner git) : ISlotHost
{
    public delegate Task<string> GitRunner(string workDir, string[] args, IReadOnlyDictionary<string, string> env, CancellationToken ct);

    private const string PlaceholderName = "README.md";

    public async Task<GallerySlot> CreateAsync(string fileName, CancellationToken ct)
    {
        using var request = Api(HttpMethod.Post, "https://api.github.com/gists");
        request.Content = JsonContent.Create(new
        {
            description = $"VrcPhotoManager gallery {fileName}",
            @public = false,
            files = new Dictionary<string, object> { [PlaceholderName] = new { content = "VrcPhotoManager gallery file, empty so far" } },
        });
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new GalleryPublishException($"GitHub did not create a gist ({(int)response.StatusCode}).");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        string id = doc.RootElement.GetProperty("id").GetString()!, owner = doc.RootElement.GetProperty("owner").GetProperty("login").GetString()!;
        return new GallerySlot(id, $"https://gist.githubusercontent.com/{owner}/{id}/raw/{fileName}");
    }

    public async Task<GallerySlot> ReplaceAsync(GallerySlot slot, byte[] content, CancellationToken ct)
    {
        string work = Path.Combine(Path.GetTempPath(), "vpm-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            // The token travels only as an HTTP header in git's environment config: never on the command line, never on disk.
            var env = new Dictionary<string, string>
            {
                ["GIT_TERMINAL_PROMPT"] = "0",
                ["GIT_CONFIG_COUNT"] = "1",
                ["GIT_CONFIG_KEY_0"] = "http.extraHeader",
                ["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token)),
            };
            string remote = $"https://gist.github.com/{slot.GistId}.git", fileName = slot.Url[(slot.Url.LastIndexOf('/') + 1)..];
            string head = await git(work, ["ls-remote", "--symref", remote, "HEAD"], env, ct);
            string branch = head.Split('\n').Select(l => l.Split('\t')[0]).FirstOrDefault(l => l.StartsWith("ref: refs/heads/"))?[5..] ?? "refs/heads/main";

            await git(work, ["init", "--quiet"], env, ct);
            await git(work, ["config", "core.autocrlf", "false"], env, ct);
            await File.WriteAllBytesAsync(Path.Combine(work, fileName), content, ct);
            await git(work, ["add", fileName], env, ct);
            await git(work, ["-c", "user.name=VrcPhotoManager", "-c", "user.email=vrcphotomanager@localhost", "commit", "--quiet", "-m", fileName], env, ct);
            await git(work, ["push", "--quiet", "--force", remote, "HEAD:" + branch], env, ct);
            var updated = slot with { Commit = (await git(work, ["rev-parse", "HEAD"], env, ct)).Trim() };

            // Checked at the commit's own address: the fixed one may still serve the older version for a few minutes.
            if (await DownloadAsync(updated, ct) is not { } served || !served.AsSpan().SequenceEqual(content))
                throw new GalleryPublishException($"GitHub does not serve {fileName} the way it was sent.");
            return updated;
        }
        finally
        {
            DeleteFolder(work);
        }
    }

    public async Task<byte[]?> DownloadAsync(GallerySlot slot, CancellationToken ct)
    {
        if (slot.Commit is null) return null;
        int file = slot.Url.LastIndexOf('/');
        try { return await http.GetByteArrayAsync($"{slot.Url[..file]}/{slot.Commit}{slot.Url[file..]}", ct); }
        catch (HttpRequestException) { return null; }
    }

    public async Task DeleteAsync(GallerySlot slot, CancellationToken ct)
    {
        using var request = Api(HttpMethod.Delete, $"https://api.github.com/gists/{slot.GistId}");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage Api(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("VrcPhotoManager");
        return request;
    }

    /// <summary>Git marks its object files read-only, which Directory.Delete refuses.</summary>
    private static void DeleteFolder(string path)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Runs git.exe with an argument list (no shell) and returns stdout.</summary>
    public static async Task<string> RunGitAsync(string workDir, string[] args, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = workDir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start git.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {args[0]} failed: {(await stderr).Trim()}");
        return await stdout;
    }
}
