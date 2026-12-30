using System.Text.RegularExpressions;

namespace VrcPhotoManager.Services;

/// <summary>One avatar change VRCX saw a friend make. The image URLs identify the avatar: the name
/// alone can be empty, and VRCX logs the previous avatar by image only.</summary>
public sealed record AvatarChange(DateTime AtUtc, string? Name, string? Image, string? PreviousImage);

/// <summary>The avatar a tagged person was wearing in a photo. Base is the avatar model named in the
/// avatar's own name ("Manuka"), null when it names none, or several.</summary>
public sealed record WornAvatar(string Person, string Name, string? Base)
{
    public bool Is(string wanted) =>
        string.Equals(wanted, Name, StringComparison.OrdinalIgnoreCase)
        || string.Equals(wanted, Base, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Works out who wore what from VRCX's avatar-change log, instead of guessing from pixels.</summary>
public static class WornAvatars
{
    /// <summary>How old the last seen change may be when no later change confirms it.</summary>
    public static readonly TimeSpan MaxUnconfirmedAge = TimeSpan.FromHours(12);

    private static readonly (string Base, Regex Pattern)[] Bases = new (string, string)[]
    {
        ("Airi", @"\bairi\b|愛莉"), ("Chiffon", "chiffon|シフォン"), ("Chocolat", @"chocolat\b|ショコラ"),
        ("Imeris", "imeris|イメリス"), ("Karin", @"\bkarin\b|カリン"), ("Kikyo", "kikyo|桔梗"),
        ("Kipfel", "kipfel|キプフェル"), ("Lasyusha", "lasyusha|ラシューシャ"), ("Leefa", "leefa|リーファ"),
        ("Lime", @"\blime\b|ライム"), ("Lumina", "lumina|ルミナ"), ("Mafuyu", "mafuyu|真冬"),
        ("Mamehinata", "mamehinata|まめひなた"), ("Manuka", "manuka|マヌカ"), ("Maya", @"\bmaya\b|舞夜"),
        ("Milfy", "milfy|ミルフィ"), ("Milltina", "milltina|ミルティナ"), ("Mizuki", "mizuki|瑞希"),
        ("Moe", @"\bmoe\b|萌"), ("Plum", @"\bplum\b"), ("Rindo", "rindo|竜胆"), ("Rurune", "rurune|ルルネ"),
        ("Rusk", @"\brusk|ラスク"), ("Selestia", "selestia|セレスティア"), ("Shinano", "shinano|しなの"),
        ("Shinra", "shinra|森羅"), ("Sio", @"\bsio\b"), ("Ukon", @"\bukon\b|右近"), ("Velle", @"\bvelle\b"),
        ("Wolferia", "wolferia|ウルフェリア"),
    }.Select(b => (b.Item1, new Regex(b.Item2, RegexOptions.IgnoreCase | RegexOptions.Compiled))).ToArray();

    /// <summary>
    /// The name of the avatar worn at a moment, or null when VRCX can't tell. VRCX misses changes made
    /// while it isn't running, so the change before the photo is only trusted when the next change says
    /// that same avatar was still being worn, or, with no next change yet, when it is recent.
    /// </summary>
    /// <param name="changes">One person's changes, oldest first.</param>
    public static string? WornAt(IReadOnlyList<AvatarChange> changes, DateTime utc)
    {
        int lo = 0, hi = changes.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (changes[mid].AtUtc <= utc) lo = mid + 1; else hi = mid;
        }
        if (lo == 0) return null;

        var worn = changes[lo - 1];
        bool trusted = lo < changes.Count
            ? ImageId(worn.Image) is string id && id == ImageId(changes[lo].PreviousImage)
            : utc - worn.AtUtc <= MaxUnconfirmedAge;
        string name = worn.Name?.Trim() ?? "";
        // VRCX logs "Loading..." when it didn't get the name in time, and sometimes the avatar's id.
        bool named = name.Length > 0 && name != "Loading..." && !name.StartsWith("avtr_", StringComparison.Ordinal);
        return trusted && named ? name : null;
    }

    public static string? BaseOf(string avatarName)
    {
        var hits = Bases.Where(b => b.Pattern.IsMatch(avatarName)).Take(2).ToList();
        return hits.Count == 1 ? hits[0].Base : null;
    }

    /// <summary>The same avatar image appears under several URLs (versions, sizes); its file id doesn't change.</summary>
    private static string? ImageId(string? url)
    {
        var m = Regex.Match(url ?? "", "file_[0-9a-f-]{36}");
        return m.Success ? m.Value : null;
    }
}
