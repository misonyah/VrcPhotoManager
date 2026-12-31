using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Control;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;

namespace VrcPhotoManager.ViewModels;

/// <summary>The dynamic gallery: one world whose rooms, photos and signs all come from what the app publishes.</summary>
public partial class MainViewModel
{
    public ICommand DynamicGalleryCommand => field ??= new RelayCommand(DynamicGalleryAsync);

    public string DynamicGalleryTooltip => GetActionTooltip("DynamicGallery",
        "Publishes the whole gallery: rooms, photos and signs. The world shows it without a new upload.\n"
        + "Setting it up needs a GitHub token (Settings) and one last upload of the world.");

    private async Task DynamicGalleryAsync()
    {
        if (_vrcdnBusy) { StatusMessage = "Wait until the upload or removal is done."; return; }
        if (BeginGalleryRun() is not { } token) return;
        await RunDynamicGalleryAsync(token, async (service, settings, video, http, progress) =>
        {
            if (DynamicState.Load(_repo) is { Ready: true }) await UpdateDynamicGalleryAsync(service, settings, http, progress);
            else await SetUpDynamicGalleryAsync(service, video, progress);
        });
    }

    /// <summary>The GitHub token, with the one-at-a-time flag taken; null (with a status message) when an update can't run.</summary>
    private string? BeginGalleryRun()
    {
        if (_galleryExportRunning) { StatusMessage = "A gallery update is already running."; return null; }
        string? token = _credentials.LoadGistToken();
        if (string.IsNullOrWhiteSpace(token)) { StatusMessage = "The gallery uses GitHub gists: set a gist-scope token in Settings first."; return null; }
        _galleryExportRunning = true;
        return token;
    }

