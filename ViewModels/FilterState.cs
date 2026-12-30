namespace VrcPhotoManager.ViewModels;

/// <summary>One Filter Photos player row, frozen - see FilterState.</summary>
public sealed record PlayerCriterion(MainViewModel.PlayerFilterOption Option, bool Exclude);

/// <summary>Every user-facing filter value at one moment, frozen. MainViewModel keeps the last
/// committed snapshot so a filter change the user cancels (because it would deselect photos it
/// hides) can be put back exactly, player rows included. Sort, thumbnail size and grid width are
/// deliberately not part of it: they reorder or reflow the grid but never change which photos
/// are shown, so they can never hide a selected photo.</summary>
public sealed record FilterState(
    string Rating,
    string Status,
    string UploadCropMode,
    string AvatarType,
    long? Library,
    IReadOnlyList<PlayerCriterion> Players,
    bool TaggedOnly,
    bool OwnOnly,
    string FaceCount,
    string PlayerCount,
    double MinSuggestionConfidence,
    bool SelectedOnly);

/// <summary>What a pending change would do to the selection: Hidden of the Selected photos
/// would stop being shown, and so would be deselected. Cause is the sentence's subject ("This
/// filter", "Turning off this library").</summary>
public sealed record DeselectWarning(string Cause, int Hidden, int Selected);
