using System.Buffers.Binary;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

public class RoomFileTests
{
    [Fact]
    public void Build_WritesHeaderPicturesAndVersion()
    {
        byte[] a = [.. Enumerable.Repeat((byte)1, 100)], b = [.. Enumerable.Repeat((byte)2, 60)];
        var file = RoomFile.Build([("remote-0001", 16, 8, 5, a), ("remote-0002", 8, 8, 4, b)], 7);
        int[] Head(int entry) => [.. Enumerable.Range(0, 6).Select(i => BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(8 + entry * 24 + i * 4)))];
        int first = 8 + 24 * 2;
        Assert.Equal("VGP1"u8.ToArray(), file[..4]);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4)));
        Assert.Equal([16, 8, 10, 5, first, 100], Head(0));
        Assert.Equal([8, 8, 10, 4, first + 100, 60], Head(1));
        Assert.Equal([.. a, .. b], file[first..(first + 160)]);
        Assert.Equal(first + 160 + RoomFile.TrailerLength, file.Length);
        Assert.Equal(7, RoomFile.Version(file));
        Assert.Null(RoomFile.Version(file[..^1]));
    }
}
