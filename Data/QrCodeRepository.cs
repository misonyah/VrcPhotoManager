using Microsoft.EntityFrameworkCore;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Data;

/// <summary>Which photos were checked for QR codes, and what was found.</summary>
public class QrCodeRepository(string dbPath)
{
    private VrcdnDbContext NewContext() => new(dbPath);

    public List<PhotoQr> GetAll()
    {
        using var context = NewContext();
        return context.PhotoQrs.AsNoTracking().ToList();
    }

    public void Save(long photoId, IEnumerable<string> codes)
    {
        using var context = NewContext();
        if (!context.Photos.Any(p => p.Id == photoId)) return; // deleted while it was being read
        context.PhotoQrs.Where(q => q.PhotoId == photoId).ExecuteDelete();
        context.PhotoQrs.Add(new PhotoQr { PhotoId = photoId, Codes = codes.ToList(), CheckedAt = DateTime.UtcNow });
        context.SaveChanges();
    }
}
