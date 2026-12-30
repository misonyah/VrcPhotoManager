using System.IO;
using System.Text.Json;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

public class GalleryPeopleTests
{
    private static readonly byte[] DummySalt = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    // Same vectors the world's shader is checked against, dummy salt 00..1f.
    [Theory]
    [InlineData("Alice", 0, "024327bb8c08de37")]
    [InlineData("Alice", 1, "d0b175f5d536a1ae")]
    [InlineData("Alice", 1000, "f38911f07ca52707")]
    [InlineData("Alice", 200000, "4c81f940e77799cf")]
    [InlineData(" padded ", 1000, "dd3a77e1cf0eef57")]
    [InlineData("Zo\u00eb", 1000, "825181e88d8c79f1")]
    [InlineData("Zoe\u0308", 1000, "bf767116572dd60d")]
    [InlineData("\U0001f63aCat", 1000, "28086bbde89b9e7b")]
    public void NameHash_MatchesTestVectors(string name, int iterations, string expected) =>
        Assert.Equal(expected, GalleryPeople.NameHash(DummySalt, name, iterations));

    private static PeopleDocument Build(params TaggedPerson[] people) =>
        GalleryPeople.Build("2026-01-02T03:04:05+00:00", DummySalt, 2, people, ["r1", "r2", "r3"]);

    [Fact]
    public void Build_MapsEveryNameAndPhotoToTheSamePerson()
    {
        var doc = Build(new(["Alice", "OldAlice"], ["r1", "r2"]), new(["Bob"], ["r2"]));

        Assert.Equal(2, doc.People);
        int alice = doc.Names.Single(n => n.Hash == GalleryPeople.NameHash(DummySalt, "Alice", 2)).Person;
        int bob = doc.Names.Single(n => n.Hash == GalleryPeople.NameHash(DummySalt, "Bob", 2)).Person;
        Assert.Equal(alice, doc.Names.Single(n => n.Hash == GalleryPeople.NameHash(DummySalt, "OldAlice", 2)).Person);
        Assert.Equal([0, 1], new[] { alice, bob }.Order());
        Assert.Equal([alice], doc.Photos.Single(p => p.RemoteId == "r1").Persons);
        Assert.Equal([0, 1], doc.Photos.Single(p => p.RemoteId == "r2").Persons);
        Assert.DoesNotContain(doc.Photos, p => p.RemoteId == "r3");
        Assert.Equal(doc.Names.Select(n => n.Hash).Order(StringComparer.Ordinal), doc.Names.Select(n => n.Hash));
    }

    [Fact]
    public void Build_NameSharedByTwoPeople_ListsBoth()
    {
        var doc = Build(new(["Alice"], ["r1"]), new(["Alice"], ["r2"]));
        Assert.Equal(2, doc.Names.Count);
        Assert.Single(doc.Names.Select(n => n.Hash).Distinct());
        Assert.Equal([0, 1], doc.Names.Select(n => n.Person).Order());
    }

    [Fact]
    public void Build_LeavesOutPeopleWithoutExportedPhotosOrNames()
    {
        var doc = Build(new(["Alice"], ["not-exported"]), new([], ["r1"]), new(["Bob", "Bob"], ["r3"]));
        Assert.Equal(1, doc.People);
        Assert.Single(doc.Names);
        Assert.Equal("r3", Assert.Single(doc.Photos).RemoteId);
    }

    [Fact]
    public void Build_ShufflesPersonNumbers()
    {
        var people = Enumerable.Range(0, 40).Select(i => new TaggedPerson([$"Name{i}"], ["r1"])).ToArray();
        int[] Numbers()
        {
            var byHash = Build(people).Names.ToDictionary(n => n.Hash, n => n.Person);
            return [.. people.Select(p => byHash[GalleryPeople.NameHash(DummySalt, p.Names.Single(), 2)])];
        }
        Assert.NotEqual(Numbers(), Numbers());
    }

