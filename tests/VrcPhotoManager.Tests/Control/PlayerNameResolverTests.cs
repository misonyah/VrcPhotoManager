using VrcPhotoManager.Services.Control;
using Xunit;

namespace VrcPhotoManager.Tests.Control;

public class PlayerNameResolverTests
{
    private static readonly PlayerCandidate Mika = new("Mika", "usr_1", null);
    private static readonly PlayerCandidate Mikan = new("Mikan", "usr_2", null);
    private static readonly PlayerCandidate Rook = new("Rook", null, 7);
    private static readonly IReadOnlyList<PlayerCandidate> All = [Mika, Mikan, Rook];

    private static IReadOnlyList<PlayerCandidate> Contains(string q) =>
        All.Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

    [Fact]
    public void ExactNameWins_OverFuzzySuperset()
    {
        var r = PlayerNameResolver.Resolve("mika", All, Contains);
        Assert.Equal(PlayerResolutionKind.Found, r.Kind);
        Assert.Equal(Mika, r.Player);
    }

    [Fact]
    public void SingleFuzzyMatch_IsFound()
    {
        var r = PlayerNameResolver.Resolve("roo", All, Contains);
        Assert.Equal(PlayerResolutionKind.Found, r.Kind);
        Assert.Equal(Rook, r.Player);
    }

    [Fact]
    public void SeveralFuzzyMatches_AreAmbiguous()
    {
        var r = PlayerNameResolver.Resolve("mi", All, Contains);
        Assert.Equal(PlayerResolutionKind.Ambiguous, r.Kind);
        Assert.Equal([Mika, Mikan], r.Candidates);
        Assert.Contains("Mika", r.Describe("mi"));
        Assert.Contains("Mikan", r.Describe("mi"));
    }

    [Fact]
    public void NoMatch_IsNotFound()
    {
        var r = PlayerNameResolver.Resolve("zed", All, Contains);
        Assert.Equal(PlayerResolutionKind.NotFound, r.Kind);
        Assert.Empty(r.Candidates);
    }

    [Fact]
    public void Ambiguous_ListsAtMostTen()
    {
        var many = Enumerable.Range(0, 15).Select(i => new PlayerCandidate($"Player{i}", $"usr_{i}", null)).ToList();
        var r = PlayerNameResolver.Resolve("player", many, q => many);
        Assert.Equal(10, r.Candidates.Count);
    }
}
