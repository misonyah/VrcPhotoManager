using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;

namespace VrcPhotoManager.ViewModels;

public class PhotoViewModel : INotifyPropertyChanged
{
    public Photo Model { get; }
    private readonly PhotoRepository _repo;
    private readonly LibraryRepository _libraries;

    private BitmapImage? _thumbnail;
    private bool _thumbnailLoadAttempted;
    private bool _thumbnailLoadInProgress;

    private string? _discordGuildIconUrl;
    private bool _discordGuildIconUrlResolved;
    private bool _discordGuildIconLoadInProgress;

    /// <summary>Right-click "Rating" submenu - CommandParameter is the rating string, or
    /// null to clear it back to unclassified.</summary>
    public ICommand SetRatingCommand { get; }

    /// <summary>Right-click "Sharing" submenu - CommandParameter is SharePolicy.Ok, SharePolicy.Never,
    /// or null for no decision.</summary>
    public ICommand SetShareDecisionCommand { get; }
    public ICommand PutBackInGalleryCommand { get; }

    public PhotoViewModel(Photo model, PhotoRepository repo, LibraryRepository libraries)
    {
        Model = model;
        _repo = repo;
        _libraries = libraries;
        SetRatingCommand = new RelayCommand<string>(SetRating);
        SetShareDecisionCommand = new RelayCommand<string>(SetShareDecision);
        PutBackInGalleryCommand = new RelayCommand<object>(_ => PutBackInGallery());
    }

    public string? FileName => Model.FileName;
    public string? Rating => Model.Rating;
    public string? ShareDecision => Model.ShareDecision;
    /// <summary>Why this photo may not go to VRCDN or the gallery, or null when it may.</summary>
    public string? BlockReason => SharePolicy.BlockReason(Model);
    public bool IsNeverShare => Model.ShareDecision == SharePolicy.Never;
    public bool IsOkToShare => Model.ShareDecision == SharePolicy.Ok;

    public void SetRating(string? rating)
    {
        Model.Rating = rating;
        Model.RatingByUser = rating is not null;
        _repo.SetRating(Model.Id, rating);
        NotifyRatingChanged();
    }

    public void SetShareDecision(string? decision)
    {
        Model.ShareDecision = decision;
        _repo.SetShareDecision(Model.Id, decision);
        OnPropertyChanged(nameof(ShareDecision));
        OnPropertyChanged(nameof(BlockReason));
        OnPropertyChanged(nameof(IsNeverShare));
        OnPropertyChanged(nameof(IsOkToShare));
    }

    /// <summary>"Removed from the gallery, 28 Dec 2026 21:04", "Rejected in VRChat, ..." or null.</summary>
    public string? OutOfGalleryText => Model.RemovedInVrChatAt is { } removed ? $"Removed from the gallery, {Local(removed)}"
        : Model.RejectedInVrChatAt is { } rejected ? $"Rejected in VRChat, {Local(rejected)}" : null;

    private static string Local(DateTime utc) => $"{DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime():d MMM yyyy HH:mm}";

    /// <summary>Counts as approved, so the photo doesn't go through the review room again.</summary>
    private void PutBackInGallery()
    {
        var now = DateTime.UtcNow;
        _repo.SetGalleryDecision([Model.Id], Services.Gallery.GalleryDecision.Approve, now);
        ShowGalleryDecision(Services.Gallery.GalleryDecision.Approve, now);
    }

    /// <summary>Shows a decision that is in the database already.</summary>
    public void ShowGalleryDecision(Services.Gallery.GalleryDecision decision, DateTime utc)
    {
        Model.RemovedInVrChatAt = decision == Services.Gallery.GalleryDecision.Remove ? utc : null;
        Model.RejectedInVrChatAt = decision == Services.Gallery.GalleryDecision.Reject ? utc : null;
        Model.GalleryApprovedAt = decision == Services.Gallery.GalleryDecision.Approve ? utc : null;
        OnPropertyChanged(nameof(OutOfGalleryText));
        OnPropertyChanged(nameof(CanTakeOutOfGallery));
    }

    public string? AvatarType => Model.AvatarType;

    private IReadOnlyList<Services.WornAvatar> _wornAvatars = [];
    /// <summary>What the tagged people wore according to VRCX (see MainViewModel.WornAvatars.cs).</summary>
    public IReadOnlyList<Services.WornAvatar> WornAvatars
    {
        get => _wornAvatars;
        set
        {
            if (_wornAvatars.SequenceEqual(value)) return;
            _wornAvatars = value;
            NotifyAvatarTypeChanged();
        }
    }

