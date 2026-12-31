using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Views;

namespace VrcPhotoManager.ViewModels;

public partial class MainViewModel : INotifyPropertyChanged
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    /// <summary>Public (not just used internally by RebuildRows' column-count math) so
    /// MainWindow.xaml.cs's cursor-anchored thumbnail-resize handler can compute the same row
    /// height this class uses, without a second hardcoded copy of the margin value.</summary>
    public const double RowMargin = 8;

    private readonly PhotoRepository _repo;
    private readonly ThumbnailService _thumbnails;
    private readonly CredentialStore _credentials;
    private readonly FaceRepository _faces;
    private readonly AvatarRegionRepository _avatarRegions;
    private readonly AvatarCatalogRepository _avatarCatalog;
    private readonly LibraryRepository _libraries;
    private readonly PhotoSourceResolver _photoSourceResolver;
    private readonly DiscordPhotoCacheService _discordCache;
    private FaceDetectionService? _faceDetector;
    private VrcxProfileLookupService? _profileLookup;
    private string? _selfUserId;
    private CcipEmbeddingService? _ccipEmbedder;
    private WdTaggerService? _tagger;
    private readonly BestPhotosRepository _bestPhotos;
    private AvatarTypeService? _avatarClassifier;
    private AvatarBodyDetectionService? _avatarBodyDetector;
    private VrcdnApiClient? _api;

    /// <summary>Periodically pings VRCDN while logged in so an idle PHP session doesn't expire
    /// out from under the app - see StartSessionKeepAlive. Disposed on shutdown (RequestShutdown).</summary>
    private System.Threading.Timer? _sessionKeepAliveTimer;
    private static readonly TimeSpan SessionKeepAliveInterval = TimeSpan.FromMinutes(10);

    /// <summary>Cancelled when the window closes, so a long-running background scan stops
    /// starting new file work instead of racing the process teardown.</summary>
    private readonly CancellationTokenSource _shutdownCts = new();

    private readonly List<PhotoViewModel> _allPhotos = [];
    public ObservableCollection<PhotoRow> Rows { get; } = [];

    private double _thumbnailSize = 160;
    public double ThumbnailSize
    {
        get => _thumbnailSize;
        set
        {
            if (Math.Abs(_thumbnailSize - value) < 0.5) return;
            _thumbnailSize = value;
            OnPropertyChanged();
            RebuildRows();
        }
    }

    private double _gridWidth = 1000;
    public double GridWidth
    {
        get => _gridWidth;
        set
        {
            if (Math.Abs(_gridWidth - value) < 1) return;
            _gridWidth = value;
            RebuildRows();
        }
    }

    private string _ratingFilter = "All";
    public string RatingFilter
    {
        get => _ratingFilter;
        set { _ratingFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }
    public string[] RatingFilterOptions { get; } = ["All", "general", "sensitive", "questionable", "explicit", "(none)"];

    private string _avatarTypeFilter = "Any";
    public string AvatarTypeFilter
    {
        get => _avatarTypeFilter;
        // Coerce null back to "Any" - WPF's Selector can clear SelectedItem when the ComboBox's
        // ItemsSource is swapped for a new list instance (see RefreshAvatarTypeFilterOptions),
        // and that null propagates back through the TwoWay SelectedItem binding into this setter.
        // Without coercion, RebuildRows()'s switch falls into its "_ =>" arm and filters to
        // p.AvatarType == null instead of showing everything.
        set { _avatarTypeFilter = value ?? "Any"; OnPropertyChanged(); OnUserFilterChanged(); }
    }

    /// <summary>Value is what RebuildRows actually matches against p.AvatarType (and what
    /// AvatarTypeFilter itself holds) - kept separate from DisplayText so the dropdown can show
    /// a "(N)" classified-photo count without that count text becoming part of the match
    /// value (which would silently break the filter, since stored AvatarType text never
    /// includes a count suffix).</summary>
    public record AvatarTypeOption(string Value, string DisplayText);

    private List<AvatarTypeOption> _avatarTypeFilterOptions =
        [new("Any", "Any"), new("Unclassified", "Unclassified"), new("No confident match", "No confident match")];
    public List<AvatarTypeOption> AvatarTypeFilterOptions
    {
        get => _avatarTypeFilterOptions;
        private set { _avatarTypeFilterOptions = value; OnPropertyChanged(); }
    }

    /// <summary>Rebuilds the avatar-type filter dropdown from the current library state -
    /// called once at startup and again after Classify Avatars runs, so newly-classified
    /// avatar types (and updated counts) show up without needing a full app restart (same
    /// pattern as RefreshPlayerFilterOptions).</summary>
    public void RefreshAvatarTypeFilterOptions()
    {
        var counts = _repo.GetAvatarTypeCounts();
        var options = new List<AvatarTypeOption>
        {
            new("Any", "Any"),
            new("Unclassified", "Unclassified"),
            new("No confident match", "No confident match"),
        };
        options.AddRange(_repo.GetDistinctAvatarTypes()
            .Select(t => new AvatarTypeOption(t, $"{t} ({counts.GetValueOrDefault(t)})")));
        AvatarTypeFilterOptions = WithWornAvatars(options);
    }

    /// <summary>Id null = "All Libraries" (no filtering). Computed live from _libraries.GetAll()
    /// on every access rather than cached/refreshed like AvatarTypeFilterOptions - the library
    /// list is small (a handful of folders/channels) and only changes via Settings' Add/Remove
    /// buttons, so there's no meaningful cost to just re-querying it each time the dropdown
    /// binds, and it sidesteps needing Settings to call back into MainViewModel on every
    /// add/remove to keep a cached copy in sync.</summary>
    public record LibraryFilterOption(long? Id, string DisplayText);

    public List<LibraryFilterOption> LibraryFilterOptions =>
        new List<LibraryFilterOption> { new(null, "All Libraries") }
            .Concat(_libraries.GetAll().Select(l => new LibraryFilterOption(l.Id, l.DisplayName)))
            .ToList();

    private long? _libraryFilter;
    public long? LibraryFilter
    {
        get => _libraryFilter;
        set { _libraryFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }

    private string _statusFilter = "All";
    public string StatusFilter
    {
        get => _statusFilter;
        set { _statusFilter = value ?? "All"; OnPropertyChanged(); OnUserFilterChanged(); }
    }
    public string[] StatusFilterOptions => [.. FixedStatusOptions, .. GalleryProfileList is { Count: > 1 } list ? list.Select(p => StatusProfile + p.Name) : []];
    private const string StatusProfile = "Gallery: ";
    private static readonly string[] FixedStatusOptions = ["All", "NotUploaded", "Uploading", "Uploaded", "Failed", StatusInGallery, StatusNotInGallery, StatusBlocked, StatusBlockedOnline, StatusRemovedInVrChat, StatusUnreadable];
    private const string StatusBlocked = "Blocked";
    private const string StatusInGallery = "In the gallery";
    private const string StatusNotInGallery = "On VRCDN, not in the gallery";
    private const string StatusRemovedInVrChat = "Removed from the gallery";
    private const string StatusBlockedOnline = "Blocked, on VRCDN";
    private const string StatusUnreadable = "Can't be loaded from VRCDN";

    /// <summary>The literal value stored in Photo.UploadCropMode for an uploaded-but-uncropped
    /// photo is null - this is the filter-dropdown stand-in for that state, distinct from "Any"
    /// (no filtering at all). See GetFilteredSortedPhotos for how it's matched.</summary>
    public const string UploadCropModeOriginal = "Original (no crop)";

    private string _uploadCropModeFilter = "Any";
    public string UploadCropModeFilter
    {
        get => _uploadCropModeFilter;
        set { _uploadCropModeFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }

    private List<string> _uploadCropModeFilterOptions = ["Any", UploadCropModeOriginal];
    public List<string> UploadCropModeFilterOptions
    {
        get => _uploadCropModeFilterOptions;
        private set { _uploadCropModeFilterOptions = value; OnPropertyChanged(); }
    }

    /// <summary>Rebuilds the "Uploaded as" filter dropdown from the current library state -
    /// called once at startup and again after Upload Selected runs, same pattern as
    /// RefreshAvatarTypeFilterOptions.</summary>
    public void RefreshUploadCropModeFilterOptions()
    {
        var options = new List<string> { "Any", UploadCropModeOriginal };
        options.AddRange(_repo.GetDistinctUploadCropModes());
        UploadCropModeFilterOptions = options;
    }

    /// <summary>One entry a photo can be cycled through via the [ / ] keys while hovering (see
    /// PhotoViewModel.CycleCropRatioOverride) - AspectRatio is Width/Height, null for "don't
    /// crop, keep the original aspect ratio". There's no batch-wide crop dropdown anymore (a
    /// per-photo override via [ / ] fully replaced it), so IsCustom's free-text ratio has no way
    /// to be entered and this list intentionally has no "Custom..." entry.</summary>
    public record UploadCropPreset(string Name, double? AspectRatio, bool IsCustom = false);

    public static readonly List<UploadCropPreset> UploadCropPresets =
    [
        new(UploadCropModeOriginal, null),
        new("1:1 (Square)", 1.0),
        new("3:4 (Portrait)", 3.0 / 4.0),
        new("4:3 (Landscape)", 4.0 / 3.0),
        new("9:16 (Portrait)", 9.0 / 16.0),
        new("16:9 (Landscape)", 16.0 / 9.0),
    ];

    private string _faceCountFilter = "Any";
    public string FaceCountFilter
    {
        get => _faceCountFilter;
        set { _faceCountFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }
    /// <summary>"N+" = at least N detected faces; 2+ and up are how "group photos" are found
    /// (also by Claude via the MCP server - see MainViewModel.Control).</summary>
    public string[] FaceCountFilterOptions { get; } = ["Any", "0", "1+", "2+", "3+", "4+", "5+"];

    /// <summary>VRCX-recorded world-instance occupancy, not detected-face count. Defaults to
    /// "Any" (no filtering) - a numbered option like "1+ (per VRCX)" is a real filter, not a
    /// no-op: a photo VRCX never got metadata for (0 players recorded) would be excluded.
    /// "(per VRCX)" on every numbered option is a reminder this counts VRCX's recorded
    /// world-instance occupancy, not detected faces.</summary>
    private string _playerCountFilter = "Any";
    public string PlayerCountFilter
    {
        get => _playerCountFilter;
        set { _playerCountFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }
    public string[] PlayerCountFilterOptions { get; } =
        ["Any", "1+ (per VRCX)", "2+ (per VRCX)", "3+ (per VRCX)", "4+ (per VRCX)", "5+ (per VRCX)",
         "6+ (per VRCX)", "7+ (per VRCX)", "8+ (per VRCX)", "9+ (per VRCX)", "10+ (per VRCX)"];

    /// <summary>0 means "off" (no confidence-based filtering) - real confidence values are
    /// always > 0 in practice, since only suggestions clearing FaceMatcher's own acceptance
    /// threshold ever get written at all, so 0 as a sentinel doesn't collide with real data.</summary>
    private double _minSuggestionConfidence;
    public double MinSuggestionConfidence
    {
        get => _minSuggestionConfidence;
        set
        {
            if (_minSuggestionConfidence == value) return;
            _minSuggestionConfidence = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MinSuggestionConfidenceLabel));
            OnUserFilterChanged();
        }
    }
    public string MinSuggestionConfidenceLabel => FormatConfidenceLabel(_minSuggestionConfidence);

    public static string FormatConfidenceLabel(double value) =>
        value <= 0 ? "Off" : value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Resets every filter (both the main bar's and FilterWindow's, since both bind to
    /// this same MainViewModel instance) back to "show everything". Assigned through the
    /// properties so each control updates, but as one change: the deselect guard runs once at
    /// the end instead of once per filter (it can't actually fire here, since every reset only
    /// widens - see OnUserFilterChanged).</summary>
    public void ClearFilters()
    {
        _applyingFilterState = true;
        try
        {
            ResetFiltersToDefaults();
        }
        finally
        {
            _applyingFilterState = false;
        }
        OnUserFilterChanged();
    }

    private void ResetFiltersToDefaults()
    {
        SelectedOnlyFilter = false;
        RatingFilter = "All";
        StatusFilter = "All";
        UploadCropModeFilter = "Any";
        AvatarTypeFilter = "Any";
        LibraryFilter = null;
        SelectedPlayerFilter = AllPlayersOption;
        TaggedOnlyFilter = false;
        OwnPhotosOnlyFilter = false;
        FaceCountFilter = "Any";
        PlayerCountFilter = "Any";
        MinSuggestionConfidence = 0;
    }

    private string _sortOption = "Date (Newest First)";
    public string SortOption
    {
        get => _sortOption;
        set { _sortOption = value; OnPropertyChanged(); RebuildRows(); }
    }
    public string[] SortOptions { get; } =
    [
        "Filename (A-Z)", "Date (Newest First)", "Date (Oldest First)",
        "Untagged Faces (Most First)", "People in World (Most First)",
        "Suggestion Confidence (Highest First)", "Most Tagging Value (New Info First)",
    ];

    /// <summary>
    /// A player filter entry is keyed by exactly one of VrcUserId (VRCX-observed player - the
    /// dropdown filters by VRCX's own "who was in this instance" data) or PersonId (a manually
    /// registered person with no VRC id - VRCX never observed them, so the only meaningful
    /// filter is "photos where this person has a confirmed face tag"). HasConfirmedTag defaults
    /// true (matches AllPlayersOption and PlayerFilterPicker's DefaultOption, neither of which
    /// should ever be hidden) - RefreshPlayerFilterOptions sets it false for a VRCX player with
    /// zero confirmed tags, so SearchPlayerFilterOptions can hide them while "Tagged only" is on.
    /// </summary>
    public record PlayerFilterOption(string? VrcUserId, long? PersonId, string DisplayText, bool HasConfirmedTag = true, string? Name = null)
    {
        public bool IsManual => PersonId is not null;
    }

    private static readonly PlayerFilterOption AllPlayersOption = new(null, null, "(all players)");

    /// <summary>FilterWindow's multi-player filter list (see PlayerFilterRow) - always shaped
    /// with exactly one trailing empty row by EnsurePlayerFilterCriteriaShape, so picking a
    /// player in what was the last row automatically reveals a fresh empty one beneath it.
    /// GetFilteredSortedPhotos intersects every non-empty non-Exclude row's photo set and
    /// subtracts every Exclude row's (e.g. "everyone but me").</summary>
    public ObservableCollection<PlayerFilterRow> PlayerFilterCriteria { get; } = [];

    /// <summary>MainWindow's single filter-bar box can only ever represent one player at a
    /// time, so it's a compatibility view onto PlayerFilterCriteria rather than its own
    /// separate state: reading it returns the first non-empty row's option (or "(all players)"
    /// if there isn't one - see PlayerFilterPicker's CollapseWhenMultiple for how the box
    /// itself shows a "N players filtered" summary instead once there's more than one),
    /// and setting it (the only thing that box's picker can do) replaces the *entire* criteria
    /// list with just that one Include row, same as picking a single player always did before
    /// FilterWindow could add more.</summary>
    public PlayerFilterOption SelectedPlayerFilter
    {
        get => PlayerFilterCriteria.FirstOrDefault(r => !r.IsEmpty)?.Option ?? AllPlayersOption;
        set
        {
            PlayerFilterCriteria.Clear();
            if (value.VrcUserId is not null || value.PersonId is not null)
            {
                PlayerFilterCriteria.Add(NewPlayerFilterRow(value));
            }
            OnPlayerFilterCriteriaChanged();
        }
    }

    /// <summary>exclude is applied before Changed is wired up, so building a row (restoring a
    /// saved or cancelled filter) never re-enters OnPlayerFilterCriteriaChanged halfway through
    /// filling the list.</summary>
    private PlayerFilterRow NewPlayerFilterRow(PlayerFilterOption option, bool exclude = false)
    {
        var row = new PlayerFilterRow(option) { Exclude = exclude };
        row.Changed += (_, _) => OnPlayerFilterCriteriaChanged();
        return row;
    }

    /// <summary>Keeps PlayerFilterCriteria shaped as "zero or more real (non-empty) rows,
    /// followed by exactly one empty row" - drops any empty row that isn't last (a row cleared
    /// back to "(all players)" in the middle of the list just disappears rather than leaving a
    /// gap), and appends a fresh empty one if the list is empty or its last row just became
    /// real. Called after every row change (PlayerFilterRow.Changed) and by
    /// RefreshPlayerFilterOptions at startup.</summary>
    private void EnsurePlayerFilterCriteriaShape()
    {
        for (int i = PlayerFilterCriteria.Count - 2; i >= 0; i--)
        {
            if (PlayerFilterCriteria[i].IsEmpty) PlayerFilterCriteria.RemoveAt(i);
        }
        if (PlayerFilterCriteria.Count == 0 || !PlayerFilterCriteria[^1].IsEmpty)
        {
            PlayerFilterCriteria.Add(NewPlayerFilterRow(AllPlayersOption));
        }
    }

    private void OnPlayerFilterCriteriaChanged()
    {
        EnsurePlayerFilterCriteriaShape();
        OnPropertyChanged(nameof(SelectedPlayerFilter));
        OnPropertyChanged(nameof(CanFilterTaggedOnly));
        OnUserFilterChanged();
    }

    /// <summary>FilterWindow's per-row remove ("x") button - explicit removal rather than just
    /// clearing the row back to "(all players)", since clearing it would leave it in place as
    /// the new trailing empty row when it's already the last one, or get silently dropped by
    /// EnsurePlayerFilterCriteriaShape's "no empty rows except the last" rule when it isn't -
    /// either way that's a confusing way to express "get rid of this filter" compared to a
    /// dedicated button.</summary>
    public void RemovePlayerFilterCriterion(PlayerFilterRow row)
    {
        PlayerFilterCriteria.Remove(row);
        OnPlayerFilterCriteriaChanged();
    }

    private List<PlayerFilterOption> _playerFilterOptions = [AllPlayersOption];
    public List<PlayerFilterOption> PlayerFilterOptions
    {
        get => _playerFilterOptions;
        private set { _playerFilterOptions = value; OnPropertyChanged(); }
    }

    /// <summary>The "Tagged only" checkbox is meaningless with no VRC-linked player required by
    /// any active row.</summary>
    public bool CanFilterTaggedOnly => PlayerFilterCriteria.Any(r => !r.IsEmpty && r.Option.VrcUserId is not null);

    private bool _taggedOnlyFilter;
    public bool TaggedOnlyFilter
    {
        get => _taggedOnlyFilter;
        set { _taggedOnlyFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }

    /// <summary>The "Own photos only" checkbox is meaningless (and disabled) if the local
    /// account's VRCX id can't be resolved - same reasoning as CanFilterTaggedOnly.</summary>
    public bool CanFilterOwnPhotosOnly => _selfUserId is not null;

    private bool _ownPhotosOnlyFilter;
    public bool OwnPhotosOnlyFilter
    {
        get => _ownPhotosOnlyFilter;
        set { _ownPhotosOnlyFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }

    /// <summary>"Selected only": shows the photos that were selected at the last committed
    /// filter change (_selectedOnlyKeep), plus anything selected since. A photo deselected while
    /// this is on stays visible (dimmed, see MainWindow.xaml) so a mis-click is easy to undo; it
    /// drops out at the next filter change, when GuardFilterChange refreshes the keep set - not at
    /// a sort/resize/background rebuild, which never touch it. Not persisted: selection itself
    /// isn't kept across restarts, so restoring this would open to an empty grid.</summary>
    private bool _selectedOnlyFilter;
    public bool SelectedOnlyFilter
    {
        get => _selectedOnlyFilter;
        set { _selectedOnlyFilter = value; OnPropertyChanged(); OnUserFilterChanged(); }
    }

    private HashSet<long> _selectedOnlyKeep = [];

    /// <summary>Asked before a user filter change (or disabling a library) deselects selected
    /// photos it would hide - true = go ahead, false = put the previous filter back. Set by
    /// MainWindow to a modal dialog. Null means "always go ahead" (the old silent behavior).</summary>
    public Func<DeselectWarning, bool>? ConfirmDeselectHidden { get; set; }

    /// <summary>The filter state the grid currently reflects - what a cancelled change goes back
    /// to. Updated only when a change is committed.</summary>
    private FilterState _committedFilterState = null!;

    /// <summary>False until InitializeAsync has loaded photos and restored the saved filters -
    /// startup must never ask or toast about photos still marked selected in the database from
    /// an earlier run.</summary>
    private bool _filterGuardReady;

    /// <summary>True while several filter properties are being assigned as one change
    /// (ClearFilters, RestoreFilterState, an MCP set_filters call) - each setter's own
    /// OnUserFilterChanged then does nothing, and the caller runs the guard once at the end.</summary>
    private bool _applyingFilterState;

    private FilterState CaptureFilterState() => new(
        _ratingFilter, _statusFilter, _uploadCropModeFilter, _avatarTypeFilter, _libraryFilter,
        PlayerFilterCriteria.Where(r => !r.IsEmpty).Select(r => new PlayerCriterion(r.Option, r.Exclude)).ToList(),
        _taggedOnlyFilter, _ownPhotosOnlyFilter, _faceCountFilter, _playerCountFilter,
        _minSuggestionConfidence, _selectedOnlyFilter);

    private static readonly string[] FilterPropertyNames =
    [
        nameof(RatingFilter), nameof(StatusFilter), nameof(UploadCropModeFilter), nameof(AvatarTypeFilter),
        nameof(LibraryFilter), nameof(SelectedPlayerFilter), nameof(CanFilterTaggedOnly), nameof(TaggedOnlyFilter),
        nameof(OwnPhotosOnlyFilter), nameof(FaceCountFilter), nameof(PlayerCountFilter),
        nameof(MinSuggestionConfidence), nameof(MinSuggestionConfidenceLabel), nameof(SelectedOnlyFilter),
    ];

    /// <summary>Puts every filter back to state and rebuilds the grid. Writes the backing fields
    /// directly (the setters would each re-run the guard), then raises PropertyChanged for all of
    /// them so the controls snap back.</summary>
    private void RestoreFilterState(FilterState state)
    {
        _applyingFilterState = true;
        try
        {
            _ratingFilter = state.Rating;
            _statusFilter = state.Status;
            _uploadCropModeFilter = state.UploadCropMode;
            _avatarTypeFilter = state.AvatarType;
            _libraryFilter = state.Library;
            _taggedOnlyFilter = state.TaggedOnly;
            _ownPhotosOnlyFilter = state.OwnOnly;
            _faceCountFilter = state.FaceCount;
            _playerCountFilter = state.PlayerCount;
            _minSuggestionConfidence = state.MinSuggestionConfidence;
            _selectedOnlyFilter = state.SelectedOnly;
            PlayerFilterCriteria.Clear();
            foreach (var c in state.Players) PlayerFilterCriteria.Add(NewPlayerFilterRow(c.Option, c.Exclude));
            EnsurePlayerFilterCriteriaShape();
        }
        finally
        {
            _applyingFilterState = false;
        }
        RebuildRows(announceDeselect: false);
        foreach (string name in FilterPropertyNames) OnPropertyChanged(name);
    }

    /// <summary>Settings' per-library Enabled checkbox. Disabling a library hides its photos
    /// unconditionally (GetFilteredSortedPhotos), so it gets the same question as a filter change
    /// when some of them are selected; false = the user cancelled and nothing changed. Before
    /// this, the toggle rebuilt via RebuildRowsWithLeadingPadding, which skips the deselect step,
    /// leaving the library's selected photos selected but hidden.</summary>
    public bool TrySetLibraryEnabled(long libraryId, bool enabled)
    {
        if (!enabled)
        {
            int hidden = _allPhotos.Count(p => p.Selected && p.Model.LibraryId == libraryId);
            if (hidden > 0 && ConfirmDeselectHidden?.Invoke(new DeselectWarning("Turning off this library", hidden, SelectedCount)) == false)
            {
                return false;
            }
        }
        _libraries.SetEnabled(libraryId, enabled);
        RebuildRows(announceDeselect: false);
        WatchLibraries();
        RefreshQrCodes();
        return true;
    }

    /// <summary>Every filter setter's hook (sort and resize call RebuildRows directly - they
    /// never change which photos are shown).</summary>
    private bool _filterQuestionOpen;

    private void OnUserFilterChanged()
    {
        // While the deselect question is open (or its Cancel restore is still queued), the
        // restore puts every filter back anyway.
        if (_applyingFilterState || _filterQuestionOpen) return;
        if (!_filterGuardReady)
        {
            RebuildRows(announceDeselect: false);
            return;
        }
        GuardFilterChange(ConfirmDeselectHidden, deferRestore: true);
    }

    /// <summary>Checks the filter values now in place against the selection, and either commits
    /// them (rebuilding the grid, deselecting what they hide) or, when confirm says no, puts the
    /// last committed state back. deferRestore runs that restore after the current dispatcher
    /// work - needed when the change came from a control's own binding update (a ComboBox or the
    /// player picker), which would otherwise not move back and could be torn down mid-update.
    /// Returns whether the change was committed and how many selected photos it hid.</summary>
    private (bool Committed, int Hidden) GuardFilterChange(Func<DeselectWarning, bool>? confirm, bool deferRestore)
    {
        var oldKeep = _selectedOnlyKeep;
        _selectedOnlyKeep = _allPhotos.Where(p => p.Selected).Select(p => p.Model.Id).ToHashSet();

        var filtered = GetFilteredSortedPhotos();
        var shown = new HashSet<PhotoViewModel>(filtered);
        int hidden = _allPhotos.Count(p => p.Selected && !shown.Contains(p));

        bool asked = hidden > 0 && confirm is not null;
        bool accepted = true;
        if (asked)
        {
            // The dialog's message loop keeps running scan/classify continuations and control
            // requests; with the unconfirmed values already in the filter fields, any rebuild
            // there would deselect what the user hasn't agreed to yet. _filterQuestionOpen holds
            // those off (RebuildRows, OnUserFilterChanged, HandleControlAsync) until the answer
            // is applied - through the deferred restore too, so nothing commits in between.
            _filterQuestionOpen = true;
            try
            {
                accepted = confirm!(new DeselectWarning("This filter", hidden, SelectedCount));
            }
            catch
            {
                _filterQuestionOpen = false;
                throw;
            }
        }

        if (!accepted)
        {
            _selectedOnlyKeep = oldKeep;
            var committed = _committedFilterState;
            if (deferRestore)
            {
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    _filterQuestionOpen = false;
                    RestoreFilterState(committed);
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            else
            {
                _filterQuestionOpen = false;
                RestoreFilterState(committed);
            }
            return (false, hidden);
        }

        _filterQuestionOpen = false;
        _committedFilterState = CaptureFilterState();
        // After a question, recompute: photos may have been scanned in while it was open.
        RebuildRows(asked ? null : filtered, announceDeselect: false);
        return (true, hidden);
    }

    private string _statusMessage = "Not logged in. Click Login to start.";
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    /// <summary>A brief, more noticeable pop-up notification than the status bar (which is easy
    /// to miss, especially mid-way through a batch action's own progress updates) - MainWindow
    /// subscribes once and animates a fade-in/hold/fade-out toast for whatever text comes
    /// through. Raised automatically by RecordActionSuccess for every long-running action's
    /// genuine completion (reuses that moment's StatusMessage text, so no per-action wiring is
    /// needed), and callable directly (ShowToast) for one-off UI feedback like a clipboard
    /// copy that isn't a RecordActionSuccess-tracked action.</summary>
    public event Action<string>? ToastRequested;

    public void ShowToast(string message) => ToastRequested?.Invoke(message);

    private readonly RescanSuggestion _rescanSuggestion;

    /// <summary>Text of the bar above the photo grid; null hides it.</summary>
    public string? RescanSuggestionMessage { get; private set; }

    /// <summary>Re-evaluated at startup, when a scan completes, on dismissal, and whenever the
    /// window is activated - the last so an app left open for days still notices.</summary>
    public void RefreshRescanSuggestion()
    {
        RescanSuggestionMessage = _noScanNeeded ? null : _rescanSuggestion.GetMessage(DateTime.UtcNow);
        OnPropertyChanged(nameof(RescanSuggestionMessage));
    }

    private Task DismissRescanSuggestionAsync()
    {
        _rescanSuggestion.Dismiss();
        RefreshRescanSuggestion();
        return Task.CompletedTask;
    }

    public ICommand DismissRescanSuggestionCommand { get; }
    public ICommand ScanLibraryCommand { get; }
    public RelayCommand ScanFacesCommand { get; }
    public RelayCommand SuggestFacesCommand { get; }
    public RelayCommand ClassifyPhotosCommand { get; }
    public RelayCommand ClassifyAvatarsCommand { get; }
    public ICommand LoginCommand { get; }
    public ICommand SyncMetadataCommand { get; }
    public RelayCommand CrossReferenceGamelogCommand { get; }
    public ICommand SyncVrcPlayerDataCommand { get; }
    public RelayCommand UploadSelectedCommand { get; }
    public RelayCommand RemoveFromVrcdnCommand { get; }
    public ICommand CropPrintSelectedCommand { get; }
    public RelayCommand DeselectAllCommand { get; }
    public ICommand UpdateVrcdnIndexCommand { get; }

    /// <summary>Drives the Deselect button's "Deselect {n} photos" label - kept up to date by
    /// RaiseSelectionDependentCommands, the same place Upload/Remove-from-VRCDN's CanExecute
    /// already gets re-evaluated on every selection change.</summary>
    public int SelectedCount => _allPhotos.Count(p => p.Selected);
    public string DeselectButtonText => SelectedCount == 0 ? "Nothing selected" : $"Deselect {Count(SelectedCount)}";

    private Task DeselectAllAsync()
    {
        foreach (var photo in _allPhotos.Where(p => p.Selected).ToList())
        {
            photo.Selected = false;
        }
        return Task.CompletedTask;
    }

    /// <summary>Appends a "Last succeeded: ..." (or "Never run yet.") line to an action
    /// button's static explanation text - baseText stays authored here rather than in XAML so
    /// it can be combined with the live timestamp in one bound string, instead of needing a
    /// converter or a multi-element ToolTip template repeated on every button.</summary>
    private bool HasSucceeded(string actionKey) => _repo.GetLastActionSuccess(actionKey) is not null;

    /// <summary>requiredActionKey, if given, is a prerequisite this button is gated on (see the
    /// RelayCommand CanExecute predicates in the constructor) - when it hasn't succeeded yet,
    /// the tooltip explains why the button is disabled instead of just showing "Never run yet."
    /// for this action with no indication of what to do about it.</summary>
    private string GetActionTooltip(string actionKey, string baseText, (string RequiredActionKey, string RequiredActionLabel)? requires = null)
    {
        DateTime? last = _repo.GetLastActionSuccess(actionKey);
        string lastLine = last is DateTime d ? $"Last succeeded: {d.ToLocalTime():g}" : "Never run yet.";
        string gateLine = requires is { } r && !HasSucceeded(r.RequiredActionKey)
            ? $"\n\nRun {r.RequiredActionLabel} first."
            : "";
        return $"{baseText}\n\n{lastLine}{gateLine}";
    }

    /// <summary>Records this action's success (for the tooltip line above), notifies the
    /// corresponding Tooltip property so a currently-open or next-shown tooltip reflects it, and
    /// pops a toast with whatever StatusMessage that action already set as its final
    /// human-readable completion text (e.g. "Face scan complete: 12 faces found across 340
    /// photos.") - free toast coverage for every long-running action without touching each one's
    /// individual code. Called once, right at each action method's genuine completion point -
    /// never from an early "unavailable"/cancelled/nothing-to-do return, so a button that never
    /// actually ran keeps showing "Never run yet." instead of a misleading timestamp (and
    /// doesn't pop a toast for doing nothing).</summary>
    private void RecordActionSuccess(string actionKey, string tooltipPropertyName)
    {
        _repo.RecordActionSuccess(actionKey);
        OnPropertyChanged(tooltipPropertyName);
        ShowToast(StatusMessage);
    }

    /// <summary>True once a VRCDN call has come back with the specific "session expired/invalid"
    /// failure (see NoteVrcdnException) - drives the Login button's red highlight in XAML, since
    /// otherwise the only sign of an expired session was a status-bar message that a later status
    /// update (e.g. an unrelated "Removed 0/1..." summary) could immediately overwrite and hide.</summary>
    private bool _isSessionExpired;
    public bool IsSessionExpired
    {
        get => _isSessionExpired;
        private set
        {
            if (_isSessionExpired == value) return;
            _isSessionExpired = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(LoginTooltip));
            NotifyPublishPanel();
        }
    }

    /// <summary>VrcdnApiClient throws VrcdnSessionExpiredException specifically for an expired/
    /// invalid session (see PostAsync/GetUsernameAsync) - distinct from network or other
    /// failures, so this is a reliable signal without string-matching the message. Kicks off a
    /// background silent-relogin attempt (fire-and-forget - the operation that hit this has
    /// already failed and reported its own error; this just prepares things for the next one).</summary>
    private void NoteVrcdnException(Exception ex)
    {
        if (ex is not VrcdnSessionExpiredException) return;
        IsSessionExpired = true;
        _ = TrySilentReloginAsync();
    }

    private bool _isRelogging;
    private DateTime _lastReloginUtc;
    private bool _loginWindowOffered;

    /// <summary>Re-runs the login flow with no visible UI - see LoginWindow's "Silent mode" doc
    /// comment. Works as long as WebView2's own persisted Patreon session is still valid, which
    /// usually outlives panel.vrcdn.live's own PHPSESSID by a wide margin. Falls back to just
    /// leaving IsSessionExpired set (red Login button) when it isn't. When only the user can get
    /// further (Patreon wants a sign-in or approval), the login window opens - once per run, so
    /// closing it isn't answered with another one.</summary>
    private async Task TrySilentReloginAsync()
    {
        // The pause keeps a login that succeeds but is refused again from retrying in a loop.
        if (_isRelogging || DateTime.UtcNow - _lastReloginUtc < TimeSpan.FromMinutes(2)) return;
        _isRelogging = true;
        _lastReloginUtc = DateTime.UtcNow;
        try
        {
            var (cookie, needsUser) = await Views.LoginWindow.TrySilentLoginAsync();
            if (cookie is null)
            {
                if (!needsUser || _loginWindowOffered || _shutdownCts.IsCancellationRequested) return;
                _loginWindowOffered = true;
                StatusMessage = "VRCDN needs you to sign in again.";
                await LoginAsync();
                return;
            }

            _credentials.SaveCookie(cookie, null);
            _api = new VrcdnApiClient(cookie);
            IsSessionExpired = false;
            StatusMessage = "VRCDN session refreshed automatically.";
            RaiseSelectionDependentCommands();
            _ = RefreshQuotaAsync();
        }
        finally
        {
            _isRelogging = false;
        }
    }

    /// <summary>Pings a lightweight VRCDN endpoint every SessionKeepAliveInterval while logged
    /// in, so an idle app doesn't silently let the PHP session time out from inactivity - the
    /// server has no way to know the app is still "in use" otherwise. Doesn't change anything
    /// server-side we don't already control (session TTL policy is VRCDN's), but keeping the
    /// session actively touched is the only lever available from this side.</summary>
    private void StartSessionKeepAlive()
    {
        _sessionKeepAliveTimer?.Dispose();
        _sessionKeepAliveTimer = new System.Threading.Timer(
            async _ => await SessionKeepAliveTickAsync(),
            null, SessionKeepAliveInterval, SessionKeepAliveInterval);
    }

    private async Task SessionKeepAliveTickAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            await api.GetQuotaAsync();
            Application.Current.Dispatcher.Invoke(() => IsSessionExpired = false);
        }
        catch (Exception ex)
        {
            Application.Current.Dispatcher.Invoke(() => NoteVrcdnException(ex));
        }
    }

    public string LoginTooltip => GetActionTooltip("Login",
        IsSessionExpired
            ? "Your VRCDN session has expired - log in again to keep uploading/syncing/removing."
            : "Sign in to panel.vrcdn.live in an embedded browser.\nNeeded before you can upload, sync, or remove photos on VRCDN.");
    public string ScanLibraryTooltip => GetActionTooltip("ScanLibrary",
        "Look for new or changed photos in every configured local folder and Discord channel.\nReads world/author/player info from VRCX and builds thumbnails.");
    public string CrossReferenceGamelogTooltip => GetActionTooltip("CrossReferenceGamelog",
        "For photos with no VRCX player data at all, e.g. taken by someone else nearby.\nGuesses who was present by matching the photo's timestamp against your own VRCX gamelog.",
        ("ScanLibrary", "Scan Libraries"));
    public string SyncVrcPlayerDataTooltip => GetActionTooltip("SyncVrcPlayerData",
        "Refresh the player cache from VRCX's friends list and gamelog history.\nTag Faces search uses this cache instead of querying VRCX live, since that got slow with a large gamelog.\nRun this occasionally to pick up new friends, renames, or people you've recently played with.");
    public string ScanFacesTooltip => GetActionTooltip("DetectFaces",
        "Detect anime-style faces in every photo and show a count badge on each thumbnail.",
        ("ScanLibrary", "Scan Libraries"));
    public string SuggestFacesTooltip => GetActionTooltip("SuggestFaces",
        "Suggest who's in each untagged face by comparing it to people's confirmed reference photos.\nSuggestions aren't automatic - review and confirm them in Tag Faces.",
        ("DetectFaces", "Detect Faces"));
    public string ClassifyPhotosTooltip => GetActionTooltip("ClassifyPhotos",
        "Rate any unrated photo using a local WD14 classifier.\nPhotos that already have a rating keep it, but get the score that Review Ratings sorts by.",
        ("ScanLibrary", "Scan Libraries"));
    public string ClassifyAvatarsTooltip => GetActionTooltip("ClassifyAvatars",
        "Detect the avatar base worn in each unclassified photo using the downloaded avatar classifier model.",
        ("ScanLibrary", "Scan Libraries"));
    public string CropPrintSelectedTooltip => GetActionTooltip("CropPrintBorders",
        "For selected Print-format (2048x1440) photos: crop off the white border and add the 1920x1080 result to your library.\nThe original is left untouched.");
    public string UploadSelectedTooltip => GetActionTooltip("UploadSelected",
        "Upload all selected photos that aren't already on VRCDN.\nPhotos marked Never share, rated questionable or explicit, or not rated yet are blocked.");
    public string SyncMetadataTooltip => GetActionTooltip("SyncVrcdnMetadata",
        "Check which photos are already uploaded to VRCDN and fix their status badge.\nFor VRCX metadata (author/world/players), use Scan Libraries instead.");
    public string RemoveFromVrcdnTooltip => GetActionTooltip("RemoveFromVrcdn",
        "Delete selected photos from VRCDN's storage and mark them Not Uploaded here.");
    public string UpdateVrcdnIndexTooltip => GetActionTooltip("UpdateVrcdnIndex",
        "Publishes a list of every currently-uploaded photo's URL to a GitHub Gist, for a Udon world script to randomly pick from.\nNeeds a GitHub gist-scope token, set in Settings. The gist's URL never changes across updates - copied to your clipboard here.");

    /// <summary>Exposed so the Settings window (opened from code-behind, like AboutWindow/
    /// MetadataWindow) can read/write the WD14 model path settings.</summary>
    public PhotoRepository Repo => _repo;

    /// <summary>Exposed so MainWindow's code-behind can open TagFacesWindow (opened from
    /// code-behind, like MetadataWindow/SettingsWindow).</summary>
    public FaceRepository Faces => _faces;
    public AvatarRegionRepository AvatarRegions => _avatarRegions;
    public AvatarCatalogRepository AvatarCatalog => _avatarCatalog;
    public LibraryRepository Libraries => _libraries;
    /// <summary>Exposed so MainWindow's code-behind (thumbnail/preview hover) and callers that
    /// construct TagFacesWindow can resolve a photo's real local path before touching its file
    /// bytes, the same way local-folder and (once cached) Discord photos both need to.</summary>
    public PhotoSourceResolver PhotoSourceResolver => _photoSourceResolver;
    public AvatarTypeService? AvatarClassifier => _avatarClassifier;
    public VrcxProfileLookupService? ProfileLookup => _profileLookup;
    public CcipEmbeddingService? CcipEmbedder => _ccipEmbedder;

    /// <summary>Currently filtered/sorted photo ids, in the order shown in the main grid - what
    /// Tag Faces' incremental "refresh suggestions for what's in view" banner scopes itself to
    /// (see FaceSuggestionService.RunAsync's scopedPhotoIds). Deliberately the FILTERED set, not
    /// the whole library - the point is a fast, bounded refresh, not a standing full rescan.</summary>
    public List<long> GetVisiblePhotoIds() => GetFilteredSortedPhotos().Select(p => p.Model.Id).ToList();

    /// <summary>True once a Tag Faces confirm has happened without the incremental "refresh
    /// suggestions for what's in view" pass having caught up yet - read by MainWindow.OpenTagFaces
    /// to decide whether a freshly-opened Tag Faces window should show that banner immediately,
    /// even if the confirm that set this happened in an earlier (now-closed) Tag Faces window -
    /// that window is a singleton, fully re-created per photo, so this flag is what actually
    /// survives across those separate openings. Written by TagFacesWindow itself via the
    /// setSuggestionsStale callback passed into its constructor.</summary>
    public bool SuggestionsMayBeStale { get; set; }

    /// <summary>The two dictionaries FaceSuggestionService.RunAsync needs, built the same way
    /// SuggestFacesAsync builds them for its own (unscoped) full-library run - reused as-is by
    /// Tag Faces' incremental refresh, which only narrows scopedPhotoIds, not these. Delegates
    /// to BuildFaceSuggestionInputsAsync so an ineligible uncached Discord photo is correctly
    /// excluded (not passed downstream with a null path) and an eligible-but-uncached one that
    /// still needs an embedding is resolved (downloaded) first - see that method's doc comment.
    /// Async because resolving can mean a real Discord CDN download.</summary>
    public Task<(Dictionary<long, string> PathByPhotoId, Dictionary<long, string?> AvatarTypeByPhotoId)> GetPhotoPathsAndAvatarTypesAsync() =>
        BuildFaceSuggestionInputsAsync();

    /// <summary>Read fresh (not cached) each time - it's a single cheap SQLite lookup, so
    /// there's no need for a separate "reload after Settings closes" step.</summary>
    public bool AutoCopyUrlOnHover => _repo.GetBoolSetting(SettingsKeys.AutoCopyVrcdnUrlOnHover);

    /// <summary>Same "read fresh, no reload step needed" reasoning as AutoCopyUrlOnHover -
    /// MainWindow's ResetHoverTimer reads this on every MouseEnter rather than caching it once
    /// at startup, so a change in Settings takes effect on the very next hover instead of
    /// needing an app restart.</summary>
    public double HoverPreviewDelaySeconds => _repo.GetDoubleSetting(SettingsKeys.HoverPreviewDelaySeconds, 0.25);

    public MainViewModel()
    {
        // Deliberately still "VrcdnManager" - the on-disk data folder name, kept stable
        // across the app's rename so existing installs don't lose their database.
        string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VrcdnManager");
        Directory.CreateDirectory(dataDir);

        // Keep the constructor cheap - it runs on the UI thread before the window can even
        // paint itself. Loading the ONNX model (a few seconds) and querying thousands of
        // photos here made the whole window appear white/unresponsive until construction
        // finished. Both are deferred to InitializeAsync, run after the window is visible.
        _repo = new PhotoRepository(Path.Combine(dataDir, "vrcdn_manager.db"));
        // Restored from the previous session - straight into the backing field (not the
        // ThumbnailSize property) since its setter calls RebuildRows, which has nothing to
        // rebuild yet (this runs before InitializeAsync loads any photos) and would just be
        // redundant work once it does.
        _thumbnailSize = _repo.GetDoubleSetting(SettingsKeys.LastThumbnailSize, _thumbnailSize);
        // Same reasoning as _thumbnailSize above - straight into the backing fields, not the
        // properties (their setters call RebuildRows, which has nothing to rebuild yet). All of
        // these are already in place before InitializeAsync's first RebuildRows() runs, so - the
        // player filter aside (see RestorePlayerFilterCriteria) - this is the entire restore, no
        // second pass needed.
        _ratingFilter = _repo.GetStringSetting(SettingsKeys.RatingFilter) ?? _ratingFilter;
        _statusFilter = _repo.GetStringSetting(SettingsKeys.StatusFilter) ?? _statusFilter;
        if (_statusFilter.StartsWith(StatusProfile, StringComparison.Ordinal) && !StatusFilterOptions.Contains(_statusFilter)) _statusFilter = "All";
        _uploadCropModeFilter = _repo.GetStringSetting(SettingsKeys.UploadCropModeFilter) ?? _uploadCropModeFilter;
        _avatarTypeFilter = _repo.GetStringSetting(SettingsKeys.AvatarTypeFilter) ?? _avatarTypeFilter;
        _faceCountFilter = _repo.GetStringSetting(SettingsKeys.FaceCountFilter) ?? _faceCountFilter;
        _playerCountFilter = _repo.GetStringSetting(SettingsKeys.PlayerCountFilter) ?? _playerCountFilter;
        _minSuggestionConfidence = _repo.GetDoubleSetting(SettingsKeys.MinSuggestionConfidence, _minSuggestionConfidence);
        _sortOption = _repo.GetStringSetting(SettingsKeys.SortOption) ?? _sortOption;
        _taggedOnlyFilter = _repo.GetBoolSetting(SettingsKeys.TaggedOnlyFilter);
        _ownPhotosOnlyFilter = _repo.GetBoolSetting(SettingsKeys.OwnPhotosOnlyFilter);
        _thumbnails = new ThumbnailService();
        _credentials = new CredentialStore(_repo);
        _faces = new FaceRepository(Path.Combine(dataDir, "vrcdn_manager.db"));
        _bestPhotos = new BestPhotosRepository(Path.Combine(dataDir, "vrcdn_manager.db"));
        _avatarRegions = new AvatarRegionRepository(Path.Combine(dataDir, "vrcdn_manager.db"));
        _avatarCatalog = new AvatarCatalogRepository(Path.Combine(dataDir, "vrcdn_manager.db"));
        _libraries = new LibraryRepository(Path.Combine(dataDir, "vrcdn_manager.db"));
        SetUpQrCodes(Path.Combine(dataDir, "vrcdn_manager.db"));
        // Shared chokepoint for every consumer that touches a photo's file bytes (thumbnail/
        // preview, Tag Faces, Detect Faces, Classify Ratings/Avatars, crop/print, VRCDN upload) -
        // see PhotoSourceResolver's own doc comment. Built once here (not per-call-site) so a
        // Discord photo's already-cached local path is reused across every consumer instead of
        // re-resolving (and potentially re-downloading) it separately for each.
        // Also reused by ScanLibraryAsync's post-sync eviction pass (see EnforceCacheLimitAsync
        // call below) so both the download-on-demand side and the eviction side agree on exactly
        // where cached originals live, instead of a second instance recomputing the same path.
        _discordCache = new DiscordPhotoCacheService(Path.Combine(dataDir, "DiscordCache"));
        string? discordToken = _credentials.LoadDiscordBotToken();
        var discordClient = discordToken is not null ? new DiscordApiClient(discordToken) : null;
        _photoSourceResolver = new PhotoSourceResolver(_repo, _discordCache, discordClient);

        ScanLibraryCommand = new RelayCommand(ScanLibraryAsync);
        _rescanSuggestion = new RescanSuggestion(_repo);
        DismissRescanSuggestionCommand = new RelayCommand(DismissRescanSuggestionAsync);
        RefreshRescanSuggestion();
        // Gated on ScanLibrary/DetectFaces having succeeded at least once (not just this
        // session - GetLastActionSuccess is persisted, so a library scanned in an earlier
        // session correctly leaves these enabled on the next launch too), in addition to the
        // existing model-availability checks. RaiseCanExecuteChanged for these fires right
        // after their prerequisite's RecordActionSuccess call, so they unlock immediately
        // within the same session instead of needing a restart.
        ScanFacesCommand = new RelayCommand(ScanFacesAsync,
            () => _faceDetector is not null && HasSucceeded("ScanLibrary"));
        SuggestFacesCommand = new RelayCommand(SuggestFacesAsync,
            () => _ccipEmbedder is not null && HasSucceeded("DetectFaces"));
        ClassifyPhotosCommand = new RelayCommand(ClassifyPhotosAsync,
            () => _tagger is not null && HasSucceeded("ScanLibrary"));
        ClassifyAvatarsCommand = new RelayCommand(ClassifyAvatarsAsync,
            () => _avatarClassifier is not null && HasSucceeded("ScanLibrary"));
        LoginCommand = new RelayCommand(LoginAsync);
        SyncMetadataCommand = new RelayCommand(SyncMetadataAsync);
        CrossReferenceGamelogCommand = new RelayCommand(CrossReferenceGamelogAsync, () => HasSucceeded("ScanLibrary"));
        SyncVrcPlayerDataCommand = new RelayCommand(SyncVrcPlayerDataAsync);
        UploadSelectedCommand = new RelayCommand(UploadSelectedAsync, CanUploadSelected);
        RemoveFromVrcdnCommand = new RelayCommand(RemoveFromVrcdnAsync, CanRemoveFromVrcdn);
        CropPrintSelectedCommand = new RelayCommand(CropPrintSelectedAsync);
        DeselectAllCommand = new RelayCommand(DeselectAllAsync, () => _allPhotos.Any(p => p.Selected));
        UpdateVrcdnIndexCommand = new RelayCommand(UpdateVrcdnIndexAsync);
        EnsurePlayerFilterCriteriaShape();
        _committedFilterState = CaptureFilterState();

        _statusMessage = "Loading...";
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        var photos = await Task.Run(() => _repo.GetAll());
        foreach (var photo in photos)
        {
            AddPhoto(new PhotoViewModel(photo, _repo, _libraries));
        }
        // Reading VRCX's history can take seconds, so the grid only waits for it when the restored
        // avatar filter needs it.
        var wornAvatars = RefreshWornAvatarsAsync();
        if (AvatarFilterNeedsWornAvatars) await wornAvatars;
        // Before the rows: the filter may be on what hangs in the gallery.
        await RefreshPublishAsync();
        RebuildRows();
        StatusMessage = $"{_allPhotos.Count} photos loaded.";
        ApplyFaceCounts();
        ApplyPlayerCounts();
        RefreshPlayerFilterOptions();
        RefreshAvatarTypeFilterOptions();
        RefreshUploadCropModeFilterOptions();
        RestorePlayerFilterCriteria();
        _committedFilterState = CaptureFilterState();
        _filterGuardReady = true;
        // Only now: a control request (MCP) must see loaded photos and restored filters.
        StartControlServer();

        TryAutoLogin();

        var (tagger, taggerError) = await Task.Run(() =>
        {
            var t = WdTaggerService.TryCreate(ResolveWdTaggerModelDir(), out string? error);
            return (t, error);
        });
        _tagger = tagger;
        if (_tagger is null)
        {
            StatusMessage = $"WD14 classifier unavailable: {taggerError}";
        }
        ClassifyPhotosCommand.RaiseCanExecuteChanged();

        var (avatarClassifier, avatarError) = await Task.Run(() =>
        {
            string? modelDir = ResolveAvatarModelDir();
            if (modelDir is null) return (null, "Avatar model directory not configured (set it via Settings).");
            var s = AvatarTypeService.TryCreate(modelDir, out string? error);
            return (s, error);
        });
        _avatarClassifier = avatarClassifier;
        ClassifyAvatarsCommand.RaiseCanExecuteChanged();
        if (_avatarClassifier is null)
        {
            StatusMessage = $"Avatar classifier unavailable: {avatarError}";
        }

        // Optional, unlike every other model here it's not gated behind CanExecute on any
        // command - it's not configured means Classify Avatars just keeps its original
        // whole-photo-only behavior (see ClassifyAvatarsAsync), not "unavailable".
        var (avatarBodyDetector, _) = await Task.Run(() =>
        {
            string? modelDir = ResolveAvatarBodyModelDir();
            if (modelDir is null) return (null, (string?)null);
            var d = AvatarBodyDetectionService.TryCreate(modelDir, out string? error);
            return (d, error);
        });
        _avatarBodyDetector = avatarBodyDetector;

        var (faceDetector, faceDetectorError) = await Task.Run(() =>
        {
            string? modelDir = ResolveFaceDetectionModelDir();
            if (modelDir is null) return (null, "Face detection model directory not configured (set it via Settings).");
            var d = FaceDetectionService.TryCreate(modelDir, out string? error);
            return (d, error);
        });
        _faceDetector = faceDetector;
        if (_faceDetector is null)
        {
            StatusMessage = $"Face detector unavailable: {faceDetectorError}";
        }
        ScanFacesCommand.RaiseCanExecuteChanged();

        var (profileLookup, profileLookupError) = await Task.Run(() =>
        {
            var s = VrcxProfileLookupService.TryCreate(out string? error);
            return (s, error);
        });
        _profileLookup = profileLookup;
        if (_profileLookup is null)
        {
            StatusMessage = $"VRCX profile-picture bootstrap unavailable: {profileLookupError}";
        }
        _selfUserId = _profileLookup?.GetSelf()?.UserId;
        CanOpenBestPhotos = true;
        OnPropertyChanged(nameof(CanFilterOwnPhotosOnly));

        var (ccipEmbedder, ccipError) = await Task.Run(() =>
        {
            string? modelDir = ResolveCcipModelDir();
            if (modelDir is null) return (null, "CCIP model directory not configured (set it via Settings).");
            var s = CcipEmbeddingService.TryCreate(modelDir, out string? error);
            return (s, error);
        });
        _ccipEmbedder = ccipEmbedder;
        SuggestFacesCommand.RaiseCanExecuteChanged();
        if (_ccipEmbedder is null)
        {
            StatusMessage = $"Face-matching unavailable: {ccipError}";
        }

        await LoadQrCodesAsync();
        _watchReady = true;
        WatchLibraries();
    }

    private long _quotaUsed;
    private long _quotaTotal;
    private bool _hasQuota;
    private bool _quotaIsEstimate;

    /// <summary>null until the first successful quota fetch (hides the display entirely rather
    /// than showing "0 / 0" before login). The "~" prefix marks UploadSelectedAsync's running
    /// local estimate (each photo's own resized upload size added as it completes) - replaced
    /// with the real server-reported value once RefreshQuotaAsync runs again after the batch, or
    /// after login/re-login.</summary>
    public string? QuotaDisplay => _hasQuota
        ? $"{(_quotaIsEstimate ? "~" : "")}{FormatBytes(_quotaUsed)} / {FormatBytes(_quotaTotal)}"
        : null;

    private static string FormatBytes(long bytes)
    {
        double gb = bytes / 1024.0 / 1024.0 / 1024.0;
        if (gb >= 1) return $"{gb:0.#} GB";
        return $"{bytes / 1024.0 / 1024.0:0.#} MB";
    }

    /// <summary>Fetches the real, authoritative quota from VRCDN - called after login/re-login
    /// and before/after an upload batch. Best-effort: a failure just leaves the last known
    /// value (or the display hidden, if there's never been a successful fetch) rather than
    /// erroring out anything that called it.</summary>
    private async Task RefreshQuotaAsync()
    {
        var api = _api;
        if (api is null) return;
        try
        {
            var quota = await api.GetQuotaAsync();
            _quotaUsed = quota.QuotaUsed;
            _quotaTotal = quota.Quota;
            _hasQuota = true;
            _quotaIsEstimate = false;
            OnPropertyChanged(nameof(QuotaDisplay));
        }
        catch (VrcdnSessionExpiredException ex)
        {
            // The first call after startup is this one, so an expired saved session is renewed now.
            NoteVrcdnException(ex);
        }
        catch
        {
            // Best-effort - offline/expired-session/etc. Not worth surfacing as an error for a
            // purely informational display.
        }
    }

    private void TryAutoLogin()
    {
        try
        {
            string? cookie = _credentials.LoadCookie(null);
            if (cookie is not null)
            {
                _api = new VrcdnApiClient(cookie);
                IsSessionExpired = false;
                StartSessionKeepAlive();
                StatusMessage = "Logged in (restored session).";
                RaiseSelectionDependentCommands();
                _ = RefreshQuotaAsync();
            }
        }
        catch (InvalidOperationException)
        {
            StatusMessage = "Saved session is password-protected. Click Login to unlock.";
        }
    }

    private async Task LoginAsync()
    {
        var window = new LoginWindow();
        bool? result = window.ShowDialog();
        if (result != true || window.SessionCookie is null)
        {
            StatusMessage = "Login cancelled.";
            return;
        }

        _credentials.SaveCookie(window.SessionCookie, null);
        _api = new VrcdnApiClient(window.SessionCookie);
        IsSessionExpired = false;
        StartSessionKeepAlive();
        StatusMessage = "Logged in.";
        RecordActionSuccess("Login", nameof(LoginTooltip));
        RaiseSelectionDependentCommands();
        await RefreshQuotaAsync();
    }

    /// <summary>Registers a photo with the library and wires its selection changes through
    /// to the Upload/Remove commands' CanExecute, so those buttons stay disabled until
    /// there's actually something selected they'd act on.</summary>
    private void AddPhoto(PhotoViewModel vm)
    {
        vm.SelectionChanged += (_, _) => RaiseSelectionDependentCommands();
        vm.PrintCropBlocked += (_, _) =>
        {
            StatusMessage = $"{vm.FileName} looks like a VRChat Print - run Crop Print Borders on it before cropping/uploading.";
        };
        _allPhotos.Add(vm);
    }

    /// <summary>A Selected+Uploaded photo is upload-eligible too when its crop has diverged from
    /// what's actually live (HasPendingCropEdit) - see PhotoViewModel.PrepareForReupload's doc
    /// comment.</summary>
    private bool CanUploadSelected() =>
        !_vrcdnBusy && _api is not null && _allPhotos.Any(p => p.Selected && (p.RemoteStatus != RemoteStatus.Uploaded || p.HasPendingCropEdit));

    private bool CanRemoveFromVrcdn() =>
        !_vrcdnBusy && _api is not null && _allPhotos.Any(p => p.Selected && p.RemoteStatus == RemoteStatus.Uploaded);

    /// <summary>Called from MainWindow's Closing handler - lets an in-progress Scan Library
    /// stop starting new file work promptly instead of continuing to churn as the app exits.</summary>
    public void RequestShutdown()
    {
        _shutdownCts.Cancel();
        _newPhotos?.Dispose();
        _sessionKeepAliveTimer?.Dispose();
        StopControlServer();
    }

    private void RaiseSelectionDependentCommands()
    {
        UploadSelectedCommand.RaiseCanExecuteChanged();
        RemoveFromVrcdnCommand.RaiseCanExecuteChanged();
        DeselectAllCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(DeselectButtonText));
        NotifyPublishPanel();
    }

    /// <summary>Result of the background-thread probe for one file - kept free of any
    /// PhotoViewModel/Model references, since those are only ever touched back on the UI
    /// thread once this returns.</summary>
    private record ScanProbeResult(VrcxPhotoMetadata? Metadata, int? Width, int? Height);

    private Task ScanLibraryAsync() => ScanLibraryAsync(onlyLibraryId: null);

    /// <summary>Public entry point for Settings' per-row "Scan now" button - scans exactly one
    /// library (local folder or Discord channel) instead of every configured one. Shares every
    /// bit of the normal scan's logic (upsert, Discord sync, cache eviction, grid refresh,
    /// finalization tail) by filtering allLibraries down to one row before anything else runs -
    /// nothing downstream needs to know it's a single-library scan.</summary>
    public Task ScanSingleLibraryAsync(long libraryId) => ScanLibraryAsync(libraryId);

    private async Task ScanLibraryAsync(long? onlyLibraryId)
    {
        try { await _scanGate.WaitAsync(_shutdownCts.Token); }
        catch (OperationCanceledException) { return; }
        int before = _allPhotos.Count;
        try { await ScanLibrariesAsync(onlyLibraryId); }
        finally { _scanGate.Release(); }
        if (_shutdownCts.IsCancellationRequested) return;
        WatchLibraries(); // a first scan, or a drive that is back
        _ = CheckNewForQrCodesAsync(_allPhotos.Skip(before).ToList());
    }

    private async Task ScanLibrariesAsync(long? onlyLibraryId)
    {
        var token = _shutdownCts.Token;
        var allLibraries = _libraries.GetAll();
        if (onlyLibraryId is long id) allLibraries = allLibraries.Where(l => l.Id == id).ToList();
        // A disabled library (Settings > Library tab) is meant to be fully paused, including
        // from scanning - applies even to the single-library "Scan now" button above, so
        // toggling Enabled off and clicking Scan now on the same row is a silent no-op rather
        // than a contradiction.
        allLibraries = allLibraries.Where(l => l.Enabled).ToList();

        var localFolderLibraries = allLibraries.Where(l => l.Type == LibraryType.LocalFolder).ToList();
        StatusMessage = "Scanning library...";

        int totalLocalFiles = 0;
        foreach (var library in localFolderLibraries)
        {
            if (library.LocalPath is null) continue;
            totalLocalFiles += await ScanLocalFolderLibraryAsync(library.Id, library.LocalPath, token);
            if (token.IsCancellationRequested) return;
        }

        // Discord sync is a graceful no-op when there's nothing to sync or no bot token is
        // configured yet - Settings' Discord setup is optional, so Scan Library must keep
        // working for local-only libraries whether or not it's been done.
        var discordLibraries = allLibraries.Where(l => l.Type == LibraryType.DiscordChannel).ToList();
        if (discordLibraries.Count > 0)
        {
            string? botToken = _credentials.LoadDiscordBotToken();
            if (botToken is not null)
            {
                using var discordClient = new DiscordApiClient(botToken);
                var progress = new Progress<string>(msg => StatusMessage = msg);
                foreach (var library in discordLibraries)
                {
                    try
                    {
                        var newPhotoIds = await DiscordLibraryService.SyncChannelAsync(library, discordClient, _repo, _libraries, progress, token);
                        // SyncChannelAsync only writes new Photo rows to the DB - nothing else
                        // adds them to _allPhotos (what RebuildRows/the UI grid actually reads
                        // from), so without this a successful Discord sync would show nothing
                        // new in the grid until an app restart. Mirrors ScanLocalFolderLibraryAsync's
                        // own AddPhoto call for each new local file.
                        foreach (long photoId in newPhotoIds)
                        {
                            if (_repo.GetById(photoId) is Photo newPhoto)
                            {
                                AddPhoto(new PhotoViewModel(newPhoto, _repo, _libraries));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // One library's sync failure (bad token scope, deleted channel, network
                        // blip) shouldn't abort the rest of the scan - local folders above already
                        // ran, and other Discord libraries below still deserve a chance.
                        StatusMessage = $"Discord sync failed for {library.DisplayName}: {ex.Message}";
                    }
                    if (token.IsCancellationRequested) return;
                }
            }

            // Reclaim cached Discord full-size originals once the configured cap is exceeded
            // (Settings' Discord cache slider - see SettingsKeys.DiscordCacheSizeLimitGb). Runs
            // whenever there are Discord libraries at all - not just when botToken is set above -
            // since a cache built up in an earlier session (when a token was configured) can
            // still be over cap even if this session has no token to sync with.
            // EnforceCacheLimitAsync is already a safe no-op when under the cap, so this doesn't
            // need its own "actually over the limit" check. A failed eviction pass (locked file,
            // disk hiccup) shouldn't abort the scan that already completed successfully above.
            try
            {
                double limitGb = _repo.GetDoubleSetting(SettingsKeys.DiscordCacheSizeLimitGb, 5);
                long limitBytes = (long)(limitGb * 1024 * 1024 * 1024);
                await _discordCache.EnforceCacheLimitAsync(_repo, limitBytes);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Discord cache eviction failed: {ex.Message}";
            }
        }

        // Finalization tail - runs exactly once per full ScanLibraryAsync call (covering every
        // local-folder AND Discord library just scanned above), not once per library. Previously
        // lived at the end of ScanLocalFolderLibraryAsync (per-local-folder), which was correct
        // back when that was the only kind of library, but would have run it once per folder
        // (and never after a Discord sync) once multi-library support landed.
        //
        // RebuildRows() here picks up any newly-synced Discord photos just added to _allPhotos
        // above - ScanLocalFolderLibraryAsync already rebuilds incrementally as it goes (see its
        // own per-chunk RebuildRows() call), so this is a harmless redundant call for the
        // local-folder case but the only one for a Discord-only scan.
        RebuildRows();
        ApplyPlayerCounts();
        StatusMessage = $"Scan complete: {totalLocalFiles} photos.";
        RecordActionSuccess(RescanSuggestion.ScanActionKey, nameof(ScanLibraryTooltip));
        RefreshRescanSuggestion();
        // Unlocks the 4 buttons gated on ScanLibrary having run at least once, and refreshes
        // their tooltips so the "Run Scan Library first." note disappears immediately instead
        // of only on the next hover after WPF's own requery happens to fire.
        ScanFacesCommand.RaiseCanExecuteChanged();
        ClassifyPhotosCommand.RaiseCanExecuteChanged();
        ClassifyAvatarsCommand.RaiseCanExecuteChanged();
        CrossReferenceGamelogCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ScanFacesTooltip));
        OnPropertyChanged(nameof(ClassifyPhotosTooltip));
        OnPropertyChanged(nameof(ClassifyAvatarsTooltip));
        OnPropertyChanged(nameof(CrossReferenceGamelogTooltip));
    }

    /// <summary>Scans one local-folder library's root - exactly the same enumerate/upsert/
    /// metadata-probe logic ScanLibraryAsync used to run against a single hardcoded root,
    /// now parameterized so it works identically for every configured local folder. New photos
    /// are tagged with libraryId so they show up correctly filtered/grouped by library later.
    /// Returns the number of image files found under root, so the outer ScanLibraryAsync can
    /// report a combined total across every local-folder library once, instead of this method
    /// reporting (and finalizing) once per folder.</summary>
    private async Task<int> ScanLocalFolderLibraryAsync(long libraryId, string root, CancellationToken token)
    {
        List<string> files;
        try
        {
            files = await Task.Run(() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .ToList(), token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Scan cancelled.";
            return 0;
        }
        catch (DirectoryNotFoundException)
        {
            StatusMessage = $"Library folder not found: {root}";
            return 0;
        }

        // Photos scanned by an older reader get one more look for an author (see PngMetadataReader.Version).
        string readerVersionKey = SettingsKeys.MetadataReaderVersionPrefix + libraryId;
        bool recheckAuthors = _repo.GetDoubleSetting(readerVersionKey, 1) < PngMetadataReader.Version;

        int processed = 0;
        foreach (var chunk in Chunk(files, 25))
        {
            if (token.IsCancellationRequested) { StatusMessage = "Scan cancelled."; return processed; }

            foreach (var path in chunk)
            {
                if (!await ScanFileAsync(libraryId, path, recheckAuthors, token)) return processed;
            }
            processed += chunk.Count;
            StatusMessage = $"Scanning... {processed}/{files.Count}";
            RebuildRows();
        }

        if (recheckAuthors) _repo.SetDoubleSetting(readerVersionKey, PngMetadataReader.Version);
        return files.Count;
    }

    /// <summary>Adds one file to the library, or completes what is still missing of a known one: metadata, size, thumbnail.
    /// False when the app is closing.</summary>
    private async Task<bool> ScanFileAsync(long libraryId, string path, bool recheckAuthors, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return true; // deleted since the scan started
        long id = _repo.UpsertLocalFile(path, info.Length, info.LastWriteTimeUtc.ToOADate(), libraryId);

        var existing = _allPhotos.FirstOrDefault(p => p.Model.LocalPath == path);
        if (existing is null)
        {
            var model = new Photo { Id = id, LocalPath = path, FileSize = info.Length, Mtime = info.LastWriteTimeUtc.ToOADate(), LibraryId = libraryId };
            existing = new PhotoViewModel(model, _repo, _libraries);
            AddPhoto(existing);
            KeepOutOfGalleries(existing);
        }

        // Re-checks photos that previously found real metadata but predate the
        // AuthorId/PhotoPlayer columns (a one-time backfill) - skips photos already
        // confirmed to have none, since re-parsing those files would be pure waste.
        bool firstMetadataScan = !existing.Model.MetadataScanned;
        bool needsMetadataScan = firstMetadataScan
            || (recheckAuthors && existing.Model.AuthorId is null)
            || (existing.Model.AuthorDisplayName is not null && existing.Model.AuthorId is null)
            || (existing.Model.WorldName is not null && existing.Model.WorldId is null);
        bool needsDimensions = existing.Model.Width is null;

        if (needsMetadataScan || needsDimensions)
        {
            ScanProbeResult probe;
            try
            {
                // The actual file I/O and PNG/bitmap parsing runs off the UI thread -
                // this is what previously made Scan Library freeze the window, since
                // only thumbnail generation was ever backgrounded.
                probe = await Task.Run(() =>
                {
                    var meta = needsMetadataScan ? PngMetadataReader.TryRead(path) : null;
                    int? w = null, h = null;
                    if (needsDimensions)
                    {
                        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                            new Uri(path), System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                            System.Windows.Media.Imaging.BitmapCacheOption.None);
                        w = decoder.Frames[0].PixelWidth;
                        h = decoder.Frames[0].PixelHeight;
                    }
                    return new ScanProbeResult(meta, w, h);
                }, token);
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Scan cancelled.";
                return false;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Couldn't scan {Path.GetFileName(path)}: {ex.Message}";
                probe = new ScanProbeResult(null, null, null);
            }

            // A repeated scan that finds nothing keeps what is there, like a world name from the gamelog.
            if (needsMetadataScan && (firstMetadataScan || probe.Metadata is not null))
            {
                var meta = probe.Metadata;
                var players = meta?.Players?.Select(p => (p.Id, p.DisplayName));
                _repo.SetVrcxMetadata(id, meta?.Author?.Id, meta?.Author?.DisplayName, meta?.World?.Name, meta?.World?.Id, players);
                existing.Model.MetadataScanned = true;
                existing.Model.AuthorId = meta?.Author?.Id;
                existing.Model.AuthorDisplayName = meta?.Author?.DisplayName;
                if (meta?.World is { } world)
                    (existing.Model.WorldName, existing.Model.WorldId, existing.Model.WorldNameInferred) = (world.Name, world.Id, false);
                existing.NotifyMetadataChanged();
            }

            if (needsDimensions && probe.Width is int w2 && probe.Height is int h2)
            {
                _repo.SetImageDimensions(id, w2, h2);
                existing.Model.Width = w2;
                existing.Model.Height = h2;
            }
        }

        if (!existing.Model.HasThumbnail)
        {
            try
            {
                byte[] thumbnail = await _thumbnails.GenerateThumbnailAsync(path, token);
                _repo.SetThumbnail(id, thumbnail);
                existing.Model.HasThumbnail = true;
                existing.NotifyThumbnailReady();
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "Scan cancelled.";
                return false;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Thumbnail failed for {Path.GetFileName(path)}: {ex.Message}";
            }
        }
        return true;
    }

    /// <summary>A photo is eligible for a batch operation (Detect Faces, Classify Avatars,
    /// Suggest Faces, Classify Ratings) if it's a local-folder photo (always available), an
    /// already-cached Discord photo, or an uncached Discord photo whose library has explicitly
    /// opted into auto-downloading originals during scans - see the design spec's "Batch-feature
    /// toggle" section for why this defaults to false.</summary>
    /// <summary>librariesById is built once per caller (see GetLibrariesById) and passed
    /// through rather than looked up per-photo here - this runs inside a .Where(...) over
    /// potentially the whole library, and a per-photo _libraries.GetById DB round-trip would
    /// turn an O(n) filter into effectively O(n) DB calls (same "avoid the per-item lookup"
    /// fix already applied to GetFilteredSortedPhotos' disabled-library check).</summary>
    private static bool IsEligibleForBatchOperation(Photo photo, Dictionary<long, Library> librariesById)
    {
        if (!librariesById.TryGetValue(photo.LibraryId, out var library) || !library.Enabled) return false;
        if (photo.RemoteSourceId is null) return true; // local-folder photo
        if (photo.LocalPath is not null) return true; // already cached
        return library.AutoDownloadOriginals;
    }

    private Dictionary<long, Library> GetLibrariesById() => _libraries.GetAll().ToDictionary(l => l.Id);

    private async Task ScanFacesAsync()
    {
        if (_faceDetector is null)
        {
            StatusMessage = "Face detector not available.";
            return;
        }

        StatusMessage = "Scanning for faces...";
        var librariesById = GetLibrariesById();
        var photos = _allPhotos.Where(p => IsEligibleForBatchOperation(p.Model, librariesById)).ToList();
        // A fully-resolved photo (already scanned, and every detection it found is now tagged,
        // marked <unknown>, or deleted - e.g. via TagFacesWindow's "All tagged" button) has
        // nothing left for the detector to find, so re-running it there is wasted ML inference.
        // Opt-out via Settings (SkipResolvedPhotosOnFaceScan) for a deliberate full rescan, e.g.
        // after swapping in a better detector model.
        if (_repo.GetBoolSetting(SettingsKeys.SkipResolvedPhotosOnFaceScan, true))
        {
            var unresolvedIds = _faces.GetPhotoIdsWithUnresolvedFaces();
            photos = photos.Where(p => !p.Model.FacesScanned || unresolvedIds.Contains(p.Model.Id)).ToList();
        }

        int processed = 0, totalExisting = 0, totalNew = 0, totalRemoved = 0;
        foreach (var vm in photos)
        {
            try
            {
                string localPath = await _photoSourceResolver.ResolveLocalPathAsync(vm.Model);
                var faces = await Task.Run(() => _faceDetector.DetectFaces(localPath));
                var result = _faces.InsertDetectedFaces(vm.Model.Id, faces);
                _repo.SetFacesScanned(vm.Model.Id);
                vm.Model.FacesScanned = true;
                totalExisting += result.Existing;
                totalNew += result.New;
                totalRemoved += result.Removed;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Face detection failed for {vm.FileName}: {ex.Message}";
            }

            processed++;
            if (processed % 25 == 0 || processed == photos.Count)
            {
                StatusMessage = $"Scanning for faces... {processed}/{photos.Count} photos, {totalNew} new, {totalExisting} existing so far";
            }
        }

        ApplyFaceCounts();
        // Existing = already-reviewed (or still-unreviewed but re-found) faces left untouched;
        // New = fresh detections actually inserted; Removed = stale, never-reviewed boxes an
        // earlier, less accurate pass left behind that this pass no longer found anywhere - see
        // FaceRepository.InsertDetectedFaces's FaceInsertResult doc comment.
        StatusMessage = $"Face scan complete: {totalNew} new faces, {totalExisting} existing across {photos.Count} photos"
            + (totalRemoved > 0 ? $" ({totalRemoved} stale untagged boxes removed)." : ".");
        RecordActionSuccess("DetectFaces", nameof(ScanFacesTooltip));
        SuggestFacesCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(SuggestFacesTooltip));
    }

    /// <summary>
    /// Fallback for photos missing VRCX-embedded data - player list and/or world name - by
    /// cross-referencing the local VRCX account's own gamelog instead. See
    /// GamelogCorrelationService and
    /// docs/superpowers/specs/2026-08-01-gamelog-player-inference-design.md (players) and
    /// docs/superpowers/specs/2026-08-02-gamelog-world-and-avatar-backfill-design.md (world).
    /// Deliberately opt-in via its own button rather than folded into Scan Library: it depends
    /// on this account's gamelog actually covering the photo's capture time, which won't always
    /// be true (VRCX closed, a gap in the log, a photo from before this account's records
    /// start), so it shouldn't run silently as part of the normal scan.
    /// </summary>
    private async Task CrossReferenceGamelogAsync()
    {
        using var gamelog = GamelogCorrelationService.TryCreate(out string? gamelogError);
        if (gamelog is null)
        {
            StatusMessage = $"Gamelog cross-reference unavailable: {gamelogError}";
            return;
        }

        var missingPlayerIds = _repo.GetPhotoIdsMissingPlayerData();
        // Both sets feed the same TryGetWorld lookup below - GetPhotoIdsMissingWorldName covers
        // photos with no world name at all, GetPhotoIdsNeedingWorldIdBackfill covers photos
        // already gamelog-inferred before world_id was read from VRCX (see its doc comment) and
        // just need the id filled in.
        var missingWorldIds = _repo.GetPhotoIdsMissingWorldName().Union(_repo.GetPhotoIdsNeedingWorldIdBackfill()).ToHashSet();
        var missingIds = missingPlayerIds.Union(missingWorldIds).ToHashSet();
        var candidates = _allPhotos.Where(p => missingIds.Contains(p.Model.Id)).ToList();

        StatusMessage = "Cross-referencing gamelog...";
        int processed = 0, matched = 0;
        foreach (var vm in candidates)
        {
            // Discord photos have LocalPath == null (they're never player/world-scanned locally,
            // so nothing skips them upstream) - TryParseCaptureTime does Path.GetFileName
            // internally, which throws on a null path, so skip them explicitly instead.
            if (vm.Model.LocalPath is not null
                && GamelogCorrelationService.TryParseCaptureTime(vm.Model.LocalPath) is DateTime time)
            {
                bool matchedAnything = false;

                if (missingPlayerIds.Contains(vm.Model.Id))
                {
                    var players = await Task.Run(() => gamelog.FindPresentPlayers(time));
                    if (players is { Count: > 0 })
                    {
                        _repo.InsertGamelogInferredPlayers(vm.Model.Id, players);
                        matchedAnything = true;
                    }
                }

                if (missingWorldIds.Contains(vm.Model.Id))
                {
                    var world = await Task.Run(() => gamelog.TryGetWorld(time));
                    if (world is not null)
                    {
                        _repo.SetWorldNameInferred(vm.Model.Id, world.Value.WorldName, world.Value.WorldId);
                        vm.Model.WorldName = world.Value.WorldName;
                        vm.Model.WorldId = world.Value.WorldId;
                        vm.Model.WorldNameInferred = true;
                        matchedAnything = true;
                    }
                }

                if (matchedAnything)
                {
                    matched++;
                    vm.NotifyMetadataChanged();
                }
            }

            processed++;
            if (processed % 25 == 0 || processed == candidates.Count)
            {
                StatusMessage = $"Cross-referencing gamelog... {processed}/{candidates.Count} photos, {matched} matched so far";
            }
        }

        ApplyPlayerCounts();
        StatusMessage = $"Gamelog cross-reference done: {matched}/{candidates.Count} photos matched (players and/or world name).";
        RecordActionSuccess("CrossReferenceGamelog", nameof(CrossReferenceGamelogTooltip));
    }

    /// <summary>
    /// Refreshes the permanent known-VRC-user cache (see KnownVrcUser) from VRCX's friends
    /// list and gamelog history, and captures any new name-history aliases (see VrcUserAlias) -
    /// both used to be done automatically every time Tag Faces opened, which a real slowness
    /// report traced to VRCX's gamelog table: it only grows, has no natural size bound, and
    /// this account's has reached thousands of distinct players, making that automatic refresh
    /// the single biggest chunk of a ~1s Tag Faces open time. Moved here as an explicit action
    /// instead - Tag Faces itself now just reads whatever this cache already has, so its
    /// freshness depends on running this periodically rather than being guaranteed current
    /// every time. Runs the DB/VRCX work off the UI thread, same shape as
    /// CrossReferenceGamelogAsync above.
    /// </summary>
    private async Task SyncVrcPlayerDataAsync()
    {
        if (_profileLookup is null)
        {
            StatusMessage = "VRC player sync unavailable - VRCX not found.";
            return;
        }

        StatusMessage = "Syncing VRC player data from VRCX...";
        int knownUserCount = await Task.Run(() =>
        {
            var friends = _profileLookup.GetFriends();
            var gamelogSeen = _profileLookup.GetGamelogSeenPlayers();
            if (_profileLookup.GetSelf() is (string selfId, string selfName))
            {
                friends.Insert(0, (selfId, selfName));
            }
            var knownUsers = _faces.UpsertKnownVrcUsersAndGetAll(friends.Concat(gamelogSeen));

            // Same alias auto-capture this used to do inline in TagFacesWindow's constructor -
            // filters out whatever's already the current/latest name for that user, so a
            // person's own current name never shows up as its own alias.
            var currentNames = friends.Concat(gamelogSeen).Concat(knownUsers)
                .GroupBy(p => p.UserId)
                .ToDictionary(g => g.Key, g => g.First().DisplayName);
            var historyCandidates = _profileLookup.GetFriendRenameHistory()
                .Concat(_profileLookup.GetGamelogNameHistory())
                .Where(c => !currentNames.TryGetValue(c.UserId, out var current)
                    || !string.Equals(current, c.Alias, StringComparison.Ordinal));
            _faces.CaptureAliasesFromHistory(historyCandidates);

            return knownUsers.Count;
        });

        StatusMessage = $"VRC player data synced: {knownUserCount} known players cached.";
        RecordActionSuccess("SyncVrcPlayerData", nameof(SyncVrcPlayerDataTooltip));
    }

    /// <summary>Builds the two dictionaries FaceSuggestionService.RunAsync needs - shared by
    /// SuggestFacesAsync's own (unscoped) full-library run and GetPhotoPathsAndAvatarTypesAsync's
    /// build for Tag Faces' incremental "refresh what's in view" banner (RunAsync's scopedPhotoIds
    /// narrows things further inside RunAsync itself, not these).
    ///
    /// FaceSuggestionService.RunAsync has no PhotoSourceResolver of its own - it just reads
    /// whatever path pathById gives it - so this is the one place that both gates ineligible
    /// Discord photos (see IsEligibleForBatchOperation) AND actually downloads an eligible-but-
    /// not-yet-cached one before the embedding loop tries to read its bytes. An ineligible photo
    /// simply gets no dictionary entry at all: RunAsync's embedding loop does
    /// `if (!pathByPhotoId.TryGetValue(...)) return;` per face, so a missing entry is a silent,
    /// clean skip rather than a caught exception from a null/missing path.
    ///
    /// Resolving (and thus downloading) is restricted to photos actually needing an embedding
    /// right now (needingEmbeddingPhotoIds) rather than every eligible-but-uncached Discord photo
    /// in the library, so this doesn't pay for a download nobody's about to use. This duplicates
    /// RunAsync's own GetDetectedFacesWithoutEmbedding(scopedPhotoIds: null) query - an accepted,
    /// cheap redundancy, same as TagFacesWindow's own separate count of the same query for its
    /// refresh banner.</summary>
    private async Task<(Dictionary<long, string> PathByPhotoId, Dictionary<long, string?> AvatarTypeByPhotoId)> BuildFaceSuggestionInputsAsync()
    {
        var needingEmbeddingPhotoIds = _faces.GetDetectedFacesWithoutEmbedding()
            .Select(f => f.PhotoId).ToHashSet();
        var librariesById = GetLibrariesById();
        var pathById = new Dictionary<long, string>();
        foreach (var vm in _allPhotos)
        {
            if (!IsEligibleForBatchOperation(vm.Model, librariesById)) continue;
            if (vm.Model.LocalPath is not null) { pathById[vm.Model.Id] = vm.Model.LocalPath; continue; }
            if (!needingEmbeddingPhotoIds.Contains(vm.Model.Id)) continue; // no unembedded face - no I/O needed
            try
            {
                pathById[vm.Model.Id] = await _photoSourceResolver.ResolveLocalPathAsync(vm.Model);
            }
            catch (Exception ex)
            {
                StatusMessage = $"Resolve failed for photo {vm.Model.Id}: {ex.Message}";
            }
        }

        var avatarTypeByPhotoId = _allPhotos.ToDictionary(p => p.Model.Id, p => p.Model.AvatarType);
        return (pathById, avatarTypeByPhotoId);
    }

    private async Task SuggestFacesAsync()
    {
        if (_ccipEmbedder is null) { StatusMessage = "CCIP face-matching model not available."; return; }

        var (pathById, avatarTypeByPhotoId) = await BuildFaceSuggestionInputsAsync();
        PhotoRepository? eliminationRepo = _repo.GetBoolSetting(SettingsKeys.EnableExifElimination, true) ? _repo : null;
        var result = await FaceSuggestionService.RunAsync(
            _faces, _ccipEmbedder, pathById, avatarTypeByPhotoId, msg => StatusMessage = msg,
            photos: eliminationRepo);

        string exifPart = result.ExifEliminations > 0
            ? $" {result.ExifEliminations} identified by VRCX-presence elimination."
            : "";

        // Elimination can succeed with zero CCIP-eligible people (it needs no reference photos
        // at all - see FaceSuggestionService.RunAsync's doc comment), so this no longer bails
        // out to a flatly discouraging message when that's the only thing that happened.
        if (result.NoEligiblePeople)
        {
            StatusMessage = result.ExifEliminations > 0
                ? $"Suggest Faces done:{exifPart} No registered person has enough reference photos yet for CCIP matching (need >= {FaceMatcher.MinReferenceEmbeddings})."
                : $"No registered person has enough reference photos yet (need >= {FaceMatcher.MinReferenceEmbeddings}: profile picture + confirmed tags combined).";
            return;
        }

        StatusMessage = $"Suggest Faces done: {result.Embedded} embeddings computed, {result.Suggested} new suggestions across {result.EligiblePeople} eligible people"
            + (result.EliminationsApplied > 0 ? $" ({result.EliminationsApplied} faces had a candidate eliminated - already confirmed elsewhere in the same photo)." : ".")
            + exifPart;
        RecordActionSuccess("SuggestFaces", nameof(SuggestFacesTooltip));
    }

    /// <summary>Rebuilds the player-filter dropdown from the current library state - called
    /// once at startup and again after the Tag Faces window closes, so newly-tagged people
    /// show their current tag/photo counts without needing a full app restart.</summary>
    public void RefreshPlayerFilterOptions()
    {
        var taggedCounts = _faces.GetTaggedUserTagCounts();
        var presentCounts = _repo.GetPresentPhotoCountsByUser();

        // "(tagged/in-photos)" - confirmed face tags vs. total photos they're present in
        // (PhotoPlayers or as author - see GetPresentPhotoCountsByUser). Every VRCX-sourced
        // player here has at least one PhotoPlayers row (that's how GetDistinctPlayers found
        // them), so the second number is never 0; the first commonly is, for anyone not yet
        // tagged.
        var vrcxPlayers = _repo.GetDistinctPlayers().Select(p =>
            (Name: p.DisplayName, Option: new PlayerFilterOption(p.UserId, null,
                $"{p.DisplayName} ({taggedCounts.GetValueOrDefault(p.UserId)}/{presentCounts.GetValueOrDefault(p.UserId)})",
                taggedCounts.GetValueOrDefault(p.UserId) > 0, p.DisplayName)));

        // Manually-created people (typed in the Tag Faces "new person" box, no linked VRC id)
        // never show up in VRCX's own player data - mixed into the same sorted list (not
        // appended after) so they land next to their alphabetical neighbors, marked "(manual)"
        // so they're visually distinct until linked to a real VRC account (see
        // PlayerFilterOption.IsManual / ItemContainerStyle in the XAML). Always HasConfirmedTag:
        // true - a manual person only ever exists because of a confirmed tag in the first place.
        var manualPeople = _faces.GetAllPersons()
            .Where(p => p.VrcUserId is null)
            .Select(p => (Name: p.Name, Option: new PlayerFilterOption(null, p.Id, $"{p.Name} (manual)", true, p.Name)));

        var options = new List<PlayerFilterOption> { AllPlayersOption };
        options.AddRange(vrcxPlayers.Concat(manualPeople)
            .OrderBy(x => NaturalSortKey(x.Name), StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Option));
        PlayerFilterOptions = options;
    }

    /// <summary>Rebuilds PlayerFilterCriteria from the previous session's saved rows (see
    /// SaveFilterState for the format) - called once at startup, after RefreshPlayerFilterOptions
    /// so each saved (VrcUserId or PersonId) has a real PlayerFilterOption to match against
    /// (matching against a placeholder object built before that list exists would show the
    /// right filter behavior but the wrong/stale display text and tagged-count in the UI). A
    /// saved id that no longer resolves to anything current (the person was deleted, or this is
    /// a stale value from a much older session) is silently dropped rather than left as a
    /// broken row - same "just don't restore what doesn't fit" approach as RestoreWindowBounds
    /// ignoring a 0x0 saved size.</summary>
    private void RestorePlayerFilterCriteria()
    {
        string? raw = _repo.GetStringSetting(SettingsKeys.PlayerFilterCriteria);
        if (string.IsNullOrEmpty(raw)) return;

        PlayerFilterCriteria.Clear();
        foreach (string entry in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = entry.Split(':', 3);
            if (fields.Length != 3) continue;
            bool exclude = fields[0] == "X";
            PlayerFilterOption? match = fields[1] switch
            {
                "U" => PlayerFilterOptions.FirstOrDefault(o => o.VrcUserId == fields[2]),
                "P" when long.TryParse(fields[2], out long personId) =>
                    PlayerFilterOptions.FirstOrDefault(o => o.PersonId == personId),
                _ => null,
            };
            if (match is null) continue;
            var row = NewPlayerFilterRow(match);
            row.Exclude = exclude;
            PlayerFilterCriteria.Add(row);
        }
        OnPlayerFilterCriteriaChanged();
    }

    /// <summary>Writes every filter/sort control's current value so the next launch can restore
    /// the exact same view (see MainWindow.SaveSessionState, which calls this alongside the
    /// window-bounds/thumbnail-size writes it already does). PlayerFilterCriteria needs its own
    /// serialization since it's a list, not a scalar: each non-empty row becomes
    /// "{X|I}:{U|P}:{id}" (Exclude-or-Include, VrcUserId-or-PersonId, the id itself), joined with
    /// "|" - e.g. "I:U:usr_abc123|X:P:42". The always-present trailing empty row (see
    /// EnsurePlayerFilterCriteriaShape) is skipped, same as RestorePlayerFilterCriteria skips
    /// anything that isn't exactly 3 fields.</summary>
    public void SaveFilterState()
    {
        _repo.SetStringSetting(SettingsKeys.RatingFilter, RatingFilter);
        _repo.SetStringSetting(SettingsKeys.StatusFilter, StatusFilter);
        _repo.SetStringSetting(SettingsKeys.UploadCropModeFilter, UploadCropModeFilter);
        _repo.SetStringSetting(SettingsKeys.AvatarTypeFilter, AvatarTypeFilter);
        _repo.SetStringSetting(SettingsKeys.FaceCountFilter, FaceCountFilter);
        _repo.SetStringSetting(SettingsKeys.PlayerCountFilter, PlayerCountFilter);
        _repo.SetDoubleSetting(SettingsKeys.MinSuggestionConfidence, MinSuggestionConfidence);
        _repo.SetStringSetting(SettingsKeys.SortOption, SortOption);
        _repo.SetBoolSetting(SettingsKeys.TaggedOnlyFilter, TaggedOnlyFilter);
        _repo.SetBoolSetting(SettingsKeys.OwnPhotosOnlyFilter, OwnPhotosOnlyFilter);

        string serializedCriteria = string.Join('|', PlayerFilterCriteria
            .Where(r => !r.IsEmpty)
            .Select(r => r.Option.VrcUserId is not null
                ? $"{(r.Exclude ? "X" : "I")}:U:{r.Option.VrcUserId}"
                : $"{(r.Exclude ? "X" : "I")}:P:{r.Option.PersonId}"));
        _repo.SetStringSetting(SettingsKeys.PlayerFilterCriteria, serializedCriteria);
    }

    /// <summary>
    /// Powers the Player filter's autocomplete box (MainWindow code-behind) - same matching
    /// behavior as the Tag Faces person picker: FuzzyNameSearch tolerates VRCX's stylized
    /// Unicode display names, and a match via a recorded alias (see VrcUserAlias) finds
    /// someone under a name they no longer go by, not just their current one. An empty query
    /// returns the full option list, matching a plain dropdown's "click to browse everything".
    /// While "Tagged only" is checked, untagged VRCX players are hidden from the suggestions too
    /// (not just from the resulting photo list) - picking one you can already see has zero
    /// confirmed tags would otherwise always show "nothing found" (found via a real report).
    /// </summary>
    public List<PlayerFilterOption> SearchPlayerFilterOptions(string query) =>
        SearchPlayerFilterOptions(query, TaggedOnlyFilter);

    /// <summary>taggedOnly decoupled from the checkbox for MCP name resolution, which must find
    /// a player whatever the UI's Tagged only state is.</summary>
    private List<PlayerFilterOption> SearchPlayerFilterOptions(string query, bool taggedOnly)
    {
        var candidates = taggedOnly ? PlayerFilterOptions.Where(o => o.HasConfirmedTag).ToList() : PlayerFilterOptions;
        if (string.IsNullOrWhiteSpace(query)) return candidates;

        var aliasesByUserId = _faces.GetAllAliasesGroupedByUser();
        return candidates.Where(o =>
            FuzzyNameSearch.Matches(o.DisplayText, query)
            || (o.VrcUserId is not null && aliasesByUserId.TryGetValue(o.VrcUserId, out var aliases)
                && aliases.Any(a => FuzzyNameSearch.Matches(a, query))))
            .ToList();
    }

    /// <summary>
    /// VRChat display names are full of decorative symbols, emoji, and stylized brackets
    /// (zero-width joiners, "★Aiko", "『Name』") - sorting on the raw string puts them in
    /// unicode-codepoint order, not where a human expects. Stripping everything but letters/
    /// digits before comparing sorts by what a person actually reads as the name; an
    /// all-symbol name (no letters/digits at all) falls back to the raw string so it still
    /// sorts somewhere stable instead of colliding with every other symbol-only name at "".
    /// </summary>
    private static string NaturalSortKey(string name)
    {
        var letters = name.Where(char.IsLetterOrDigit).ToArray();
        return letters.Length > 0 ? new string(letters) : name;
    }

    /// <summary>Pulls face counts in one bulk query and applies them to already-loaded
    /// PhotoViewModels - called after a scan, once at startup so counts from a previous scan
    /// are visible immediately without re-scanning, and after the Tag Faces window closes so
    /// the badge for the just-tagged photo updates without a full re-scan.</summary>
    public void ApplyFaceCounts()
    {
        var counts = _faces.GetFaceCountsByPhoto();
        foreach (var vm in _allPhotos)
        {
            var (total, tagged) = counts.GetValueOrDefault(vm.Model.Id, (0, 0));
            vm.DetectedFaceCount = total;
            vm.TaggedFaceCount = tagged;
        }
    }

    /// <summary>Pulls VRCX world-instance player counts in one bulk query - called after a
    /// library scan and once at startup, mirroring ApplyFaceCounts.</summary>
    private void ApplyPlayerCounts()
    {
        var counts = _repo.GetPlayerCountsByPhoto();
        foreach (var vm in _allPhotos)
        {
            vm.WorldPlayerCount = counts.GetValueOrDefault(vm.Model.Id, 0);
        }
    }

    /// <summary>
    /// Checks the path configured via the Settings window first, then a folder next to the
    /// exe (so a public build works for anyone who drops the model there), then the stable
    /// %LOCALAPPDATA% default (see DefaultModelPaths - works across app updates/packaging),
    /// falling back to the dev machine's path this was built against.
    /// </summary>
    private string ResolveWdTaggerModelDir()
    {
        string? configured = _repo.GetStringSetting(SettingsKeys.WdModelDir);
        if (configured is not null && Directory.Exists(configured)) return configured;

        string local = Path.Combine(AppContext.BaseDirectory, "wd14-model");
        if (Directory.Exists(local)) return local;

        if (Directory.Exists(DefaultModelPaths.WdTagger)) return DefaultModelPaths.WdTagger;

        return @"D:\AI-Tools\wd14-tagger\model";
    }

    private string? ResolveCcipModelDir()
    {
        string? configured = _repo.GetStringSetting(SettingsKeys.CcipModelDir);
        if (configured is not null && Directory.Exists(configured)) return configured;
        return Directory.Exists(DefaultModelPaths.Ccip) ? DefaultModelPaths.Ccip : null;
    }

    private string? ResolveFaceDetectionModelDir()
    {
        string? configured = _repo.GetStringSetting(SettingsKeys.FaceDetectionModelDir);
        if (configured is not null && Directory.Exists(configured)) return configured;
        return Directory.Exists(DefaultModelPaths.FaceDetection) ? DefaultModelPaths.FaceDetection : null;
    }

    private string? ResolveAvatarModelDir()
    {
        string? configured = _repo.GetStringSetting(SettingsKeys.AvatarModelDir);
        if (configured is not null && Directory.Exists(configured)) return configured;
        return Directory.Exists(DefaultModelPaths.Avatar) ? DefaultModelPaths.Avatar : null;
    }

    private string? ResolveAvatarBodyModelDir()
    {
        string? configured = _repo.GetStringSetting(SettingsKeys.AvatarBodyModelDir);
        if (configured is not null && Directory.Exists(configured)) return configured;
        return Directory.Exists(DefaultModelPaths.AvatarBodyDetection) ? DefaultModelPaths.AvatarBodyDetection : null;
    }

    /// <summary>
    /// Runs the WD14 classifier in-process for any photo that still has no rating.
    /// </summary>
    private async Task ClassifyPhotosAsync()
    {
        if (_tagger is null) { StatusMessage = "WD14 classifier not available."; return; }

        var librariesById = GetLibrariesById();
        var toClassify = _allPhotos.Where(p => (p.Rating is null || p.Model.UnsafeScore is null) && IsEligibleForBatchOperation(p.Model, librariesById)).ToList();
        if (toClassify.Count == 0) { StatusMessage = "Nothing to classify - every photo already has a rating."; return; }

        int done = 0;
        // Bounded to core count: the actual bottleneck is CPU-side preprocessing (image
        // decode + resize), not the GPU inference call itself - WdTaggerService serializes
        // its own session.Run() calls internally now (seeing concurrent Run() calls on a
        // DirectML session natively crash the process - see
        // feedback-onnx-directml-concurrency-crash memory), so it's safe to run several
        // photos' preprocessing concurrently here. Safe without explicit locking around the
        // UI-touching code below despite the concurrency: nothing here uses
        // ConfigureAwait(false), so every `await Task.Run(...)` resumes back on the UI
        // thread's captured SynchronizationContext - the WPF Dispatcher serializes those
        // resumptions, so the vm/_repo/StatusMessage/`done` updates never actually run at
        // the same instant even though several photos' heavy work overlaps in the pool.
        using var semaphore = new SemaphoreSlim(Environment.ProcessorCount);
        var tasks = toClassify.Select(async vm =>
        {
            await semaphore.WaitAsync();
            try
            {
                string localPath = await _photoSourceResolver.ResolveLocalPathAsync(vm.Model);
                // A photo that already has a rating keeps it - only its missing score is filled in.
                var (rating, score) = await Task.Run(() => _tagger.ClassifyRatingScored(localPath));
                vm.Model.Rating ??= rating;
                vm.Model.UnsafeScore = score;
                _repo.SetScannerRating(vm.Model.Id, rating, score);
                vm.NotifyRatingChanged();
            }
            catch (Exception ex)
            {
                StatusMessage = $"Classification failed for {vm.FileName}: {ex.Message}";
            }
            finally
            {
                semaphore.Release();
            }

            done++;
            if (done % 20 == 0 || done == toClassify.Count)
            {
                StatusMessage = $"Classifying... {done}/{toClassify.Count}";
            }
        });
        await Task.WhenAll(tasks);

        StatusMessage = $"Classified {done} photos.";
        RecordActionSuccess("ClassifyPhotos", nameof(ClassifyPhotosTooltip));
        RebuildRows();
    }

    /// <summary>Runs the avatar-type classifier in-process for any photo not yet classified
    /// (AvatarTypeConfidence is null) PLUS any photo previously scored "no confident match"
    /// (AvatarTypeConfidence set, AvatarType null) - Plan A's label set grows over time as its
    /// pipeline is re-run and republished, so a photo that missed against today's model is
    /// worth retrying once a bigger model is downloaded, not permanently skipped like
    /// ClassifyPhotosAsync's "already has a value" photos.
    ///
    /// What the classifier is actually shown is a crop, not the frame. Already-detected faces
    /// decide it: each becomes a head crop (Services.AvatarHeadCrop, which carries the
    /// measurement behind that choice - whole-frame classification scored 0/305 against a known
    /// ground truth where head crops scored 29). Only a photo with no detected face falls back
    /// to _avatarBodyDetector (optional - see its loading in InitializeAsync), and only a photo
    /// with neither is classified whole.
    ///
    /// Either way the count of located subjects decides where the result lands: 0-1 means one
    /// label on Photo.AvatarType, while 2+ means a real group shot - each subject gets
    /// classified on its own crop and written as its own AvatarRegion (auto-detected,
    /// unconfirmed - see AvatarRegionRepository.AddAutoDetectedRegion), same "review in Tag
    /// Faces" flow as a face suggestion. That photo's
    /// Photo.AvatarType is deliberately left alone (never set) in this case - a single whole-
    /// photo label would misrepresent a photo that's now known to have several different
    /// avatars, and GetPhotoIdsWithRegions is what actually prevents it from looking "still
    /// missing" and getting re-processed forever.</summary>
    private async Task ClassifyAvatarsAsync()
    {
        if (_avatarClassifier is null) { StatusMessage = "Avatar classifier not available."; return; }

        var missingIds = _repo.GetPhotoIdsMissingAvatarType();
        var retryIds = _repo.GetPhotoIdsWithNoConfidentMatch();
        var regionIds = _avatarRegions.GetPhotoIdsWithRegions();
        var librariesById = GetLibrariesById();
        var toClassify = _allPhotos.Where(p => (missingIds.Contains(p.Model.Id) || retryIds.Contains(p.Model.Id))
            && !regionIds.Contains(p.Model.Id) && IsEligibleForBatchOperation(p.Model, librariesById)).ToList();
        if (toClassify.Count == 0) { StatusMessage = "Nothing to classify - every photo already has an avatar-type result."; return; }

        // Loaded once for the whole batch rather than per photo - see GetDetectedFacesByPhoto.
        var facesByPhoto = _faces.GetDetectedFacesByPhoto(toClassify.Select(p => p.Model.Id).ToList());

        int done = 0, failed = 0, multiAvatarPhotos = 0, regionsCreated = 0;
        // See ClassifyPhotosAsync for why bounded concurrency here is safe: AvatarTypeService/
        // AvatarBodyDetectionService each serialize their own session.Run() calls internally, so
        // only the CPU-bound preprocessing overlaps across threads.
        using var semaphore = new SemaphoreSlim(Environment.ProcessorCount);
        var tasks = toClassify.Select(async vm =>
        {
            await semaphore.WaitAsync();
            try
            {
                string localPath = await _photoSourceResolver.ResolveLocalPathAsync(vm.Model);

                // Detected faces first: an avatar's head is what actually identifies its base,
                // and it's a tiny part of the frame, so cropping to it is the difference between
                // working and not. Only when a photo has no detected face at all does this fall
                // back to the body detector / whole photo below.
                var faces = facesByPhoto.GetValueOrDefault(vm.Model.Id, []);
                List<BodyBox> bodies = faces.Count > 0
                    ? faces.Select(AvatarHeadCrop.For).ToList()
                    : _avatarBodyDetector is not null
                        ? await Task.Run(() => _avatarBodyDetector.DetectBodies(localPath))
                        : [];

                if (bodies.Count <= 1)
                {
                    // One subject (or none to locate) - a single whole-photo label is the honest
                    // answer, so it lands on Photo.AvatarType rather than as an AvatarRegion.
                    BodyBox? box = bodies.Count == 1 ? bodies[0] : null;
                    var (label, catalogId, confidence) = await Task.Run(() => box is { } b
                        ? _avatarClassifier.Classify(localPath, (b.X, b.Y, b.Width, b.Height))
                        : _avatarClassifier.Classify(localPath));
                    long? resolvedCatalogId = label is not null && catalogId is not null
                        ? _avatarCatalog.GetOrCreateByTrainedCatalogId(catalogId, label)
                        : null;
                    vm.Model.AvatarType = label;
                    vm.Model.AvatarCatalogId = resolvedCatalogId;
                    vm.Model.AvatarTypeConfidence = confidence;
                    _repo.SetAvatarType(vm.Model.Id, label, resolvedCatalogId, confidence);
                    vm.NotifyAvatarTypeChanged();
                }
                else
                {
                    multiAvatarPhotos++;
                    foreach (var body in bodies)
                    {
                        var (label, catalogId, confidence) = await Task.Run(() =>
                            _avatarClassifier.Classify(localPath, (body.X, body.Y, body.Width, body.Height)));
                        long? resolvedCatalogId = label is not null && catalogId is not null
                            ? _avatarCatalog.GetOrCreateByTrainedCatalogId(catalogId, label)
                            : null;
                        _avatarRegions.AddAutoDetectedRegion(vm.Model.Id, body.X, body.Y, body.Width, body.Height,
                            resolvedCatalogId, label, confidence);
                        regionsCreated++;
                    }
                }
            }
            catch (Exception ex)
            {
                failed++;
                StatusMessage = $"Avatar classification failed for {vm.FileName}: {ex.Message}";
            }
            finally
            {
                semaphore.Release();
            }

            done++;
            if (done % 20 == 0 || done == toClassify.Count)
            {
                StatusMessage = $"Classifying avatars... {done}/{toClassify.Count}";
            }
        });
        await Task.WhenAll(tasks);

        string multiAvatarPart = multiAvatarPhotos > 0
            ? $" {multiAvatarPhotos} group photos got {regionsCreated} per-avatar regions instead (review in Tag Faces)."
            : "";
        StatusMessage = (failed > 0
            ? $"Classified {done - failed} photos' avatar types ({failed} failed)."
            : $"Classified {done} photos' avatar types.") + multiAvatarPart;
        RecordActionSuccess("ClassifyAvatars", nameof(ClassifyAvatarsTooltip));
        RefreshAvatarTypeFilterOptions();
        RebuildRows();
    }

    /// <summary>
    /// VRChat's "Print" feature pads photos to 2048x1440 with a white border around the real
    /// 1920x1080 content. Crops the border off selected photos that match, saving a new file
    /// (original untouched) and adding it to the library.
    /// </summary>
    private async Task CropPrintSelectedAsync()
    {
        var candidates = _allPhotos.Where(p => p.Selected && CropPrintService.LooksLikePrintFormat(p.Model.Width, p.Model.Height)).ToList();
        if (candidates.Count == 0) { StatusMessage = "No selected photos look like Print-format (2048x1440)."; return; }

        int cropped = 0, skipped = 0;
        foreach (var vm in candidates)
        {
            try
            {
                string localPath = await _photoSourceResolver.ResolveLocalPathAsync(vm.Model);
                bool hasBorder = await Task.Run(() => CropPrintService.HasWhiteBorder(localPath));
                if (!hasBorder) { skipped++; continue; }

                string newPath = await Task.Run(() => CropPrintService.CropAndSave(localPath));
                var info = new FileInfo(newPath);
                // The cropped file is saved alongside its source, so it belongs to the same library.
                long id = _repo.UpsertLocalFile(newPath, info.Length, info.LastWriteTimeUtc.ToOADate(), vm.Model.LibraryId);
                _repo.SetImageDimensions(id, 1920, 1080);
                AddPhoto(new PhotoViewModel(new Photo { Id = id, LocalPath = newPath, FileSize = info.Length, Mtime = info.LastWriteTimeUtc.ToOADate(), Width = 1920, Height = 1080, LibraryId = vm.Model.LibraryId }, _repo, _libraries));
                cropped++;
            }
            catch (Exception ex)
            {
                StatusMessage = $"Crop failed for {vm.FileName}: {ex.Message}";
            }
        }

        StatusMessage = $"Cropped {cropped} print-format photo(s), skipped {skipped} (no white border found).";
        RecordActionSuccess("CropPrintBorders", nameof(CropPrintSelectedTooltip));
        RebuildRows();
    }

    private bool AnyWithoutAddress() => _allPhotos.Any(p => p.RemoteStatus == RemoteStatus.Uploaded && p.Model is { LocalPath: not null, RemoteId: null });

    /// <summary>VRCDN takes a while to process an upload and only then says what its address is. Until the app knows it,
    /// the photo can't be in a gallery.</summary>
    private async Task WaitForAddressesAsync(TimeSpan atMost)
    {
        string done = StatusMessage;
        for (var until = DateTime.UtcNow + atMost; AnyWithoutAddress() && DateTime.UtcNow < until;)
        {
            StatusMessage = "Waiting until VRCDN has processed the new photos…";
            await Task.Delay(TimeSpan.FromSeconds(10));
            await SyncMetadataAsync();
            done = StatusMessage;
        }
        StatusMessage = AnyWithoutAddress() ? "Uploaded, but VRCDN is still processing some photos. Click Sync Metadata later." : done;
    }

    private async Task SyncMetadataAsync()
    {
        if (_api is null) { StatusMessage = "Log in first."; return; }

        StatusMessage = "Syncing metadata from VRCDN...";
        string username;
        List<RemoteObject> remoteObjects;
        try
        {
            username = await _api.GetUsernameAsync();
            remoteObjects = await _api.ListObjectsAsync();
        }
        catch (Exception ex)
        {
            NoteVrcdnException(ex);
            StatusMessage = $"Sync failed: {ex.Message}";
            return;
        }

        var unresolved = _repo.SyncRemoteMatches(
            remoteObjects.Select(o => (o.Original, o.Id, o.Extension, o.Size)),
            username);

        // refresh in-memory view models from the db
        // Discord photos have LocalPath == null until resolved/cached - ToDictionary rejects a
        // null key, and a null-LocalPath vm has nothing in this dictionary to match anyway, so
        // both the dictionary build and the lookup below exclude them.
        var refreshed = _repo.GetAll().Where(p => p.LocalPath != null).ToDictionary(p => p.LocalPath!);
        foreach (var vm in _allPhotos)
        {
            if (vm.Model.LocalPath is not null && refreshed.TryGetValue(vm.Model.LocalPath, out var updated))
            {
                vm.Model.RemoteStatus = updated.RemoteStatus;
                vm.Model.RemoteUrl = updated.RemoteUrl;
                vm.Model.RemoteId = updated.RemoteId;
                vm.RefreshStatus();
            }
        }
        await RemoveReplacedCopiesAsync();
        int lost = await MarkLostUploadsAsync();

        int galleryFiles = remoteObjects.Count(o => PhotoRepository.IsGalleryObject(o.Original));
        int photoObjects = remoteObjects.Count - galleryFiles;
        string galleryNote = galleryFiles > 0 ? $" ({galleryFiles} gallery files listed under Gallery uploads)" : "";
        StatusMessage = unresolved.Count == 0
            ? $"Sync complete: {photoObjects} remote objects matched{galleryNote}."
            : $"Sync complete: {photoObjects - unresolved.Count} matched, {unresolved.Count} remote objects had no local match{galleryNote}.";
        if (lost > 0) StatusMessage += $" {lost} uploaded photo{(lost == 1 ? "" : "s")} could not be found on VRCDN: marked Failed. Check the files there before uploading again.";
        RecordActionSuccess("SyncVrcdnMetadata", nameof(SyncMetadataTooltip));
    }

    /// <summary>A photo uploaded again leaves its old copy on VRCDN. That goes only once the new one has an address:
    /// until then the gallery shows the old copy, and an upload the app cannot find must not cost it.</summary>
    private async Task RemoveReplacedCopiesAsync()
    {
        foreach (var vm in _allPhotos.Where(p => p.Model is { RemoteStatus: RemoteStatus.Uploaded, RemoteId: not null, PendingRemovalRemoteId: not null }).ToList())
        {
            try
            {
                if (vm.Model.PendingRemovalRemoteId != vm.Model.RemoteId) await _api!.RemoveObjectAsync(vm.Model.PendingRemovalRemoteId!);
                vm.Model.PendingRemovalRemoteId = null;
                _repo.SetPendingRemovalRemoteId(vm.Model.Id, null);
            }
            catch (Exception ex) { NoteVrcdnException(ex); return; }   // the next sync tries again
        }
    }

    private async Task<int> MarkLostUploadsAsync()
    {
        if (!AnyWithoutAddress()) return 0;
        List<ActiveJob> jobs;
        try { jobs = await _api!.ListActiveJobsAsync(); }
        catch (Exception ex) { NoteVrcdnException(ex); return 0; }
        var lost = LostUploads.Find(_allPhotos.Select(p => p.Model), jobs, DateTime.UtcNow).Select(p => p.Id).ToHashSet();
        foreach (var vm in _allPhotos.Where(p => lost.Contains(p.Model.Id)))
        {
            vm.Model.RemoteStatus = RemoteStatus.Failed;
            _repo.UpdateRemoteStatus(vm.Model.Id, RemoteStatus.Failed);
            vm.RefreshStatus();
        }
        return lost.Count;
    }

    /// <summary>The Upload Selected button. MCP's upload_selected calls RunUploadSelectedAsync
    /// directly for the result; both go through the same _vrcdnBusy gate.</summary>
    private Task UploadSelectedAsync() => RunUploadSelectedAsync();

    /// <summary>Set while an upload or a Remove from VRCDN is running, from the button or from
    /// Claude - one at a time, since both rewrite the same photos' remote state and the VRCDN
    /// object list.</summary>
    private bool _vrcdnBusy;

    public async Task<UploadResult> RunUploadSelectedAsync()
    {
        if (_vrcdnBusy) return UploadResult.Refused("An upload or VRCDN removal is already running.");
        _vrcdnBusy = true;
        RaiseSelectionDependentCommands();
        try
        {
            var result = await UploadSelectedCoreAsync();
            if (result.Uploaded > 0) { UpdateGalleryAfterUpload(); await RefreshPublishAsync(); }
            return result;
        }
        finally
        {
            _vrcdnBusy = false;
            RaiseSelectionDependentCommands();
        }
    }

    private async Task<UploadResult> UploadSelectedCoreAsync()
    {
        if (_api is null) { StatusMessage = "Log in first."; return UploadResult.Refused("Not logged in to VRCDN."); }

        // Selected+Uploaded photos whose crop has diverged from what's live (HasPendingCropEdit)
        // are eligible too - PrepareForReupload below reverts them to NotUploaded right before
        // this loop processes them, same as any other not-yet-uploaded photo.
        var toUpload = _allPhotos.Where(p => p.Selected && (p.RemoteStatus != RemoteStatus.Uploaded || p.HasPendingCropEdit)).ToList();
        if (toUpload.Count == 0) { StatusMessage = "Nothing selected to upload."; return UploadResult.Refused("Nothing selected needs uploading."); }

        // Blocked photos stay selected and are named, so nothing is silently left out.
        var blocked = toUpload.Where(p => p.BlockReason is not null).ToList();
        var blockedReasons = blocked.Select(p => $"{p.FileName}: {p.BlockReason}").ToList();
        string blockedNote = blocked.Count == 0 ? ""
            : $" {blocked.Count} blocked and not uploaded (e.g. {blockedReasons[0]}). Use Review Ratings to decide.";
        toUpload = toUpload.Except(blocked).ToList();
        if (toUpload.Count == 0)
        {
            StatusMessage = $"Nothing uploaded.{blockedNote}";
            ShowToast(StatusMessage);
            return new UploadResult(0, 0, 0, [], blockedReasons);
        }

        // No batch-wide crop dropdown anymore - each photo uploads at its original resolution
        // unless it has its own CropRatioOverride (set via the [ / ] keys while hovering, see
        // Photo.CropRatioOverride). A stale/unrecognized override label (shouldn't normally
        // happen) falls back to no crop rather than crashing the upload. AspectRatio is null for
        // the "Original (no crop)" preset, which is also this method's own "no override" default -
        // both correctly mean "don't crop".
        (double? Ratio, string? Label) ResolvePhotoCrop(PhotoViewModel photo)
        {
            if (photo.Model.CropRatioOverride is null) return (null, null);
            var preset = UploadCropPresets.FirstOrDefault(p => p.Name == photo.Model.CropRatioOverride);
            return preset is null ? (null, null) : (preset.AspectRatio, preset.AspectRatio is null ? null : preset.Name);
        }

        // Fetched once, not per-photo - only used to build the RemoteUrl string below, which
        // is the same for every photo in this batch.
        string username = await _api.GetUsernameAsync();

        // Settings' "Upload Image Format" section - see SettingsKeys.UploadImageFormat.
        string uploadFormat = _repo.GetStringSetting(SettingsKeys.UploadImageFormat) == "png" ? "png" : "jpg";
        string uploadContentType = uploadFormat == "png" ? "image/png" : "image/jpeg";

        // Real baseline before the batch starts - each photo's own resized upload size is added
        // to this locally as it completes (see below) for a live-updating estimate during the
        // run, without hitting the quota endpoint once per photo. Replaced by another real fetch
        // once the whole batch finishes.
        await RefreshQuotaAsync();

        int done = 0;
        int uploaded = 0;
        var failures = new List<string>();
        foreach (var vm in toUpload)
        {
            // Asked again right before sending: the user may have marked it while the batch ran.
            if (vm.BlockReason is string blockReason)
            {
                blockedReasons.Add($"{vm.FileName}: {blockReason}");
                continue;
            }
            if (vm.RemoteStatus == RemoteStatus.Uploaded) vm.PrepareForReupload();

            vm.Model.RemoteStatus = RemoteStatus.Uploading;
            vm.RefreshStatus();
            _repo.UpdateRemoteStatus(vm.Model.Id, RemoteStatus.Uploading);

            try
            {
                var (photoCropRatio, photoCropLabel) = ResolvePhotoCrop(vm);
                string localPath = await _photoSourceResolver.ResolveLocalPathAsync(vm.Model);
                var (resized, width, height) = await _thumbnails.PrepareForUploadAsync(
                    localPath, photoCropRatio, vm.Model.CropOffsetX, vm.Model.CropOffsetY, uploadFormat);
                // Only a cropped upload gets a resolution suffix - an uncropped one keeps its
                // filename exactly as before crop-on-upload existed, so existing uploads/
                // filename-matching (SyncRemoteMatches) aren't affected.
                string baseFileName = Path.GetFileNameWithoutExtension(vm.FileName);
                string uploadFileName = photoCropRatio is not null ? $"{baseFileName}_{width}x{height}.{uploadFormat}" : $"{baseFileName}.{uploadFormat}";
                await _api.UploadBytesAsync(uploadFileName, resized, uploadContentType);

                // Live estimate: the real VRCDN-reported figure would need a round trip per
                // photo, which is wasteful for a purely informational display - accumulate
                // locally instead, using the exact byte count just uploaded, and mark it as an
                // estimate (see QuotaDisplay's "~" prefix) until RefreshQuotaAsync confirms the
                // real value at the end of the batch.
                if (_hasQuota)
                {
                    _quotaUsed += resized.Length;
                    _quotaIsEstimate = true;
                    OnPropertyChanged(nameof(QuotaDisplay));
                }

                vm.Model.RemoteStatus = RemoteStatus.Uploaded;
                vm.Model.UploadedAt = DateTime.UtcNow.ToString("o");
                vm.Model.UploadCropMode = photoCropLabel;
                vm.Model.UploadedFormat = uploadFormat;
                // Snapshot the "what's really live" baseline (see Photo.UploadedOffsetX's doc
                // comment) so HasPendingCropEdit correctly reads false until the crop is nudged
                // again.
                vm.Model.UploadedOffsetX = vm.Model.CropOffsetX;
                vm.Model.UploadedOffsetY = vm.Model.CropOffsetY;
                _repo.UpdateRemoteStatus(vm.Model.Id, RemoteStatus.Uploaded, uploadedAt: vm.Model.UploadedAt);
                _repo.SetUploadCropMode(vm.Model.Id, photoCropLabel);
                _repo.SetUploadedFormat(vm.Model.Id, uploadFormat);
                vm.Model.UploadedWidth = width;
                vm.Model.UploadedHeight = height;
                _repo.SetUploadedSize(vm.Model.Id, width, height);
                _repo.SetUploadedOffset(vm.Model.Id, vm.Model.CropOffsetX, vm.Model.CropOffsetY);

                // UploadBytesAsync only returns a job id, not the object's final id/URL - VRCDN
                // resolves that asynchronously, AND reformats the filename server-side
                // (confirmed live: this app's own upload of
                // "VRChat_2026-07-11_23-30-14.050_7680x4320.jpg" came back from ListObjects as
                // "vrchat_20260711_233014050_7680x4320.jpg"), so a naive exact-name lookup can
                // never find it - reuse SyncRemoteMatches' real matching logic instead, run
                // right after this photo's own upload rather than deferred to the trailing
                // batch-wide sync. Best-effort: if VRCDN hasn't finished processing the upload
                // yet, this just doesn't resolve it this pass, and the trailing
                // SyncMetadataAsync call below still catches it as a fallback.
                var remoteObjects = await _api.ListObjectsAsync();
                _repo.SyncRemoteMatches(remoteObjects.Select(o => (o.Original, o.Id, o.Extension, o.Size)), username);
                (vm.Model.RemoteUrl, vm.Model.RemoteId) = _repo.GetRemoteInfo(vm.Model.Id);

                // CropOffsetX/Y and CropRatioOverride are deliberately NOT reset here - they now
                // double as the record of what this upload actually used, so the preview overlay
                // (see CropOverlayRatioResolver) can keep showing the real, actually-live crop
                // instead of snapping back to "centered" the moment the upload finishes. An
                // earlier version reset them, which also meant re-adjusting the same photo later
                // started from scratch instead of from what was actually last uploaded.

                // Clear selection on success (so the button correctly disables once nothing
                // eligible remains, and the next batch starts from an empty selection) - but
                // leave failed uploads selected, so they're easy to spot and retry.
                vm.Selected = false;
                _repo.SetSelected(vm.Model.Id, false);
                uploaded++;
            }
            catch (Exception ex)
            {
                vm.Model.RemoteStatus = RemoteStatus.Failed;
                _repo.UpdateRemoteStatus(vm.Model.Id, RemoteStatus.Failed);
                NoteVrcdnException(ex);
                StatusMessage = $"Failed to upload {vm.FileName}: {ex.Message}";
                failures.Add($"{vm.FileName}: {ex.Message}");
            }
            vm.RefreshStatus();

            done++;
            StatusMessage = $"Uploading... {done}/{toUpload.Count}";
            await Task.Delay(300);
        }

        StatusMessage = $"Upload complete: {done}/{toUpload.Count} processed.{blockedNote}";
        RecordActionSuccess("UploadSelected", nameof(UploadSelectedTooltip));
        RaiseSelectionDependentCommands();
        RefreshUploadCropModeFilterOptions();
        await RefreshQuotaAsync();
        // Fallback safety net for anything the per-photo lookup above missed (VRCDN still
        // processing at the time), not the primary resolution path anymore.
        await SyncMetadataAsync();
        await WaitForAddressesAsync(TimeSpan.FromSeconds(90));
        return new UploadResult(toUpload.Count, uploaded, failures.Count, failures, blockedReasons);
    }

    /// <summary>
    /// Deletes selected, currently-uploaded photos from VRCDN's storage (not just local
    /// bookkeeping) via the same removeObject call the web panel uses, then resets their
    /// local status back to NotUploaded. This is destructive on VRCDN's end - the file has
    /// to be re-uploaded to get a working URL again - so it's confirmed before running.
    /// </summary>
    private async Task RemoveFromVrcdnAsync()
    {
        if (_vrcdnBusy) { StatusMessage = "An upload or VRCDN removal is already running."; return; }
        _vrcdnBusy = true;
        RaiseSelectionDependentCommands();
        try
        {
            await RemoveFromVrcdnCoreAsync();
        }
        finally
        {
            _vrcdnBusy = false;
            RaiseSelectionDependentCommands();
        }
    }

    private async Task RemoveFromVrcdnCoreAsync()
    {
        if (_api is null) { StatusMessage = "Log in first."; return; }

        var toRemove = _allPhotos.Where(p => p.Selected && p.RemoteStatus == RemoteStatus.Uploaded).ToList();
        if (toRemove.Count == 0) { StatusMessage = "Nothing selected is currently uploaded."; return; }

        var confirm = MessageBox.Show(
            $"Remove {toRemove.Count} photo(s) from VRCDN? This deletes them from your VRCDN storage " +
            "(any URL/photo-frame using them will break) - you'd need to re-upload to restore them.",
            "Remove from VRCDN", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) { StatusMessage = "Remove cancelled."; return; }

        int done = 0;
        var failures = new List<string>();
        foreach (var vm in toRemove)
        {
            try
            {
                if (vm.Model.RemoteId is not null)
                {
                    await _api.RemoveObjectAsync(vm.Model.RemoteId);
                }
                _repo.ClearRemoteStatus(vm.Model.Id);
                vm.Model.RemoteStatus = RemoteStatus.NotUploaded;
                vm.Model.RemoteUrl = null;
                vm.Model.RemoteId = null;
                vm.Model.UploadedAt = null;
                // ClearRemoteStatus also nulls this in the database - was missing here, leaving
                // the in-memory Photo (and therefore the grid's crop badge and the "Uploaded as"
                // filter, which both read this live object rather than re-querying the db) still
                // showing the photo under its old crop mode after removal.
                vm.Model.UploadCropMode = null;
                vm.RefreshStatus();
                done++;
            }
            catch (Exception ex)
            {
                NoteVrcdnException(ex);
                failures.Add($"{vm.FileName}: {ex.Message}");
            }
        }

        // Previously this unconditionally overwrote the per-photo failure message set in the
        // catch above with just "Removed 0/1...", so a real failure (e.g. an expired session)
        // was completely invisible to the user - they'd only ever see a bare, unexplained count.
        StatusMessage = failures.Count == 0
            ? $"Removed {done}/{toRemove.Count} photo(s) from VRCDN."
            : $"Removed {done}/{toRemove.Count} photo(s) from VRCDN. Failed: {string.Join("; ", failures)}";
        if (done > 0)
        {
            RecordActionSuccess("RemoveFromVrcdn", nameof(RemoveFromVrcdnTooltip));
            // Neither of these ran before - a removed photo could stay visible under a "Status:
            // Uploaded" or "Uploaded as: <its old crop>" filter until some unrelated action
            // happened to trigger a rebuild, and a crop-mode option nothing uses anymore lingered
            // in the "Uploaded as" dropdown.
            RefreshUploadCropModeFilterOptions();
            UpdateGalleryAfterUpload();
            await RefreshPublishAsync();
            RebuildRows();
        }
        RaiseSelectionDependentCommands();
    }

    /// <summary>First-use default for the gist's filename base - a random GUID, generated once
    /// and persisted, deliberately not tied to anything meaningful (it's just a label; VRCDN
    /// isn't even involved here, unlike Photo.CropRatioOverride's similar-sounding but unrelated
    /// naming concern) - see Settings for how to change it.</summary>
    private string ResolveIndexFileNameBase()
    {
        string? saved = _repo.GetStringSetting(SettingsKeys.IndexFileNameBase);
        if (!string.IsNullOrWhiteSpace(saved)) return saved;

        string generated = Guid.NewGuid().ToString("N");
        _repo.SetStringSetting(SettingsKeys.IndexFileNameBase, generated);
        return generated;
    }

    /// <summary>csv (default - "url,width,height,worldname" per line, no header) is the easiest
    /// for a Udon script to parse (String.Split('\n') then Split(',') - no JSON library
    /// dependency) while still letting it size a display quad to the right aspect ratio before
    /// the image loads. txt is url-only, one per line (no world name - it's inherently one field
    /// per line). json is an array of {Url,Width,Height,WorldName} objects, parseable via
    /// VRChat's VRCJson.TryDeserializeFromJson if that structure is preferred. World name is
    /// sanitized (see SanitizeCsvField) for the csv/json cases too, for consistency and because
    /// a raw comma in it would still break a naive Udon Split(',') even inside quoted JSON
    /// content once round-tripped through a simple parser that doesn't understand CSV quoting.</summary>
    private static string BuildIndexContent(List<(string Url, int? Width, int? Height, string? WorldName)> photos, string format) => format switch
    {
        "json" => JsonSerializer.Serialize(photos.Select(p => new { p.Url, p.Width, p.Height, WorldName = SanitizeCsvField(p.WorldName) })),
        "txt" => string.Join('\n', photos.Select(p => p.Url)),
        _ => string.Join('\n', photos.Select(p => $"{p.Url},{p.Width},{p.Height},{SanitizeCsvField(p.WorldName)}")),
    };

    /// <summary>Replaces characters that would break a naive (non-CSV-quoting-aware) Udon
    /// Split(',')-based parser - the field delimiter itself, semicolons (a common alternate
    /// delimiter some parsers use), double quotes (real CSV's own escape mechanism, which this
    /// simple format doesn't implement), and newlines (would silently split one row into two) -
    /// with spaces. World names are free-form VRChat text and can contain any of these. UTF-8
    /// characters (e.g. Japanese world titles) pass through untouched - only these specific
    /// ASCII punctuation characters are touched, and the gist API transmits the content as UTF-8
    /// regardless (System.Net.Http.Json defaults to UTF-8 JSON).</summary>
    private static string SanitizeCsvField(string? value) =>
        string.IsNullOrEmpty(value) ? "" : value.Replace(',', ' ').Replace(';', ' ').Replace('"', ' ').Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>Publishes every currently-uploaded photo's URL (see
    /// PhotoRepository.GetUploadedPhotoUrlsForIndex) to a GitHub Gist for a Udon world script to
    /// randomly select from - see GistIndexService's doc comment for why a gist (not VRCDN
    /// itself) hosts this: VRCDN mints a brand-new object/URL on every upload with no way to
    /// overwrite in place, which would break a world's hardcoded reference on every regeneration;
    /// a gist's raw URL stays the same across content updates instead. Creates the gist on first
    /// use (persisting its id), updates it in place on every later call.</summary>
    private async Task UpdateVrcdnIndexAsync()
    {
        string? token = _credentials.LoadGistToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            StatusMessage = "Set a GitHub gist-scope token in Settings first (VRCDN Photo Index section).";
            return;
        }

        var photos = _repo.GetUploadedPhotoUrlsForIndex();
        if (photos.Count == 0)
        {
            StatusMessage = "Nothing uploaded yet - nothing to index.";
            return;
        }

        string format = _repo.GetStringSetting(SettingsKeys.IndexFileFormat) is string f && !string.IsNullOrWhiteSpace(f) ? f : "csv";
        string extension = format is "json" or "txt" ? format : "csv";
        string fileName = $"{ResolveIndexFileNameBase()}.{extension}";
        string content = BuildIndexContent(photos, format);

        try
        {
            var gist = new GistIndexService(token);
            string? gistId = _repo.GetStringSetting(SettingsKeys.GistId);
            string url;
            if (gistId is null)
            {
                (gistId, url) = await gist.CreateGistAsync(fileName, content,
                    "VRC Photo Manager - VRCDN photo index for a Udon world script");
                _repo.SetStringSetting(SettingsKeys.GistId, gistId);
                _repo.SetStringSetting(SettingsKeys.GistIndexUrl, url);
            }
            else
            {
                await gist.UpdateGistAsync(gistId, fileName, content);
                url = _repo.GetStringSetting(SettingsKeys.GistIndexUrl) ?? "";
            }

            if (!string.IsNullOrEmpty(url)) Clipboard.SetText(url);
            StatusMessage = $"VRCDN index updated ({photos.Count} photos) - URL copied to clipboard.";
            RecordActionSuccess("UpdateVrcdnIndex", nameof(UpdateVrcdnIndexTooltip));
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to update VRCDN index: {ex.Message}";
        }
    }

    /// <summary>Photos worth a sharing decision, most urgent first (see SharePolicy.ReviewOrder).</summary>
    public IReadOnlyList<PhotoViewModel> GetReviewQueue()
    {
        var libraries = GetLibrariesById();
        var byModel = _allPhotos.Where(p => IsEligibleForBatchOperation(p.Model, libraries)).ToDictionary(p => p.Model);
        return SharePolicy.ReviewOrder(byModel.Keys).Select(m => byModel[m]).ToList();
    }

    public void RefreshAfterReview()
    {
        // Only a filter on blocked photos can show something else after a review.
        if (StatusFilter is StatusBlocked or StatusBlockedOnline) RebuildRows();
    }

    private bool _galleryExportRunning;


    /// <summary>filtered can be passed in when the caller just computed it (GuardFilterChange),
    /// to skip a second pass. announceDeselect: a rebuild that isn't a user filter change (scan,
    /// classify, upload, face detection - anything that changes the photos' own data) can still
    /// drop selected photos out of the current filter; those are deselected silently as before,
    /// but now with a toast, since no dialog should interrupt background work. Returns how many
    /// were deselected.</summary>
    private int RebuildRows(List<PhotoViewModel>? filtered = null, bool announceDeselect = true)
    {
        // The filter fields hold values the user hasn't confirmed yet; GuardFilterChange rebuilds
        // once the answer is in (commit or restore), which picks up whatever changed meanwhile.
        if (_filterQuestionOpen) return 0;
        int columns = Math.Max(1, (int)(_gridWidth / (_thumbnailSize + RowMargin)));
        filtered ??= GetFilteredSortedPhotos();
        int deselected = 0;

        Application.Current.Dispatcher.Invoke(() =>
        {
            // A filter change (this is every filter setter's own RebuildRows call, not just a
            // sort/thumbnail-size-driven one) can hide photos that were Selected - previously
            // they stayed selected but invisible, so "Upload Selected" could silently act on
            // photos you could no longer see or reason about. Membership-only check (not a
            // sort-only RebuildRows call check) - a sort-only rebuild's filtered set has the
            // exact same members as before, just reordered, so this is always a safe no-op then.
            var filteredSet = new HashSet<PhotoViewModel>(filtered);
            foreach (var p in _allPhotos)
            {
                if (p.Selected && !filteredSet.Contains(p))
                {
                    p.Selected = false;
                    _repo.SetSelected(p.Model.Id, false);
                    deselected++;
                }
            }

            Rows.Clear();
            foreach (var chunk in Chunk(filtered, columns))
            {
                Rows.Add(new PhotoRow(chunk));
            }
            RowsRebuilt?.Invoke(this, EventArgs.Empty);

            if (deselected > 0 && announceDeselect && _filterGuardReady)
            {
                ShowToast($"{deselected} selected photo(s) no longer match the filter and were deselected.");
            }
        });
        return deselected;
    }

    /// <summary>Raised at the end of RebuildRows (not RebuildRowsWithLeadingPadding - that one's
    /// specifically built to keep the same photo under the cursor across a resize, which this
    /// would defeat) - MainWindow resets its cached hover-target FrameworkElement in response.
    /// PhotoGrid's ItemsControl uses VirtualizingPanel.VirtualizationMode="Recycling", so a stale
    /// reference to a container from before a rebuild can get silently reassigned to a DIFFERENT
    /// photo's DataContext as the recycled containers get reused - a real report: pressing [ / ]
    /// right after an upload finished (which rebuilds the grid) appeared to do nothing to the
    /// photo actually being hovered, because it was quietly mutating a different, off-screen one
    /// instead. Forcing a fresh MouseEnter to re-establish the hover target after every rebuild
    /// closes that gap.</summary>
    public event EventHandler? RowsRebuilt;

    /// <summary>Rebuilds Rows the same way RebuildRows does, but with leadingBlankCount null
    /// entries prepended to the flat filtered/sorted list before chunking - all real photos
    /// stay grouped with the same neighbors they'd normally have, just shifted as a block. Only
    /// row 0 ever ends up with blanks (leadingBlankCount is always less than the column count -
    /// see MainWindow's Alt+scroll handler, the only caller), so every row after the first is
    /// unaffected. Used to keep the photo under the cursor roughly in place across a thumbnail-
    /// size resize, where the plain unpadded rebuild that ThumbnailSize's setter already
    /// triggers would otherwise reflow which row/column a given photo lands in.</summary>
    public void RebuildRowsWithLeadingPadding(int leadingBlankCount)
    {
        int columns = Math.Max(1, (int)(_gridWidth / (_thumbnailSize + RowMargin)));
        var filtered = GetFilteredSortedPhotos();

        var padded = new List<object?>(leadingBlankCount + filtered.Count);
        padded.AddRange(Enumerable.Repeat<object?>(null, leadingBlankCount));
        padded.AddRange(filtered);

        Application.Current.Dispatcher.Invoke(() =>
        {
            Rows.Clear();
            foreach (var chunk in Chunk(padded, columns))
            {
                Rows.Add(new PhotoRow(chunk));
            }
        });
    }

    private List<PhotoViewModel> GetFilteredSortedPhotos()
    {
        IEnumerable<PhotoViewModel> filtered = _allPhotos;
        // Unconditional, not one of the toggleable Filter Photos criteria below - a disabled
        // library (Settings > Library tab) is meant to be fully paused, not just optionally
        // filterable back into view. Computed once per call as a HashSet rather than a per-photo
        // _libraries.GetById lookup - the library list is small, this avoids one DB round trip
        // per photo on every rebuild.
        var disabledLibraryIds = _libraries.GetAll().Where(l => !l.Enabled).Select(l => l.Id).ToHashSet();
        if (disabledLibraryIds.Count > 0)
        {
            filtered = filtered.Where(p => !disabledLibraryIds.Contains(p.Model.LibraryId));
        }
        if (RatingFilter != "All")
        {
            filtered = RatingFilter == "(none)"
                ? filtered.Where(p => p.Rating is null)
                : filtered.Where(p => p.Rating == RatingFilter);
        }
        if (StatusFilter != "All")
        {
            filtered = StatusFilter switch
            {
                StatusBlocked => filtered.Where(p => p.BlockReason is not null),
                StatusInGallery => filtered.Where(p => p.IsInGallery),
                StatusNotInGallery => filtered.Where(p => p.RemoteStatus == RemoteStatus.Uploaded && !p.IsInGallery),
                StatusUnreadable => filtered.Where(p => p.Model.RemoteId is { } id && _galleryChanges?.IsUnreadable(id) == true),
                StatusRemovedInVrChat => filtered.Where(p => p.OutOfGalleryText is not null),
                StatusBlockedOnline => filtered.Where(p => p.BlockReason is not null && p.RemoteStatus == RemoteStatus.Uploaded),
                _ when StatusFilter.StartsWith(StatusProfile, StringComparison.Ordinal) =>
                    GalleryProfileList.FirstOrDefault(p => StatusProfile + p.Name == StatusFilter) is { } gallery ? filtered.Intersect(InProfile(gallery.Slot)) : [],
                _ => filtered.Where(p => p.RemoteStatus.ToString() == StatusFilter),
            };
        }
        if (UploadCropModeFilter != "Any")
        {
            filtered = UploadCropModeFilter == UploadCropModeOriginal
                ? filtered.Where(p => p.RemoteStatus == RemoteStatus.Uploaded && p.Model.UploadCropMode is null)
                : filtered.Where(p => p.Model.UploadCropMode == UploadCropModeFilter);
        }
        if (AvatarTypeFilter != "Any")
        {
            filtered = AvatarTypeFilter switch
            {
                "Unclassified" => filtered.Where(p => p.Model.AvatarTypeConfidence is null),
                "No confident match" => filtered.Where(p => p.Model.AvatarTypeConfidence is not null && p.AvatarType is null),
                _ => filtered.Where(p => p.AvatarType == AvatarTypeFilter || p.WornAvatars.Any(w => w.Is(AvatarTypeFilter))),
            };
        }
        if (OwnPhotosOnlyFilter && _selfUserId is not null)
        {
            filtered = filtered.Where(p => p.Model.AuthorId == _selfUserId);
        }
        if (LibraryFilter is long libraryFilterId)
        {
            filtered = filtered.Where(p => p.Model.LibraryId == libraryFilterId);
        }
        if (SelectedOnlyFilter)
        {
            filtered = filtered.Where(p => p.Selected || _selectedOnlyKeep.Contains(p.Model.Id));
        }
        // Every non-empty row narrows further: an Include row intersects (the photo must have
        // THIS player too, on top of whatever earlier rows already required), an Exclude row
        // subtracts (the photo must NOT have this player - e.g. "everyone but me"). Order
        // between rows doesn't matter since each is applied as its own independent Where.
        foreach (var row in PlayerFilterCriteria.Where(r => !r.IsEmpty))
        {
            if (row.Option.VrcUserId is string userId)
            {
                // "Tagged only" stands on its own - it must NOT further narrow the VRCX-presence
                // set below, since a confirmed face tag can exist on a photo VRCX never matched a
                // player to at all (e.g. a manually-drawn box, or metadata scanning missed them).
                // Requiring both would silently hide correctly-tagged photos (found via a real
                // report: a person tagged on a photo with zero photo_players rows).
                var photoIds = TaggedOnlyFilter
                    ? _faces.GetTaggedPhotoIdsForUser(userId)
                    : _repo.GetPhotoIdsForUser(userId);
                filtered = row.Exclude
                    ? filtered.Where(p => !photoIds.Contains(p.Model.Id))
                    : filtered.Where(p => photoIds.Contains(p.Model.Id));
            }
            else if (row.Option.PersonId is long personId)
            {
                // Manual person - no VRCX presence data to filter from, so "selected" already
                // means "show their tagged photos" (see GetTaggedPhotoIdsForPerson).
                var taggedPhotoIds = _faces.GetTaggedPhotoIdsForPerson(personId);
                filtered = row.Exclude
                    ? filtered.Where(p => !taggedPhotoIds.Contains(p.Model.Id))
                    : filtered.Where(p => taggedPhotoIds.Contains(p.Model.Id));
            }
        }
        if (FaceCountFilter == "0")
        {
            filtered = filtered.Where(p => p.DetectedFaceCount == 0);
        }
        else if (FaceCountFilter.EndsWith('+') && int.TryParse(FaceCountFilter[..^1], out int minFaces))
        {
            filtered = filtered.Where(p => p.DetectedFaceCount >= minFaces);
        }
        if (PlayerCountFilter != "Any")
        {
            int minWorldPlayers = int.Parse(PlayerCountFilter.Split('+')[0]);
            filtered = filtered.Where(p => p.WorldPlayerCount >= minWorldPlayers);
        }
        if (MinSuggestionConfidence > 0)
        {
            var suggestedPhotoIds = _faces.GetPhotoIdsWithSuggestionConfidenceAtLeast((float)MinSuggestionConfidence);
            filtered = filtered.Where(p => suggestedPhotoIds.Contains(p.Model.Id));
        }

        // Computed once (not inside the sort lambdas below, which LINQ would otherwise
        // re-invoke once per photo - a full DB query per comparison instead of one total),
        // but only when the matching sort is actually selected, to avoid the query entirely
        // otherwise.
        Dictionary<long, float>? maxConfidenceByPhoto = SortOption == "Suggestion Confidence (Highest First)"
            ? _faces.GetMaxSuggestionConfidenceByPhoto() : null;
        Dictionary<long, int>? taggingValueByPhoto = SortOption == "Most Tagging Value (New Info First)"
            ? _faces.GetPhotoTaggingValueScores() : null;

        filtered = SortOption switch
        {
            "Date (Newest First)" => filtered.OrderByDescending(p => p.Model.Mtime),
            "Date (Oldest First)" => filtered.OrderBy(p => p.Model.Mtime),
            // "Untagged" = detected but not yet confirmed - lets a person work through the
            // biggest tagging backlogs first instead of hunting for them in filename order.
            "Untagged Faces (Most First)" => filtered.OrderByDescending(p => p.DetectedFaceCount - p.TaggedFaceCount),
            "People in World (Most First)" => filtered.OrderByDescending(p => p.WorldPlayerCount),
            // Highest-confidence suggestions first - the ones most likely to be correct, so a
            // review pass can clear the easy/obvious ones fastest. A photo with no unconfirmed
            // suggestion at all sorts last (GetValueOrDefault's 0 default reads as "no
            // suggestion", never a real one - FaceMatcher's own acceptance floor keeps every
            // real stored confidence comfortably above 0).
            "Suggestion Confidence (Highest First)" => filtered.OrderByDescending(
                p => maxConfidenceByPhoto!.GetValueOrDefault(p.Model.Id, 0f)),
            // Ascending - GetPhotoTaggingValueScores returns LOWER for more valuable (a
            // thinly-referenced or brand-new person), so this surfaces the photos whose tagging
            // would teach the matching algorithm the most, not just clear the biggest backlog.
            // int.MaxValue default sorts a fully-resolved photo (nothing left to tag) last.
            "Most Tagging Value (New Info First)" => filtered.OrderBy(
                p => taggingValueByPhoto!.GetValueOrDefault(p.Model.Id, int.MaxValue)),
            _ => filtered.OrderBy(p => p.Model.LocalPath),
        };

        return filtered.ToList();
    }

    private static List<List<T>> Chunk<T>(List<T> source, int size)
    {
        var result = new List<List<T>>();
        for (int i = 0; i < source.Count; i += size)
        {
            result.Add(source.GetRange(i, Math.Min(size, source.Count - i)));
        }
        return result;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
