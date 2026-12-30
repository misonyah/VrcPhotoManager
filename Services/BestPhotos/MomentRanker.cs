namespace VrcPhotoManager.Services.BestPhotos;

public sealed record RankedMoment(Moment Moment, double Value, IReadOnlyList<string> Reasons);

/// <summary>Orders moments by how likely they are to be a memory worth keeping. "People" are everyone
/// VRCX recorded in the world, so someone counts by how many days they appear on, not by being there.</summary>
public static class MomentRanker
{
    private const int RegularDays = 5;
    private const int ReunionGapDays = 90;

    /// <summary>What each further moment of the same evening is worth compared to the one before.</summary>
    private const double SameEvening = 0.7;

    private static readonly Dictionary<(int Month, int Day), string> SpecialDays = new()
    {
        [(1, 1)] = "New Year", [(2, 14)] = "Valentine's Day", [(10, 31)] = "Halloween",
        [(12, 24)] = "Christmas", [(12, 25)] = "Christmas", [(12, 26)] = "Christmas", [(12, 31)] = "New Year's Eve",
    };

    /// <summary>A night in VR belongs to the day it started on.</summary>
    private static DateTime Evening(DateTime t) => t.AddHours(-8).Date;

    public static List<RankedMoment> Rank(IReadOnlyList<Moment> moments, string? selfId)
    {
        var daysWith = new Dictionary<string, SortedSet<DateTime>>();
        var firstVisit = new Dictionary<string, DateTime>();
        foreach (var p in moments.SelectMany(m => m.Photos).Select(s => s.Photo))
        {
            var day = Evening(p.Time);
            foreach (string person in p.People)
            {
                if (person == selfId) continue;
                if (!daysWith.TryGetValue(person, out var days)) daysWith[person] = days = [];
                days.Add(day);
            }
            if (p.WorldId is string w && (!firstVisit.TryGetValue(w, out var first) || day < first)) firstVisit[w] = day;
        }
        var previousDay = daysWith.ToDictionary(kv => kv.Key, kv => kv.Value.Zip(kv.Value.Skip(1)).ToDictionary(x => x.Second, x => x.First));
        double mostDays = Math.Log(1 + daysWith.Values.Select(d => d.Count).DefaultIfEmpty(1).Max());

        var scored = moments.Select(m => Score(m)).OrderByDescending(r => r.Value).ToList();

        // Moments already on VRCDN take their evening's first places.
        var taken = new Dictionary<DateTime, int>();
        foreach (var r in scored.Where(r => r.Moment.Keep.Any(p => p.Uploaded))) Take(r);
        return [.. scored
            .Select(r => r.Moment.Keep.Any(p => p.Uploaded) ? r : r with { Value = r.Value * Math.Pow(SameEvening, Take(r)) })
            .OrderByDescending(r => r.Value).ThenBy(r => r.Moment.Photos[0].Photo.Id)];

        int Take(RankedMoment r)
        {
            var day = Evening(r.Moment.Photos[0].Photo.Time);
            int before = taken.GetValueOrDefault(day);
            taken[day] = before + 1;
            return before;
        }

        RankedMoment Score(Moment m)
        {
            var reasons = new List<string>();
            var best = m.Keep.Count > 0 ? m.Keep[0] : m.Photos[0].Photo;
            var a = best.Analysis;
            var day = Evening(best.Time);
            var people = m.Photos.SelectMany(s => s.Photo.People).Distinct().Where(daysWith.ContainsKey).ToList();

            // Up to five people, the closest counting most.
            double friends = people.Select(p => Math.Log(1 + daysWith[p].Count) / mostDays).OrderByDescending(c => c).Take(5)
                .Select((c, i) => c * Math.Pow(0.5, i)).Sum() / 1.94;
            int regulars = people.Count(p => daysWith[p].Count >= RegularDays);
            // Who was in the world says little about a photo without people in view, and less when only
            // one is: that is often just the user.
            double together = a.Faces == 0 ? 0.2 : (0.2 + 0.8 * best.Presence) * (a.Faces == 1 ? 0.75 : 1);
            double value = 1.0 * friends * together;
            if (regulars > 0 && together >= 0.5) reasons.Add(regulars == 1 ? "a friend you see often" : $"{regulars} friends you see often");

            int gap = people.Where(p => daysWith[p].Count >= RegularDays && previousDay[p].ContainsKey(day))
                .Select(p => (day - previousDay[p][day]).Days).DefaultIfEmpty(0).Max();
            if (gap >= ReunionGapDays && a.Faces > 0) { value += 0.4 * together; if (together >= 0.5) reasons.Add($"together again after {gap} days"); }

            value += 0.35 * Math.Min(a.Faces, 6) / 6.0;
            if (a.Faces >= 3) reasons.Add($"group photo ({a.Faces} faces)");

            if (SpecialDays.TryGetValue((day.Month, day.Day), out var special)) { value += 0.4; reasons.Add(special); }
            if (best.WorldId is string w && firstVisit[w] == day) { value += 0.15; reasons.Add("first time in this world"); }

            value += (0.4 * a.Smile + 0.15 * a.Camera) * best.Presence + 0.2 * a.Gesture - 0.2 * a.CutOff - 0.5 * a.Menu - 0.7 * Math.Max(0, 1 - a.Brightness / 45);
            if (a.Faces > 0 && a.Smile >= 0.5) reasons.Add("smiles");
            if (a.Gesture >= 0.5) reasons.Add("hug, wave or pose");
            // Taking several photos of something means it mattered at the time.
            value += 0.1 * Math.Min(m.Photos.Count - 1, 3) / 3.0;
            if (m.Decided && m.Keep.Count > 0) { value += 0.3; reasons.Add("you chose it"); }
            return new RankedMoment(m, value, reasons);
        }
    }
}
