using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Control;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;

namespace VrcPhotoManager.ViewModels;

/// <summary>One gallery in the Galleries window.</summary>
public sealed record GalleryProfileRow(int Slot, string Name, bool IsDefault, bool Hidden, string Photos, bool CanMoveUp, bool CanMoveDown, bool CanDelete)
{
    public bool Public => !Hidden;
}

/// <summary>Several galleries in one world: their names, order and default, and which photos each has.</summary>
public partial class MainViewModel
{
    public ObservableCollection<GalleryProfileRow> GalleryProfileRows { get; } = [];

    /// <summary>What the galleries are now, what is left to do, and how full the storage is.</summary>
    public string GalleryProfilesSummary { get; private set; } = "";
    public string? AddProfileProblem { get; private set; }
    public bool CanAddProfile => AddProfileProblem is null;
    public string AddProfileTooltip => AddProfileProblem ?? "Adds an empty gallery. Nobody else sees it until you tick Public.";
    /// <summary>The gallery was set up before a world could have more than one, or making room was stopped halfway.</summary>
    public bool NeedsRoomForProfiles => DynamicState.Load(_repo) is { } s && (s.Ready || s.ProfileSlots > 1) && s.Grown().MissingSlots > 0;

    public IReadOnlyList<GalleryProfile> GalleryProfileList => GalleryProfiles.Load(_repo).List;

    public void RefreshGalleryProfiles()
    {
        var profiles = GalleryProfiles.Load(_repo);
        var state = DynamicState.Load(_repo);
        GalleryProfileRows.Clear();
        for (int i = 0; i < profiles.List.Count; i++)
        {
            var p = profiles.List[i];
            int photos = InProfile(p.Slot).Select(x => x.Model.RemoteId ?? x.Model.Id.ToString()).Distinct().Count();
            int online = state?.NewestOf(p.Slot)?.Photos.Select(x => x.RemoteId).Distinct().Count() ?? 0;
            string text = p.Slot == GalleryProfiles.Main ? $"{Count(online)} in the world" : $"{Count(photos)}, {online} in the world";
            GalleryProfileRows.Add(new(p.Slot, p.Name, p.Slot == profiles.Default, p.Hidden, text, i > 0, i < profiles.List.Count - 1, p.Slot != GalleryProfiles.Main));
        }
        int slots = state is { Ready: true } ? state.ProfileSlots : 1;
        AddProfileProblem = _galleryExportRunning && NeedsRoomForProfiles ? "Making room: wait until the addresses are there."
            : state is not { Ready: true } ? (NeedsRoomForProfiles ? "Making room was stopped halfway. Click Make room to finish it." : "Set up the gallery first.")
            : slots == 1 ? "This gallery was set up for one set of photos. Click Make room first."
            : profiles.Add("x", slots) is null ? $"There are {slots} galleries, and the world has addresses for no more. Delete one first." : null;
        string start = profiles.List.First(p => p.Slot == profiles.Default).Name;
        GalleryProfilesSummary = (profiles.List.Count == 1 ? "One gallery: visitors have nothing to choose. " : $"{profiles.List.Count} galleries. New instances start with \u201c{start}\u201d. ")
            + (state is { Ready: true } ? $"Storage: {state.FilesInUse} of {state.Files.Count} room files in use." : "")
            + (_galleryChanges is { Any: true } c ? $"\nNot in the world yet ({ChangeText(c)}): click Update gallery in the main window." : "");
        OnPropertyChanged(nameof(GalleryProfilesSummary));
        OnPropertyChanged(nameof(AddProfileProblem));
        OnPropertyChanged(nameof(CanAddProfile));
        OnPropertyChanged(nameof(AddProfileTooltip));
        OnPropertyChanged(nameof(NeedsRoomForProfiles));
    }

    /// <summary>The photos somebody put in a gallery. The main one also has every uploaded photo nobody chose a gallery for.</summary>
    private IEnumerable<PhotoViewModel> InProfile(int slot) => _allPhotos.Where(p => GalleryProfiles.Has(GalleryProfiles.MaskOf(p.Model), slot)
        && (slot != GalleryProfiles.Main || p.RemoteStatus == RemoteStatus.Uploaded));

    /// <summary>Saves the galleries, and publishes them when the gallery updates by itself.</summary>
    private async Task ChangeProfilesAsync(Func<GalleryProfiles, GalleryProfiles> change)
    {
        string filter = StatusFilter;
        var before = GalleryProfiles.Load(_repo);
        var after = change(before);
        after.Save(_repo);
        OnPropertyChanged(nameof(StatusFilterOptions));
        if (filter.StartsWith(StatusProfile, StringComparison.Ordinal))
            StatusFilter = before.List.FirstOrDefault(p => StatusProfile + p.Name == filter) is { } was && after.List.FirstOrDefault(p => p.Slot == was.Slot) is { } now && after.List.Count > 1 ? StatusProfile + now.Name : "All";
        UpdateGalleryAfterUpload();
        await RefreshPublishAsync();
        RefreshGalleryProfiles();
    }

