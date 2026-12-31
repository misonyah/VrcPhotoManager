using System.IO;
using System.Windows;
using System.Windows.Interop;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Control;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.ViewModels;

/// <summary>Outcome of one Upload Selected run - returned to Claude's upload_selected; the button
/// ignores it (its progress already goes to the status bar). Blocked names each photo SharePolicy
/// held back and why. Refusal is set when nothing ran.</summary>
public sealed record UploadResult(int Attempted, int Uploaded, int Failed, IReadOnlyList<string> Failures,
    IReadOnlyList<string> Blocked, string? Refusal = null)
{
    public static UploadResult Refused(string why) => new(0, 0, 0, [], [], why);
}

/// <summary>The running app's answers to <c>--mcp</c> control requests (ControlPipeServer ->
/// HandleControlAsync). Everything runs on the UI dispatcher and goes through the same members
/// the window uses, so what Claude changes is exactly what a click would change, and it shows up
/// live in the grid. Two invariants carry over from the UI: selecting only ever touches photos
/// the current filter shows (so nothing is selected-but-hidden), and a filter change that would
/// deselect photos is refused unless Claude says allow_deselect.</summary>
public partial class MainViewModel
{
    private ControlPipeServer? _controlServer;
    private Mcp.McpHttpHost? _mcpHttp;
    private Task _mcpHttpChange = Task.CompletedTask;

    private const int MaxSamples = 20;

    // OperatingSystem.IsWindows(): always true for this WPF app, but it's what tells the platform
    // analyzer the pipe's Windows-only ACL calls are reachable only there.
    private void StartControlServer()
    {
        if (!OperatingSystem.IsWindows()) return;
        _controlServer = new ControlPipeServer(ControlPipeServer.DefaultPipeName, HandleControlAsync);
        _controlServer.Start();
        ApplyMcpHttpSetting();
    }

    /// <summary>Starts or stops the local HTTP server to match the setting; also called when Settings
    /// are saved. Changes run one after another, so a quick off-on can't collide on the port.</summary>
    public void ApplyMcpHttpSetting()
    {
        bool enabled = _repo.GetBoolSetting(SettingsKeys.McpHttpEnabled, false);
        _mcpHttpChange = ChangeAsync(_mcpHttpChange);

        async Task ChangeAsync(Task previous)
        {
            await previous;
            if (enabled == (_mcpHttp is not null) || !OperatingSystem.IsWindows()) return;
            try
            {
                if (enabled)
                {
                    string key = new CredentialStore(_repo).GetOrCreateMcpHttpKey();
                    string pipe = ControlPipeServer.DefaultPipeName;
                    _mcpHttp = await Task.Run(() => Mcp.McpHttpHost.StartAsync(Mcp.McpHttpHost.DefaultPort, key, pipe));
                }
                else
                {
                    var host = _mcpHttp!;
                    _mcpHttp = null;
                    await Task.Run(() => host.DisposeAsync().AsTask());
                }
            }
            catch (Exception ex)
            {
                // Never worth more than a message: the app and the --mcp way in work without it.
                StatusMessage = $"Claude can't connect to the app directly: {ex.Message}";
            }
        }
    }

    private void StopControlServer()
    {
        if (OperatingSystem.IsWindows()) _ = _controlServer?.DisposeAsync().AsTask();
        if (_mcpHttp is { } host) _ = Task.Run(() => host.DisposeAsync().AsTask());
    }

    public Task<ControlResponse> HandleControlAsync(ControlRequest request) =>
        Application.Current.Dispatcher.InvokeAsync(() => DispatchControlAsync(request)).Task.Unwrap();

