using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>
/// When a photo was taken. VRChat writes the local capture time into the screenshot's filename in
/// one of two shapes (date first, or resolution first); there is no stored capture-time column, so
/// the filename is the source of truth and the file's mtime is only a fallback for irregular names.
/// </summary>
public static class CaptureTime
{
    internal static readonly Regex DateFirstPattern = new(
        @"^VRChat_(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})_(?<h>\d{2})-(?<mi>\d{2})-(?<s>\d{2})\.(?<ms>\d{3})_(?<res>\d+x\d+)\.",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static readonly Regex ResolutionFirstPattern = new(
        @"^VRChat_(?<res>\d+x\d+)_(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})_(?<h>\d{2})-(?<mi>\d{2})-(?<s>\d{2})\.(?<ms>\d{3})\.",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Matches either VRChat filename shape; null when the name is irregular.</summary>
    internal static Match? MatchName(string fileName)
    {
        var m = DateFirstPattern.Match(fileName);
        m = m.Success ? m : ResolutionFirstPattern.Match(fileName);
        return m.Success ? m : null;
    }

    public static bool TryParse(string fileName, out DateTime local)
    {
        local = default;
        var m = MatchName(fileName);
        if (m is null) return false;
        int G(string name) => int.Parse(m.Groups[name].Value, CultureInfo.InvariantCulture);
        try
        {
            local = new DateTime(G("y"), G("mo"), G("d"), G("h"), G("mi"), G("s"), G("ms"), DateTimeKind.Unspecified);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false; // a name that looks right but holds an impossible date
        }
    }

    /// <summary>Capture time from the filename, else the file's mtime (Photo.Mtime: an OLE Automation date in UTC) in local
    /// time. Without either, as for a Discord photo (0), 1 January 1970.</summary>
    public static DateTime Resolve(string? localPath, double mtime)
    {
        if (localPath is not null && TryParse(Path.GetFileName(localPath), out var parsed)) return parsed;
        if (mtime <= 0) return new DateTime(1970, 1, 1);
        var local = DateTime.SpecifyKind(DateTime.FromOADate(mtime), DateTimeKind.Utc).ToLocalTime();
        return DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
    }
}
