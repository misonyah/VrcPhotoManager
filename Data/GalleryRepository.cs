using Microsoft.EntityFrameworkCore;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Data;

/// <summary>Files the removed "Export gallery layout" put online and that nobody deleted yet. Nothing adds rows any more;
/// the command line's clean-up options read and delete them.</summary>
public class GalleryRepository(string dbPath)
{
    public const string KindVideo = "video";

    private VrcdnDbContext NewContext() => new(dbPath);

    public List<GalleryUpload> ListAll()
    {
        using var context = NewContext();
        return context.GalleryUploads.AsNoTracking().OrderBy(u => u.Id).ToList();
    }

    public void Delete(long id)
    {
        using var context = NewContext();
        context.GalleryUploads.Where(u => u.Id == id).ExecuteDelete();
    }
}
