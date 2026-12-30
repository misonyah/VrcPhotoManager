using System.Buffers.Text;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services.Gallery;

// gallery_people.json, format 1.0: who is tagged in which gallery photo,
// with display names only as salted hashes. Never add names, user ids, face boxes or confidences here.

public sealed record PeopleDocument(string Format, string FormatVersion, string Generated, byte[] Salt, int Iterations,
    int People, IReadOnlyList<PeopleName> Names, IReadOnlyList<PeoplePhoto> Photos);
public sealed record PeopleName(string Hash, int Person);
public sealed record PeoplePhoto(string RemoteId, IReadOnlyList<int> Persons);

/// <summary>One person: every display name they are known by, and the uploads they are tagged in.</summary>
public sealed record TaggedPerson(IReadOnlyCollection<string> Names, IReadOnlyCollection<string> RemoteIds);

public static class GalleryPeople
{
    public const string FileName = "gallery_people.json";
    public const string FormatName = "vrc-photo-gallery-people";
    public const string FormatVersion = "1.0";
    private const int SaltLength = 32;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>h = SHA-256(salt || UTF-8 name), then <paramref name="iterations"/> times
    /// h = SHA-256(h || salt); the first 8 bytes in lower-case hex. The name is used exactly as
    /// VRChat shows it: no trimming, case change or Unicode normalization.</summary>
    public static string NameHash(ReadOnlySpan<byte> salt, string name, int iterations)
    {
        byte[] block = new byte[SHA256.HashSizeInBytes + salt.Length];
        var hash = block.AsSpan(0, SHA256.HashSizeInBytes);
        salt.CopyTo(block.AsSpan(SHA256.HashSizeInBytes));

        SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(name)], hash);
        Span<byte> next = stackalloc byte[SHA256.HashSizeInBytes];
        for (int i = 0; i < iterations; i++)
        {
            SHA256.HashData(block, next);
            next.CopyTo(hash);
        }
        return Convert.ToHexStringLower(hash[..8]);
    }

    /// <summary>People without a name or without an exported photo are left out. Person numbers are
    /// random and names are sorted by hash, so neither order says anything about who is who.</summary>
    public static PeopleDocument Build(string generated, byte[] salt, int iterations, IEnumerable<TaggedPerson> tagged,
        IReadOnlyList<string> exportedRemoteIds)
    {
        var exported = exportedRemoteIds.ToHashSet(StringComparer.Ordinal);
        TaggedPerson[] people = [.. tagged.Where(p => p.Names.Count > 0 && p.RemoteIds.Any(exported.Contains))];
        RandomNumberGenerator.Shuffle(people.AsSpan());

        var names = people.SelectMany((p, person) => p.Names.Distinct(StringComparer.Ordinal).Select(name => (name, person)))
            .AsParallel().Select(x => new PeopleName(NameHash(salt, x.name, iterations), x.person))
            .AsEnumerable().OrderBy(n => n.Hash, StringComparer.Ordinal).ThenBy(n => n.Person).ToList();

        var inPhoto = people.SelectMany((p, person) => p.RemoteIds.Distinct(StringComparer.Ordinal).Select(id => (id, person)))
            .ToLookup(x => x.id, x => x.person, StringComparer.Ordinal);
        var photos = exportedRemoteIds.Where(inPhoto.Contains).Select(id => new PeoplePhoto(id, [.. inPhoto[id].Order()])).ToList();

        return new PeopleDocument(FormatName, FormatVersion, generated, salt, iterations, people.Length, names, photos);
    }

    public static string Serialize(PeopleDocument doc) => JsonSerializer.Serialize(doc, Options);

    /// <summary>Written to a temp file and renamed, so a reader never sees half a file.</summary>
    public static void Write(string path, PeopleDocument doc)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, Serialize(doc), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>This database's own salt: random, created on first use, then the same for every export.</summary>
    public static byte[] GetOrCreateSalt(PhotoRepository repo)
    {
        if (repo.GetStringSetting(SettingsKeys.GalleryPeopleSalt) is { } stored && Base64.IsValid(stored)
            && Convert.FromBase64String(stored) is { Length: SaltLength } existing)
            return existing;
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        repo.SetStringSetting(SettingsKeys.GalleryPeopleSalt, Convert.ToBase64String(salt));
        return salt;
    }
}

/// <summary>Everyone with a confirmed face tag on a gallery photo, from the app's own data plus the
/// name history VRCX has (<paramref name="vrcxNames"/>), which also covers names the app's capped
/// alias list has dropped.</summary>
public sealed class GalleryPeopleSource(PhotoRepository photos, FaceRepository faces, Func<IEnumerable<(string UserId, string Name)>> vrcxNames)
{
    public IReadOnlyList<TaggedPerson> Load()
    {
        // Rows that share one upload are one gallery photo, so their tags add up.
        var remoteIds = photos.GetGalleryCandidates().ToDictionary(p => p.Id, p => p.RemoteId!);
        var tags = faces.GetTaggedVrcUsers().Where(t => remoteIds.ContainsKey(t.PhotoId)).ToList();

        var names = faces.GetKnownVrcUsers().Select(u => (u.UserId, Name: u.DisplayName))
            .Concat(faces.GetAllAliasesGroupedByUser().SelectMany(g => g.Value.Select(alias => (UserId: g.Key, Name: alias))))
            .Concat(vrcxNames())
            .Where(n => !string.IsNullOrWhiteSpace(n.Name))
            .ToLookup(n => n.UserId, n => n.Name, StringComparer.Ordinal);

        return tags.GroupBy(t => t.VrcUserId, StringComparer.Ordinal).Select(person =>
        {
            // The tag's own label can be a nickname, which could be some other visitor's display name.
            var known = names[person.Key].Distinct(StringComparer.Ordinal).ToList();
            return new TaggedPerson(known.Count > 0 ? known : [person.First().Name],
                [.. person.Select(t => remoteIds[t.PhotoId]).Distinct(StringComparer.Ordinal)]);
        }).ToList();
    }
}

/// <summary>Settings > General > Advanced: how often a name is hashed.</summary>
public sealed record GalleryPeopleSettings(int Iterations)
{
    public const int DefaultIterations = 200_000;
    public const int MaxIterations = 10_000_000;

    public static GalleryPeopleSettings Load(PhotoRepository repo) => new(
        int.TryParse(repo.GetStringSetting(SettingsKeys.GalleryPeopleIterations), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? Math.Clamp(n, 1, MaxIterations) : DefaultIterations);

    public static void Save(PhotoRepository repo, GalleryPeopleSettings s) => repo.SetStringSetting(SettingsKeys.GalleryPeopleIterations,
        Math.Clamp(s.Iterations, 1, MaxIterations).ToString(CultureInfo.InvariantCulture));
}
