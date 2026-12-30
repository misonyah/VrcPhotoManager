using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class PngHeaderTests
{
    internal static byte[] Png(int w, int h)
    {
        var src = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Rgb24, null, new byte[w * h * 3], w * 3); made.Freeze(); return made; });
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void TryReadSize_Png()
    {
        Assert.True(PngHeader.TryReadSize(Png(37, 21).AsSpan(0, 33), out int w, out int h));
        Assert.Equal((37, 21), (w, h));
    }

    [Fact]
    public void TryReadSize_JpegHeader_False()
    {
        var jpeg = new byte[33];
        jpeg[0] = 0xFF; jpeg[1] = 0xD8; jpeg[2] = 0xFF;
        Assert.False(PngHeader.TryReadSize(jpeg, out _, out _));
    }

    [Fact]
    public void TryReadSize_TooShort_False() => Assert.False(PngHeader.TryReadSize(Png(5, 5).AsSpan(0, 10), out _, out _));

    [Fact]
    public async Task Backfill_FillsMissingSizesFromServedHeaders_AndSkipsFailures()
    {
        using var db = new TempDb();
        var ok = db.AddUploadedPhoto("remote-0001", uploadedW: null, uploadedH: null);
        var broken = db.AddUploadedPhoto("remote-0002", uploadedW: null, uploadedH: null);
        var known = db.AddUploadedPhoto("remote-0003", uploadedW: 100, uploadedH: 50);
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath.Contains("remote-0001")
            ? new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Png(1536, 1152)) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        int filled = await ServedSizeBackfill.RunAsync(db.Photos, new HttpClient(handler), null, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(1, filled);
        using var ctx = db.Context();
        Assert.Equal((1536, 1152), ctx.Photos.Where(p => p.Id == ok.Id).Select(p => new { p.UploadedWidth, p.UploadedHeight }).AsEnumerable().Select(x => (x.UploadedWidth, x.UploadedHeight)).Single());
        Assert.Null(ctx.Photos.Single(p => p.Id == broken.Id).UploadedWidth);
        Assert.Equal(100, ctx.Photos.Single(p => p.Id == known.Id).UploadedWidth);
        Assert.Equal(2, handler.Calls);
        Assert.All(handler.Ranges, r => Assert.Equal("bytes=0-32", r));
    }
}

public sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public int Calls;
    public List<string> Ranges { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        lock (Ranges) Ranges.Add(request.Headers.Range?.ToString() ?? "");
        return Task.FromResult(respond(request));
    }
}