    /// <summary>VRCX's record beats the classifier's guess when there is one.</summary>
    public string? AvatarLabel => _wornAvatars.Count > 0
        ? string.Join(", ", _wornAvatars.Select(w => w.Name).Distinct())
        : AvatarType;

    public string? AvatarTooltip => _wornAvatars.Count > 0
        ? string.Join("\n", _wornAvatars.Select(w => $"{w.Person}: {w.Name}")) + "\n(from VRCX's avatar history)"
        : AvatarType;
    public RemoteStatus RemoteStatus => Model.RemoteStatus;
    public string? RemoteUrl => Model.RemoteUrl;
    public string? UploadCropMode => Model.UploadCropMode;
    public double CropOffsetX => Model.CropOffsetX;
    public double CropOffsetY => Model.CropOffsetY;
    public string? CropRatioOverride => Model.CropRatioOverride;
    public string? PendingRemovalRemoteId => Model.PendingRemovalRemoteId;
    public string? UploadedFormat => Model.UploadedFormat;

    /// <summary>Drives the cloud badge's color (gray instead of the usual cyan). Deliberately
    /// NOT derived from RemoteUrl's extension - confirmed live that VRCDN's ListObjects API
    /// reports ".png" for every object regardless of what was actually uploaded (every one of
    /// this app's own uploads is genuinely JPEG, yet 100% of RemoteUrls end in .png), so the URL
    /// is not a reliable signal of the real format. UploadedFormat instead records what THIS APP
    /// actually encoded and sent, at upload time (see MainViewModel.UploadSelectedAsync).</summary>
    public bool IsUploadedAsPng => UploadedFormat == "png";

    /// <summary>True when this Uploaded photo's live crop (ratio + offset) has diverged from
    /// what's actually on VRCDN - i.e. the user has cycled/nudged the crop since the upload,
    /// so this photo needs a real re-upload to make those baked-in pixels match. Distinguishes
    /// "just browsing/previewing a candidate crop" (CropRatioOverride/CropOffsetX/Y moved but
    /// still equal the Uploaded* baseline - a no-op) from "a real pending edit" - the trigger
    /// for both the cyan selection-border hint and for Upload Selected re-uploading it. Always
    /// false once RemoteStatus leaves Uploaded (NotUploaded/Failed photos are just "not
    /// uploaded", not "pending edit").</summary>
    public bool HasPendingCropEdit =>
        Model.RemoteStatus == RemoteStatus.Uploaded &&
        (Model.CropRatioOverride != Model.UploadCropMode ||
         Model.CropOffsetX != Model.UploadedOffsetX ||
         Model.CropOffsetY != Model.UploadedOffsetY);

    /// <summary>Used to block [ / ]/arrow-key crop adjustment on a Print-format photo before its
    /// white border has been cropped off (CropPrintService.HasWhiteBorder does a real pixel
    /// check for that specific case; LooksLikePrintFormat is a cheap resolution-only proxy,
    /// deliberately not doing an image decode on every keypress just to gate an interaction). A
    /// genuine non-Print photo that happens to share this exact resolution is a rare, low-cost
    /// false positive - it just can't be per-photo cropped via the keyboard, same as it
    /// couldn't be miscropped by Crop Print Borders either.</summary>
    public bool IsPrintFormat => CropPrintService.LooksLikePrintFormat(Model.Width, Model.Height);

    /// <summary>Per-keypress nudge amount - a -1..1 fraction of the crop's available slack per
    /// axis, so 50 presses moves the crop from centered to a pinned edge. 0.1 (10 presses full
    /// range) was too coarse for real use - a single tap moved the crop by a visually large
    /// jump, per a real report.</summary>
    private const double CropNudgeStep = 0.02;

    /// <summary>Raised when [ / ] is pressed on a Print-format photo and refused (see
    /// IsPrintFormat/CycleCropRatioOverride) - MainWindow surfaces this as a status message so
    /// the keypress doesn't just silently do nothing.</summary>
    public event EventHandler? PrintCropBlocked;

