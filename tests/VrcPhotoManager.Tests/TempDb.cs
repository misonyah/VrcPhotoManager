using System.IO;
using Microsoft.Data.Sqlite;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Tests;

/// <summary>A fresh, fully migrated database file in %TEMP%, deleted on dispose.</summary>
public sealed class TempDb : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vpm-test-{Guid.NewGuid():N}.db");
    public PhotoRepository Photos { get; }

    public TempDb() => Photos = new PhotoRepository(Path);

    public VrcdnDbContext Context() => new(Path);

    /// <summary>Adds an uploaded photo with neutral placeholder values.</summary>
    public Photo AddUploadedPhoto(string remoteId, string fileName = "VRChat_2024-03-01_21-15-03.250_1920x1080.png",
        string? world = "Example World", string? rating = "general", int? uploadedW = 2048, int? uploadedH = 1152,
        string? cropMode = null)
    {
        using var ctx = Context();
        var photo = new Photo
        {
            LibraryId = ctx.Libraries.Select(l => l.Id).First(),
            LocalPath = $@"X:\photos\{remoteId}\{fileName}",
            Width = 1920, Height = 1080, Rating = rating, WorldName = world,
            WorldId = world is null ? null : "wrld_00000000",
            RemoteStatus = RemoteStatus.Uploaded, RemoteId = remoteId,
            RemoteUrl = $"https://vrcdn.cloud/example/{remoteId}.png",
            UploadedWidth = uploadedW, UploadedHeight = uploadedH, UploadCropMode = cropMode,
        };
        ctx.Photos.Add(photo);
        ctx.SaveChanges();
        return photo;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(Path); } catch (IOException) { }
    }
}
