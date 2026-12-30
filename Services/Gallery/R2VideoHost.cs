using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>A gallery file could not be published. The rest carries on without it.</summary>
public sealed class GalleryPublishException(string message) : Exception(message);

/// <summary>A file published and verified on its host.</summary>
public sealed record PublishedFile(string RemoteId, string Url, long StoredBytes);

/// <summary>What room videos are made with and where they go.</summary>
public sealed record VideoOutput(IVideoHost Host, IVideoEncoder Encoder);

/// <summary>Where gallery videos are published.</summary>
public interface IVideoHost
{
    /// <summary>The public address, without a slash at the end, that every published URL starts with.</summary>
    string BaseUrl { get; }

    /// <summary>Proves that files can be stored, read back at their public address and deleted, or throws
    /// GalleryPublishException. Called before the first video is encoded, which takes much longer.</summary>
    Task CheckAsync(CancellationToken ct);

    Task<PublishedFile> PublishAsync(string name, string path, CancellationToken ct);
    Task DeleteAsync(string remoteId, CancellationToken ct);
}

/// <summary>An R2 API token's key pair. A secret: only CredentialStore keeps it.</summary>
public sealed record R2Key(string AccessKeyId, string SecretAccessKey)
{
    // A record prints its members by default; this one must never reach a log or a message.
    public override string ToString() => "R2Key";
}

/// <summary>A Cloudflare R2 bucket and the public address (custom domain) its files are served from.</summary>
public sealed partial record R2Target(string AccountId, string Bucket, string PublicBaseUrl)
{
    /// <summary>Checks and normalizes what the user typed. The account box also takes the "S3 API" address the
    /// dashboard shows. Throws ArgumentException with a message for the user.</summary>
    public static R2Target Parse(string? account, string? bucket, string? publicUrl)
    {
        var id = AccountPattern().Match(account ?? "");
        if (!id.Success) throw new ArgumentException("The Cloudflare account ID is 32 letters and digits; it is on the R2 overview page.");
        bucket = (bucket ?? "").Trim();
        if (!BucketPattern().IsMatch(bucket)) throw new ArgumentException("The bucket name has 3-63 lowercase letters, digits and hyphens.");
        string address = (publicUrl ?? "").Trim().TrimEnd('/');
        if (!address.Contains("://", StringComparison.Ordinal)) address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Contains('.')
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.UserInfo.Length > 0)
            throw new ArgumentException("The public address is the bucket's custom domain, like https://photos.example.com.");
        return new R2Target(id.Value.ToLowerInvariant(), bucket, $"https://{uri.Authority}");
    }

    [GeneratedRegex("(?<![0-9a-fA-F])[0-9a-fA-F]{32}(?![0-9a-fA-F])")]
    private static partial Regex AccountPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketPattern();
}

/// <summary>
/// Stores files in a Cloudflare R2 bucket through its S3 API. R2 serves a file exactly as it was uploaded
/// (VRCDN re-encodes videos, which removes the key frames a world needs to jump from photo to photo).
/// </summary>
public sealed class R2VideoHost(R2Target target, R2Key key, HttpClient http, Func<DateTimeOffset>? clock = null) : IVideoHost
{
    public string BaseUrl => target.PublicBaseUrl;

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public async Task CheckAsync(CancellationToken ct)
    {
        string name = $"check-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}.txt";
        var body = RandomNumberGenerator.GetBytes(64);
        string sha = Convert.ToHexStringLower(SHA256.HashData(body));
        await SendAsync(HttpMethod.Put, name, sha, () => Content(new ByteArrayContent(body), "text/plain"), ct);
        try
        {
            await VerifyServedAsync(name, sha, ct);
        }
        finally
        {
            await DeleteAsync(name, CancellationToken.None);
        }
    }

    public async Task<PublishedFile> PublishAsync(string name, string path, CancellationToken ct)
    {
        string sha;
        long size;
        await using (var file = File.OpenRead(path))
        {
            size = file.Length;
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        }
        await SendAsync(HttpMethod.Put, name, sha, () => Content(new StreamContent(File.OpenRead(path)), "video/mp4"), ct);
        try
        {
            await VerifyServedAsync(name, sha, ct);
        }
        catch
        {
            try { await DeleteAsync(name, CancellationToken.None); }
            catch (GalleryPublishException) { }
            throw;
        }
        return new PublishedFile(name, $"{target.PublicBaseUrl}/{name}", size);
    }

