using System.Buffers.Binary;
using System.IO;
using System.Text;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class PngMetadataReaderTests
{
    private const string Note = """{"application":"VRCX","version":1,"author":{"id":"usr_note","displayName":"NoteName"},"world":{"name":"Note World","id":"wrld_note","instanceId":"wrld_note:1"},"players":[{"id":"usr_note","displayName":"NoteName"},{"id":"usr_b","displayName":"B"}]}""";

    private const string VrchatXmp = """
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
          <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:xmp="http://ns.adobe.com/xap/1.0/">
            <rdf:Description><xmp:CreatorTool>VRChat</xmp:CreatorTool><xmp:Author>GameName &amp; Co</xmp:Author></rdf:Description>
            <rdf:Description xmlns:vrc="http://ns.vrchat.com/vrc/1.0/">
              <vrc:WorldID>wrld_game</vrc:WorldID><vrc:WorldDisplayName>Game World</vrc:WorldDisplayName><vrc:AuthorID>usr_game</vrc:AuthorID>
            </rdf:Description>
          </rdf:RDF>
        </x:xmpmeta>
        """;

    private static string Lightroom(string description) => $"""
        <?xpacket begin="\uFEFF" id="W5M0MpCehiHzreSzNTczkc9d"?>
        <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
          <rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:vrc="http://ns.vrchat.com/vrc/1.0/"
              vrc:WorldID="wrld_game" vrc:WorldDisplayName="Game World" vrc:AuthorID="usr_game">
            <dc:creator><rdf:Seq><rdf:li>GameName</rdf:li></rdf:Seq></dc:creator>
            {description}
          </rdf:Description></rdf:RDF></x:xmpmeta>
        <?xpacket end="w"?>
        """;

    private static byte[] Text(string keyword, string text) => [.. Encoding.UTF8.GetBytes(keyword), 0, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)];

    private static VrcxPhotoMetadata? Read(params (string Type, byte[] Data)[] chunks)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        foreach (var (type, data) in (IEnumerable<(string, byte[])>)[("IHDR", new byte[13]), .. chunks, ("IDAT", new byte[5000]), ("IEND", [])])
        {
            byte[] length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            ms.Write([.. length, .. Encoding.ASCII.GetBytes(type), .. data, 0, 0, 0, 0]);
        }
        ms.Position = 0;
        return PngMetadataReader.TryRead(ms);
    }

    [Fact]
    public void VrcxNote_WinsOverVrchatsFields()
    {
        var meta = Read(("iTXt", Text("XML:com.adobe.xmp", VrchatXmp)), ("iTXt", Text("Description", Note)))!;
        Assert.Equal(new VrcxPhotoAuthor("usr_note", "NoteName"), meta.Author);
        Assert.Equal("wrld_note", meta.World!.Id);
        Assert.Equal(2, meta.Players!.Count);
    }

    [Fact]
    public void VrchatsOwnFields_AreTheFallback()
    {
        var meta = Read(("iTXt", Text("XML:com.adobe.xmp", VrchatXmp)))!;
        Assert.Equal(new VrcxPhotoAuthor("usr_game", "GameName & Co"), meta.Author);
        Assert.Equal(new VrcxPhotoWorld("Game World", "wrld_game", null), meta.World);
        Assert.Null(meta.Players);
    }

    [Fact]
    public void Lightroom_KeepsTheVrcxNoteInItsDescription()
    {
        string description = $"""<dc:description><rdf:Alt><rdf:li xml:lang="x-default">{Note}</rdf:li></rdf:Alt></dc:description>""";
        var meta = Read(("iTXt", Text("XML:com.adobe.xmp", Lightroom(description))))!;
        Assert.Equal("usr_note", meta.Author!.Id);
        Assert.Equal(2, meta.Players!.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<dc:description><rdf:Alt><rdf:li>A nice day</rdf:li></rdf:Alt></dc:description>")]
    public void Lightroom_WithoutTheNote_UsesVrchatsFields(string description)
    {
        var meta = Read(("iTXt", Text("XML:com.adobe.xmp", Lightroom(description))))!;
        Assert.Equal(new VrcxPhotoAuthor("usr_game", "GameName"), meta.Author);
        Assert.Equal("Game World", meta.World!.Name);
    }

    [Theory]
    [InlineData("<not xml")]
    [InlineData("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"/>")]
    [InlineData("<!DOCTYPE a [<!ENTITY b \"c\">]><a>&b;</a>")]
    public void OtherXmp_IsNoMetadata(string xmp) => Assert.Null(Read(("iTXt", Text("XML:com.adobe.xmp", xmp))));

    [Fact]
    public void PlainPng_And_TruncatedFile_AreNoMetadata()
    {
        Assert.Null(Read());
        Assert.Null(PngMetadataReader.TryRead(new MemoryStream([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0x7F, 0xFF, 0xFF, 0xFF, (byte)'I', (byte)'D', (byte)'A', (byte)'T', 1, 2, 3, 4])));
    }

    [Fact]
    public void StoringMetadataWithoutAWorld_KeepsTheInferredOne_AndRecordedPlayersReplaceInferredOnes()
    {
        using var db = new TempDb();
        long id = db.AddUploadedPhoto("r1", world: null).Id;
        db.Photos.SetWorldNameInferred(id, "Gamelog World", "wrld_log");
        db.Photos.InsertGamelogInferredPlayers(id, [("usr_x", "X")]);

        db.Photos.SetVrcxMetadata(id, "usr_a", "A", null, null);
        var photo = db.Photos.GetAll().Single(p => p.Id == id);
        Assert.Equal(("usr_a", "Gamelog World", true), (photo.AuthorId, photo.WorldName, photo.WorldNameInferred));
        Assert.Single(db.Photos.GetGamelogInferredPlayersForPhoto(id));

        db.Photos.SetVrcxMetadata(id, "usr_a", "A", "Real World", "wrld_real", [("usr_a", "A")]);
        photo = db.Photos.GetAll().Single(p => p.Id == id);
        Assert.Equal(("Real World", "wrld_real", false), (photo.WorldName, photo.WorldId, photo.WorldNameInferred));
        Assert.Empty(db.Photos.GetGamelogInferredPlayersForPhoto(id));
    }
}
