using System.Net.Http;
using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>Where room videos go and what makes them, as typed in Settings (the key is in CredentialStore).</summary>
public sealed record VideoSettings(string AccountId, string Bucket, string PublicUrl, string FfmpegPath)
{
    public static VideoSettings Load(PhotoRepository repo) => new(
        repo.GetStringSetting(SettingsKeys.R2AccountId) ?? "", repo.GetStringSetting(SettingsKeys.R2Bucket) ?? "",
        repo.GetStringSetting(SettingsKeys.R2PublicUrl) ?? "", repo.GetStringSetting(SettingsKeys.FfmpegPath) ?? "");

    public void Save(PhotoRepository repo)
    {
        repo.SetStringSetting(SettingsKeys.R2AccountId, AccountId.Trim());
        repo.SetStringSetting(SettingsKeys.R2Bucket, Bucket.Trim());
        repo.SetStringSetting(SettingsKeys.R2PublicUrl, PublicUrl.Trim());
        repo.SetStringSetting(SettingsKeys.FfmpegPath, FfmpegPath.Trim());
    }

    /// <summary>The bucket, or an exception whose message tells the user what is missing.</summary>
    public R2VideoHost Host(R2Key? key, HttpClient http)
    {
        var target = R2Target.Parse(AccountId, Bucket, PublicUrl);
        return new R2VideoHost(target, key ?? throw new ArgumentException("The Cloudflare R2 access key is missing."), http);
    }

    /// <summary>Host and encoder, or an exception whose message tells the user what is missing.</summary>
    public VideoOutput Output(R2Key? key, HttpClient http) => new(Host(key, http), new FfmpegVideoEncoder(RequireFfmpeg()));

    public string RequireFfmpeg() => FfmpegVideoEncoder.Find(FfmpegPath) ?? throw new ArgumentException(string.IsNullOrWhiteSpace(FfmpegPath)
        ? "ffmpeg was not found on PATH. Install it (winget install Gyan.FFmpeg) or choose ffmpeg.exe." : "There is no ffmpeg.exe at the chosen path.");
}