    public async Task<GalleryProfile?> AddProfileAsync(string name)
    {
        RefreshGalleryProfiles();
        if (AddProfileProblem is { } problem) { StatusMessage = problem; return null; }
        CheckNewName(name, null);
        GalleryProfile? added = null;
        await ChangeProfilesAsync(p =>
        {
            var made = p.Add(name, DynamicState.Load(_repo)!.ProfileSlots)!.Value;
            added = made.Added;
            return made.Profiles;
        });
        StatusMessage = $"Added \u201c{added!.Name}\u201d. Put photos in it: right-click a photo > Galleries. Only you can see it, here in the app, until you tick Public.";
        return added;
    }

    private void CheckNewName(string name, int? slot)
    {
        string clean = GalleryProfiles.CleanName(name);
        if (GalleryProfileList.Any(p => p.Slot != slot && string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"There is a gallery \u201c{clean}\u201d already.");
    }

    public async Task RenameProfileAsync(int slot, string name)
    {
        CheckNewName(name, slot);
        await ChangeProfilesAsync(p => p.With(p.List.First(x => x.Slot == slot) with { Name = name }));
    }

    public Task MoveProfileAsync(int slot, int by) => ChangeProfilesAsync(p => p.Move(slot, by));
    public Task MakeDefaultProfileAsync(int slot) => ChangeProfilesAsync(p => p with { Default = slot });
    public Task HideProfileAsync(int slot, bool hidden) => ChangeProfilesAsync(p => p.With(p.List.First(x => x.Slot == slot) with { Hidden = hidden }));

    /// <summary>How many photos are in this gallery, and how many of them in no other.</summary>
    public (int Photos, int OnlyHere) ProfileUse(int slot)
    {
        var photos = InProfile(slot).ToList();
        return (photos.Count, photos.Count(p => GalleryProfiles.MaskOf(p.Model) == 1 << slot));
    }

    /// <summary>The photos stay where they are, and in their other galleries.</summary>
    public async Task DeleteProfileAsync(int slot)
    {
        if (slot == GalleryProfiles.Main) return;
        SaveMasks(_allPhotos.Where(p => GalleryProfiles.Has(GalleryProfiles.MaskOf(p.Model), slot)).Select(p => (p, GalleryProfiles.MaskOf(p.Model) & ~(1 << slot))).ToList());
        await ChangeProfilesAsync(p => p.Without(slot));
    }

    /// <summary>Whether all, some (null) or none of the photos are in the gallery.</summary>
    public static bool? AreInProfile(IReadOnlyCollection<PhotoViewModel> photos, int slot)
    {
        int n = photos.Count(p => GalleryProfiles.Has(GalleryProfiles.MaskOf(p.Model), slot));
        return n == 0 ? false : n == photos.Count ? true : null;
    }

    public async Task PutInProfileAsync(IReadOnlyCollection<PhotoViewModel> photos, int slot, bool add)
    {
        // Photos that share a file on VRCDN go together: the world shows the file.
        var remote = photos.Select(p => p.Model.RemoteId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var all = _allPhotos.Where(p => p.Model.RemoteId is { } id && remote.Contains(id)).Concat(photos).Distinct();
        SaveMasks(all.Select(p => (p, add ? GalleryProfiles.MaskOf(p.Model) | 1 << slot : GalleryProfiles.MaskOf(p.Model) & ~(1 << slot))).ToList());
        var profile = GalleryProfileList.First(p => p.Slot == slot);
        int nowhere = photos.Count(p => p.Model.GalleryProfileMask == 0);
        StatusMessage = $"{Count(photos.Count)} {(add ? "put in" : "taken out of")} \u201c{profile.Name}\u201d."
            + (nowhere > 0 ? $" {nowhere} in no gallery now." : "") + (profile.Hidden && add ? " It isn't public: tick Public in Galleries… to show it in the world." : UpdateGalleryByItself ? " The gallery updates in a minute." : " Update the gallery to show it in the world.");
        UpdateGalleryAfterUpload();
        await RefreshPublishAsync();
    }

    private void SaveMasks(IReadOnlyCollection<(PhotoViewModel Photo, int Mask)> masks)
    {
        _repo.SetGalleryProfiles(masks.Select(m => (m.Photo.Model.Id, (int?)m.Mask)));
        foreach (var (photo, mask) in masks) photo.Model.GalleryProfileMask = mask;
    }

    public void ShowProfilePhotos(int slot)
    {
        _applyingFilterState = true;
        try
        {
            ResetFiltersToDefaults();
            StatusFilter = GalleryProfileList.Count > 1 ? StatusProfile + GalleryProfileList.First(p => p.Slot == slot).Name : StatusInGallery;
        }
        finally { _applyingFilterState = false; }
        OnUserFilterChanged();
    }

    /// <summary>Creates the addresses that more than one gallery needs. The photos that are online stay as they are. False when it stopped.</summary>
    public async Task<bool> MakeRoomForProfilesAsync()
    {
        if (DynamicState.Load(_repo) is not { } state) { StatusMessage = "Set up the gallery first."; return false; }
        if (_vrcdnBusy) { StatusMessage = "Wait until the upload or removal is done."; return false; }
        if (BeginGalleryRun() is not { } token) return false;
        RefreshGalleryProfiles();
        bool ok = await RunDynamicGalleryAsync(token, async (service, _, video, _, progress) =>
        {
            var grown = state.Grown();
            grown.Save(_repo);
            await CreateAddressesAsync(service, video, grown, progress);
        });
        RefreshGalleryProfiles();
        return ok;
    }

    /// <summary>How many addresses that creates.</summary>
    public int MissingForProfiles => DynamicState.Load(_repo)?.Grown().MissingSlots ?? 0;

    // ---- For Claude

    private sealed class ProfilesParams { public string Action { get; set; } = "list"; public string? Gallery { get; set; } public string? Name { get; set; } public bool Confirm { get; set; } }
    private sealed class PutParams { public string Gallery { get; set; } = ""; public string[]? Files { get; set; } public string Action { get; set; } = "add"; public bool Confirm { get; set; } }

    private GalleryProfile ProfileNamed(string? name) => GalleryProfileList.FirstOrDefault(p => string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ControlException($"No gallery is called '{name}'. There are: {string.Join(", ", GalleryProfileList.Select(p => p.Name))}.");

    private async Task<object> ProfilesForControlAsync(ProfilesParams p)
    {
        object Now(string? note = null)
        {
            RefreshGalleryProfiles();
            return new
            {
                note, summary = GalleryProfilesSummary, can_add = CanAddProfile, why_not = AddProfileProblem,
                galleries = GalleryProfileRows.Select(r => new { name = r.Name, is_default = r.IsDefault, hidden = r.Hidden, photos = r.Photos }).ToList(),
            };
        }
        try
        {
            switch (p.Action)
            {
                case "list": return Now();
                case "make_room":
                    if (!NeedsRoomForProfiles) return Now("There is room already.");
                    if (!p.Confirm) return Now($"Would create {MissingForProfiles} secret gists on the user's GitHub account and write a new building file. The world has to be built and uploaded once afterwards.");
                    return await MakeRoomForProfilesAsync() ? Now(StatusMessage) : throw new ControlException(StatusMessage);
                case "add": return await AddProfileAsync(p.Name ?? "") is not null ? Now() : throw new ControlException(StatusMessage);
                case "rename": await RenameProfileAsync(ProfileNamed(p.Gallery).Slot, p.Name ?? ""); return Now();
                case "up" or "down": await MoveProfileAsync(ProfileNamed(p.Gallery).Slot, p.Action == "up" ? -1 : 1); return Now();
                case "default": await MakeDefaultProfileAsync(ProfileNamed(p.Gallery).Slot); return Now();
                case "hide" or "show": await HideProfileAsync(ProfileNamed(p.Gallery).Slot, p.Action == "hide"); return Now();
                case "delete":
                    var gone = ProfileNamed(p.Gallery);
                    if (gone.Slot == GalleryProfiles.Main) throw new ControlException("The main gallery can't be deleted, only hidden: it takes the photos nobody chose a gallery for.");
                    var (photos, only) = ProfileUse(gone.Slot);
                    if (!p.Confirm) return Now($"Would delete '{gone.Name}' with {photos} photos, {only} of them in no other gallery. The files stay.");
                    await DeleteProfileAsync(gone.Slot);
                    return Now();
                default: throw new ControlException("action must be list, make_room, add, rename, up, down, default, hide, show or delete.");
            }
        }
        catch (ArgumentException ex) { throw new ControlException(ex.Message); }
    }

    private async Task<object> PutForControlAsync(PutParams p)
    {
        if (p.Action is not ("add" or "remove" or "move")) throw new ControlException("action must be add, remove or move.");
        var profile = ProfileNamed(p.Gallery);
        var wanted = p.Files?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var photos = _allPhotos.Where(x => wanted?.Contains(x.FileName) ?? x.Selected).ToList();
        if (photos.Count == 0) throw new ControlException(wanted is null ? "No photo is selected." : "None of these files is in the app.");
        if (p.Confirm)
        {
            if (p.Action == "move") SaveMasks(photos.Select(x => (x, 1 << profile.Slot)).ToList());
            await PutInProfileAsync(photos, profile.Slot, p.Action != "remove");
        }
        return new
        {
            preview = !p.Confirm, gallery = profile.Name, action = p.Action, photos = photos.Count,
            not_uploaded = photos.Count(x => x.RemoteStatus != RemoteStatus.Uploaded), not_found = wanted?.Except(photos.Select(x => x.FileName), StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }
}
