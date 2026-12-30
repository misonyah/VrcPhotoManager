using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Models;

namespace VrcPhotoManager.Services.BestPhotos;

/// <summary>Measures one photo with the WD14 tagger that also rates photos: once for the whole photo,
/// then for each of its largest faces, where a smile is still visible in a group shot.</summary>
public sealed class PhotoAnalyser
{
    private const int MaxFaces = 6;

    /// <summary>Large enough for a face in a group photo; an 8K original doesn't need more.</summary>
    private const int DecodeWidth = 3840;

    private readonly WdTaggerService _tagger;
    private readonly int[] _smile, _closed, _camera, _gesture, _menu;

    public PhotoAnalyser(WdTaggerService tagger)
    {
        _tagger = tagger;
        _smile = Find("smile", "grin", ":d", "happy");
        _closed = Find("closed_eyes");
        _camera = Find("looking_at_viewer");
        _gesture = Find("hug", "holding_hands", "headpat", "heart_hands", "waving", "v");
        _menu = Find("user_interface", "fake_screenshot");
    }

    // A tag this model doesn't know simply never counts.
    private int[] Find(params string[] names) => [.. names.Select(_tagger.IndexOfTag).Where(i => i >= 0)];

    /// <summary>width and height: the size the face boxes were measured in.</summary>
    public PhotoAnalysis Analyse(long photoId, string path, int width, int height, IReadOnlyList<DetectedFace> faces)
    {
        var photo = Load(path, width);
        double scaleX = (double)photo.PixelWidth / width, scaleY = (double)photo.PixelHeight / height;
        float[] whole = _tagger.TagScores(photo);

        double sum = 0, smile = 0, closed = 0, camera = 0, cut = 0;
        foreach (var f in faces.OrderByDescending(f => (double)f.Width * f.Height).Take(MaxFaces))
        {
            double weight = Math.Sqrt((double)f.Width * f.Height);
            if (weight <= 0) continue;
            double margin = 0.35 * Math.Max(f.Width, f.Height);
            int left = (int)Math.Clamp((f.X - margin) * scaleX, 0, photo.PixelWidth - 1);
            int top = (int)Math.Clamp((f.Y - margin) * scaleY, 0, photo.PixelHeight - 1);
            int right = (int)Math.Clamp((f.X + f.Width + margin) * scaleX, left + 1, photo.PixelWidth);
            int bottom = (int)Math.Clamp((f.Y + f.Height + margin) * scaleY, top + 1, photo.PixelHeight);
            float[] face = _tagger.TagScores(new CroppedBitmap(photo, new Int32Rect(left, top, right - left, bottom - top)));

            sum += weight;
            smile += weight * Max(face, _smile);
            closed += weight * Max(face, _closed);
            camera += weight * Max(face, _camera);
            bool touchesEdge = f.X <= 0.004 * width || f.Y <= 0.004 * height
                || f.X + f.Width >= 0.996 * width || f.Y + f.Height >= 0.996 * height;
            if (touchesEdge) cut += weight;
        }
        if (sum == 0) sum = 1;

        var (layout, sharpness, brightness) = MeasureLight(photo);
        return new PhotoAnalysis
        {
            PhotoId = photoId, Faces = faces.Count,
            Smile = smile / sum, EyesClosed = closed / sum, Camera = camera / sum, CutOff = cut / sum,
            Gesture = Max(whole, _gesture), Menu = Max(whole, _menu),
            Sharpness = sharpness, Brightness = brightness, Layout = layout, Tags = TagVector.FromScores(whole).ToBytes(),
        };
    }

    private static double Max(float[] scores, int[] tags) => tags.Length == 0 ? 0 : tags.Max(i => scores[i]);

    private static BitmapSource Load(string path, int width)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        if (width > DecodeWidth) b.DecodePixelWidth = DecodeWidth;
        b.UriSource = new Uri(path);
        b.EndInit();
        b.Freeze();
        return b;
    }

    public static (byte[] Layout, double Sharpness, double Brightness) MeasureLight(BitmapSource photo)
    {
        const int w = 256, h = 144, cell = w / PhotoAnalysis.LayoutWidth;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.Fant);
        using (var dc = visual.RenderOpen()) dc.DrawImage(photo, new Rect(0, 0, w, h));
        var small = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        small.Render(visual);
        byte[] px = new byte[w * h * 4];
        small.CopyPixels(px, w * 4, 0);
        var grey = new double[w * h];
        for (int i = 0; i < grey.Length; i++) grey[i] = 0.114 * px[i * 4] + 0.587 * px[i * 4 + 1] + 0.299 * px[i * 4 + 2];

        var cells = new double[PhotoAnalysis.LayoutSize];
        double edges = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double g = grey[y * w + x];
                cells[y / cell * PhotoAnalysis.LayoutWidth + x / cell] += g;
                if (x > 0 && y > 0 && x < w - 1 && y < h - 1)
                    edges += Math.Abs(4 * g - grey[(y - 1) * w + x] - grey[(y + 1) * w + x] - grey[y * w + x - 1] - grey[y * w + x + 1]);
            }
        }
        return ([.. cells.Select(c => (byte)Math.Round(c / (cell * cell)))], Math.Log(1 + edges / ((w - 2) * (h - 2))), grey.Average());
    }
}
