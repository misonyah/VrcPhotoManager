using System.Buffers.Binary;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>Reads a PNG's pixel size from its first 33 bytes (signature + IHDR chunk).</summary>
public static class PngHeader
{
    public const int Length = 33;
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool TryReadSize(ReadOnlySpan<byte> first33, out int width, out int height)
    {
        width = height = 0;
        if (first33.Length < Length || !first33[..8].SequenceEqual(Signature)) return false;
        if (!first33.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(first33.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(first33.Slice(20, 4));
        return width > 0 && height > 0;
    }
}
