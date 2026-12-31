using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.GooglePhotos;
using Xunit;

namespace VrcPhotoManager.Tests;

public sealed class GooglePhotosTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"vpm-google-{Guid.NewGuid():N}");
    private static readonly GoogleAccount App = new("example-id", "example-secret");

    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static string Param(string address, string name) => Uri.UnescapeDataString(new Uri(address).Query.TrimStart('?').Split('&').First(p => p.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..]);

    [Fact]
    public void TheClientFile_IsRead_AndOtherFilesAreRefused()
    {
        Assert.Equal(App, GoogleAccount.FromClientFile("""{"installed":{"client_id":"example-id","client_secret":"example-secret","redirect_uris":["http://localhost"]}}"""));
        Assert.Contains("Desktop app", Assert.Throws<InvalidDataException>(() => GoogleAccount.FromClientFile("""{"web":{"client_id":"a"}}""")).Message);
        foreach (string other in (string[])["", "[]", "{}", "hello", """{"installed":5}""", """{"installed":{"client_id":7}}"""])
            Assert.Throws<InvalidDataException>(() => GoogleAccount.FromClientFile(other));
        Assert.DoesNotContain("secret", App.ToString());
    }

    [Fact]
    public async Task Login_TakesTheCodeOnlyWithItsOwnState_AndProvesItself()
    {
        string? sent = null, shown = null, asked = null;
        Task? browser = null;
        var http = new HttpClient(new StubHandler(r =>
        {
            sent = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json($$"""{"access_token":"short","expires_in":3600,"refresh_token":"lasting","scope":"{{GoogleLogin.Scope}}"}""");
        }));
        var login = new GoogleLogin(http, address =>
        {
            asked = address;
            browser = Task.Run(async () =>
            {
                using var web = new HttpClient();
                string back = Param(address, "redirect_uri");
                Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync(back + "favicon.ico")).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync(back + "?code=stolen&state=wrong")).StatusCode);
                shown = await web.GetStringAsync($"{back}?state={Param(address, "state")}&code=4%2Fgood");
            });
        });
        var account = await login.LogInAsync(App, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        await browser!;
        Assert.Equal("lasting", account.RefreshToken);
        Assert.Contains("Logged in", shown);
        Assert.StartsWith("http://127.0.0.1:", Param(asked!, "redirect_uri"));
        Assert.Contains("code=4%2Fgood", sent);
        string verifier = sent!.Split('&').First(p => p.StartsWith("code_verifier=", StringComparison.Ordinal))[14..];
        Assert.Equal(Param(asked!, "code_challenge"), Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Assert.Equal("short", await login.AccessTokenAsync(account, CancellationToken.None));
    }

    [Fact]
    public async Task ARefusedLogin_IsSaidInWords()
    {
        var login = new GoogleLogin(new HttpClient(), address => Task.Run(() => new HttpClient().GetAsync($"{Param(address, "redirect_uri")}?state={Param(address, "state")}&error=access_denied")));
        Assert.Contains("didn't allow", (await Assert.ThrowsAsync<GoogleLoginException>(() => login.LogInAsync(App, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token))).Message);

        var expired = new GoogleLogin(new HttpClient(new StubHandler(_ => Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest))), _ => { });
        Assert.Contains("expired", (await Assert.ThrowsAsync<GoogleLoginException>(() => expired.AccessTokenAsync(App with { RefreshToken = "old" }, CancellationToken.None))).Message);
    }

    [Fact]
    public async Task PickedPhotos_AreListedOverAllPages_VideosCounted()
    {
        var picker = Picker(r => r.RequestUri!.Query.Contains("pageToken=two")
            ? Json("""{"mediaItems":[{"id":"b","type":"VIDEO","mediaFile":{}}]}""")
            : Json("""{"mediaItems":[{"id":"a","type":"PHOTO","createTime":"2018-08-12T01:02:03Z","mediaFile":{"baseUrl":"https://lh3.googleusercontent.com/x","mimeType":"image/jpeg","filename":"IMG 1.jpg","mediaFileMetadata":{"width":4000,"height":3000}}}],"nextPageToken":"two"}"""));
        var (photos, videos) = await picker.ListAsync("s", CancellationToken.None);
        Assert.Equal(1, videos);
        Assert.Equal(new PickedPhoto("a", new DateTime(2018, 8, 12, 1, 2, 3, DateTimeKind.Utc), "IMG 1.jpg", "image/jpeg", "https://lh3.googleusercontent.com/x", 4000, 3000), Assert.Single(photos));
    }

    [Fact]
    public async Task ASession_SaysHowToWait()
    {
        var session = await Picker(_ => Json("""{"id":"s","pickerUri":"https://photos.google.com/picker/x","pollingConfig":{"pollInterval":"5.5s","timeoutIn":"1799s"},"mediaItemsSet":false}""")).StartAsync(CancellationToken.None);
        Assert.Equal(new PickSession("s", "https://photos.google.com/picker/x", false, TimeSpan.FromSeconds(5.5), TimeSpan.FromSeconds(1799)), session);
    }

    [Fact]
    public async Task ADownload_HasItsDate_AndIsNotRepeated()
    {
        string? asked = null, bearer = null;
        var picker = Picker(r => { asked = r.RequestUri!.ToString(); bearer = r.Headers.Authorization!.ToString(); return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }; });
        var photo = new PickedPhoto("a", new DateTime(2018, 8, 12, 1, 2, 3, DateTimeKind.Utc), "../IMG:1.png", "image/png", "https://lh3.googleusercontent.com/x", 40, 30);
        string path = (await picker.DownloadAsync(photo, _folder, CancellationToken.None))!;
        Assert.Equal(("https://lh3.googleusercontent.com/x=d", "Bearer t"), (asked, bearer));
        Assert.Equal(_folder, Path.GetDirectoryName(path));
        Assert.Equal("20180812-010203_IMG_1.png", Path.GetFileName(path));
        Assert.Equal(photo.TakenUtc, File.GetLastWriteTimeUtc(path));
        Assert.Null(await picker.DownloadAsync(photo, _folder, CancellationToken.None));
        Assert.Single(Directory.GetFiles(_folder));

        path = (await picker.DownloadAsync(photo with { FileName = "IMG_2.HEIC", MimeType = "image/heic" }, _folder, CancellationToken.None))!;
        Assert.EndsWith("IMG_2.jpg", path);
        Assert.EndsWith("=w40-h30", asked);
    }

    [Fact]
    public async Task TheToken_GoesOnlyToGoogle()
    {
        var picker = Picker(_ => throw new InvalidOperationException("asked"));
        foreach (string address in (string[])["https://example.com/x", "http://lh3.googleusercontent.com/x", "https://googleusercontent.com.example.com/x", ""])
            await Assert.ThrowsAsync<InvalidDataException>(() => picker.DownloadAsync(new("a", DateTime.UtcNow, "a.jpg", "image/jpeg", address, 1, 1), _folder, CancellationToken.None));
    }

    // A 16 x 8 picture with one red corner (top left), stored in each of the eight ways: it must come back in the same place.
    [Theory]
    [InlineData(1, 0, 0)] [InlineData(2, 1, 0)] [InlineData(3, 1, 1)] [InlineData(4, 0, 1)]
    [InlineData(5, 0, 0)] [InlineData(6, 1, 0)] [InlineData(7, 1, 1)] [InlineData(8, 0, 1)]
    public void ATurnedPhoto_IsStoredUpright(int orientation, int right, int down)
    {
        const int w = 64, h = 32;
        var pixels = new byte[w * h * 3];
        for (int y = 0; y < h / 2; y++) for (int x = 0; x < w / 2; x++) pixels[(y * w + x) * 3 + 2] = 255;
        var data = new BitmapMetadata("jpg");
        data.SetQuery("/app1/ifd/{ushort=274}", (ushort)orientation);
        var encoder = new JpegBitmapEncoder { QualityLevel = 100, Frames = { BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, pixels, w * 3), null, data, null) } };
        using var file = new MemoryStream();
        encoder.Save(file);

        var shown = new FormatConvertedBitmap(BitmapFrame.Create(new MemoryStream(UprightJpeg.Turn(file.ToArray())), BitmapCreateOptions.None, BitmapCacheOption.OnLoad), PixelFormats.Bgr24, null, 0);
        Assert.Equal(orientation >= 5 ? (h, w) : (w, h), (shown.PixelWidth, shown.PixelHeight));
        var red = new List<(int, int)>();
        foreach (int cy in (int[])[0, 1]) foreach (int cx in (int[])[0, 1])
        {
            var one = new byte[3];
            shown.CopyPixels(new System.Windows.Int32Rect(shown.PixelWidth * (1 + 2 * cx) / 4, shown.PixelHeight * (1 + 2 * cy) / 4, 1, 1), one, 3, 0);
            if (one[2] > 150) red.Add((cx, cy));
        }
        Assert.Equal((right, down), Assert.Single(red));
    }

    [Fact]
    public void TheSavedAccount_IsEncrypted_AndCanBeForgotten()
    {
        using var db = new TempDb();
        var store = new CredentialStore(db.Photos);
        Assert.Null(store.LoadGoogleAccount());
        store.SaveGoogleAccount(App with { RefreshToken = "lasting" });
        Assert.Equal(App with { RefreshToken = "lasting" }, store.LoadGoogleAccount());
        Assert.DoesNotContain("lasting", Encoding.UTF8.GetString(db.Photos.GetSetting("google_account")!));
        store.SaveGoogleAccount(null);
        Assert.Null(store.LoadGoogleAccount());
    }

    private static GooglePhotosPicker Picker(Func<HttpRequestMessage, HttpResponseMessage> answer) => new(new HttpClient(new StubHandler(answer)), _ => Task.FromResult("t"));
}