    /// <summary>Called by MainViewModel.UploadSelectedAsync right before re-uploading a
    /// Selected+Uploaded photo whose crop has diverged from what's live (HasPendingCropEdit).
    /// Reverting to NotUploaded (mirroring RemoveFromVrcdnAsync's own ClearRemoteStatus call,
    /// though this doesn't touch VRCDN itself - only local tracking) makes the existing upload
    /// flow treat it like any other not-yet-uploaded photo. The old RemoteId is kept (not just
    /// discarded) as PendingRemovalRemoteId so the upload that follows can actually delete the
    /// old VRCDN object afterward (see MainViewModel.UploadSelectedAsync) - otherwise
    /// re-uploading would just leave the old copy behind as an orphaned, quota-consuming
    /// duplicate rather than replacing it. Unlike the old RevertForRecrop, this is no longer
    /// called on every keypress - just browsing/cycling a candidate crop on an Uploaded photo no
    /// longer un-uploads it (see NudgeCropOffset/CycleCropRatioOverride's doc comments and
    /// HasPendingCropEdit) - only an actual re-upload commits to it.</summary>
    public void PrepareForReupload()
    {
        string? oldRemoteId = Model.RemoteId;
        Model.RemoteStatus = RemoteStatus.NotUploaded;
        Model.RemoteUrl = null;
        Model.RemoteId = null;
        Model.UploadedAt = null;
        Model.UploadCropMode = null;
        if (oldRemoteId is not null) Model.PendingRemovalRemoteId = oldRemoteId;
        _repo.MarkPendingReupload(Model.Id, oldRemoteId);
        RefreshStatus();
    }

    /// <summary>Adjusts where the upload crop sits within the source image (see
    /// Photo.CropOffsetX's doc comment) - called from MainWindow's PreviewKeyDown while this
    /// photo is the one currently hovered. No longer reverts an already-Uploaded photo back to
    /// NotUploaded on every nudge - it just moves the tentative candidate crop; HasPendingCropEdit
    /// detects the divergence from what's live, and the Selected setter snaps it back on
    /// deselect if the user backs out (see PhotoViewModel.Selected's doc comment).</summary>
    public void NudgeCropOffset(int dx, int dy)
    {
        double newX = Math.Clamp(Model.CropOffsetX + dx * CropNudgeStep, -1, 1);
        double newY = Math.Clamp(Model.CropOffsetY + dy * CropNudgeStep, -1, 1);
        if (newX == Model.CropOffsetX && newY == Model.CropOffsetY) return;

        Model.CropOffsetX = newX;
        Model.CropOffsetY = newY;
        _repo.SetCropOffset(Model.Id, newX, newY);
        OnPropertyChanged(nameof(CropOffsetX));
        OnPropertyChanged(nameof(CropOffsetY));
        OnPropertyChanged(nameof(HasPendingCropEdit));
    }

    /// <summary>Cycles this photo's per-photo crop-ratio override forward (direction=+1) or
    /// backward (direction=-1) through the same fixed presets as the global upload-crop
    /// dropdown, skipping "Custom..." (a keyboard cycle can't usefully drive its free-text
    /// ratio). Called from MainWindow's PreviewKeyDown ([ / ] keys) while this photo is the one
    /// currently hovered - see Photo.CropRatioOverride's doc comment. Cycling wraps through a
    /// null "use the dropdown" state between the last and first preset, rather than skipping
    /// straight from last to first, so there's always an easy way back to "just use the
    /// dropdown" without having to know which preset that currently is. No longer reverts an
    /// already-Uploaded photo back to NotUploaded on every cycle - see NudgeCropOffset's doc
    /// comment and HasPendingCropEdit. Also selects the photo - picking a crop via [ / ] is a
    /// clear signal you want it included in the next Upload Selected batch, not just
    /// previewed.</summary>
    public void CycleCropRatioOverride(int direction, IReadOnlyList<MainViewModel.UploadCropPreset> presets)
    {
        if (IsPrintFormat)
        {
            PrintCropBlocked?.Invoke(this, EventArgs.Empty);
            return;
        }

        Selected = true;

        var cyclable = presets.Where(p => !p.IsCustom).ToList();
        if (cyclable.Count == 0) return;

        // States: 0 = null ("use the dropdown"), 1..cyclable.Count = cyclable[state - 1].
        int totalStates = cyclable.Count + 1;
        // FindIndex returns -1 for a stale/unrecognized label (e.g. a preset removed since it
        // was set), which +1 conveniently also lands on 0 - the same "treat as null" state.
        int currentState = Model.CropRatioOverride is null
            ? 0
            : cyclable.FindIndex(p => p.Name == Model.CropRatioOverride) + 1;
        int nextState = ((currentState + direction) % totalStates + totalStates) % totalStates;

        string? newOverride = nextState == 0 ? null : cyclable[nextState - 1].Name;
        if (newOverride == Model.CropRatioOverride) return;

        Model.CropRatioOverride = newOverride;
        _repo.SetCropRatioOverride(Model.Id, newOverride);
        OnPropertyChanged(nameof(CropRatioOverride));
        OnPropertyChanged(nameof(HasPendingCropEdit));
    }

