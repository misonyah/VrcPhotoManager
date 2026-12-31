using System.Text.Json;
using System.Text.Json.Serialization;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>A set of photos the visitors can choose in the gallery world. Slot is its place among the addresses and never
/// changes. A hidden one is not public: neither its photos nor its name are in the world.</summary>
public sealed record GalleryProfile(int Slot, string Name, bool Hidden = false);

/// <summary>The profiles in the order the world lists them. New instances start with Default.</summary>
public sealed record GalleryProfiles(IReadOnlyList<GalleryProfile> List, int Default = GalleryProfiles.Main)
{
    /// <summary>The gallery that was there before profiles. It takes every photo nobody chose a profile for, so it can be
    /// hidden but not deleted.</summary>
    public const int Main = 0;
    /// <summary>As many as the world has addresses for.</summary>
    public const int Slots = 8;
    public const int MaxName = 40;

    public static readonly GalleryProfiles Initial = new([new(Main, "Main gallery")]);

    [JsonIgnore] public IEnumerable<GalleryProfile> Visible => List.Where(p => !p.Hidden);

    public static GalleryProfiles Load(PhotoRepository repo) =>
        repo.GetStringSetting(SettingsKeys.GalleryProfiles) is { Length: > 0 } json ? JsonSerializer.Deserialize<GalleryProfiles>(json)! : Initial;

    public void Save(PhotoRepository repo) => repo.SetStringSetting(SettingsKeys.GalleryProfiles, JsonSerializer.Serialize(this));

    /// <summary>The profile new instances start with: the chosen one, or the first that is online.</summary>
    public int? Start(IReadOnlyCollection<int> online) => online.Contains(Default) ? Default : List.Select(p => (int?)p.Slot).FirstOrDefault(s => online.Contains(s!.Value));

    /// <summary>With one more at the end, or null when all slots are taken. It is hidden until the user makes it public.</summary>
    public (GalleryProfiles Profiles, GalleryProfile Added)? Add(string name, int slots)
    {
        int slot = Enumerable.Range(0, Math.Min(slots, Slots)).FirstOrDefault(s => List.All(p => p.Slot != s), -1);
        if (slot < 0) return null;
        var added = new GalleryProfile(slot, CleanName(name), Hidden: true);
        return (this with { List = [.. List, added] }, added);
    }

    public GalleryProfiles With(GalleryProfile changed) => this with { List = [.. List.Select(p => p.Slot == changed.Slot ? changed with { Name = CleanName(changed.Name) } : p)] };

    public GalleryProfiles Move(int slot, int by)
    {
        var list = List.ToList();
        int at = list.FindIndex(p => p.Slot == slot), to = at + by;
        if (at < 0 || to < 0 || to >= list.Count) return this;
        (list[at], list[to]) = (list[to], list[at]);
        return this with { List = list };
    }

    public GalleryProfiles Without(int slot) => slot == Main ? this : new([.. List.Where(p => p.Slot != slot)], Default == slot ? Main : Default);

    /// <summary>One line that fits on the world's board. Throws ArgumentException for an empty name.</summary>
    public static string CleanName(string name)
    {
        string one = string.Join(' ', name.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        if (one.Length == 0) throw new ArgumentException("A gallery needs a name.");
        return one.Length <= MaxName ? one : one[..MaxName].TrimEnd();
    }

    // ---- which photos

    public static int MaskOf(Photo p) => p.GalleryProfileMask ?? 1 << Main;
    public static bool Has(int mask, int slot) => (mask >> slot & 1) != 0;

    /// <summary>The profiles of every remote id: two rows can share a file.</summary>
    public static Dictionary<string, int> ByRemoteId(IEnumerable<Photo> photos) =>
        photos.GroupBy(p => p.RemoteId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Aggregate(0, (m, p) => m | MaskOf(p)), StringComparer.Ordinal);

    /// <summary>Changes when the world's board would look different.</summary>
    [JsonIgnore] public string Look => JsonSerializer.Serialize(new { Default, List = Visible });
}

/// <summary>The profiles' addresses for the world, format 2.0: gallery_profiles.json.</summary>
public static class ProfileList
{
    public const string FileName = "gallery_profiles.json";
    public const string FormatName = "vrc-photo-gallery-profiles";

    /// <summary>Only what is online: a visible profile with photos.</summary>
    public static byte[] Serialize(DynamicState state, GalleryProfiles profiles, int revision)
    {
        var online = profiles.Visible.Select(p => (Profile: p, Layout: state.NewestOf(p.Slot))).Where(p => p.Layout is { Photos.Count: > 0 }).ToList();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = FormatName, formatVersion = DynamicList.FormatVersion, building = state.BuildingId, revision,
            @default = profiles.Start([.. online.Select(p => p.Profile.Slot)]) ?? GalleryProfiles.Main,
            profiles = online.Select(p => new
            {
                slot = p.Profile.Slot, name = p.Profile.Name, layout = p.Layout!.Number,
                photos = p.Layout.Photos.Select(x => x.RemoteId).Distinct().Count(),
            }),
        }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
