using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>
/// Fills Photo.UploadedWidth/Height for uploads made before the size was recorded, by reading the
/// first 33 bytes of each served PNG (VRCDN serves every image as PNG). Reading the real header
/// beats recomputing the fit/crop, which could not account for uploads from older tools.
/// </summary>
public static class ServedSizeBackfill
{
    public static async Task<int> RunAsync(PhotoRepository repo, HttpClient http, IProgress<string>? progress,
        TimeSpan delayBetween, CancellationToken ct)
    {
        var missing = repo.GetUploadedPhotosMissingSize();
        int filled = 0, done = 0;
        foreach (var (id, url) in missing)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(0, PngHeader.Length - 1);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(ct);
                    var buffer = new byte[PngHeader.Length];
                    int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
                    if (PngHeader.TryReadSize(buffer.AsSpan(0, read), out int w, out int h))
                    {
                        repo.SetUploadedSize(id, w, h);
                        filled++;
                    }
                }
            }
            catch (HttpRequestException) { } // left null: the export excludes and reports it
            catch (IOException) { }
            done++;
            progress?.Report($"Reading served photo sizes: {done}/{missing.Count}");
            if (delayBetween > TimeSpan.Zero) await Task.Delay(delayBetween, ct);
        }
        return filled;
    }
}
