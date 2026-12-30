namespace VrcPhotoManager.Services.Control;

/// <summary>A pickable person: a VRCX-observed player (VrcUserId) or a manually registered one
/// (PersonId) - the same two kinds as MainViewModel.PlayerFilterOption. Name is the plain display
/// name, without the "(tagged/present)" or "(manual)" suffix the dropdown shows.</summary>
public sealed record PlayerCandidate(string Name, string? VrcUserId, long? PersonId)
{
    public string Kind => PersonId is not null ? "manual person" : "VRCX player";
}

public enum PlayerResolutionKind { Found, Ambiguous, NotFound }

public sealed record PlayerResolution(PlayerResolutionKind Kind, PlayerCandidate? Player, IReadOnlyList<PlayerCandidate> Candidates)
{
    /// <summary>The error Claude gets back - lists candidates so it can ask the user or retry
    /// with the exact name.</summary>
    public string Describe(string query) => Kind switch
    {
        PlayerResolutionKind.Found => $"'{query}' is {Player!.Name}.",
        PlayerResolutionKind.NotFound => $"No player matches '{query}'.",
        _ => $"'{query}' matches several players; use one exact name: "
             + string.Join("; ", Candidates.Select(c => $"{c.Name} ({c.Kind})")) + ".",
    };
}

/// <summary>Turns a name Claude was given into exactly one player, or refuses. Claude must never
/// silently act on the first of several fuzzy matches - selecting the wrong person's photos (and
/// then maybe uploading them) is the costly mistake here.</summary>
public static class PlayerNameResolver
{
    private const int MaxCandidates = 10;

    public static PlayerResolution Resolve(
        string name, IReadOnlyList<PlayerCandidate> all, Func<string, IReadOnlyList<PlayerCandidate>> fuzzy)
    {
        var exact = all.Where(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return new(PlayerResolutionKind.Found, exact[0], exact);
        if (exact.Count > 1) return new(PlayerResolutionKind.Ambiguous, null, exact.Take(MaxCandidates).ToList());

        var matches = fuzzy(name);
        return matches.Count switch
        {
            0 => new(PlayerResolutionKind.NotFound, null, []),
            1 => new(PlayerResolutionKind.Found, matches[0], matches),
            _ => new(PlayerResolutionKind.Ambiguous, null, matches.Take(MaxCandidates).ToList()),
        };
    }
}