    /// <summary>Runs with everything the gallery needs, reports what stops it and gives the one-at-a-time flag back.</summary>
    private async Task<bool> RunDynamicGalleryAsync(string token, Func<DynamicGalleryService, GallerySettings, VideoOutput?, HttpClient, IProgress<string>, Task> work)
    {
        NotifyPublishPanel();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var settings = GallerySettings.Load(_repo);
            VideoOutput? video = null;
            if (settings.Videos)
            {
                try { video = VideoSettings.Load(_repo).Output(_credentials.LoadR2Key(), http); }
                catch (ArgumentException ex) { StatusMessage = $"Room videos: {ex.Message} See Settings > Upload & Sharing."; return false; }
            }
            var service = new DynamicGalleryService(_repo, new GistSlotHost(token, http, GistSlotHost.RunGitAsync),
                GalleryPhotos.RenderFromSource(_photoSourceResolver, _thumbnails), video, GallerySmallFolder, TimeSpan.FromSeconds(2));
            await work(service, settings, video, http, new Progress<string>(m => StatusMessage = m));
            return true;
        }
        catch (OperationCanceledException) { StatusMessage = "Gallery stopped. It continues where it left off next time."; return false; }
        catch (Exception ex) { StatusMessage = $"Gallery stopped: {ex.Message} It continues where it left off next time."; return false; }
        finally
        {
            _galleryExportRunning = false;
            await RefreshPublishAsync();
        }
    }

    private async Task SetUpDynamicGalleryAsync(DynamicGalleryService service, VideoOutput? video, IProgress<string> progress)
    {
        var state = DynamicState.Load(_repo) ?? DynamicState.Create(GalleryBuilding.Default,
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)));
        if (MessageBox.Show($"Set up the dynamic gallery, with {state.Building.Rooms} rooms for {state.Building.Rooms * GalleryBuilding.PhotosPerRoom} photos?\n\n"
                + $"This creates {state.MissingSlots} secret gists on your GitHub account, empty for now. Anyone who has the address of a secret gist can open it.\n\n"
                + "Afterwards, build and upload the world once more with the file this saves.",
                "Set up dynamic gallery", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) { StatusMessage = "Setup cancelled."; return; }
        await CreateAddressesAsync(service, video, state, progress);
    }

    /// <summary>Creates what is missing and writes the file the world is built from.</summary>
    private async Task CreateAddressesAsync(DynamicGalleryService service, VideoOutput? video, DynamicState state, IProgress<string> progress)
    {
        state = await Task.Run(() => service.SetUpAsync(state, progress, _shutdownCts.Token));
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), GalleryBuildingFile.FileName);
        File.WriteAllText(path, GalleryBuildingFile.Serialize(state, video?.Host.BaseUrl, _profileLookup?.GetSelf()?.DisplayName));
        StatusMessage = $"The dynamic gallery is set up. For the world build: {path}";
    }

    private async Task UpdateDynamicGalleryAsync(DynamicGalleryService service, GallerySettings settings, HttpClient http, IProgress<string> progress)
    {
        await Task.Run(() => ServedSizeBackfill.RunAsync(_repo, http, progress, TimeSpan.FromMilliseconds(100), _shutdownCts.Token));
        // No question: the next update can put everything back, and the status bar says what changed.
        await PublishDynamicGalleryAsync(service, settings, new HashSet<string>(), progress);
    }

    /// <summary>For Claude's update_gallery: what an update would change, or the update itself. Nothing is asked in the window.</summary>
    private async Task<object> UpdateGalleryForControlAsync(bool confirm)
    {
        if (DynamicState.Load(_repo) is not { Ready: true }) throw new ControlException("The dynamic gallery is not set up yet. The user does that once, with the button in the app.");
        if (!confirm)
        {
            var settings = GallerySettings.Load(_repo);
            var c = GalleryChanges.Find(_repo, _selfUserId)!;
            return new { preview = true, photos = c.Shown.Count - c.ToRemove.Count + c.ToAdd.Count, added = c.ToAdd.Count, removed = c.ToRemove.Count, moved_between_galleries = c.Moved,
                galleries_changed = c.ProfilesChanged, new_photos_need_approval = settings.Review };
        }
        if (_vrcdnBusy) throw new ControlException("An upload or removal is running. Try again when it is done.");
        if (BeginGalleryRun() is not { } token) throw new ControlException(StatusMessage);
        bool ok = await RunDynamicGalleryAsync(token, (service, settings, _, http, progress) => UpdateDynamicGalleryAsync(service, settings, http, progress));
        return ok ? new { updated = true, message = StatusMessage } : throw new ControlException(StatusMessage);
    }

    private async Task PublishDynamicGalleryAsync(DynamicGalleryService service, GallerySettings settings, IReadOnlySet<string> hide, IProgress<string> progress)
    {
        if (_api is not null && AnyWithoutAddress()) await SyncMetadataAsync();
        var options = new DynamicPublishOptions(settings.Ratings, settings.MaxPerRoom, _selfUserId, settings.Videos ? settings.VideoCrf : null, hide, settings.Review, settings.BrightenDark);
        var r = await Task.Run(() => service.PublishAsync(options, progress, _shutdownCts.Token));
        StatusMessage = $"Gallery updated: {r.Photos} photos, {r.Added} new, {r.Removed} removed. It shows in the world within about 5 minutes."
            + (r.Waiting > 0 ? $" {r.Waiting} wait for your approval in the review room." : "")
            + (r.NoRoom > 0 ? $" {r.NoRoom} did not fit in the building." : "")
            + (r.WithoutFile > 0 ? $" {r.WithoutFile} have no small version: their originals were not found." : "")
            + (r.VideosFailed > 0 ? $" {r.VideosFailed} room videos failed; update again to retry." : "");
        RecordActionSuccess("DynamicGallery", nameof(DynamicGalleryTooltip));
    }

    /// <summary>gallery_people.json for the user's own world build: who is tagged in the photos the gallery shows now.</summary>
    public async Task SavePeopleFileAsync(string path)
    {
        StatusMessage = "Hashing the names of tagged people…";
        try
        {
            var doc = await Task.Run(() =>
            {
                List<string> shown = DynamicState.Load(_repo) is { Layouts.Count: > 0 } state ? [.. state.ShownNow()]
                    : [.. GalleryPhotos.Candidates(_repo, GallerySettings.Load(_repo).Ratings, _selfUserId).Select(c => c.Photo.RemoteId)];
                var made = GalleryPeople.Build(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                    GalleryPeople.GetOrCreateSalt(_repo), GalleryPeopleSettings.Load(_repo).Iterations,
                    new GalleryPeopleSource(_repo, _faces, () => _profileLookup?.GetAllNamesSeen() ?? []).Load(), shown);
                GalleryPeople.Write(path, made);
                return made;
            });
            StatusMessage = $"Saved {doc.People} people in {doc.Photos.Count} photos. Keep that file private.";
        }
        catch (Exception ex) { StatusMessage = $"The people file was not saved: {ex.Message}"; }
    }

    // ---- What the user decides inside the world

    private static readonly TimeSpan QuietBeforePublish = TimeSpan.FromMinutes(1), RetryAfter = TimeSpan.FromMinutes(10);
    private System.Windows.Threading.DispatcherTimer? _worldDecisions;
    private bool _readingWorldDecisions;
    private DateTime? _publishDecisionsAt;
    private bool _publishUploads;

    /// <summary>The next quiet minute publishes, when the user chose that in Settings.</summary>
    private void UpdateGalleryAfterUpload()
    {
        if (!GallerySettings.Load(_repo).UpdateAfterUploads) return;
        _publishUploads = true;
        _publishDecisionsAt = DateTime.UtcNow + QuietBeforePublish;
        NotifyPublishPanel();
    }

    /// <summary>Looks at VRChat's log every 10 seconds. Costs nothing until the dynamic gallery and its world id are set up.</summary>
    public void WatchWorldDecisions()
    {
        _worldDecisions = new() { Interval = TimeSpan.FromSeconds(10) };
        int tick = 0;
        _worldDecisions.Tick += async (_, _) =>
        {
            if (++tick % 3 == 0 && !_shutdownCts.IsCancellationRequested) await RefreshPublishAsync();
            if (_readingWorldDecisions || _shutdownCts.IsCancellationRequested) return;
            _readingWorldDecisions = true;
            try { await TakeOverWorldDecisionsAsync(); }
            catch (Exception ex) { StatusMessage = $"What you decided in VRChat could not be read: {ex.Message}"; }
            finally { _readingWorldDecisions = false; }
        };
        _worldDecisions.Start();
    }

    private async Task TakeOverWorldDecisionsAsync()
    {
        string? world = _repo.GetStringSetting(SettingsKeys.GalleryWorldId);
        if (string.IsNullOrEmpty(world) || DynamicState.Load(_repo) is not { Ready: true } state) return;
        var (decided, changed) = await Task.Run(() =>
        {
            string? saved = _repo.GetStringSetting(SettingsKeys.GalleryLogPositions);
            var positions = GalleryLogReader.LoadPositions(saved);
            var decisions = new GalleryLogReader(GalleryLogReader.DefaultFolder, state.BuildingId, world).Read(positions);
            var profiles = GalleryProfiles.Load(_repo);
            int? start = decisions.Where(d => d.Decision == GalleryDecision.Default).Select(d => (int?)Convert.ToInt64(d.Id, 16)).LastOrDefault(s => profiles.Visible.Any(p => p.Slot == s));
            bool newStart = start is not null && start != profiles.Default;
            if (newStart) (profiles with { Default = start!.Value }).Save(_repo);
            var ids = decisions.Count == 0 ? [] : decisions.Select(d => d.Decision).Distinct().ToDictionary(k => k,
                k => state.Decidable(k).ToLookup(DynamicLayout.ShortId, StringComparer.Ordinal));
            var rows = decisions.Count == 0 ? null : _repo.GetAll().Where(p => p.RemoteId is not null).ToLookup(p => p.RemoteId!, p => p.Id, StringComparer.Ordinal);
            var done = new List<(WorldDecision Decision, long[] Rows)>();
            foreach (var d in decisions)
            {
                long[] photo = [.. ids[d.Decision][d.Id].SelectMany(r => rows![r])];
                if (photo.Length == 0) continue;
                _repo.SetGalleryDecision(photo, d.Decision, d.Utc);
                done.Add((d, photo));
            }
            // Only after the decisions are stored, so none is lost.
            string now = System.Text.Json.JsonSerializer.Serialize(positions);
            if (now != saved) _repo.SetStringSetting(SettingsKeys.GalleryLogPositions, now);
            return (done, done.Count > 0 || newStart);
        });

        if (changed)
        {
            var byId = PhotosById();
            foreach (var (d, rows) in decided)
                foreach (long id in rows)
                    byId.GetValueOrDefault(id)?.ShowGalleryDecision(d.Decision, d.Utc);
            _publishDecisionsAt = DateTime.UtcNow + QuietBeforePublish;
            StatusMessage = (decided.Count > 0 ? $"{decided.Count} decisions from VRChat noted." : "The gallery that new instances start with was changed in VRChat.") + " The gallery updates in a minute.";
        }
        if (_publishDecisionsAt is not { } at || DateTime.UtcNow < at || _galleryExportRunning || _vrcdnBusy) return;
        if (BeginGalleryRun() is not { } token) { _publishDecisionsAt = DateTime.UtcNow + RetryAfter; return; }
        _publishDecisionsAt = null;
        bool ok = await RunDynamicGalleryAsync(token, async (service, settings, _, _, progress) =>
        {
            // Nobody asked to publish other new photos, unless uploads go there by themselves: without the review room they wait for "Update gallery".
            var shown = DynamicState.Load(_repo)!.ShownNow();
            var hide = settings.Review || _publishUploads ? [] : _repo.GetGalleryCandidates().Where(p => p.GalleryApprovedAt is null && !shown.Contains(p.RemoteId!)).Select(p => p.RemoteId!).ToHashSet();
            await PublishDynamicGalleryAsync(service, settings, hide, progress);
        });
        if (!ok) _publishDecisionsAt = DateTime.UtcNow + RetryAfter;
        else if (_publishDecisionsAt is null) _publishUploads = false;
    }
}
