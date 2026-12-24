using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: a step of a run changes only the rows that differ, and a comment being typed stays
/// with its line.</summary>
static class KeptRowsChecks
{
    public static void Run(Action<bool, string> check)
    {
        // What a panel does with the steps: the rows themselves (a number each), beside the words they show.
        static (List<int> Rows, List<string> Words) Apply(IReadOnlyList<string> shown, IReadOnlyList<string> wanted, IReadOnlyList<KeptRowStep> steps)
        {
            var rows = Enumerable.Range(0, shown.Count).ToList(); var words = shown.ToList(); int made = shown.Count;
            foreach (var step in steps)
                switch (step.Change)
                {
                    case KeptRowChange.Remove: rows.RemoveAt(step.At); words.RemoveAt(step.At); break;
                    case KeptRowChange.Insert: rows.Insert(step.At, made++); words.Insert(step.At, wanted[step.From]); break;
                    default: int row = rows[step.From]; var said = words[step.From]; rows.RemoveAt(step.From); words.RemoveAt(step.From); rows.Insert(step.At, row); words.Insert(step.At, said); break;
                }
            return (rows, words);
        }
        string Steps(string[] shown, string[] wanted) => string.Join(" ", CodeKeptRows.Steps(shown, wanted).Select(s => s.Change + " " + s.At + (s.Change == KeptRowChange.Move ? " from " + s.From : "")));

        string[] list = ["project", "Alpha", "Beta", "Gamma", "Delta"];
        check(Steps(list, [.. list]) == "", "nothing changed: no row is touched");
        check(Steps(list, ["project", "Alpha", "Beta, working", "Gamma", "Delta"]) == "Remove 2 Insert 2", "a session that starts to work: only its row is made again");
        check(Steps(list, ["project", "Gamma", "Alpha", "Beta", "Delta"]) == "Move 1 from 3", "a session that becomes the newest: only its row moves");
        check(Steps(list, ["project", "New", "Alpha", "Beta", "Gamma", "Delta"]) == "Insert 1" && Steps(list, ["project", "Alpha", "Gamma", "Delta"]) == "Remove 2", "a new or deleted session: the others stay");
        var random = new Random(48); bool right = true, kept = true;
        for (int turn = 0; turn < 3000; turn++)
        {
            string[] Some() => [.. Enumerable.Range(0, random.Next(0, 14)).Select(_ => ((char)('a' + random.Next(0, 9))).ToString())];
            string[] shown = Some(), wanted = Some(); var steps = CodeKeptRows.Steps(shown, wanted); var (rows, words) = Apply(shown, wanted, steps);
            right &= words.SequenceEqual(wanted) && rows.Distinct().Count() == rows.Count;
            int common = shown.Distinct().Sum(w => Math.Min(shown.Count(x => x == w), wanted.Count(x => x == w)));
            kept &= rows.Count(r => r < shown.Length) == common && steps.Count(s => s.Change == KeptRowChange.Insert) == wanted.Length - common;
        }
        check(right && kept, "3,000 random lists: the wanted rows are shown, and every row that is in both is the same one as before");

        // The line under a comment.
        static string Text(params string[] lines) => string.Join("\n", lines) + "\n";
        var sixty = Enumerable.Range(1, 80).Select(i => "line " + i).ToArray();
        string old = Text(sixty);
        check(CodeReviewLines.Now(old, old, 60) == (60, true), "the same file: the same line");
        check(CodeReviewLines.Now(old, Text(["one", "two", "three", .. sixty]), 60) == (63, true), "three lines more at the top: line 60 is line 63");
        check(CodeReviewLines.Now(old, Text([.. sixty[..9], .. sixty[14..]]), 60) == (55, true) && CodeReviewLines.Now(old, Text([.. sixty[..70], "more", .. sixty[70..]]), 60) == (60, true), "lines taken out above it, or new ones under it");
        check(CodeReviewLines.Now(old, Text([.. sixty[..59], "another text", .. sixty[60..]]), 60) == (60, false), "a line that was written anew is another line, in the same place");
        check(CodeReviewLines.Now(old, Text(["one", .. sixty[..59], .. sixty[60..]]), 60) == (61, false), "a line that is gone: the place where it was");
        check(CodeReviewLines.Now(old, "", 60) is (<= 1, false) && CodeReviewLines.Now(null, old, 3) == (83, true), "an emptied file, and one that had nothing");

        var was = new CodeChange { Path = "notes.txt", Before = Text("a", "b", "c"), After = Text("a", "B", "c"), AfterHash = "first" };
        var now = new CodeChange { Path = "notes.txt", Before = was.Before, After = Text("top", "a", "B", "c"), AfterHash = "second" };
        var comment = CodeReviewComment.OnDiff(was, new('+', null, 2, "B"), "why a capital?");
        check(CodeReviewLines.Follow(comment, was, now) is { Line: 3, Revision: "second", Quote: "B", Note: "why a capital?" } followed && followed.Id == comment.Id, "a comment goes with its line, and is sent as one on the file as it is now");
        check(CodeReviewLines.Follow(CodeReviewComment.OnDiff(was, new('-', 2, null, "b"), "keep this"), was, now) is { Original: true, Line: 2, Revision: "second" }, "one on a removed line stays on it");
        check(CodeReviewLines.Follow(comment, was, new() { Path = "notes.txt", Before = was.Before, After = Text("a", "bee", "c"), AfterHash = "third" }) == comment, "one whose line was written anew keeps its line, so sending it asks for the current one");
        var older = comment with { Revision = "older" };
        check(CodeReviewLines.Follow(older, was, now) == older, "and so does one that was written on an older version");

        // Where the box stands: a heading, lines 1 and 2, line 3 written anew, then lines 9 and 10 after a gap.
        (int? Before, int? After)[] lines = [(null, null), (1, 1), (2, 2), (3, null), (null, 3), (null, null), (9, 9), (10, 10)];
        check(CodeReviewLines.Under(lines, false, 2) == 2 && CodeReviewLines.Under(lines, false, 3) == 4 && CodeReviewLines.Under(lines, true, 3) == 3, "a comment stands under its own line, the old or the new one");
        check(CodeReviewLines.Under(lines, false, 6) == 4 && CodeReviewLines.Under(lines, false, 40) == 7, "or under the last line shown before it");
        check(CodeReviewLines.Under(lines[6..], false, 4) == -1 && CodeReviewLines.Under([(null, null)], false, 4) == 0 && CodeReviewLines.Under([], false, 4) == -1, "or at the top, or at the end when no line is shown");
    }
}
