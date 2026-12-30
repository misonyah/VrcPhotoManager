using System.Buffers.Binary;

namespace VrcPhotoManager.Services.Gallery.Dynamic;

/// <summary>A file of BC1 pictures: "VGP1", the number of pictures, 24 bytes about each (width, height, format, mips, offset,
/// length), the pictures, then "VGR1" and the version, so a world can tell that a cached copy is older than its list.</summary>
public static class RoomFile
{
    public const int TrailerLength = 8;

    /// <summary>Unity's TextureFormat.DXT1.</summary>
    private const int FormatDxt1 = 10;

    public static byte[] Build(IReadOnlyList<(string RemoteId, int W, int H, int Mips, byte[] Bc1)> photos, int version)
    {
        int offset = 8 + 24 * photos.Count, end = offset + photos.Sum(p => p.Bc1.Length);
        var file = new byte[end + TrailerLength];
        "VGP1"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), photos.Count);
        for (int i = 0; i < photos.Count; i++)
        {
            var p = photos[i];
            int[] head = [p.W, p.H, FormatDxt1, p.Mips, offset, p.Bc1.Length];
            for (int k = 0; k < head.Length; k++) BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8 + 24 * i + 4 * k), head[k]);
            p.Bc1.CopyTo(file, offset);
            offset += p.Bc1.Length;
        }
        "VGR1"u8.CopyTo(file.AsSpan(end));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(end + 4), version);
        return file;
    }

    public static int? Version(byte[] file) => file.Length >= TrailerLength && file.AsSpan(file.Length - TrailerLength, 4).SequenceEqual("VGR1"u8)
        ? BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 4)) : null;
}
