using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>Something the user clicked in the gallery world. Id is DynamicLayout.ShortId, or the profile's
/// slot in 12 hex digits for Default.</summary>
public sealed record WorldDecision(DateTime Utc, GalleryDecision Decision, string Id);

/// <summary>How far one VRChat log was read, and the world its client was in at that point.</summary>
public sealed record LogPosition(long Offset, string? World, string? NextWorld);

/// <summary>Reads what the user decided inside the gallery world from VRChat's own logs: a world can't send anything, but it
/// can write a line there. Any world can write such a line, so it counts only while the client is in the gallery's world and
/// only with the gallery's building id.</summary>
public sealed partial class GalleryLogReader(string folder, string buildingId, string worldId)
{
    private const int ChunkBytes = 4 << 20;

    public static string DefaultFolder => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "..", "LocalLow", "VRChat", "VRChat"));

    /// <summary>Everything new since the positions, which are updated. Only complete lines are read.</summary>
    public IReadOnlyList<WorldDecision> Read(Dictionary<string, LogPosition> positions)
    {
        var found = new List<WorldDecision>();
        if (!Directory.Exists(folder)) return found;
        var files = Directory.GetFiles(folder, "output_log_*.txt").ToDictionary(f => Path.GetFileName(f)!, StringComparer.OrdinalIgnoreCase);
        foreach (string gone in positions.Keys.Where(k => !files.ContainsKey(k)).ToList()) positions.Remove(gone);
        foreach (var (name, path) in files)
        {
            var at = positions.GetValueOrDefault(name) ?? new LogPosition(0, null, null);
            try { positions[name] = ReadFile(path, at, found); }
            catch (IOException) { /* VRChat has it; next time */ }
        }
        return [.. found.OrderBy(d => d.Utc)];
    }

    private LogPosition ReadFile(string path, LogPosition at, List<WorldDecision> found)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < at.Offset) at = new LogPosition(0, null, null);
        var buffer = new byte[ChunkBytes];
        while (stream.Length > at.Offset)
        {
            stream.Position = at.Offset;
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            int end = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(0, read - 1)) + 1;
            if (end == 0)
            {
                if (read < buffer.Length) break;    // a line still being written
                end = read;                         // no line is this long: skip it
            }
            foreach (string line in Encoding.UTF8.GetString(buffer, 0, end).Split('\n')) at = Line(line.TrimEnd('\r'), at, found);
            at = at with { Offset = at.Offset + end };
        }
        return at;
    }

    private LogPosition Line(string line, LogPosition at, List<WorldDecision> found)
    {
        if (LinePattern().Match(line) is not { Success: true } m) return at;
        string text = m.Groups["text"].Value;
        if (text.StartsWith("[Behaviour] ", StringComparison.Ordinal))
        {
            if (WorldPattern().Match(text) is { Success: true } next) return at with { NextWorld = next.Groups[1].Value };
            if (text.StartsWith("[Behaviour] Entering Room", StringComparison.Ordinal)) return at with { World = at.NextWorld };
            if (text.StartsWith("[Behaviour] OnLeftRoom", StringComparison.Ordinal)) return at with { World = null };
            return at;
        }
        if (at.World != worldId || DecisionPattern().Match(text) is not { Success: true } d || d.Groups["building"].Value != buildingId) return at;
        if (!DateTime.TryParseExact(m.Groups["time"].Value, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var utc)) return at;
        found.Add(new WorldDecision(utc, Enum.Parse<GalleryDecision>(d.Groups["what"].Value, ignoreCase: true), d.Groups["id"].Value));
        return at;
    }

    public static Dictionary<string, LogPosition> LoadPositions(string? json) =>
        string.IsNullOrEmpty(json) ? new(StringComparer.OrdinalIgnoreCase) : new(JsonSerializer.Deserialize<Dictionary<string, LogPosition>>(json)!, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?<time>\d{4}\.\d\d\.\d\d \d\d:\d\d:\d\d) \w+ +-  (?<text>.*)$")]
    private static partial Regex LinePattern();

    [GeneratedRegex(@"^\[Behaviour\] (?:Destination set: |Joining )(wrld_[0-9a-f-]{36})")]
    private static partial Regex WorldPattern();

    [GeneratedRegex(@"^\[PhotoGallery\] (?<what>remove|approve|reject|default) (?<building>[0-9a-f]{32}) (?<id>[0-9a-f]{12})$")]
    private static partial Regex DecisionPattern();
}