    [Fact]
    public void Serialize_HasOnlyTheAgreedFields()
    {
        string json = GalleryPeople.Serialize(Build(new TaggedPerson(["Alice"], ["r1"])));
        Assert.DoesNotContain("Alice", json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(["format", "formatVersion", "generated", "salt", "iterations", "people", "names", "photos"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("vrc-photo-gallery-people", root.GetProperty("format").GetString());
        Assert.Equal("1.0", root.GetProperty("formatVersion").GetString());
        Assert.Equal(DummySalt, root.GetProperty("salt").GetBytesFromBase64());
        Assert.Equal(["hash", "person"], root.GetProperty("names")[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(["remoteId", "persons"], root.GetProperty("photos")[0].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Salt_IsCreatedOnceAndDiffersBetweenDatabases()
    {
        using var a = new TempDb();
        using var b = new TempDb();
        byte[] salt = GalleryPeople.GetOrCreateSalt(a.Photos);
        Assert.Equal(32, salt.Length);
        Assert.Equal(salt, GalleryPeople.GetOrCreateSalt(a.Photos));
        Assert.NotEqual(salt, GalleryPeople.GetOrCreateSalt(b.Photos));
    }

    /// <summary>Tags a person on a photo, the way the Tag Faces window stores it.</summary>
    internal static void Tag(TempDb db, long photoId, string? userId, string label, bool confirmed = true, bool deletedFace = false)
    {
        var faces = new FaceRepository(db.Path);
        long person = (userId is null ? faces.CreatePerson(label) : faces.FindOrCreatePersonByVrcUserId(userId, label)).Id;
        long face = faces.AddManualFace(photoId, new FaceBox(1, 1, 10, 10)).Id;
        faces.UpsertFaceLabel(face, person, confirmed, FaceLabelSource.Manual);
        if (!deletedFace) return;
        using var ctx = db.Context();
        ctx.DetectedFaces.Single(f => f.Id == face).Deleted = true;
        ctx.SaveChanges();
    }

    [Fact]
    public void Source_CountsOnlyConfirmedTagsOfPeopleWithAVrchatAccount()
    {
        using var db = new TempDb();
        long photo = db.AddUploadedPhoto("r1").Id;
        Tag(db, photo, "usr_a", "Alice");
        Tag(db, photo, "usr_b", "Bob", confirmed: false);
        Tag(db, photo, "usr_c", "Carol", deletedFace: true);
        Tag(db, photo, null, "Somebody");

        var person = Assert.Single(new GalleryPeopleSource(db.Photos, new FaceRepository(db.Path), () => []).Load());
        Assert.Equal(["Alice"], person.Names);
        Assert.Equal(["r1"], person.RemoteIds);
    }

    [Fact]
    public void Source_CollectsCurrentAndPastNames_AndUsesTheLabelOnlyWhenNothingElseIsKnown()
    {
        using var db = new TempDb();
        long photo = db.AddUploadedPhoto("r1").Id;
        Tag(db, photo, "usr_a", "Nickname");
        var faces = new FaceRepository(db.Path);
        faces.UpsertKnownVrcUsersAndGetAll([("usr_a", "Alice")]);
        faces.AddAlias("usr_a", "OlderAlice");

        var person = Assert.Single(new GalleryPeopleSource(db.Photos, faces,
            () => [("usr_a", "OldestAlice"), ("usr_a", "Alice"), ("usr_a", ""), ("usr_other", "Mallory")]).Load());
        Assert.Equal(["Alice", "OlderAlice", "OldestAlice"], person.Names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Source_JoinsTagsOfRowsThatShareOneUpload()
    {
        using var db = new TempDb();
        long first = db.AddUploadedPhoto("same", "a.png").Id, second = db.AddUploadedPhoto("same", "b.png").Id;
        Tag(db, first, "usr_a", "Alice");
        Tag(db, second, "usr_b", "Bob");

        var people = new GalleryPeopleSource(db.Photos, new FaceRepository(db.Path), () => []).Load();
        Assert.Equal(["Alice", "Bob"], people.Select(p => p.Names.Single()).Order());
        Assert.All(people, p => Assert.Equal(["same"], p.RemoteIds));
    }

    [Fact]
    public void Settings_DefaultAndLimits()
    {
        using var db = new TempDb();
        Assert.Equal(200000, GalleryPeopleSettings.Load(db.Photos).Iterations);
        GalleryPeopleSettings.Save(db.Photos, new GalleryPeopleSettings(5000));
        Assert.Equal(5000, GalleryPeopleSettings.Load(db.Photos).Iterations);
        db.Photos.SetStringSetting(SettingsKeys.GalleryPeopleIterations, "0");
        Assert.Equal(1, GalleryPeopleSettings.Load(db.Photos).Iterations);
    }
}
