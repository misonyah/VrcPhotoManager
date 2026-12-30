using System.IO;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace VrcPhotoManager.Services;

public record VrcxPhotoAuthor(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("displayName")] string DisplayName);

public record VrcxPhotoWorld(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("instanceId")] string? InstanceId);

public record VrcxPhotoMetadata(
    [property: JsonPropertyName("author")] VrcxPhotoAuthor? Author,
    [property: JsonPropertyName("world")] VrcxPhotoWorld? World,
    [property: JsonPropertyName("players")] List<VrcxPhotoAuthor>? Players);

/// <summary>
/// Who took a screenshot and where, from the PNG's own text chunks - no need to correlate against
/// VRCX's database by timestamp. Two sources, best first: the JSON note VRCX embeds at capture time
/// (author, world/instance, full player list with id+displayName), then the XMP fields VRChat itself
/// writes (author and world, no players). Photo editors like Lightroom drop the VRCX chunk but carry
/// its note into XMP as dc:description, so that is read as a VRCX note too. Reads the raw PNG chunk
/// structure directly (tEXt/iTXt) rather than depending on exiftool.exe or a heavier imaging library.
/// </summary>
public static class PngMetadataReader
{
    /// <summary>Raise when the reader learns a new source: a scan then looks once more at photos
    /// without an author (see ScanLocalFolderLibraryAsync).</summary>
    public const int Version = 2;

    private const string VrcxKeyword = "Description", XmpKeyword = "XML:com.adobe.xmp";
    private const int MaxTextChunk = 16 * 1024 * 1024;

    private static readonly XNamespace Vrc = "http://ns.vrchat.com/vrc/1.0/";
    private static readonly XNamespace Xmp = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    public static VrcxPhotoMetadata? TryRead(string pngPath)
    {
        using var fs = new FileStream(pngPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return TryRead(fs);
    }

    public static VrcxPhotoMetadata? TryRead(Stream png)
    {
        var (note, xmpText) = ReadTextChunks(png);
        var vrcx = ParseVrcxNote(note);
        if (vrcx is { Author: not null, World: not null } || ParseXml(xmpText) is not { } xmp) return vrcx;

        vrcx ??= ParseVrcxNote(FirstItem(xmp, Dc + "description"));
        var author = vrcx?.Author ?? VrchatAuthor(xmp);
        var world = vrcx?.World ?? VrchatWorld(xmp);
        return vrcx is null && author is null && world is null ? null : new VrcxPhotoMetadata(author, world, vrcx?.Players);
    }

    private static VrcxPhotoAuthor? VrchatAuthor(XDocument xmp) =>
        Property(xmp, Vrc + "AuthorID") is { } id && (Property(xmp, Xmp + "Author") ?? FirstItem(xmp, Dc + "creator")) is { } name
            ? new VrcxPhotoAuthor(id, name) : null;

    private static VrcxPhotoWorld? VrchatWorld(XDocument xmp) =>
        Property(xmp, Vrc + "WorldID") is { } id && Property(xmp, Vrc + "WorldDisplayName") is { } name
            ? new VrcxPhotoWorld(name, id, null) : null;

    /// <summary>VRChat writes XMP properties as elements, Lightroom rewrites them as attributes.</summary>
    private static string? Property(XDocument xmp, XName name) =>
        Clean(xmp.Descendants(name).FirstOrDefault()?.Value ?? xmp.Descendants().Attributes(name).FirstOrDefault()?.Value);

    private static string? FirstItem(XDocument xmp, XName name) =>
        Clean(xmp.Descendants(name).Descendants(Rdf + "li").FirstOrDefault()?.Value);

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static VrcxPhotoMetadata? ParseVrcxNote(string? json)
    {
        if (json is null) return null;
        try
        {
            var note = System.Text.Json.JsonSerializer.Deserialize<VrcxPhotoMetadata>(json);
            return note is { Author: null, World: null, Players: null } ? null : note;
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // not VRCX-tagged, or a format this doesn't understand - not fatal
        }
    }

    private static XDocument? ParseXml(string? text)
    {
        if (text is null) return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(text.Trim('\0', '\uFEFF', ' ', '\r', '\n')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static (string? VrcxNote, string? Xmp) ReadTextChunks(Stream png)
    {
        string? note = null, xmp = null;
        using var br = new BinaryReader(png, Encoding.UTF8, leaveOpen: true);

        byte[] signature = br.ReadBytes(8);
        if (signature.Length != 8 || signature[1] != 'P' || signature[2] != 'N' || signature[3] != 'G') return (null, null);

        while (png.Position + 12 <= png.Length)
        {
            uint length = ReadUInt32BigEndian(br);
            string type = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (length > png.Length - png.Position) break; // cut off or not a real chunk
            // zTXt (compressed) not used by VRCX or VRChat as of this writing
            if (type is "tEXt" or "iTXt" && length <= MaxTextChunk)
            {
                byte[] data = br.ReadBytes((int)length);
                note ??= type == "tEXt" ? DecodeTEXt(data, VrcxKeyword) : DecodeITXt(data, VrcxKeyword);
                xmp ??= type == "iTXt" ? DecodeITXt(data, XmpKeyword) : null;
                png.Seek(4, SeekOrigin.Current); // CRC, not verified
            }
            else
            {
                png.Seek((long)length + 4, SeekOrigin.Current); // never load the picture itself
            }
            if (type == "IEND") break;
        }
        return (note, xmp);
    }

    private static string? DecodeTEXt(byte[] data, string keyword)
    {
        int nullIndex = Array.IndexOf(data, (byte)0);
        if (nullIndex < 0) return null;
        string key = Encoding.Latin1.GetString(data, 0, nullIndex);
        if (key != keyword) return null;
        return Encoding.Latin1.GetString(data, nullIndex + 1, data.Length - nullIndex - 1);
    }

    private static string? DecodeITXt(byte[] data, string keyword)
    {
        int pos = Array.IndexOf(data, (byte)0);
        if (pos < 0) return null;
        string key = Encoding.UTF8.GetString(data, 0, pos);
        if (key != keyword) return null;

        pos++; // skip null
        if (pos + 2 > data.Length || data[pos] != 0) return null; // compressed text isn't supported
        pos += 2; // compression flag + method bytes
        pos = Array.IndexOf(data, (byte)0, pos) + 1; // skip language tag
        pos = Array.IndexOf(data, (byte)0, pos) + 1; // skip translated keyword
        return Encoding.UTF8.GetString(data, pos, data.Length - pos);
    }

    private static uint ReadUInt32BigEndian(BinaryReader br)
    {
        Span<byte> bytes = stackalloc byte[4];
        br.Read(bytes);
        return (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
    }
}
