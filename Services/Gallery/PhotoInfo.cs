using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>What a gallery says about a photo: the user's own corrections (Photo.*Override, Caption) over the
/// detected values. selfUserId is the user's VRChat id from VRCX, or null when VRCX can't tell.</summary>
public sealed partial class PhotoInfo(string? selfUserId, IReadOnlyDictionary<long, string> localRoots)
{
    public const string UnknownPhotographer = "?";

    /// <summary>In the dynamic gallery's lists: the user took it. The world knows their name, so it needn't be online.</summary>
    public const string OwnerPhotographer = "*";

    public static PhotoInfo Load(PhotoRepository photos, string? selfUserId) => new(selfUserId, photos.GetLocalLibraryRoots());

    public static string? World(Photo p) => Clean(p.WorldOverride) ?? Clean(p.WorldName);

    /// <summary>The detected id belongs to the detected name, so a corrected world has none.</summary>
    public static string? WorldId(Photo p) => Clean(p.WorldOverride) is null ? p.WorldId : null;

    public static DateTime Captured(Photo p) =>
        PhotoDate.TryParse(p.CapturedOverride, out var own) ? own : CaptureTime.Resolve(p.LocalPath, p.Mtime);

    /// <summary>Who to credit, or null for no credit line. Never an id.</summary>
    public string? Photographer(Photo p) => p.PhotographerOverride is { } own ? Clean(own) : DefaultPhotographer(p);

    /// <summary>The credit when the user hasn't set one: nobody for the user's own photos, "?" when it isn't recorded.</summary>
    public string? DefaultPhotographer(Photo p)
    {
        if (!string.IsNullOrEmpty(p.AuthorId))
        {
            // Without the user's own id their photos can't be told apart: no credit beats crediting them on every photo.
            if (selfUserId is null || p.AuthorId == selfUserId) return null;
            return Clean(p.AuthorDisplayName) ?? UnknownPhotographer;
        }
        return IsInMonthFolder(p) ? null : UnknownPhotographer;
    }

    /// <summary>True for the user's own photos as far as anything says so, unless a credit (or none) was set by hand.
    /// VRChat saves prints in the same folders, and those are often somebody else's: they need a recorded author.</summary>
    public bool IsOwn(Photo p) => p.PhotographerOverride is null && DefaultPhotographer(p) is null && !CreditSkipped(p)
        && (!string.IsNullOrEmpty(p.AuthorId) || (p.Width, p.Height) is not (2048, 1440));

    /// <summary>False when nothing says who took this photo. The user's own photos count as known, also without a credit line.</summary>
    public bool PhotographerKnown(Photo p) => (Clean(p.PhotographerOverride) ?? DefaultPhotographer(p)) != UnknownPhotographer;

    /// <summary>True when this photo's credit was left out only because the user's own id is unknown.</summary>
    public bool CreditSkipped(Photo p) => selfUserId is null && p.PhotographerOverride is null && !string.IsNullOrEmpty(p.AuthorId);

    /// <summary>VRChat saves the user's own photos in yyyy-MM folders directly under the library's folder.</summary>
    private bool IsInMonthFolder(Photo p)
    {
        if (p.LocalPath is null || !localRoots.TryGetValue(p.LibraryId, out string? root)) return false;
        string? folder = Path.GetDirectoryName(p.LocalPath);
        return folder is not null && MonthFolder().IsMatch(Path.GetFileName(folder))
            && string.Equals(Path.GetDirectoryName(folder)?.TrimEnd('\\', '/'), Path.GetFullPath(root).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="credits">False leaves out photographer and caption, for formats that don't have them.</param>
    public LayoutPhoto ToLayout(Photo p, bool credits) => new(p.Id, p.RemoteId!, Captured(p), World(p), WorldId(p),
        p.Rating ?? GalleryPhotos.UnratedRating, credits ? Photographer(p) : null, credits ? Clean(p.Caption) : null);

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])$")]
    private static partial Regex MonthFolder();
}

/// <summary>The local date and time a user types for a photo, and how it is stored (ISO 8601 without offset).</summary>
public static class PhotoDate
{
    private static readonly string[] Formats = [.. new[] { "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF" }
        .SelectMany(f => new[] { f, f.Replace(" ", "'T'") }), "yyyy-MM-dd"];

    public static bool TryParse(string? text, out DateTime local) =>
        DateTime.TryParseExact(text?.Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out local) && local.Year >= 2000;

    public static string Store(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
    public static string Display(DateTime local) => local.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
}

/// <summary>A field to save; Value null takes the correction away.</summary>
public sealed record InfoValue(string? Value);

/// <summary>Corrections to save for one or more photos. A null member stays as it is.</summary>
public sealed record PhotoInfoChange(InfoValue? Photographer = null, InfoValue? World = null, InfoValue? Caption = null, InfoValue? Captured = null)
{
    public bool IsEmpty => this == new PhotoInfoChange();
}

/// <summary>One field of the Edit Info dialog, over one or many photos. Photos that differ show as Mixed and stay
/// untouched until something is entered or the field is reset: typing and deleting again never clears them.</summary>
public sealed class PhotoInfoField
{
    private readonly string? _stored;
    private bool _reset;

    /// <param name="stored">The saved value of every photo: null when not set, "" for "no credit".</param>
    public PhotoInfoField(IEnumerable<string?> stored)
    {
        var values = stored.Distinct(StringComparer.Ordinal).ToList();
        Mixed = values.Count > 1;
        _stored = Mixed ? null : values.FirstOrDefault();
        Text = _stored ?? "";
        NoCredit = _stored == "";
    }

    public bool Mixed { get; }
    public string Text { get; set; }
    public bool NoCredit { get; set; }

    /// <summary>The photos still differ and will be left alone.</summary>
    public bool KeepsMixed => Mixed && Change is null;

    public void Reset() => (Text, NoCredit, _reset) = ("", false, true);

    public InfoValue? Change
    {
        get
        {
            string? value = NoCredit ? "" : string.IsNullOrWhiteSpace(Text) ? null : Text.Trim();
            bool changed = Mixed ? value is not null || _reset : value != _stored;
            return changed ? new InfoValue(value) : null;
        }
    }
}
