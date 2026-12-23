namespace Mason.Code;

public enum KeptRowChange { Remove, Insert, Move }

/// <summary>One step in bringing a list up to date: take the row at <paramref name="At"/> out, put the wanted row
/// <paramref name="From"/> in there, or move the row at <paramref name="From"/> there.</summary>
public readonly record struct KeptRowStep(KeptRowChange Change, int At, int From = -1);

/// <summary>docs/design/review-fixes.md §25: a list on screen is brought up to date row by row, so a row that did not change
/// keeps its focus, the text typed in it and its place.</summary>
public static class CodeKeptRows
{
    /// <summary>The steps that turn the rows on screen into the wanted ones. A row is known by everything it shows.</summary>
    public static IReadOnlyList<KeptRowStep> Steps(IReadOnlyList<string> shown, IReadOnlyList<string> wanted)
    {
        var free = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (int i = 0; i < shown.Count; i++)
        {
            if (!free.TryGetValue(shown[i], out var same)) free[shown[i]] = same = new();
            same.Enqueue(i);
        }
        var from = wanted.Select(row => free.TryGetValue(row, out var same) && same.TryDequeue(out int i) ? i : -1).ToArray();
        var stays = from.Where(i => i >= 0).ToHashSet();
        var steps = new List<KeptRowStep>();
        for (int i = shown.Count - 1; i >= 0; i--) if (!stays.Contains(i)) steps.Add(new(KeptRowChange.Remove, i));
        var now = Enumerable.Range(0, shown.Count).Where(stays.Contains).ToList();
        for (int i = 0; i < from.Length; i++)
        {
            if (from[i] < 0) { steps.Add(new(KeptRowChange.Insert, i, i)); now.Insert(i, -1); continue; }
            int at = now.IndexOf(from[i], i);
            if (at == i) continue;
            steps.Add(new(KeptRowChange.Move, i, at)); now.RemoveAt(at); now.Insert(i, from[i]);
        }
        return steps;
    }
}