    private async Task<ControlResponse> DispatchControlAsync(ControlRequest r)
    {
        // A modal dialog (the deselect question, Remove from VRCDN's confirm, ...) runs a nested
        // message loop; acting underneath it would change state the user is in the middle of
        // deciding about.
        if (IsShowingDialog() || _filterQuestionOpen)
        {
            throw new ControlException("VrcPhotoManager is showing a dialog that needs an answer first. Try again once it's closed.");
        }
        if (!_filterGuardReady) throw new ControlException("VrcPhotoManager is still loading. Try again in a moment.");

        object result = r.Method switch
        {
            "get_view" => GetView(),
            "find_photos" => FindPhotos(r.ParamsAs<CriteriaParams>().Criteria ?? new()),
            "list_options" => ListOptions(r.ParamsAs<ListOptionsParams>()),
            "select_photos" => SelectPhotos(r.ParamsAs<SelectParams>()),
            "deselect_all" => DeselectAllForControl(),
            "set_filters" => SetFilters(r.ParamsAs<SetFiltersParams>()),
            "upload_selected" => await UploadForControlAsync(r.ParamsAs<ConfirmParams>().Confirm),
            "update_gallery" => await UpdateGalleryForControlAsync(r.ParamsAs<ConfirmParams>().Confirm),
            "gallery_profiles" => await ProfilesForControlAsync(r.ParamsAs<ProfilesParams>()),
            "put_in_gallery" => await PutForControlAsync(r.ParamsAs<PutParams>()),
            "credit_photos" => CreditPhotos(r.ParamsAs<CreditParams>()),
            "list_spare_copies" => await ListSpareCopiesAsync(),
            "turn_photos" => await TurnForControlAsync(r.ParamsAs<TurnParams>()),
            "rate_selected" => RateSelected(r.ParamsAs<RateParams>()),
            "never_share_selected" => NeverShareSelected(r.ParamsAs<ConfirmParams>().Confirm),
            _ => throw new ControlException($"Unknown method '{r.Method}'."),
        };
        return ControlResponse.Success(r.Id, result);
    }

    /// <summary>ComponentDispatcher.IsThreadModal only covers Window.ShowDialog; MessageBox.Show
    /// (e.g. "Remove N photo(s) from VRCDN?", whose photo list is already captured) is a Win32
    /// dialog that never sets it, yet its message loop still runs this dispatcher's work. So also
    /// look for a disabled main window (any owned modal disables it) and for any visible standard
    /// dialog window (#32770) on the UI thread - an unowned MessageBox disables nothing.</summary>
    private static bool IsShowingDialog()
    {
        if (ComponentDispatcher.IsThreadModal) return true;
        if (Application.Current.MainWindow is Window main
            && new WindowInteropHelper(main).Handle is var hwnd && hwnd != IntPtr.Zero
            && !NativeMethods.IsWindowEnabled(hwnd))
        {
            return true;
        }

        bool found = false;
        NativeMethods.EnumThreadWindows(NativeMethods.GetCurrentThreadId(), (w, _) =>
        {
            var name = new System.Text.StringBuilder(16);
            NativeMethods.GetClassName(w, name, name.Capacity);
            found = name.ToString() == "#32770" && NativeMethods.IsWindowVisible(w);
            return !found;
        }, IntPtr.Zero);
        return found;
    }

