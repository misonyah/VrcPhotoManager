namespace VrcPhotoManager.Services.BestPhotos;

/// <summary>A moment the user decided: all its photos and the ones kept.</summary>
public sealed record LabelledMoment(IReadOnlyList<Candidate> Photos, IReadOnlyCollection<long> Kept);

/// <summary>Accuracies: how often the top photo is one the user kept, on moments left out of the training.</summary>
public sealed record TrainingResult(double[] Weights, bool UseLearned, int Moments, double StandardAccuracy, double LearnedAccuracy);

/// <summary>Learns the scorer's weights from the user's choices: logistic regression on kept-versus-not
/// pairs, pulled towards the standard weights so few choices change little.</summary>
public static class PickTrainer
{
    public const int MinMoments = 40;
    private const int Folds = 5;
    private const double Pull = 0.02;

    public static TrainingResult Train(IReadOnlyList<LabelledMoment> choices)
    {
        // Keeping all or none says nothing about which photo is better.
        var useful = choices.Where(c => c.Kept.Count > 0 && c.Kept.Count < c.Photos.Count).ToList();
        if (useful.Count < MinMoments) return new(PhotoScorer.StandardWeights, false, useful.Count, 0, 0);

        int standard = 0, learned = 0, onlyStandard = 0, onlyLearned = 0;
        for (int fold = 0; fold < Folds; fold++)
        {
            var weights = Fit([.. useful.Where((_, i) => i % Folds != fold)]);
            foreach (var m in useful.Where((_, i) => i % Folds == fold))
            {
                bool s = Right(m, PhotoScorer.StandardWeights), l = Right(m, weights);
                if (s) standard++;
                if (l) learned++;
                if (s && !l) onlyStandard++;
                if (l && !s) onlyLearned++;
            }
        }
        // One-sided sign test at about 5%: better on the moments where the two disagree, beyond luck.
        bool better = onlyLearned - onlyStandard > 1.645 * Math.Sqrt(onlyLearned + onlyStandard);
        return new(better ? Fit(useful) : PhotoScorer.StandardWeights, better, useful.Count,
            (double)standard / useful.Count, (double)learned / useful.Count);
    }

    private static bool Right(LabelledMoment m, double[] weights) => m.Kept.Contains(PhotoScorer.Rank(m.Photos, weights)[0].Photo.Id);

    private static double[] Fit(IReadOnlyList<LabelledMoment> moments)
    {
        var start = PhotoScorer.StandardWeights;
        var pairs = new List<(double[] Diff, double Weight)>();
        foreach (var m in moments)
        {
            var features = m.Photos.ToDictionary(p => p.Id, p => PhotoScorer.Features(p, m.Photos));
            var kept = m.Photos.Where(p => m.Kept.Contains(p.Id)).ToList();
            var rest = m.Photos.Where(p => !m.Kept.Contains(p.Id)).ToList();
            // Every moment counts the same, however many photos it has.
            double weight = 1.0 / (kept.Count * rest.Count * moments.Count);
            foreach (var k in kept)
                foreach (var r in rest)
                    pairs.Add(([.. features[k.Id].Zip(features[r.Id], (x, y) => x - y)], weight));
        }

        double[] w = [.. start];
        for (int step = 0; step < 2000; step++)
        {
            double[] gradient = [.. w.Zip(start, (a, b) => Pull * (a - b))];
            foreach (var (diff, weight) in pairs)
            {
                double miss = weight / (1 + Math.Exp(PhotoScorer.Dot(w, diff)));
                for (int i = 0; i < w.Length; i++) gradient[i] -= miss * diff[i];
            }
            for (int i = 0; i < w.Length; i++) w[i] -= 0.5 * gradient[i];
        }
        return w;
    }
}
