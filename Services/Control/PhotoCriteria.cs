using System.ComponentModel;
using System.Text.Json.Serialization;

namespace VrcPhotoManager.Services.Control;

/// <summary>What Claude asks for in find_photos/select_photos - every field optional, all of
/// them combined with AND. Players are given by name here; the app resolves them to photo-id
/// sets (PlayerNameResolver + its own presence/tag lookups) before calling Matches, which keeps
/// Matches free of any database or UI dependency.</summary>
public sealed record PhotoCriteria
{
    [JsonPropertyName("files"), Description("Only these photos, by file name without folder.")]
    public string[]? Files { get; init; }

    /// <summary>Detected faces in frame. "Group photo" = 2.</summary>
    [JsonPropertyName("faces_min"), Description("Minimum detected faces in frame. A \"group photo\" is faces_min: 2.")]
    public int? FacesMin { get; init; }
    [JsonPropertyName("faces_max"), Description("Maximum detected faces in frame.")]
    public int? FacesMax { get; init; }

    /// <summary>VRCX-recorded instance occupancy - everyone in the world, not who's in frame.</summary>
    [JsonPropertyName("people_in_world_min"), Description("Minimum people VRCX recorded in the whole instance - not who is in frame.")]
    public int? PeopleInWorldMin { get; init; }

    [JsonPropertyName("players_required"), Description("Player names that must all be in the photo (VRCX presence, or a confirmed face tag with tagged_only).")]
    public string[]? PlayersRequired { get; init; }
    [JsonPropertyName("players_excluded"), Description("Player names that must not be in the photo, e.g. yourself for \"everyone but me\".")]
    public string[]? PlayersExcluded { get; init; }

    /// <summary>Required players must have a confirmed face tag, not just VRCX presence.</summary>
    [JsonPropertyName("tagged_only"), Description("Required players must have a confirmed face tag, not just VRCX presence.")]
    public bool? TaggedOnly { get; init; }

    /// <summary>Case-insensitive substring of the world name.</summary>
    [JsonPropertyName("world"), Description("World name contains this text (case-insensitive).")]
    public string? World { get; init; }

    [JsonPropertyName("taken_after"), Description("Taken on or after this date (YYYY-MM-DD).")]
    public DateOnly? TakenAfter { get; init; }
    [JsonPropertyName("taken_before"), Description("Taken on or before this date (YYYY-MM-DD).")]
    public DateOnly? TakenBefore { get; init; }

    [JsonPropertyName("rating"), Description("Content rating: general, sensitive, questionable, explicit, or (none) for unrated.")]
    public string? Rating { get; init; }
    [JsonPropertyName("status"), Description("VRCDN upload status: NotUploaded, Uploading, Uploaded, Failed, Blocked (may not be shared), or \"Blocked, on VRCDN\" (may not be shared but already uploaded).")]
    public string? Status { get; init; }
    [JsonPropertyName("avatar"), Description("Avatar name or base, exactly as list_options kind=avatar shows it: what VRCX recorded a tagged friend wearing, or what the classifier detected.")]
    public string? Avatar { get; init; }

    /// <summary>Library display name (case-insensitive).</summary>
    [JsonPropertyName("library"), Description("Library name, as list_options kind=library shows it.")]
    public string? Library { get; init; }

    [JsonPropertyName("own_only"), Description("Only photos you took yourself.")]
    public bool? OwnOnly { get; init; }
    [JsonPropertyName("selected"), Description("true = only currently selected photos, false = only unselected ones.")]
    public bool? Selected { get; init; }

    [JsonIgnore]
    public bool IsEmpty =>
        (Files is null || Files.Length == 0) && FacesMin is null && FacesMax is null && PeopleInWorldMin is null
        && (PlayersRequired is null || PlayersRequired.Length == 0)
        && (PlayersExcluded is null || PlayersExcluded.Length == 0)
        && World is null && TakenAfter is null && TakenBefore is null
        && IsAll(Rating) && IsAll(Status) && IsAll(Avatar) && Library is null
        && OwnOnly is null && Selected is null;

