using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VrcPhotoManager.Services.GooglePhotos;

/// <summary>One picking session: the page where the user picks, and how often to ask whether they are done.</summary>
public sealed record PickSession(string Id, string Address, bool Done, TimeSpan Ask, TimeSpan Timeout);

public sealed record PickedPhoto(string Id, DateTime TakenUtc, string FileName, string MimeType, string BaseUrl, int Width, int Height);

/// <summary>Google's Photos Picker API. Google gives apps no access to the whole library: the user picks photos on Google's own
/// page, at most 2000 at a time, and the app can read those.</summary>
public sealed partial class GooglePhotosPicker(HttpClient http, Func<CancellationToken, Task<string>> accessToken)
{
    private const string Api = "https://photospicker.googleapis.com/v1/";

    public async Task<PickSession> StartAsync(CancellationToken token) => Session(await SendAsync(HttpMethod.Post, "sessions", token));

    public async Task<PickSession> LookAsync(string id, CancellationToken token) => Session(await SendAsync(HttpMethod.Get, "sessions/" + Uri.EscapeDataString(id), token));

    /// <summary>Google asks apps to close a session after use. It ends by itself too, so a failure doesn't matter.</summary>
    public async Task EndAsync(string id)
    {
        try { await SendAsync(HttpMethod.Delete, "sessions/" + Uri.EscapeDataString(id), new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or GoogleLoginException) { }
    }

    /// <summary>What was picked. Videos are only counted.</summary>
    public async Task<(List<PickedPhoto> Photos, int Videos)> ListAsync(string sessionId, CancellationToken token)
    {
        var photos = new List<PickedPhoto>();
        int videos = 0;
        string? page = null;
        do
        {
            var answer = await SendAsync(HttpMethod.Get, $"mediaItems?pageSize=100&sessionId={Uri.EscapeDataString(sessionId)}{(page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page))}", token);
            if (answer.TryGetProperty("mediaItems", out var items))
                foreach (var item in items.EnumerateArray())
                {
                    if (Text(item, "type") != "PHOTO" || !item.TryGetProperty("mediaFile", out var file)) { videos++; continue; }
                    var size = file.TryGetProperty("mediaFileMetadata", out var m) ? m : default;
                    DateTime.TryParse(Text(item, "createTime"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var taken);
                    photos.Add(new(Text(item, "id"), taken, Text(file, "filename"), Text(file, "mimeType"), Text(file, "baseUrl"), Number(size, "width"), Number(size, "height")));
                }
            page = Text(answer, "nextPageToken") is { Length: > 0 } next ? next : null;
        } while (page is not null);
        return (photos, videos);
    }

    /// <summary>The name on this PC: when it was taken (UTC) and its own name, so the same photo picked twice is recognised.</summary>
    public static string LocalName(PickedPhoto photo)
    {
        string name = BadCharacters().Replace(Path.GetFileNameWithoutExtension(photo.FileName), "_").Trim(' ', '.', '_');
        if (name.Length > 80) name = name[..80];
        if (name.Length == 0) name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(photo.Id)))[..12];
        return $"{photo.TakenUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}_{name}{(KeepsItsFormat(photo) ? Extension(photo) : ".jpg")}";
    }

    /// <summary>Downloads one photo, upright and with its date. Null when it is there already.</summary>
    public async Task<string?> DownloadAsync(PickedPhoto photo, string folder, CancellationToken token)
    {
        string path = Path.Combine(folder, LocalName(photo));
        if (File.Exists(path)) return null;
        // The token goes only to Google.
        if (!Uri.TryCreate(photo.BaseUrl, UriKind.Absolute, out var from) || from.Scheme != "https" || !from.Host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Google sent an address that isn't Google's.");
        // "=d" is the original file, without its place. A format the app can't read, like HEIC, comes as a JPEG in full size.
        string address = photo.BaseUrl + (KeepsItsFormat(photo) ? "=d" : $"=w{Math.Max(photo.Width, 1)}-h{Math.Max(photo.Height, 1)}");
        using var answer = await SendRawAsync(HttpMethod.Get, address, token);
        byte[] bytes = await answer.Content.ReadAsByteArrayAsync(token);
        bytes = await Task.Run(() => UprightJpeg.Turn(bytes), token);

        Directory.CreateDirectory(folder);
        string part = path + ".part";
        try
        {
            await File.WriteAllBytesAsync(part, bytes, token);
            if (photo.TakenUtc.Year > 1900) File.SetLastWriteTimeUtc(part, photo.TakenUtc);
            File.Move(part, path);
        }
        finally { if (File.Exists(part)) File.Delete(part); }
        return path;
    }

    private static bool KeepsItsFormat(PickedPhoto photo) => photo.MimeType is "image/jpeg" or "image/png" or "image/webp";
    private static string Extension(PickedPhoto photo) => photo.MimeType switch { "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };

    private async Task<JsonElement> SendAsync(HttpMethod method, string what, CancellationToken token)
    {
        using var answer = await SendRawAsync(method, Api + what, token);
        string text = await answer.Content.ReadAsStringAsync(token);
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string address, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(token));
            if (method == HttpMethod.Post) request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            var answer = await http.SendAsync(request, token);
            if (answer.IsSuccessStatusCode) return answer;
            using (answer)
            {
                if (attempt < 3 && (int)answer.StatusCode is 429 or >= 500)
                {
                    await Task.Delay(answer.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 << attempt), token);
                    continue;
                }
                string text = await answer.Content.ReadAsStringAsync(token);
                if (text.Contains("SERVICE_DISABLED", StringComparison.Ordinal)) throw new GoogleLoginException("Your Google app can't use Google Photos yet: enable the Google Photos Picker API in it, wait a few minutes and try again.");
                if (text.Contains("FAILED_PRECONDITION", StringComparison.Ordinal)) throw new HttpRequestException("Google says this account can't pick photos, or picking isn't finished.");
                throw new HttpRequestException($"Google Photos answered with {(int)answer.StatusCode}.");
            }
        }
    }

    private static PickSession Session(JsonElement s)
    {
        var polling = s.TryGetProperty("pollingConfig", out var p) ? p : default;
        return new(Text(s, "id"), Text(s, "pickerUri"), s.TryGetProperty("mediaItemsSet", out var set) && set.ValueKind == JsonValueKind.True,
            Seconds(polling, "pollInterval", 5), Seconds(polling, "timeoutIn", 1800));
    }

    // Google writes durations as "5s" or "1799.99s".
    private static TimeSpan Seconds(JsonElement e, string name, double otherwise) =>
        TimeSpan.FromSeconds(double.TryParse(Text(e, name).TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out double s) ? s : otherwise);

    private static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int Number(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && int.TryParse(v.ToString(), out int n) ? n : 0;

    [GeneratedRegex("[^\\w .()+-]+")]
    private static partial Regex BadCharacters();
}
