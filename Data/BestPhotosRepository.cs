using Microsoft.EntityFrameworkCore;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Data;

/// <summary>Stored measurements and the user's choices for Best Photos.</summary>
public class BestPhotosRepository(string dbPath)
{
    private VrcdnDbContext NewContext() => new(dbPath);

    /// <summary>Only results of the current version.</summary>
    public Dictionary<long, PhotoAnalysis> GetAnalyses()
    {
        using var context = NewContext();
        return context.PhotoAnalyses.AsNoTracking().Where(a => a.Version == PhotoAnalysis.CurrentVersion).ToDictionary(a => a.PhotoId);
    }

    public void SaveAnalyses(IReadOnlyCollection<PhotoAnalysis> analyses)
    {
        using var context = NewContext();
        var ids = analyses.Select(a => a.PhotoId).ToList();
        using var transaction = context.Database.BeginTransaction();
        context.PhotoAnalyses.Where(a => ids.Contains(a.PhotoId)).ExecuteDelete();
        context.PhotoAnalyses.AddRange(analyses);
        context.SaveChanges();
        transaction.Commit();
    }

    public List<MomentChoice> GetChoices()
    {
        using var context = NewContext();
        return context.MomentChoices.AsNoTracking().ToList();
    }

    /// <summary>Records which photos of a moment to keep, replacing earlier choices for them.</summary>
    public void SaveChoice(IReadOnlyCollection<long> photoIds, IReadOnlyCollection<long> keptIds)
    {
        using var context = NewContext();
        using var transaction = context.Database.BeginTransaction();
        context.MomentChoices.Where(c => photoIds.Contains(c.PhotoId)).ExecuteDelete();
        string id = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;
        context.MomentChoices.AddRange(photoIds.Select(p => new MomentChoice { PhotoId = p, ChoiceId = id, Kept = keptIds.Contains(p), DecidedAt = now }));
        context.SaveChanges();
        transaction.Commit();
    }

    /// <summary>Puts a moment's photos back to exactly these earlier choices (none = undecided).</summary>
    public void RestoreChoices(IReadOnlyCollection<long> photoIds, IReadOnlyCollection<MomentChoice> earlier)
    {
        using var context = NewContext();
        using var transaction = context.Database.BeginTransaction();
        context.MomentChoices.Where(c => photoIds.Contains(c.PhotoId)).ExecuteDelete();
        context.MomentChoices.AddRange(earlier);
        context.SaveChanges();
        transaction.Commit();
    }

    /// <summary>Detected faces, without those the user marked as "not a face". No ids = every photo.</summary>
    public Dictionary<long, List<DetectedFace>> GetFaces(IReadOnlyCollection<long>? photoIds = null)
    {
        using var context = NewContext();
        var notAFace = context.FaceLabels.Where(l => l.Confirmed && l.PersonId == null).Select(l => l.DetectedFaceId);
        var faces = context.DetectedFaces.AsNoTracking().Where(f => !f.Deleted && !notAFace.Contains(f.Id));
        if (photoIds is not null) faces = faces.Where(f => photoIds.Contains(f.PhotoId));
        return faces.OrderBy(f => f.Id).ToList().GroupBy(f => f.PhotoId).ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>Who VRCX recorded in the world, per photo: from the photo itself, else from the gamelog.</summary>
    public Dictionary<long, List<string>> GetPeopleByPhoto()
    {
        using var context = NewContext();
        var people = context.PhotoPlayers.AsNoTracking().Select(p => new { p.PhotoId, p.UserId })
            .Concat(context.GamelogInferredPlayers.AsNoTracking().Select(p => new { p.PhotoId, p.UserId })).ToList();
        return people.GroupBy(p => p.PhotoId).ToDictionary(g => g.Key, g => g.Select(p => p.UserId).Distinct().ToList());
    }
}