    /// <summary>requiredPlayerPhotos: photos containing every required player (null = no
    /// required players). excludedPlayerPhotos: photos containing any excluded player.</summary>
    public bool Matches(PhotoFacts f, ISet<long>? requiredPlayerPhotos, ISet<long>? excludedPlayerPhotos)
    {
        if (Files is { Length: > 0 } files && !files.Contains(f.FileName, StringComparer.OrdinalIgnoreCase)) return false;
        if (FacesMin is int fmin && f.Faces < fmin) return false;
        if (FacesMax is int fmax && f.Faces > fmax) return false;
        if (PeopleInWorldMin is int pmin && f.PeopleInWorld < pmin) return false;
        if (World is string w && (f.WorldName is null || !f.WorldName.Contains(w, StringComparison.OrdinalIgnoreCase))) return false;

        if (TakenAfter is not null || TakenBefore is not null)
        {
            if (f.CapturedAt is not DateTime at) return false;
            var day = DateOnly.FromDateTime(at);
            if (TakenAfter is DateOnly after && day < after) return false;
            if (TakenBefore is DateOnly before && day > before) return false;
        }

        if (!IsAll(Rating) && !RatingMatches(Rating!, f.Rating)) return false;
        if (!IsAll(Status) && !StatusMatches(Status!, f)) return false;
        if (!IsAll(Avatar) && !AvatarMatches(Avatar!, f)) return false;
        if (Library is string l && !string.Equals(l, f.LibraryName, StringComparison.OrdinalIgnoreCase)) return false;
        if (OwnOnly is true && !f.Own) return false;
        if (Selected is bool sel && f.Selected != sel) return false;

        if (requiredPlayerPhotos is not null && !requiredPlayerPhotos.Contains(f.Id)) return false;
        if (excludedPlayerPhotos is not null && excludedPlayerPhotos.Contains(f.Id)) return false;
        return true;
    }

    /// <summary>The dropdowns' own "show everything" values (Any / All) are no criterion at all,
    /// so a value copied from list_options never silently matches nothing.</summary>
    private static bool IsAll(string? value) => value is null or "Any" or "All";

    /// <summary>Same special values as the Avatar dropdown (MainViewModel.GetFilteredSortedPhotos):
    /// "Unclassified" = never run through the classifier, "No confident match" = classified but
    /// below the confidence floor.</summary>
    private static bool AvatarMatches(string wanted, PhotoFacts f) => wanted switch
    {
        "Unclassified" => !f.AvatarClassified,
        "No confident match" => f.AvatarClassified && f.AvatarType is null,
        _ => string.Equals(wanted, f.AvatarType, StringComparison.OrdinalIgnoreCase)
            || (f.WornAvatars?.Any(w => w.Is(wanted)) ?? false),
    };

    /// <summary>The two Blocked values of the Status dropdown are about SharePolicy, not about the
    /// upload state itself.</summary>
    private static bool StatusMatches(string wanted, PhotoFacts f) => wanted.ToLowerInvariant() switch
    {
        "blocked" => f.Blocked,
        "blocked, on vrcdn" => f.Blocked && string.Equals(f.Status, "Uploaded", StringComparison.OrdinalIgnoreCase),
        _ => string.Equals(wanted, f.Status, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>"(none)" means unrated - the same spelling as the Rating dropdown.</summary>
    private static bool RatingMatches(string wanted, string? actual) =>
        wanted == "(none)" ? actual is null : string.Equals(wanted, actual, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The per-photo values criteria are matched against, copied off a PhotoViewModel.</summary>
public sealed record PhotoFacts(
    long Id,
    string? FileName,
    DateTime? CapturedAt,
    string? WorldName,
    string? Rating,
    string Status,
    string? AvatarType,
    long LibraryId,
    string? LibraryName,
    bool Own,
    int Faces,
    int PeopleInWorld,
    bool Selected,
    bool AvatarClassified = true,
    bool Blocked = false,
    IReadOnlyList<WornAvatar>? WornAvatars = null);
