using System.Globalization;
using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>The gallery's settings (Settings > Upload &amp; Sharing), with their defaults and limits in one place.</summary>
/// <param name="Credits">Photographer names and captions go online with the photos.</param>
public sealed record GallerySettings(
    int MaxPerRoom,
    IReadOnlySet<string> Ratings,
    bool Credits = false,
    bool Videos = false,
    int VideoCrf = GallerySettings.DefaultVideoCrf,
    bool KnownPhotographersOnly = false,
    bool Review = false,
    bool BrightenDark = false,
    bool UpdateAfterUploads = false)
{
    /// <summary>A world room has 30 frames.</summary>
    public const int MaxPerRoomLimit = 30;
    public const int DefaultVideoCrf = 24, MinVideoCrf = 16, MaxVideoCrf = 32;

    public static GallerySettings Default { get; } = new(MaxPerRoomLimit, GalleryPhotos.AllRatings.ToHashSet());

    public static GallerySettings Load(PhotoRepository repo)
    {
        int Int(string key, int fallback) =>
            int.TryParse(repo.GetStringSetting(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        string? ratingsText = repo.GetStringSetting(SettingsKeys.GalleryRatings);
        var ratings = ratingsText is null
            ? Default.Ratings
            : ratingsText.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(GalleryPhotos.AllRatings.Contains).ToHashSet();

        return new GallerySettings(
            Math.Clamp(Int(SettingsKeys.GalleryMaxPerRoom, Default.MaxPerRoom), 1, MaxPerRoomLimit),
            ratings,
            repo.GetStringSetting(SettingsKeys.GalleryCredits)?.StartsWith('2') == true,
            repo.GetBoolSetting(SettingsKeys.GalleryVideos, Default.Videos),
            Math.Clamp(Int(SettingsKeys.GalleryVideoCrf, DefaultVideoCrf), MinVideoCrf, MaxVideoCrf),
            repo.GetBoolSetting(SettingsKeys.GalleryKnownPhotographersOnly, false),
            repo.GetBoolSetting(SettingsKeys.GalleryReview, false),
            repo.GetBoolSetting(SettingsKeys.GalleryBrightenDark, false),
            repo.GetBoolSetting(SettingsKeys.GalleryUpdateAfterUploads, false));
    }

    public static void Save(PhotoRepository repo, GallerySettings s)
    {
        repo.SetStringSetting(SettingsKeys.GalleryMaxPerRoom, s.MaxPerRoom.ToString(CultureInfo.InvariantCulture));
        repo.SetStringSetting(SettingsKeys.GalleryRatings, string.Join(",", GalleryPhotos.AllRatings.Where(s.Ratings.Contains)));
        repo.SetStringSetting(SettingsKeys.GalleryCredits, s.Credits ? "2.1" : "1.2");
        repo.SetBoolSetting(SettingsKeys.GalleryVideos, s.Videos);
        repo.SetStringSetting(SettingsKeys.GalleryVideoCrf, s.VideoCrf.ToString(CultureInfo.InvariantCulture));
        repo.SetBoolSetting(SettingsKeys.GalleryKnownPhotographersOnly, s.KnownPhotographersOnly);
        repo.SetBoolSetting(SettingsKeys.GalleryReview, s.Review);
        repo.SetBoolSetting(SettingsKeys.GalleryBrightenDark, s.BrightenDark);
        repo.SetBoolSetting(SettingsKeys.GalleryUpdateAfterUploads, s.UpdateAfterUploads);
    }
}
