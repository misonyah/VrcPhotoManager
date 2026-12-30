using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>
/// Frames of a photo video: one photo per second, held for five frames of
/// which the first is a key frame. Under the picture area a strip of 16 black or white blocks holds the frame number, so a
/// world can check that the player really shows the frame it asked for.
/// </summary>
public static class PhotoVideo
{
    public const int LayoutVersion = 2;
    public const int Width = 2048;
    public const int PictureHeight = 1152;
    public const int StripHeight = 16;
    public const int Height = PictureHeight + StripHeight;
    public const int StripBits = 16;
    /// <summary>Copies of each photo, so a player that lands a frame late still shows it.</summary>
    public const int FramesPerPhoto = 5;
    public const int FrameBytes = Width * Height * 4;

    /// <summary>The frame's BGRA pixels, where the photo is in it, and whether it lies on its side (turned 90 degrees
    /// clockwise, for tall photos, which would lose almost half their resolution upright). Photos are only ever scaled
    /// down. The photo's edge pixels are repeated to the edge of the picture area so that nothing bleeds into it.</summary>
    public static (byte[] Bgra, Int32Rect Rect, bool Rotated) Frame(BitmapSource photo, int number) => WpfThread.Run(() =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(number);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(number, 1 << StripBits);
        static double Fit(int w, int h) => Math.Min(1, Math.Min((double)Width / w, (double)PictureHeight / h));
        bool rotated = Fit(photo.PixelHeight, photo.PixelWidth) > Fit(photo.PixelWidth, photo.PixelHeight);
        BitmapSource turned = rotated ? new TransformedBitmap(photo, new RotateTransform(90)) : photo;
        if (turned.CanFreeze) turned.Freeze();
        double scale = Fit(turned.PixelWidth, turned.PixelHeight);
        int w = Math.Clamp((int)Math.Round(turned.PixelWidth * scale), 1, Width);
        int h = Math.Clamp((int)Math.Round(turned.PixelHeight * scale), 1, PictureHeight);
        var picture = w == turned.PixelWidth && h == turned.PixelHeight ? turned : SheetRenderer.Downscale(turned, w, h);
        BitmapSource bgra = picture.Format == PixelFormats.Bgra32 ? picture : new FormatConvertedBitmap(picture, PixelFormats.Bgra32, null, 0);

        var frame = new byte[FrameBytes];
        const int stride = Width * 4;
        bgra.CopyPixels(new Int32Rect(0, 0, w, h), frame, stride, 0);
        for (int y = 0; y < h && w < Width; y++)
        {
            int last = y * stride + (w - 1) * 4;
            for (int o = last + 4; o < (y + 1) * stride; o += 4) Buffer.BlockCopy(frame, last, frame, o, 4);
        }
        for (int y = h; y < PictureHeight; y++) Buffer.BlockCopy(frame, (h - 1) * stride, frame, y * stride, stride);

        const int block = Width / StripBits;
        for (int y = PictureHeight; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int o = y * stride + x * 4;
                byte v = (number >> (x / block) & 1) != 0 ? (byte)255 : (byte)0;
                frame[o] = frame[o + 1] = frame[o + 2] = v;
                frame[o + 3] = 255;
            }
        return (frame, new Int32Rect(0, 0, w, h), rotated);
    });
}

/// <summary>Turns frames into a video file, one at a time: a room of 30 frames would be 290 MB in memory.</summary>
public interface IVideoEncoder
{
    /// <summary>Writes an .mp4 to <paramref name="path"/> and checks that every frame can be jumped to and carries
    /// its number. Throws GalleryPublishException when it can't.</summary>
    Task EncodeAsync(IAsyncEnumerable<byte[]> frames, int crf, string path, CancellationToken ct);
}

public sealed class FfmpegVideoEncoder(string ffmpegPath) : IVideoEncoder
{
    /// <summary>The configured ffmpeg.exe, else the first one on PATH, else null.</summary>
    public static string? Find(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured.Trim()) ? configured.Trim() : null;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => Path.Combine(d.Trim('"'), "ffmpeg.exe")).FirstOrDefault(File.Exists);
    }

    public async Task EncodeAsync(IAsyncEnumerable<byte[]> frames, int crf, string path, CancellationToken ct)
    {
        int count = 0;
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Counted([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var frame in frames.WithCancellation(token)) { count++; yield return frame; }
        }
        await RunAsync(
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{PhotoVideo.Width}x{PhotoVideo.Height}", "-r", "1", "-i", "-",
            "-vf", $"fps={PhotoVideo.FramesPerPhoto},scale=out_color_matrix=bt709:out_range=tv,format=yuv420p",
            "-c:v", "libx264", "-preset", "veryslow", "-tune", "stillimage", "-crf", crf.ToString(CultureInfo.InvariantCulture),
            "-g", $"{PhotoVideo.FramesPerPhoto}", "-keyint_min", $"{PhotoVideo.FramesPerPhoto}", "-sc_threshold", "0", "-bf", "0",
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
            "-map_metadata", "-1", "-movflags", "+faststart", path,
        ], Counted(ct), ct);

        // Once only the key frames (one per photo), once all frames.
        if (!await NumbersAreRightAsync(path, ["-skip_frame", "nokey"], count, 1, ct) || !await NumbersAreRightAsync(path, [], count, PhotoVideo.FramesPerPhoto, ct))
            throw new GalleryPublishException("The encoded video failed its check: a frame is missing, is no key frame, or has the wrong number.");
    }

    /// <summary>Each strip block of the decoded frames becomes one grey pixel; every photo must appear <paramref name="copies"/> times in a row.</summary>
    private async Task<bool> NumbersAreRightAsync(string path, string[] decode, int photos, int copies, CancellationToken ct)
    {
        var strips = await RunAsync(
        [
            "-hide_banner", "-loglevel", "error", .. decode, "-i", path,
            "-vf", $"crop={PhotoVideo.Width}:{PhotoVideo.StripHeight}:0:{PhotoVideo.PictureHeight},scale={PhotoVideo.StripBits}:1:flags=area,format=gray",
            "-fps_mode", "passthrough", "-f", "rawvideo", "-",
        ], null, ct);
        bool good = strips.Length == photos * copies * PhotoVideo.StripBits;
        for (int i = 0; good && i < strips.Length; i++)
            good = strips[i] >= 128 == ((i / PhotoVideo.StripBits / copies >> (i % PhotoVideo.StripBits) & 1) != 0);
        return good;
    }

    /// <summary>Runs ffmpeg with the given input and returns what it writes to its standard output.</summary>
    private async Task<byte[]> RunAsync(string[] args, IAsyncEnumerable<ReadOnlyMemory<byte>>? input, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new GalleryPublishException("Could not start ffmpeg.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new GalleryPublishException($"Could not start ffmpeg: {ex.Message}");
        }
        using (process)
        {
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, CancellationToken.None);
            try
            {
                try
                {
                    if (input is not null)
                        await foreach (var frame in input.WithCancellation(ct)) await process.StandardInput.BaseStream.WriteAsync(frame, ct);
                    process.StandardInput.Close();
                }
                catch (IOException) { } // ffmpeg gave up and closed the pipe: its own message and exit code say why
                await process.WaitForExitAsync(ct);
            }
            finally
            {
                if (!process.HasExited) process.Kill();
            }
            string message = (await errors).Trim();
            await copy;
            if (process.ExitCode != 0) throw new GalleryPublishException($"ffmpeg failed: {(message.Length > 300 ? message[..300] : message)}");
            return output.ToArray();
        }
    }
}
