using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.ViewModels;

/// <summary>Names the avatars of tagged people from VRCX's avatar-change log. Nothing is stored: tags
/// change and VRCX keeps the history, so it is worked out at startup and after tagging.</summary>
public partial class MainViewModel
{
    private int _wornAvatarsRun;

    /// <summary>The restored avatar filter is neither a built-in value nor a classifier label.</summary>
    private bool AvatarFilterNeedsWornAvatars =>
        AvatarTypeFilter is not ("Any" or "Unclassified" or "No confident match")
        && !_repo.GetDistinctAvatarTypes().Contains(AvatarTypeFilter);

    public async Task RefreshWornAvatarsAsync()
    {
        int run = ++_wornAvatarsRun;
        // Only names that carry a capture time: a file's mtime can be a copy date.
        var takenUtc = new Dictionary<long, DateTime>();
        foreach (var p in _allPhotos)
        {
            if (p.FileName is string name && CaptureTime.TryParse(name, out var local))
                takenUtc[p.Model.Id] = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
        }

        Dictionary<long, List<WornAvatar>> worn;
        try
        {
            worn = await Task.Run(() => FindWornAvatars(takenUtc));
        }
        catch (Exception ex)
        {
            StatusMessage = $"Avatar names from VRCX unavailable: {ex.Message}";
            return;
        }
        if (run != _wornAvatarsRun) return; // a newer run has fresher tags

        foreach (var p in _allPhotos)
        {
            p.WornAvatars = worn.TryGetValue(p.Model.Id, out var list) ? list : [];
        }
        RefreshAvatarTypeFilterOptions();
    }

    private Dictionary<long, List<WornAvatar>> FindWornAvatars(Dictionary<long, DateTime> takenUtc)
    {
        var lookup = _profileLookup ?? VrcxProfileLookupService.TryCreate(out _);
        if (lookup is null) return [];

        var tagged = _faces.GetTaggedVrcUsers().Where(t => takenUtc.ContainsKey(t.PhotoId)).ToList();
        var changes = lookup.GetAvatarChanges(tagged.Select(t => t.VrcUserId));
        var result = new Dictionary<long, List<WornAvatar>>();
        foreach (var (photoId, userId, person) in tagged.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!changes.TryGetValue(userId, out var own)
                || WornAvatars.WornAt(own, takenUtc[photoId]) is not string name) continue;
            if (!result.TryGetValue(photoId, out var list)) result[photoId] = list = [];
            list.Add(new WornAvatar(person, name, WornAvatars.BaseOf(name)));
        }
        return result;
    }

    /// <summary>Adds the worn avatars to the classifier's options: bases first, then full names. A
    /// name the classifier also uses keeps one entry, counting the photos either way matches.</summary>
    private List<AvatarTypeOption> WithWornAvatars(List<AvatarTypeOption> options)
    {
        var worn = _allPhotos.SelectMany(p => p.WornAvatars).ToList();
        var bases = worn.Select(w => w.Base).OfType<string>();
        var names = worn.Select(w => w.Name);
        var added = Sorted(bases).Concat(Sorted(names)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var result = options.Where(o => !added.Contains(o.Value, StringComparer.OrdinalIgnoreCase)).ToList();
        result.InsertRange(Math.Min(3, result.Count), added.Select(v => new AvatarTypeOption(v,
            $"{v} ({_allPhotos.Count(p => p.AvatarType == v || p.WornAvatars.Any(w => w.Is(v)))})")));

        // Swapping the list clears a selection that isn't in it, so the current filter always stays.
        if (result.All(o => o.Value != AvatarTypeFilter)) result.Add(new AvatarTypeOption(AvatarTypeFilter, $"{AvatarTypeFilter} (0)"));
        return result;

        static IEnumerable<string> Sorted(IEnumerable<string> values) =>
            values.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase);
    }
}