    public Task DeleteAsync(string remoteId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, remoteId, S3Signer.EmptyHash, null, ct);

    private static HttpContent Content(HttpContent content, string type)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return content;
    }

    private async Task SendAsync(HttpMethod method, string name, string bodySha256, Func<HttpContent>? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"https://{target.AccountId}.r2.cloudflarestorage.com/{target.Bucket}/{Uri.EscapeDataString(name)}");
        request.Content = content?.Invoke();
        S3Signer.Sign(request, bodySha256, key, "auto", _now());
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new GalleryPublishException($"Cloudflare R2 could not be reached: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GalleryPublishException("Cloudflare R2 did not answer in time."); // HttpClient's own timeout
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            throw new GalleryPublishException(response.StatusCode switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized =>
                    "Cloudflare R2 refused the key. Check the account ID, the access key and that the token may read and write objects in this bucket.",
                HttpStatusCode.NotFound => $"Cloudflare R2 has no bucket \"{target.Bucket}\" in this account.",
                _ => $"Cloudflare R2 answered {(int)response.StatusCode} {response.ReasonPhrase}.",
            });
        }
    }

    /// <summary>Downloads the file from its public address: the same bytes, and in parts too, which is how a
    /// video player reads it.</summary>
    private async Task VerifyServedAsync(string name, string sha, CancellationToken ct)
    {
        string url = $"{target.PublicBaseUrl}/{name}";
        try
        {
            using (var part = new HttpRequestMessage(HttpMethod.Get, url))
            {
                part.Headers.Range = new RangeHeaderValue(0, 15);
                using var answer = await http.SendAsync(part, ct);
                if (answer.StatusCode != HttpStatusCode.PartialContent)
                    throw new GalleryPublishException(answer.IsSuccessStatusCode
                        ? $"{target.PublicBaseUrl} does not serve parts of a file, which video players need."
                        : $"The upload worked, but {target.PublicBaseUrl} answers {(int)answer.StatusCode}. Is it connected to the bucket \"{target.Bucket}\"?");
            }
            using var full = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            full.EnsureSuccessStatusCode();
            await using var served = await full.Content.ReadAsStreamAsync(ct);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(served, ct)) != sha)
                throw new GalleryPublishException($"{target.PublicBaseUrl} serves other bytes than were uploaded.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GalleryPublishException($"The upload worked, but {target.PublicBaseUrl} did not answer in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new GalleryPublishException($"The upload worked, but {target.PublicBaseUrl} could not be read: {ex.Message}");
        }
    }
}

/// <summary>AWS Signature Version 4 for S3 requests without a query string.</summary>
public static class S3Signer
{
    public const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>Signs host, range and every x-amz-* header of the request.</summary>
    public static void Sign(HttpRequestMessage request, string bodySha256, R2Key key, string region, DateTimeOffset now)
    {
        var uri = request.RequestUri!;
        string time = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), day = time[..8];
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", bodySha256);
        request.Headers.TryAddWithoutValidation("x-amz-date", time);

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["host"] = uri.Authority };
        foreach (var (name, values) in request.Headers)
        {
            string lower = name.ToLowerInvariant();
            if (lower == "range" || lower.StartsWith("x-amz-", StringComparison.Ordinal)) headers[lower] = string.Join(",", values).Trim();
        }
        string signed = string.Join(";", headers.Keys);
        string canonical = $"{request.Method.Method}\n{uri.AbsolutePath}\n\n{string.Concat(headers.Select(h => $"{h.Key}:{h.Value}\n"))}\n{signed}\n{bodySha256}";
        string scope = $"{day}/{region}/s3/aws4_request";
        string toSign = $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";

        var k = Encoding.UTF8.GetBytes("AWS4" + key.SecretAccessKey);
        foreach (string part in new[] { day, region, "s3", "aws4_request" }) k = HMACSHA256.HashData(k, Encoding.UTF8.GetBytes(part));
        string signature = Convert.ToHexStringLower(HMACSHA256.HashData(k, Encoding.UTF8.GetBytes(toSign)));
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={key.AccessKeyId}/{scope},SignedHeaders={signed},Signature={signature}");
    }
}
