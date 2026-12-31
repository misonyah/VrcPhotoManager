using System.Text.Encodings.Web;
using System.Text.Json;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>What the world build needs: the building and every address the world may load. Private: it holds the owner's
/// display name and all addresses.</summary>
public static class GalleryBuildingFile
{
    public const string FileName = "gallery_building.json";
    public const string FormatName = "vrc-photo-gallery-building";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true,
    };

    /// <param name="videoBase">Where the videos are served, or null without videos.</param>
    /// <param name="owner">The display name that may remove photos inside the world, or null.</param>
    public static string Serialize(DynamicState state, string? videoBase, string? owner)
    {
        if (!state.Ready) throw new InvalidOperationException("Set up the dynamic gallery first.");
        return JsonSerializer.Serialize(new
        {
            Format = FormatName,
            FormatVersion = "1.1",
            Building = state.BuildingId,
            state.Courts,
            GalleryBuilding.RoomsPerCourt,
            GalleryBuilding.PhotosPerRoom,
            Owner = owner,
            Newest = state.Newest!.Url,
            Profiles = state.ProfileList?.Url,
            Lists = state.Lists.Select(l => l!.Url),
            Overviews = state.Overviews.Select(f => f.Slot!.Url),
            Files = state.Files.Select(f => f.Slot!.Url),
            Review = state.ReviewList!.Url,
            ReviewFiles = state.ReviewFiles.Select(f => f.Slot!.Url),
            Videos = videoBase is null ? [] : Enumerable.Range(0, DynamicState.VideoNumbers).Select(n => $"{videoBase}/{state.VideoName(n)}").ToArray(),
        }, Options);
    }
}