    /// <summary>UploadCropMode trimmed to just the ratio (e.g. "4:3" out of "4:3 (Landscape)") -
    /// the full label is still available via the badge's ToolTip.</summary>
    public string? UploadCropModeShort => Model.UploadCropMode is string mode ? CropRatioLabels.ShortLabel(mode) : null;
    public string? AuthorDisplayName => Model.AuthorDisplayName;
    public string? WorldName => Model.WorldName;

    /// <summary>Built on demand from the real PhotoPlayer/GamelogInferredPlayer rows -
    /// PhotoRepository's actual relational source of truth for a photo's players (see
    /// SetVrcxMetadata/InsertGamelogInferredPlayers), rather than a flattened string column.
    /// Queried live rather than cached since this only runs once per hover-preview pop-up, not
    /// per photo in the grid.</summary>
    public string PlayersTooltip
    {
        get
        {
            if (!Model.MetadataScanned) return "Not scanned yet";

            var players = _repo.GetPlayersForPhoto(Model.Id);
            IEnumerable<string> names = players.Count > 0
                ? players.Select(p => p.DisplayName)
                : _repo.GetGamelogInferredPlayersForPhoto(Model.Id).Select(p => p.DisplayName);

            string joined = string.Join(", ", names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            return joined.Length == 0 ? "No VRCX metadata" : $"{Model.WorldName}\nPlayers: {joined}";
        }
    }

    /// <summary>Whether VRCX embedded any real metadata for this photo - drives the small
    /// people-icon badge on the thumbnail. Not the same signal as DetectedFaceCount (that's
    /// computer-vision face detection; this is VRCX's own author/player tagging).</summary>
    public bool HasVrcxMetadata => Model.AuthorDisplayName is not null;

    /// <summary>Raised when Selected changes, so MainViewModel can re-evaluate the
    /// Upload/Remove-from-VRCDN commands' enabled state without polling every photo.</summary>
    public event EventHandler? SelectionChanged;

    public bool Selected
    {
        get => Model.Selected;
        set
        {
            if (Model.Selected == value) return;
            Model.Selected = value;
            // Deselecting a tentative candidate crop (browsed via [ / ]/nudging while Uploaded,
            // never actually re-uploaded) snaps it back to what's really live instead of leaving
            // an orphaned pending edit around - see the user's own framing: "reset the crop back
            // to the uploaded one when image is deselected". An actual Upload Selected run always
            // clears Selected itself on success (see MainViewModel.UploadSelectedAsync), so this
            // only ever fires for a deselect the user did on purpose.
            if (!value && HasPendingCropEdit)
            {
                Model.CropRatioOverride = Model.UploadCropMode;
                Model.CropOffsetX = Model.UploadedOffsetX;
                Model.CropOffsetY = Model.UploadedOffsetY;
                _repo.SetCropRatioOverride(Model.Id, Model.CropRatioOverride);
                _repo.SetCropOffset(Model.Id, Model.CropOffsetX, Model.CropOffsetY);
                OnPropertyChanged(nameof(CropRatioOverride));
                OnPropertyChanged(nameof(CropOffsetX));
                OnPropertyChanged(nameof(CropOffsetY));
                OnPropertyChanged(nameof(HasPendingCropEdit));
            }
            OnPropertyChanged();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>VRCX-recorded world-instance player count (not detected-face count) - drives
    /// the "People in world" filter.</summary>
    private int _worldPlayerCount;
    public int WorldPlayerCount
    {
        get => _worldPlayerCount;
        set
        {
            if (_worldPlayerCount == value) return;
            _worldPlayerCount = value;
            OnPropertyChanged();
        }
    }

    private static readonly SolidColorBrush AllTaggedBadgeBrush = CreateFrozenBrush(0xCC, 0x1B, 0x5E, 0x20);
    private static readonly SolidColorBrush DefaultBadgeBrush = CreateFrozenBrush(0xCC, 0x00, 0x00, 0x00);

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private int _detectedFaceCount;
    public int DetectedFaceCount
    {
        get => _detectedFaceCount;
        set
        {
            if (_detectedFaceCount == value) return;
            _detectedFaceCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FaceCountDisplay));
            OnPropertyChanged(nameof(FaceCountBadgeBrush));
        }
    }

    private int _taggedFaceCount;
    public int TaggedFaceCount
    {
        get => _taggedFaceCount;
        set
        {
            if (_taggedFaceCount == value) return;
            _taggedFaceCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FaceCountDisplay));
            OnPropertyChanged(nameof(FaceCountBadgeBrush));
        }
    }

    /// <summary>"3" while nobody's tagged yet, "1/3" while partially tagged, and back to just
    /// "3" (rendered in FaceCountBadgeBrush's dark green) once every detected face has a
    /// confirmed real-person label.</summary>
    public string FaceCountDisplay => TaggedFaceCount > 0 && TaggedFaceCount < DetectedFaceCount
        ? $"{TaggedFaceCount}/{DetectedFaceCount}"
        : DetectedFaceCount.ToString();

    public Brush FaceCountBadgeBrush =>
        DetectedFaceCount > 0 && TaggedFaceCount == DetectedFaceCount ? AllTaggedBadgeBrush : DefaultBadgeBrush;

    /// <summary>
    /// Lazily fetched on first access (i.e. when the item is actually realized by the
    /// virtualizing row panel), so off-screen rows never hold a decoded bitmap or query the
    /// thumbnail blob at all. The fetch itself (SQLite read + bitmap decode) runs on a
    /// background thread and only touches the UI thread for the final property assignment -
    /// a synchronous read here would otherwise block scrolling for real, visible time
    /// whenever it collided with a concurrent writer (e.g. an in-progress Discord sync
    /// inserting new rows) and had to wait out SQLite's busy-timeout, confirmed as a real
    /// reported symptom, not a hypothetical.
    /// </summary>
    public BitmapImage? Thumbnail
    {
        get
        {
            if (!_thumbnailLoadAttempted && !_thumbnailLoadInProgress && Model.HasThumbnail)
            {
                _thumbnailLoadInProgress = true;
                _ = LoadThumbnailAsync();
            }
            return _thumbnail;
        }
    }

    private async Task LoadThumbnailAsync()
    {
        // BitmapImage can be constructed and decoded off the UI thread as long as it's
        // Frozen before any thread touches it again - Freeze() makes it thread-independent,
        // which is what lets the DB read AND the decode both happen in the background here.
        var bmp = await Task.Run(() =>
        {
            byte[]? bytes = _repo.GetThumbnail(Model.Id);
            if (bytes is null) return null;
            var b = new BitmapImage();
            b.BeginInit();
            b.CacheOption = BitmapCacheOption.OnLoad;
            b.StreamSource = new MemoryStream(bytes);
            b.EndInit();
            b.Freeze();
            return b;
        });

        // Resumes on the UI thread (this method was called from the Thumbnail getter, which
        // only ever runs there) - safe to touch _thumbnail/raise PropertyChanged directly.
        _thumbnailLoadAttempted = true;
        _thumbnailLoadInProgress = false;
        if (bmp is not null)
        {
            _thumbnail = bmp;
            OnPropertyChanged(nameof(Thumbnail));
        }
    }

    /// <summary>Small per-thumbnail badge showing which Discord server a photo came from - null
    /// for a local-folder photo (fast-pathed below, no lookup at all) or a Discord library whose
    /// guild has no custom icon set. Same off-UI-thread lazy pattern as Thumbnail: the owning
    /// Library's icon URL is resolved once (a small, rarely-changing table, but still done in
    /// the background on principle after the Thumbnail scroll-hang fix), then the actual bitmap
    /// is shared process-wide via DiscordGuildIconCache since every photo in a library has the
    /// same one icon.</summary>
    public BitmapImage? DiscordGuildIcon
    {
        get
        {
            if (Model.RemoteSourceId is null) return null; // local-folder photo, never has one
            if (_discordGuildIconUrlResolved && _discordGuildIconUrl is not null)
            {
                var cached = DiscordGuildIconCache.TryGet(_discordGuildIconUrl);
                if (cached is not null) return cached;
            }
            else if (_discordGuildIconUrlResolved)
            {
                return null; // resolved, this library's guild genuinely has no icon
            }

            if (!_discordGuildIconLoadInProgress)
            {
                _discordGuildIconLoadInProgress = true;
                _ = LoadDiscordGuildIconAsync();
            }
            return null;
        }
    }

    private async Task LoadDiscordGuildIconAsync()
    {
        if (!_discordGuildIconUrlResolved)
        {
            _discordGuildIconUrl = await Task.Run(() => _libraries.GetById(Model.LibraryId)?.DiscordGuildIconUrl);
            _discordGuildIconUrlResolved = true;
        }
        if (_discordGuildIconUrl is not null)
        {
            await DiscordGuildIconCache.LoadAsync(_discordGuildIconUrl);
        }
        _discordGuildIconLoadInProgress = false;
        OnPropertyChanged(nameof(DiscordGuildIcon));
    }

    private bool _isInGallery;

    /// <summary>In the last published gallery - shown as a small gallery mark beside the cloud badge.</summary>
    public bool IsInGallery
    {
        get => _isInGallery;
        set
        {
            if (_isInGallery == value) return;
            _isInGallery = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanTakeOutOfGallery));
        }
    }

    public bool CanTakeOutOfGallery => IsInGallery && OutOfGalleryText is null;

    private string? _galleryNote;

    /// <summary>For the cloud badge: that the photo is online, and whether the gallery has it or why not.</summary>
    public string CloudTip => "On VRCDN. Click to copy the address." + (_galleryNote is null ? "" : "\n" + _galleryNote);

    /// <summary>Takes over whether the gallery shows this photo. changes: null without a gallery.</summary>
    public void ShowGalleryPlace(Services.Gallery.Dynamic.GalleryChanges? changes)
    {
        string? id = Model.RemoteId, note = null;
        IsInGallery = id is not null && changes is not null && changes.Shown.Contains(id);
        if (id is not null && changes is not null)
            note = OutOfGalleryText is { } decided ? decided
                : changes.ToRemove.Contains(id) ? "In the gallery until its next update" + (changes.LeftOut.TryGetValue(id, out string? why) ? $": {why}." : ".")
                : IsInGallery ? "In the gallery."
                : changes.Waiting.Contains(id) ? "Waits for your approval in the gallery's review room."
                : changes.ToAdd.Contains(id) ? "In the gallery after its next update."
                : changes.LeftOut.TryGetValue(id, out string? reason) ? $"Not in the gallery: {reason}."
                : BlockReason is { } blocked ? $"Not in the gallery: {blocked}" : null;
        if (note == _galleryNote) return;
        _galleryNote = note;
        OnPropertyChanged(nameof(CloudTip));
    }

    public void RefreshStatus()
    {
        OnPropertyChanged(nameof(RemoteStatus));
        OnPropertyChanged(nameof(RemoteUrl));
        OnPropertyChanged(nameof(UploadedFormat));
        OnPropertyChanged(nameof(IsUploadedAsPng));
        OnPropertyChanged(nameof(UploadCropMode));
        OnPropertyChanged(nameof(UploadCropModeShort));
        OnPropertyChanged(nameof(CropOffsetX));
        OnPropertyChanged(nameof(CropOffsetY));
        OnPropertyChanged(nameof(CropRatioOverride));
        OnPropertyChanged(nameof(PendingRemovalRemoteId));
        OnPropertyChanged(nameof(HasPendingCropEdit));
    }

    public void NotifyRatingChanged()
    {
        OnPropertyChanged(nameof(Rating));
        OnPropertyChanged(nameof(BlockReason));
    }

    public void NotifyAvatarTypeChanged()
    {
        OnPropertyChanged(nameof(AvatarType));
        OnPropertyChanged(nameof(AvatarLabel));
        OnPropertyChanged(nameof(AvatarTooltip));
    }

    public void NotifyMetadataChanged()
    {
        OnPropertyChanged(nameof(HasVrcxMetadata));
        OnPropertyChanged(nameof(PlayersTooltip));
        OnPropertyChanged(nameof(AuthorDisplayName));
        OnPropertyChanged(nameof(WorldName));
    }

    public void NotifyThumbnailReady()
    {
        _thumbnail = null;
        _thumbnailLoadAttempted = false;
        OnPropertyChanged(nameof(Thumbnail));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
