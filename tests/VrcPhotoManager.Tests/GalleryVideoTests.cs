using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

[Collection(WpfCollection.Name)]
public sealed class GalleryVideoTests : IDisposable
{
    private const string Account = "0123456789abcdef0123456789abcdef";
    private static readonly R2Key Key = new("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");

    private readonly TempDb _db = new();
    public void Dispose() => _db.Dispose();

    // ---- signing and the bucket

    [Fact]
    public void Signer_MatchesTheExampleInAmazonsDocumentation()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://examplebucket.s3.amazonaws.com/test.txt");
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-9");
        S3Signer.Sign(request, S3Signer.EmptyHash, Key, "us-east-1", new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));
        Assert.EndsWith("SignedHeaders=host;range;x-amz-content-sha256;x-amz-date,Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41",
            request.Headers.GetValues("Authorization").Single());
    }

    [Theory]
    [InlineData(Account, "photos.example.com")]
    [InlineData("https://" + Account + ".r2.cloudflarestorage.com/my-bucket", " https://photos.example.com/ ")]
    public void Target_AcceptsWhatTheDashboardShows(string account, string address) =>
        Assert.Equal(new R2Target(Account, "my-bucket", "https://photos.example.com"), R2Target.Parse(account, "my-bucket", address));

    [Theory]
    [InlineData("", "my-bucket", "photos.example.com")]
    [InlineData(Account + "0", "my-bucket", "photos.example.com")]
    [InlineData(Account, "My Bucket", "photos.example.com")]
    [InlineData(Account, "my-bucket", "http://photos.example.com")]
    [InlineData(Account, "my-bucket", "https://photos.example.com/folder")]
    [InlineData(Account, "my-bucket", "")]
    public void Target_RefusesOthers(string account, string bucket, string address) =>
        Assert.Throws<ArgumentException>(() => R2Target.Parse(account, bucket, address));

    [Fact]
    public async Task Host_StoresVerifiesAndDeletes()
    {
        var bucket = new FakeBucket();
        var host = Host(bucket);
        await host.CheckAsync(default);
        Assert.Empty(bucket.Files);

        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(5000));
            var published = await host.PublishAsync("a.mp4", file, default);
            Assert.Equal(("a.mp4", "https://photos.example.com/a.mp4", 5000L), (published.RemoteId, published.Url, published.StoredBytes));
            Assert.Equal(File.ReadAllBytes(file), bucket.Files["a.mp4"]);
            Assert.Equal("video/mp4", bucket.LastType);
            await host.DeleteAsync("a.mp4", default);
            Assert.Empty(bucket.Files);

            bucket.CorruptServed = true;
            await Assert.ThrowsAsync<GalleryPublishException>(() => host.PublishAsync("b.mp4", file, default));
            Assert.Empty(bucket.Files);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Host_ErrorsNameTheCauseAndNeverTheKey()
    {
        var bucket = new FakeBucket { Refuse = HttpStatusCode.Forbidden };
        var refused = await Assert.ThrowsAsync<GalleryPublishException>(() => Host(bucket).CheckAsync(default));
        Assert.Contains("refused the key", refused.Message);
        Assert.DoesNotContain(Key.SecretAccessKey, refused.ToString());
        Assert.DoesNotContain(Key.SecretAccessKey, Key.ToString());

        bucket = new FakeBucket { NoRanges = true };
        Assert.Contains("parts", (await Assert.ThrowsAsync<GalleryPublishException>(() => Host(bucket).CheckAsync(default))).Message);
        Assert.Empty(bucket.Files);
    }

    [Fact]
    public void Key_IsStoredEncrypted_AndCanBeRemoved()
    {
        var store = new CredentialStore(_db.Photos);
        Assert.Null(store.LoadR2Key());
        store.SaveR2Key(Key);
        Assert.Equal(Key, store.LoadR2Key());
        Assert.DoesNotContain(Key.SecretAccessKey, System.Text.Encoding.UTF8.GetString(_db.Photos.GetSetting("r2_api_key")!));
        store.SaveR2Key(null);
        Assert.Null(store.LoadR2Key());
    }

    // ---- frames and ffmpeg

    [Fact]
    public void Frame_NumbersThePhoto_AndLaysTallOnesOnTheirSide()
    {
        var (bgra, rect, rotated) = PhotoVideo.Frame(Picture(2048, 1152), 5);
        Assert.Equal((new Int32Rect(0, 0, 2048, 1152), false), (rect, rotated));
        byte Block(int bit) => bgra[(PhotoVideo.PictureHeight * PhotoVideo.Width + bit * 128 + 64) * 4];
        Assert.Equal(new byte[] { 255, 0, 255, 0 }, new[] { Block(0), Block(1), Block(2), Block(3) });

        // Red on top, blue below; turned clockwise, the top is on the right.
        var tall = Picture(1152, 2048, y => y < 1024 ? Colors.Red : Colors.Blue);
        (bgra, rect, rotated) = PhotoVideo.Frame(tall, 0);
        Assert.Equal((new Int32Rect(0, 0, 2048, 1152), true), (rect, rotated));
        Assert.Equal((255, 255), (bgra[(600 * 2048 + 10) * 4], bgra[(600 * 2048 + 2000) * 4 + 2]));

        // Small photos keep their size; their edge is repeated outside.
        (bgra, rect, rotated) = PhotoVideo.Frame(Picture(640, 480, _ => Colors.Red), 0);
        Assert.Equal((new Int32Rect(0, 0, 640, 480), false), (rect, rotated));
        Assert.Equal(255, bgra[(1100 * 2048 + 2000) * 4 + 2]);

        (_, rect, rotated) = PhotoVideo.Frame(Picture(2048, 2048), 0);
        Assert.Equal((new Int32Rect(0, 0, 1152, 1152), false), (rect, rotated));
    }

    [Fact]
    public async Task Ffmpeg_MakesAVideoWhoseFramesAreRight()
    {
        if (FfmpegVideoEncoder.Find(null) is not { } ffmpeg) return; // not installed here
        string path = Path.Combine(Path.GetTempPath(), $"vpm-test-{Guid.NewGuid():N}.mp4");
        try
        {
            async IAsyncEnumerable<byte[]> Frames(int first)
            {
                for (int i = 0; i < 4; i++) yield return await Task.Run(() => PhotoVideo.Frame(Picture(2048, 1152, _ => i % 2 == 0 ? Colors.Red : Colors.Blue), first + i).Bgra);
            }
            var encoder = new FfmpegVideoEncoder(ffmpeg);
            await encoder.EncodeAsync(Frames(0), 24, path, default); // checks key frames and numbers itself
            Assert.True(new FileInfo(path).Length > 1000);
            var wrong = await Assert.ThrowsAsync<GalleryPublishException>(() => encoder.EncodeAsync(Frames(1), 24, path, default));
            Assert.Contains("failed its check", wrong.Message);
            await Assert.ThrowsAsync<GalleryPublishException>(() => encoder.EncodeAsync(Frames(0), 24, Path.Combine(path + "-no", "x.mp4"), default));
        }
        finally { File.Delete(path); }
    }

    private static BitmapSource Picture(int w, int h, Func<int, Color>? row = null)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            var c = row?.Invoke(y) ?? Colors.Gray;
            for (int o = y * w * 4; o < (y + 1) * w * 4; o += 4) { px[o] = c.B; px[o + 1] = c.G; px[o + 2] = c.R; px[o + 3] = 255; }
        }
        var bmp = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4); made.Freeze(); return made; });
        bmp.Freeze();
        return bmp;
    }

    private static R2VideoHost Host(FakeBucket bucket) =>
        new(R2Target.Parse(Account, "my-bucket", "photos.example.com"), Key, new HttpClient(bucket));

    /// <summary>The S3 API and the public address of one bucket.</summary>
    private sealed class FakeBucket : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public HttpStatusCode? Refuse { get; init; }
        public bool NoRanges { get; init; }
        public bool CorruptServed { get; set; }
        public string? LastType { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.Host == $"{Account}.r2.cloudflarestorage.com")
            {
                Assert.StartsWith("/my-bucket/", request.RequestUri.AbsolutePath);
                Assert.Contains("/auto/s3/aws4_request", request.Headers.GetValues("Authorization").Single());
                if (Refuse is { } code) return new HttpResponseMessage(code);
                if (request.Method == HttpMethod.Delete) { Files.Remove(name); return new HttpResponseMessage(HttpStatusCode.NoContent); }
                var body = await request.Content!.ReadAsByteArrayAsync(ct);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(body)), request.Headers.GetValues("x-amz-content-sha256").Single());
                LastType = request.Content.Headers.ContentType!.MediaType;
                Files[name] = body;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            Assert.Equal("photos.example.com", request.RequestUri.Host);
            Assert.False(request.Headers.Contains("Authorization"));
            if (!Files.TryGetValue(name, out var file)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var served = CorruptServed ? file[..^1] : file;
            return request.Headers.Range is null || NoRanges
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) }
                : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(served[..16]) };
        }
    }
}
