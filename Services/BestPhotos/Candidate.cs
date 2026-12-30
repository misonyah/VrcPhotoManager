using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.BestPhotos;

/// <summary>One analysed photo that may be shared. People: VRChat user ids recorded in the world.</summary>
public sealed record Candidate(long Id, DateTime Time, string? WorldId, bool Uploaded, IReadOnlyList<string> People, PhotoAnalysis Analysis)
{
    /// <summary>How clearly people are in view, 0-1: 1 is one close face or a group at some distance.</summary>
    public double Presence { get; init; } = 1;

    public TagVector Tags { get; } = TagVector.FromBytes(Analysis.Tags);

    private readonly double[] _layout = Normalise(Analysis.Layout);

    /// <summary>How alike the brightness layouts are, -1..1.</summary>
    public double LayoutSimilarity(Candidate other)
    {
        if (_layout.Length != other._layout.Length) return 0;
        double sum = 0;
        for (int i = 0; i < _layout.Length; i++) sum += _layout[i] * other._layout[i];
        return sum;
    }

    /// <summary>A difference nobody would care about.</summary>
    public bool LooksIdentical(Candidate other) => LayoutSimilarity(other) >= 0.99 && Tags.Similarity(other.Tags) >= 0.985;

    private static double[] Normalise(byte[] grid)
    {
        if (grid.Length == 0) return [];
        double mean = grid.Average(b => (double)b);
        double norm = Math.Sqrt(grid.Sum(b => (b - mean) * (b - mean)));
        return [.. grid.Select(b => norm < 1 ? 0 : (b - mean) / norm)];
    }
}

/// <summary>A photo's strongest tags as (tag number, strength 0..255).</summary>
public sealed class TagVector
{
    public const int MaxTags = 64;

    private readonly (ushort Tag, byte Value)[] _tags;
    private readonly double _norm;

    public TagVector(IEnumerable<(ushort Tag, byte Value)> tags)
    {
        _tags = [.. tags.OrderBy(t => t.Tag)];
        _norm = Math.Sqrt(_tags.Sum(t => (double)t.Value * t.Value));
    }

    public static TagVector FromScores(IReadOnlyList<float> scores) => new(scores
        .Select((s, i) => (Tag: (ushort)i, Value: (byte)Math.Clamp(Math.Round(s * 255), 0, 255)))
        .Where(t => t.Value > 0).OrderByDescending(t => t.Value).ThenBy(t => t.Tag).Take(MaxTags));

    public static TagVector FromBytes(byte[] bytes) =>
        new(Enumerable.Range(0, bytes.Length / 3).Select(i => ((ushort)(bytes[i * 3] | bytes[i * 3 + 1] << 8), bytes[i * 3 + 2])));

    public byte[] ToBytes() => [.. _tags.SelectMany(t => new[] { (byte)t.Tag, (byte)(t.Tag >> 8), t.Value })];

    /// <summary>Cosine similarity, 0..1.</summary>
    public double Similarity(TagVector other)
    {
        if (_norm == 0 || other._norm == 0) return 0;
        double dot = 0;
        for (int i = 0, j = 0; i < _tags.Length && j < other._tags.Length;)
        {
            if (_tags[i].Tag < other._tags[j].Tag) i++;
            else if (_tags[i].Tag > other._tags[j].Tag) j++;
            else dot += (double)_tags[i++].Value * other._tags[j++].Value;
        }
        return dot / (_norm * other._norm);
    }
}
