using System.Net;
using System.Net.Http;
using System.Text.Json;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

public sealed class FakeSlotHost : ISlotHost
{
    public Dictionary<string, byte[]> Files { get; } = [];
    public List<string> Writes { get; } = [];
    public int Created;
    public int FailCreateAt = -1;
    public string? FailWrite;
    public bool Offline;

    private static string Name(GallerySlot s) => s.Url[(s.Url.LastIndexOf('/') + 1)..];

    public Task<GallerySlot> CreateAsync(string fileName, CancellationToken ct)
    {
        if (Created == FailCreateAt) throw new GalleryPublishException("limit");
        return Task.FromResult(new GallerySlot($"g{Created++}", $"https://gist.githubusercontent.com/example/g{Created}/raw/{fileName}"));
    }

    public Task<GallerySlot> ReplaceAsync(GallerySlot slot, byte[] content, CancellationToken ct)
    {
        if (Name(slot) == FailWrite) throw new GalleryPublishException("no");
        Writes.Add(Name(slot));
        Files[Name(slot)] = content;
        return Task.FromResult(slot with { Commit = $"c{Writes.Count}" });
    }

    public Task<byte[]?> DownloadAsync(GallerySlot slot, CancellationToken ct) => Task.FromResult(Offline ? null : Files.GetValueOrDefault(Name(slot)));
    public Task DeleteAsync(GallerySlot slot, CancellationToken ct) => Task.CompletedTask;
}

public class GistSlotHostTests
{
    private const string Token = "ghp_exampletoken0000";

    [Fact]
    public async Task Replace_PushesOneFreshCommit_AndChecksItsOwnAddress()
    {
        var calls = new List<string[]>();
        string? fetched = null;
        byte[] content = [1, 2, 3];
        Task<string> Git(string dir, string[] args, IReadOnlyDictionary<string, string> env, CancellationToken ct)
        {
            calls.Add(args);
            Assert.DoesNotContain(args, a => a.Contains(Token));
            return Task.FromResult(args[0] switch { "ls-remote" => "ref: refs/heads/master\tHEAD\nabc\tHEAD\n", "rev-parse" => "feed\n", _ => "" });
        }
        var http = new HttpClient(new StubHandler(r => { fetched = r.RequestUri!.ToString(); return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }; }));
        var host = new GistSlotHost(Token, http, Git);
        var slot = await host.ReplaceAsync(new GallerySlot("abc", "https://gist.githubusercontent.com/example/abc/raw/room00_0.bin"), content, default);

        Assert.Equal("feed", slot.Commit);
        Assert.Equal("https://gist.githubusercontent.com/example/abc/raw/room00_0.bin", slot.Url);
        Assert.Equal("https://gist.githubusercontent.com/example/abc/raw/feed/room00_0.bin", fetched);
        Assert.Contains(calls, c => c[0] == "push" && c.Contains("--force") && c[^1] == "HEAD:refs/heads/master");
        await Assert.ThrowsAsync<GalleryPublishException>(() => host.ReplaceAsync(slot, [9], default));
    }

    [Fact]
    public async Task Create_MakesASecretGist_WithAnAddressWithoutCommit()
    {
        string? body = null;
        var http = new HttpClient(new StubHandler(r =>
        {
            body = r.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"id\":\"abc\",\"owner\":{\"login\":\"example\"}}") };
        }));
        var slot = await new GistSlotHost(Token, http, (_, _, _, _) => Task.FromResult("")).CreateAsync("room00_0.bin", default);
        Assert.Equal(new GallerySlot("abc", "https://gist.githubusercontent.com/example/abc/raw/room00_0.bin"), slot);
        Assert.False(JsonDocument.Parse(body!).RootElement.GetProperty("public").GetBoolean());
    }
}