    private static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hwnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc callback, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int maxCount);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
    }

    private sealed class CriteriaParams { public PhotoCriteria? Criteria { get; set; } }

    private sealed class SelectParams
    {
        public PhotoCriteria? Criteria { get; set; }
        public string Mode { get; set; } = "add";
    }

    private sealed class ListOptionsParams
    {
        public string Kind { get; set; } = "";
        public string? Query { get; set; }
    }

    private sealed class ConfirmParams { public bool Confirm { get; set; } }

    private sealed class CreditParams
    {
        public string[] Files { get; set; } = [];
        public string Photographer { get; set; } = "";
        public bool Confirm { get; set; }
    }

    private sealed class TurnParams
    {
        public string[] Files { get; set; } = [];
        public bool Confirm { get; set; }
    }

    private sealed class RateParams
    {
        public string Rating { get; set; } = "";
        public bool Confirm { get; set; }
    }

    private sealed class SetFiltersParams
    {
        public bool Clear { get; set; }
        public bool AllowDeselect { get; set; }
        public string? Rating { get; set; }
        public string? Status { get; set; }
        public string? UploadedAs { get; set; }
        public string? Avatar { get; set; }
        public string? Library { get; set; }
        public string[]? PlayersRequired { get; set; }
        public string[]? PlayersExcluded { get; set; }
        public bool? TaggedOnly { get; set; }
        public bool? OwnOnly { get; set; }
        public string? Faces { get; set; }
        public string? PeopleInWorld { get; set; }
        public double? MinSuggestionConfidence { get; set; }
        public bool? SelectedOnly { get; set; }
    }

    // ---- read ----

    private object GetView()
    {
        var shown = GetFilteredSortedPhotos();
        return new
        {
            total_photos = _allPhotos.Count,
            shown = shown.Count,
            selected = SelectedCount,
            sort = SortOption,
            filters = DescribeFilters(),
            logged_in_to_vrcdn = _api is not null,
            vrcdn_busy = _vrcdnBusy,
        };
    }

    private object DescribeFilters() => new
    {
        rating = RatingFilter,
        status = StatusFilter,
        uploaded_as = UploadCropModeFilter,
        avatar = AvatarTypeFilter,
        library = LibraryFilterOptions.FirstOrDefault(o => o.Id == LibraryFilter)?.DisplayText ?? "All Libraries",
        players = PlayerFilterCriteria.Where(r => !r.IsEmpty)
            .Select(r => new { name = r.Option.Name ?? r.Option.DisplayText, exclude = r.Exclude }).ToList(),
        tagged_only = TaggedOnlyFilter,
        own_only = OwnPhotosOnlyFilter,
        faces = FaceCountFilter,
        people_in_world = PlayerCountFilter,
        min_suggestion_confidence = MinSuggestionConfidence,
        selected_only = SelectedOnlyFilter,
    };

    /// <summary>Photos in enabled libraries - the most any filter can show.</summary>
    private List<PhotoViewModel> PhotosInEnabledLibraries()
    {
        var disabled = _libraries.GetAll().Where(l => !l.Enabled).Select(l => l.Id).ToHashSet();
        return _allPhotos.Where(p => !disabled.Contains(p.Model.LibraryId)).ToList();
    }

    private (List<PhotoViewModel> Shown, int OutsideFilter) Match(PhotoCriteria criteria)
    {
        var matcher = BuildMatcher(criteria);
        var shown = GetFilteredSortedPhotos().Where(matcher).ToList();
        int all = PhotosInEnabledLibraries().Count(matcher);
        return (shown, all - shown.Count);
    }

    private object FindPhotos(PhotoCriteria criteria)
    {
        var (shown, outside) = Match(criteria);
        return new
        {
            matched_shown = shown.Count,
            matched_outside_filter = outside,
            samples = shown.Take(MaxSamples).Select(Sample).ToList(),
        };
    }

    private object Sample(PhotoViewModel p)
    {
        var players = _repo.GetPlayersForPhoto(p.Model.Id).Select(x => x.DisplayName).ToList();
        if (players.Count == 0) players = _repo.GetGamelogInferredPlayersForPhoto(p.Model.Id).Select(x => x.DisplayName).ToList();
        return new
        {
            id = p.Model.Id,
            file = p.FileName,
            taken = CaptureTime.Resolve(p.Model.LocalPath, p.Model.Mtime).ToString("yyyy-MM-dd HH:mm"),
            world = p.Model.WorldName,
            faces = p.DetectedFaceCount,
            people_in_world = p.WorldPlayerCount,
            players,
            avatars_worn = p.WornAvatars.Select(w => new { person = w.Person, avatar = w.Name }).ToList(),
            rating = p.Rating,
            rating_set_by_hand = p.Model.RatingByUser,
            unsafe_score = p.Model.UnsafeScore is double score ? Math.Round(score, 3) : (double?)null,
            sharing = p.ShareDecision,
            blocked_reason = p.BlockReason,
            status = p.RemoteStatus.ToString(),
            selected = p.Selected,
        };
    }

    private object ListOptions(ListOptionsParams p) => p.Kind switch
    {
        "rating" => RatingFilterOptions,
        "status" => StatusFilterOptions,
        "uploaded_as" => UploadCropModeFilterOptions,
        "avatar" => AvatarTypeFilterOptions.Select(o => o.Value).ToList(),
        "library" => LibraryFilterOptions.Select(o => o.DisplayText).ToList(),
        "faces" => FaceCountFilterOptions,
        "people_in_world" => PlayerCountFilterOptions,
        "players" => SearchPlayerFilterOptions(p.Query ?? "", taggedOnly: false)
            .Where(o => o.VrcUserId is not null || o.PersonId is not null)
            .Take(25)
            .Select(o => new { name = o.Name ?? o.DisplayText, kind = o.IsManual ? "manual person" : "VRCX player", shown_as = o.DisplayText })
            .ToList(),
        _ => throw new ControlException(
            "kind must be one of: rating, status, uploaded_as, avatar, library, faces, people_in_world, players."),
    };

    // ---- matching ----

    private Func<PhotoViewModel, bool> BuildMatcher(PhotoCriteria c)
    {
        bool taggedOnly = c.TaggedOnly == true;
        HashSet<long>? required = null;
        foreach (var option in (c.PlayersRequired ?? []).Select(ResolvePlayer))
        {
            var ids = PhotoIdsFor(option, taggedOnly);
            if (required is null) required = ids;
            else required.IntersectWith(ids);
        }
        HashSet<long>? excluded = null;
        foreach (var option in (c.PlayersExcluded ?? []).Select(ResolvePlayer))
        {
            // Excluding someone means "not in it" by any evidence - VRCX presence or a tag.
            (excluded ??= []).UnionWith(PhotoIdsFor(option, taggedOnly: false));
            excluded.UnionWith(PhotoIdsFor(option, taggedOnly: true));
        }

        var libraryNames = _libraries.GetAll().ToDictionary(l => l.Id, l => l.DisplayName);
        if (c.Library is string lib && !libraryNames.Values.Contains(lib, StringComparer.OrdinalIgnoreCase))
        {
            throw new ControlException($"No library named '{lib}'. Libraries: {string.Join(", ", libraryNames.Values)}.");
        }

        return p => c.Matches(new PhotoFacts(
            p.Model.Id,
            p.FileName,
            CaptureTime.Resolve(p.Model.LocalPath, p.Model.Mtime),
            p.Model.WorldName,
            p.Rating,
            p.RemoteStatus.ToString(),
            p.AvatarType,
            p.Model.LibraryId,
            libraryNames.GetValueOrDefault(p.Model.LibraryId),
            _selfUserId is not null && p.Model.AuthorId == _selfUserId,
            p.DetectedFaceCount,
            p.WorldPlayerCount,
            p.Selected,
            p.Model.AvatarTypeConfidence is not null,
            p.BlockReason is not null,
            p.WornAvatars), required, excluded);
    }

    private HashSet<long> PhotoIdsFor(PlayerFilterOption option, bool taggedOnly) =>
        option.VrcUserId is string userId
            ? (taggedOnly ? _faces.GetTaggedPhotoIdsForUser(userId) : _repo.GetPhotoIdsForUser(userId))
            : _faces.GetTaggedPhotoIdsForPerson(option.PersonId!.Value);

    private PlayerFilterOption ResolvePlayer(string name)
    {
        var options = PlayerFilterOptions.Where(o => o.VrcUserId is not null || o.PersonId is not null).ToList();
        PlayerCandidate ToCandidate(PlayerFilterOption o) => new(o.Name ?? o.DisplayText, o.VrcUserId, o.PersonId);

        var resolution = PlayerNameResolver.Resolve(name, options.Select(ToCandidate).ToList(),
            q => SearchPlayerFilterOptions(q, taggedOnly: false)
                .Where(o => o.VrcUserId is not null || o.PersonId is not null)
                .Select(ToCandidate).ToList());
        if (resolution.Kind != PlayerResolutionKind.Found) throw new ControlException(resolution.Describe(name));

        var found = resolution.Player!;
        return options.First(o => o.VrcUserId == found.VrcUserId && o.PersonId == found.PersonId);
    }

    // ---- change ----

    private object SelectPhotos(SelectParams p)
    {
        var criteria = p.Criteria ?? new();
        if (criteria.IsEmpty)
        {
            throw new ControlException("Give at least one criterion (use deselect_all to clear the selection).");
        }
        if (p.Mode is not ("add" or "replace" or "remove"))
        {
            throw new ControlException("mode must be add, replace or remove.");
        }

        var (matched, outside) = Match(criteria);
        var matchedSet = matched.ToHashSet();
        int selectedBefore = SelectedCount;
        int changed = 0;

        void Set(PhotoViewModel photo, bool value)
        {
            if (photo.Selected == value) return;
            photo.Selected = value;
            changed++;
        }

        if (p.Mode == "replace")
        {
            foreach (var photo in _allPhotos.Where(x => x.Selected && !matchedSet.Contains(x)).ToList()) Set(photo, false);
        }
        foreach (var photo in matched) Set(photo, p.Mode != "remove");

        int delta = SelectedCount - selectedBefore;
        if (changed > 0)
        {
            ShowToast(p.Mode == "remove" || delta < 0
                ? $"Claude deselected {Math.Abs(delta)} photo(s)."
                : $"Claude selected {delta} photo(s).");
        }
        return new
        {
            changed,
            selected = SelectedCount,
            matched_shown = matched.Count,
            matched_outside_filter = outside,
            note = outside > 0
                ? $"{outside} more photo(s) match but are hidden by the current filter; widen it with set_filters to include them."
                : null,
        };
    }

    private object DeselectAllForControl()
    {
        int count = SelectedCount;
        foreach (var photo in _allPhotos.Where(x => x.Selected).ToList()) photo.Selected = false;
        if (count > 0) ShowToast($"Claude deselected {count} photo(s).");
        return new { deselected = count, selected = SelectedCount };
    }

    private object SetFilters(SetFiltersParams p)
    {
        // Validate and resolve everything before touching any filter, so a bad value changes
        // nothing.
        string? Check(string name, string? value, IReadOnlyList<string> allowed) =>
            value is null ? null : FilterValues.Validate(name, value, allowed) is string e ? throw new ControlException(e) : value;

        string? rating = Check("rating", p.Rating, RatingFilterOptions);
        string? status = Check("status", p.Status, StatusFilterOptions);
        string? uploadedAs = Check("uploaded_as", p.UploadedAs, UploadCropModeFilterOptions);
        string? avatar = Check("avatar", p.Avatar, AvatarTypeFilterOptions.Select(o => o.Value).ToList());
        string? faces = Check("faces", p.Faces, FaceCountFilterOptions);
        // "3+" is accepted for "3+ (per VRCX)" - the suffix is a UI reminder, not part of the value.
        string? peopleInWorld = p.PeopleInWorld is null ? null
            : PlayerCountFilterOptions.FirstOrDefault(o => o == p.PeopleInWorld || o.StartsWith(p.PeopleInWorld + " ", StringComparison.Ordinal))
              ?? throw new ControlException(FilterValues.Validate("people_in_world", p.PeopleInWorld, PlayerCountFilterOptions)!);
        LibraryFilterOption? library = p.Library is null ? null
            : LibraryFilterOptions.FirstOrDefault(o => string.Equals(o.DisplayText, p.Library, StringComparison.OrdinalIgnoreCase))
              ?? throw new ControlException(FilterValues.Validate("library", p.Library, LibraryFilterOptions.Select(o => o.DisplayText).ToList())!);
        var required = (p.PlayersRequired ?? []).Select(ResolvePlayer).ToList();
        var excluded = (p.PlayersExcluded ?? []).Select(ResolvePlayer).ToList();
        bool replacePlayers = p.PlayersRequired is not null || p.PlayersExcluded is not null;
        // 0.5 = the Filter Photos slider's own maximum, so the user can always see the value.
        if (p.MinSuggestionConfidence is < 0 or > 0.5)
        {
            throw new ControlException("min_suggestion_confidence must be between 0 (off) and 0.5.");
        }

        _applyingFilterState = true;
        try
        {
            if (p.Clear) ResetFiltersToDefaults();
            if (rating is not null) RatingFilter = rating;
            if (status is not null) StatusFilter = status;
            if (uploadedAs is not null) UploadCropModeFilter = uploadedAs;
            if (avatar is not null) AvatarTypeFilter = avatar;
            if (library is not null) LibraryFilter = library.Id;
            if (faces is not null) FaceCountFilter = faces;
            if (peopleInWorld is not null) PlayerCountFilter = peopleInWorld;
            if (p.TaggedOnly is bool tagged) TaggedOnlyFilter = tagged;
            if (p.OwnOnly is bool own) OwnPhotosOnlyFilter = own;
            if (p.MinSuggestionConfidence is double conf) MinSuggestionConfidence = conf;
            if (p.SelectedOnly is bool selectedOnly) SelectedOnlyFilter = selectedOnly;
            if (replacePlayers)
            {
                PlayerFilterCriteria.Clear();
                foreach (var o in required) PlayerFilterCriteria.Add(NewPlayerFilterRow(o));
                foreach (var o in excluded) PlayerFilterCriteria.Add(NewPlayerFilterRow(o, exclude: true));
                OnPlayerFilterCriteriaChanged();
            }
        }
        finally
        {
            _applyingFilterState = false;
        }

        int selectedBefore = SelectedCount;
        var (committed, hidden) = GuardFilterChange(_ => p.AllowDeselect, deferRestore: false);
        if (committed) ShowToast("Claude changed the filters.");
        return new
        {
            committed,
            deselected = committed ? hidden : 0,
            refused = committed ? null
                : $"Not applied: this would deselect {hidden} of the {selectedBefore} selected photos it hides. " +
                  "Ask the user, then repeat with allow_deselect: true to apply anyway.",
            shown = GetFilteredSortedPhotos().Count,
            selected = SelectedCount,
            filters = DescribeFilters(),
        };
    }

    /// <summary>Each photo is one database write on the UI thread; this keeps a call short, and a
    /// mistaken one small.</summary>
    private const int MaxMarkedAtOnce = 500;

    private List<PhotoViewModel> SelectedToMark()
    {
        var selected = _allPhotos.Where(x => x.Selected).ToList();
        if (selected.Count == 0) throw new ControlException("No photos are selected. Select them first with select_photos.");
        if (selected.Count > MaxMarkedAtOnce)
        {
            throw new ControlException($"{selected.Count} photos are selected; mark at most {MaxMarkedAtOnce} at a time.");
        }
        return selected;
    }

    private object RateSelected(RateParams p)
    {
        string[] ratings = RatingFilterOptions.Where(o => o is not ("All" or "(none)")).ToArray();
        if (!ratings.Contains(p.Rating)) throw new ControlException($"rating must be one of: {string.Join(", ", ratings)}.");

        var selected = SelectedToMark();
        var refused = selected.Where(x => SharePolicy.RatingUnblocks(x.Rating, p.Rating)).ToList();
        // A scanner rating that already matches still counts: this makes it the user's own.
        var toRate = selected.Except(refused).Where(x => x.Rating != p.Rating || !x.Model.RatingByUser).ToList();
        var current = toRate.GroupBy(x => x.Rating ?? "(none)").ToDictionary(g => g.Key, g => g.Count());
        int newlyBlocked = toRate.Count(x => x.BlockReason is null && SharePolicy.BlockReason(p.Rating, x.ShareDecision) is not null);
        if (p.Confirm && toRate.Count > 0)
        {
            foreach (var photo in toRate) photo.SetRating(p.Rating);
            RefreshAfterReview();
            ShowToast($"Claude rated {toRate.Count} photo(s) {p.Rating}.");
        }
        return new
        {
            preview = !p.Confirm,
            rating = p.Rating,
            changed = p.Confirm ? toRate.Count : 0,
            would_change = p.Confirm ? 0 : toRate.Count,
            previous_ratings = current,
            newly_blocked = newlyBlocked,
            refused = refused.Count,
            refused_samples = refused.Take(MaxSamples).Select(x => $"{x.FileName}: {x.BlockReason ?? "the user allowed it by hand"}").ToList(),
            refused_note = refused.Count > 0
                ? "Not rated, because a safe rating would unblock them. Only the user can do that, in the app."
                : null,
            next = p.Confirm ? null : "Show this to the user; call again with confirm: true only after they agree.",
        };
    }

    /// <summary>Fills in a photographer only where nothing says who took the photo: a recorded author, the user's own photos
    /// and what the user set by hand always win.</summary>
    private object CreditPhotos(CreditParams p)
    {
        string name = p.Photographer.Trim();
        if (name.Length == 0) throw new ControlException("photographer must not be empty.");
        if (p.Files.Length is 0 or > 500) throw new ControlException("files must name 1 to 500 photos.");

        var wanted = p.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = _allPhotos.Where(x => wanted.Contains(x.FileName)).ToList();
        var info = LoadPhotoInfo();
        var open = found.Where(x => x.Model.PhotographerOverride is null && !info.PhotographerKnown(x.Model)).ToList();
        if (p.Confirm && open.Count > 0)
        {
            SavePhotoInfo(open, new PhotoInfoChange(Photographer: new InfoValue(name)));
            ShowToast($"Claude credited {open.Count} photo(s) to {name}.");
        }
        var missing = wanted.Except(found.Select(x => x.FileName), StringComparer.OrdinalIgnoreCase).ToList();
        return new
        {
            preview = !p.Confirm,
            photographer = name,
            changed = p.Confirm ? open.Count : 0,
            would_change = p.Confirm ? 0 : open.Count,
            already_known = found.Count - open.Count,
            not_found = missing.Count,
            not_found_samples = missing.Take(MaxSamples).ToList(),
        };
    }

    private async Task<object> ListSpareCopiesAsync()
    {
        if (_api is null) throw new ControlException("Not logged in to VRCDN. The user has to log in in the app first.");
        List<RemoteObject> files;
        try { files = await _api.ListObjectsAsync(); }
        catch (Exception ex) { NoteVrcdnException(ex); throw new ControlException($"VRCDN didn't answer: {ex.Message}"); }
        var spare = SpareCopies.Find(files, [.. _allPhotos.Select(p => p.Model)]);
        return new
        {
            files_on_vrcdn = files.Count,
            spare_copies = spare.Count,
            megabytes = Math.Round(spare.Sum(s => s.File.Size) / 1e6, 1),
            samples = spare.OrderByDescending(s => s.File.Size).Take(100)
                .Select(s => new { photo = Path.GetFileName(s.Photo.LocalPath), spare_file = $"{s.File.Id}.{s.File.Extension}", kept_file = s.Photo.RemoteId, megabytes = Math.Round(s.File.Size / 1e6, 1) }).ToList(),
        };
    }

    private async Task<object> TurnForControlAsync(TurnParams p)
    {
        if (p.Files.Length is 0 or > 20) throw new ControlException("files must name 1 to 20 photos.");
        var wanted = p.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = _allPhotos.Where(x => wanted.Contains(x.FileName)).ToList();
        var missing = wanted.Except(found.Select(x => x.FileName), StringComparer.OrdinalIgnoreCase).ToList();
        if (!p.Confirm) return new { preview = true, would_turn = found.Count, on_vrcdn = found.Count(x => x.RemoteStatus == RemoteStatus.Uploaded), not_found = missing };

        var (turned, toUpload, problems) = await TurnPhotosAsync(found, 0);
        if (turned > 0) ShowToast($"Claude turned {turned} photo(s) upside down.");
        return new { preview = false, turned, selected_for_upload = toUpload, problems, not_found = missing };
    }

    private object NeverShareSelected(bool confirm)
    {
        var selected = SelectedToMark();
        var toMark = selected.Where(x => !x.IsNeverShare).ToList();
        int hadOk = toMark.Count(x => x.IsOkToShare);
        int onVrcdn = selected.Count(x => x.RemoteStatus == RemoteStatus.Uploaded);
        if (confirm && toMark.Count > 0)
        {
            foreach (var photo in toMark) photo.SetShareDecision(SharePolicy.Never);
            RefreshAfterReview();
            ShowToast($"Claude marked {toMark.Count} photo(s) Never share.");
        }
        return new
        {
            preview = !confirm,
            changed = confirm ? toMark.Count : 0,
            would_change = confirm ? 0 : toMark.Count,
            already_never_share = selected.Count - toMark.Count,
            replaces_the_users_ok = hadOk,
            already_on_vrcdn = onVrcdn,
            on_vrcdn_note = onVrcdn > 0
                ? "Marking does not take photos down. The user can do that with Remove from VRCDN in the app."
                : null,
            next = confirm ? null : "Show this to the user; call again with confirm: true only after they agree.",
        };
    }

    private async Task<object> UploadForControlAsync(bool confirm)
    {
        var selected = _allPhotos.Where(x => x.Selected).ToList();
        var eligible = selected.Where(x => x.RemoteStatus != RemoteStatus.Uploaded || x.HasPendingCropEdit).ToList();
        // Only a report: RunUploadSelectedAsync applies SharePolicy itself, and nothing here can
        // override it - unblocking a photo is the user's own decision, made in the app.
        var blocked = eligible.Where(x => x.BlockReason is not null).ToList();
        var toUpload = eligible.Except(blocked).ToList();
        if (!confirm)
        {
            return new
            {
                preview = true,
                would_upload = toUpload.Count,
                replaces_existing_vrcdn_copy = toUpload.Count(x =>
                    x.RemoteStatus == RemoteStatus.Uploaded || x.PendingRemovalRemoteId is not null),
                already_uploaded_skipped = selected.Count - eligible.Count,
                blocked = blocked.Count,
                blocked_reasons = blocked.GroupBy(x => x.BlockReason!).ToDictionary(g => g.Key, g => g.Count()),
                blocked_samples = blocked.Take(MaxSamples).Select(x => $"{x.FileName}: {x.BlockReason}").ToList(),
                crops = toUpload.GroupBy(x => x.CropRatioOverride ?? UploadCropModeOriginal)
                    .ToDictionary(g => g.Key, g => g.Count()),
                format = _repo.GetStringSetting(SettingsKeys.UploadImageFormat) == "png" ? "png" : "jpg",
                quota = QuotaDisplay,
                logged_in_to_vrcdn = _api is not null,
                vrcdn_busy = _vrcdnBusy,
                next = "Show this to the user; call again with confirm: true only after they agree.",
            };
        }

        if (_api is null) throw new ControlException("Not logged in to VRCDN. The user needs to log in in the app first.");
        if (_vrcdnBusy) throw new ControlException("An upload or VRCDN removal is already running.");
        if (eligible.Count == 0) throw new ControlException("Nothing selected needs uploading.");
        if (toUpload.Count == 0)
        {
            throw new ControlException(
                $"All {blocked.Count} photo(s) that need uploading are blocked from sharing (e.g. {blocked[0].FileName}: {blocked[0].BlockReason}). " +
                "Only the user can unblock them, with Review Ratings in the app.");
        }

        ShowToast($"Claude started uploading {toUpload.Count} photo(s).");
        UploadResult result;
        try
        {
            result = await RunUploadSelectedAsync();
        }
        catch (VrcdnSessionExpiredException ex)
        {
            NoteVrcdnException(ex);
            throw new ControlException("The VRCDN login had expired, so nothing was uploaded. The app is trying to log in again by itself; try again in a minute, and if it still fails the user needs to log in in the app.");
        }
        if (result.Refusal is not null) throw new ControlException(result.Refusal);
        return new
        {
            uploaded = result.Uploaded,
            failed = result.Failed,
            failures = result.Failures,
            blocked = result.Blocked,
            selected = SelectedCount,
            quota = QuotaDisplay,
        };
    }
}
