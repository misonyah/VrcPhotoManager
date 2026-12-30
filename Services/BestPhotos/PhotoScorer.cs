namespace VrcPhotoManager.Services.BestPhotos;

public sealed record ScoredPhoto(Candidate Photo, double Score);

/// <summary>Compares photos of one moment. Scores of different moments are not comparable: sharpness
/// is measured against the moment's other photos.</summary>
public static class PhotoScorer
{
    // Order of Features() and of every weight array, including ones learned by PickTrainer.
    public static readonly double[] StandardWeights = [1.0, 0.5, -0.6, -0.6, 0.35, 0.4, 0.25, -0.8, -0.4];

    public static double[] Features(Candidate photo, IReadOnlyList<Candidate> moment)
    {
        var a = photo.Analysis;
        double mean = moment.Average(p => p.Analysis.Sharpness);
        double spread = Math.Max(0.1, Math.Sqrt(moment.Average(p => Math.Pow(p.Analysis.Sharpness - mean, 2))));
        return
        [
            a.Smile,
            // Laughing with eyes shut is as good as looking at the camera.
            Math.Max(a.Camera, Math.Min(a.EyesClosed, a.Smile)),
            a.EyesClosed * Math.Max(0, 1 - 2 * a.Smile),
            a.CutOff,
            Math.Sqrt(Math.Min(a.Faces, 8)),
            a.Gesture,
            Math.Clamp((a.Sharpness - mean) / spread, -1, 1),
            a.Menu,
            Math.Max(0, 1 - a.Brightness / 35),
        ];
    }

    public static double Dot(double[] weights, double[] features) => weights.Zip(features, (w, f) => w * f).Sum();

    /// <summary>Best first.</summary>
    public static List<ScoredPhoto> Rank(IReadOnlyList<Candidate> moment, double[] weights) =>
        [.. moment.Select(p => new ScoredPhoto(p, Dot(weights, Features(p, moment)))).OrderByDescending(s => s.Score).ThenBy(s => s.Photo.Id)];
}
