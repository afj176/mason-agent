using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>
/// The checks card in plain words (docs/design/run-screen.md): a headline that follows the run's state, and one row per
/// check saying what was checked and how, with Expected / Saw for a failure. Check kinds, hashes, requirement IDs and raw
/// exception text never reach these strings. The app's card and the CLI's list both read from here.
/// </summary>
public static class CodeCheckWords
{
    public enum Mark { Passed, Looked, Failed, NotChecked, Pending }
    public enum Tone { Good, Look, Bad, Running, Idle }

    public sealed record Row(Mark Mark, string What, string How, string? Expected, string? Saw, string Details);
    public sealed record Group(string Label, List<Row> Rows);
    public sealed record Card(Tone Tone, string Headline, string Subline, int Passed, int Failed, int Total, List<Group> Groups, List<string> Replaced);

    /// <param name="state">The session state: Running, Completed, Needs verification, Failed, Stopped…</param>
    /// <param name="detail">The session detail; its reason clause becomes the subline when the run needs a look.</param>
    public static Card Build(CodeAcceptancePlan plan, string state, string detail, bool running)
    {
        var groups = new List<Group>();
        var seen = new HashSet<string>();
        int passed = 0, failed = 0, ran = 0;
        foreach (var check in plan.Checks)
        {
            var result = CodeCheckEvidence.Result(plan, check);
            var row = RowFor(check, result, running);
            if (row.Mark is Mark.Passed or Mark.Looked) passed++;
            if (row.Mark == Mark.Failed) failed++;
            if (result != null) ran++;
            string label = check.Unit >= 1 && check.Unit <= plan.Units.Length ? Sentence(plan.Units[check.Unit - 1]) : "";
            if (!seen.Add(label + "\n" + row.Mark + "\n" + row.What)) continue;
            var group = groups.FirstOrDefault(g => g.Label == label);
            if (group == null) groups.Add(group = new Group(label, []));
            group.Rows.Add(row);
        }
        // A group with one label for the whole request reads as noise: drop the label when there is only one group,
        // and when a group's only row already says the same thing.
        if (groups.Count == 1) groups[0] = groups[0] with { Label = "" };
        for (int i = 0; i < groups.Count; i++)
            if (groups[i].Rows.Any(r => Same(groups[i].Label, r.What))) groups[i] = groups[i] with { Label = "" };
        int total = groups.Sum(g => g.Rows.Count);
        int rowsPassed = groups.Sum(g => g.Rows.Count(r => r.Mark is Mark.Passed or Mark.Looked));
        int rowsFailed = groups.Sum(g => g.Rows.Count(r => r.Mark == Mark.Failed));
        var replaced = plan.Superseded.Select(Replaced).ToList();
        var (tone, headline, subline) = Headline(groups, rowsPassed, rowsFailed, total, ran, state, detail, running);
        return new Card(tone, headline, subline, rowsPassed, rowsFailed, total, groups, replaced);
    }

    static (Tone, string, string) Headline(List<Group> groups, int passed, int failed, int total, int ran, string state, string detail, bool running)
    {
        string checks = total == 1 ? "check" : "checks";
        if (running) return (Tone.Running, "Checking…", $"{passed + failed} of {total} done");
        if (total == 0) return (Tone.Idle, "No checks for this request", "Nothing in it could be checked automatically.");
        if (ran == 0) return (Tone.Idle, "Checks didn't run", Reason(detail) is { Length: > 0 } why ? why : "The run stopped before checking.");
        if (failed > 0)
        {
            var first = groups.SelectMany(g => g.Rows).First(r => r.Mark == Mark.Failed);
            return (Tone.Bad, $"{failed} of {total} {checks} failed", first.What);
        }
        if (state is "Needs verification" or "Stopped" or "Blocked" || passed < total)
        {
            string why = Reason(detail);
            string lead = $"{passed} {(passed == 1 ? "check" : "checks")} passed";
            return (Tone.Look, "Works, but take a look", why.Length > 0 ? lead + " · " + why : lead);
        }
        bool allEdge = groups.SelectMany(g => g.Rows).All(r => r.How.Contains(" in Edge", StringComparison.Ordinal));
        return (Tone.Good, total == 1 ? "The check passed" : $"All {total} checks passed", allEdge ? "In Edge at phone and desktop width" : "Each one ran after the last change");
    }

    /// <summary>The reason clause of a session detail, shortened: "The model could not design valid independent browser
    /// tests, so that extra review did not run. Look at…" becomes "the extra review couldn't run on this page".</summary>
    public static string Reason(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "";
        if (detail.Contains("could not design valid independent browser tests", StringComparison.Ordinal)) return "the extra review couldn't run on this page";
        if (detail.Contains("disagree", StringComparison.OrdinalIgnoreCase)) return "the model and Mason's checks disagree";
        if (detail.Contains("kept repeating", StringComparison.Ordinal)) return "Mason stopped a loop";
        // Drop a leading "N feature checks passed." and keep the next sentence.
        var text = Regex.Replace(detail, @"^\s*\d+ feature checks? passed\.\s*", "");
        text = Regex.Replace(text, @"^(Completed|Needs verification)\s*·\s*", "");
        int stop = text.IndexOf(". ", StringComparison.Ordinal);
        if (stop > 0) text = text[..stop];
        text = text.TrimEnd('.');
        if (text.Length > 90) text = text[..87].TrimEnd() + "…";
        return text.Length > 0 ? char.ToLowerInvariant(text[0]) + text[1..] : "";
    }

    public static Row RowFor(AcceptanceCheck check, AcceptanceResult? result, bool running)
    {
        string what = What(check);
        string page = check.Path.TrimStart('.', '/');
        if (result == null)
            return check.Kind == "unverified"
                ? new Row(Mark.NotChecked, what, "No automatic check for this", null, null, "")
                : new Row(running ? Mark.Pending : Mark.NotChecked, what, running ? "Waiting to run" : "Not run yet", null, null, "");
        var detail = result.Detail ?? "";
        if (detail.StartsWith("checked by looking · ", StringComparison.Ordinal))
        {
            var m = Regex.Match(detail, @"^checked by looking · (?<judge>.+?) looked at the page");
            string judge = m.Success ? ModelName(m.Groups["judge"].Value) : "The model";
            return new Row(Mark.Looked, what, judge + " looked at the page", null, null, "Looked at " + (page.Length > 0 ? page : "the page") + " at desktop width");
        }
        if (result.Passed)
            return new Row(Mark.Passed, what, How(check, detail), null, null, Details(check, detail));
        if (CodeCheckEvidence.Status(check, result) == "Unverified")
            return new Row(Mark.NotChecked, what, check.Kind == "unverified" ? "No automatic check for this" : NotRunWhy(detail), null, null, "");
        return new Row(Mark.Failed, what, How(check, detail), Expected(check), Saw(check, detail), Details(check, detail));
    }

    /// <summary>What was checked, as a sentence.</summary>
    public static string What(AcceptanceCheck c)
    {
        string feature = Regex.Replace(c.Feature ?? "", @"^Independent review\s*·\s*", "").Trim();
        string file = c.Path.TrimStart('.', '/');
        return c.Kind switch
        {
            "browser_heading" when c.Expected.Length > 0 => $"Heading reads “{c.Expected}”",
            "browser_text" when c.Expected.Length > 0 => $"Page says “{c.Expected}”",
            "browser_click" when c.Target.Length > 0 => $"Clicking “{c.Target}” shows “{c.Expected}”",
            "document_text" when c.Expected.Length > 0 => $"{file} contains “{c.Expected}”",
            "browser_canvas" => feature.Length > 0 ? Sentence(feature) : "The canvas draws a picture",
            "python_test" or "project_test" => feature.Length > 0 ? Sentence(feature) + " · tests pass" : "The project's tests pass",
            _ => feature.Length > 0 ? Sentence(feature) : "Check on " + file
        };
    }

    static string How(AcceptanceCheck c, string detail)
    {
        string file = c.Path.TrimStart('.', '/');
        bool independent = (c.Feature ?? "").StartsWith("Independent review", StringComparison.Ordinal);
        if (c.Kind.StartsWith("browser_", StringComparison.Ordinal))
        {
            string where = $"Opened {file} in Edge";
            if (c.Kind == "browser_canvas") return where + " · measured what the canvas draws";
            if (independent) return where + " · a test the model wrote after the work";
            return where + (detail.Contains("390px and 1280px", StringComparison.Ordinal) || !detail.Contains(" · Edge ") ? " · phone and desktop width" : "");
        }
        return c.Kind switch
        {
            "document_text" => "Read " + file,
            "python_test" => "Ran the Python tests",
            "project_test" => "Ran the project's tests",
            _ => "Checked " + file
        };
    }

    static string Details(AcceptanceCheck c, string detail)
    {
        var parts = new List<string>();
        string file = c.Path.TrimStart('.', '/');
        if (file.Length > 0) parts.Add(file);
        var edge = Regex.Match(detail, @"Edge (?<v>\d+(?:\.\d+)*)");
        if (edge.Success) parts.Add("Edge " + edge.Groups["v"].Value);
        if (detail.Contains("390px and 1280px", StringComparison.Ordinal)) parts.Add("390 and 1280 px wide");
        var exit = Regex.Match(detail, @"· exit (?<n>-?\d+)");
        if (exit.Success) parts.Add("exit code " + exit.Groups["n"].Value);
        return string.Join(" · ", parts);
    }

    static string? Expected(AcceptanceCheck c) => c.Kind switch
    {
        "browser_flow" => "Every step of the test passes",
        "python_test" or "project_test" => "The tests pass",
        _ => string.IsNullOrWhiteSpace(c.Expected) ? null : c.Expected
    };

    /// <summary>What Mason saw, in plain words, from a failure's raw detail.</summary>
    public static string Saw(AcceptanceCheck c, string detail)
    {
        // "Step 2 after click #add, text #cart: expected '1 item', observed '' (0 visible)."
        var step = Regex.Match(detail, @"Step (?<n>\d+)(?: after (?<after>[^,]+))?, (?<op>\w+) (?<target>[^:]+): expected '(?<exp>[^']*)', observed '(?<obs>[^']*)' \((?<count>\d+) visible\)");
        if (step.Success)
        {
            string observed = step.Groups["obs"].Value;
            string seen = step.Groups["count"].Value == "0" ? "Nothing matching was on the page" : observed.Length == 0 ? "It was empty" : $"“{observed}”";
            return $"{seen}, at step {step.Groups["n"].Value}";
        }
        var timeout = Regex.Match(detail, @"Timeout (?<ms>\d+)ms exceeded");
        if (timeout.Success)
        {
            double seconds = Math.Round(int.Parse(timeout.Groups["ms"].Value) / 1000.0, 1);
            return $"Not on the page after {seconds:0.#} seconds";
        }
        if (detail.Contains("text missing", StringComparison.Ordinal)) return "The file doesn't contain it";
        if (Regex.Match(detail, @"· exit (?<n>-?\d+)") is { Success: true } exit) return $"The tests failed (exit code {exit.Groups["n"].Value})";
        if (detail.Contains("did not finish within", StringComparison.Ordinal) || detail.Contains("exceeded its time budget", StringComparison.Ordinal)) return "The page didn't finish loading in time";
        // The last clause of "path · assertion · reason", without code-ish noise.
        var tail = detail.Split(" · ").Last().Trim();
        tail = Regex.Replace(tail, @"\b[0-9a-f]{16,}\b", "").Trim();
        tail = Regex.Replace(tail, @"(?i)^(error|exception|invalid\w*exception):\s*", "");
        if (tail.Length > 140) tail = tail[..137].TrimEnd() + "…";
        return tail.Length > 0 ? tail : "It didn't match";
    }

    static string NotRunWhy(string detail) =>
        detail.Contains("requires Auto or approval", StringComparison.Ordinal) ? "Needs Auto, or your OK, to open the page"
        : detail.Contains("changed during", StringComparison.Ordinal) ? "Files changed while checking · run again"
        : detail.Contains("changed after planning", StringComparison.Ordinal) ? "The test changed after planning"
        : "Not checked automatically";

    /// <summary>A replaced check from <see cref="CodeAcceptancePlan.Superseded"/> ("Feature [kind] · expected: X").</summary>
    public static string Replaced(string line)
    {
        var m = Regex.Match(line, @"^(?<f>.*?) \[[a-z_]+\] · expected: (?<e>.*)$");
        return m.Success ? (m.Groups["e"].Value.Length > 0 ? $"{Sentence(m.Groups["f"].Value)} · “{m.Groups["e"].Value}”" : Sentence(m.Groups["f"].Value)) : Regex.Replace(line, @" \[[a-z_]+\]", "");
    }

    static bool Same(string a, string b) => string.Equals(a.Trim().TrimEnd('.'), b.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>A served alias such as "mason-chat-2ab9a710f231" is not a name a person knows: say "The model".</summary>
    public static string ModelName(string judge) =>
        Regex.IsMatch(judge, @"^mason-[a-z]+-[0-9a-f]{6,}$") || judge.Trim().Length == 0 ? "The model" : judge.Trim();

    /// <summary>The status line under the transcript: "6 feature checks passed. The model could not design…" becomes
    /// "6 checks passed · the extra review couldn't run on this page". Other details are left as they are.</summary>
    public static string StatusLine(string detail)
    {
        var m = Regex.Match(detail ?? "", @"^\s*(?<n>\d+) feature checks? passed\.\s*(?<rest>.+)$", RegexOptions.Singleline);
        if (!m.Success) return detail ?? "";
        int n = int.Parse(m.Groups["n"].Value);
        string why = Reason(detail!);
        return $"{n} {(n == 1 ? "check" : "checks")} passed" + (why.Length > 0 ? " · " + why : "");
    }

    static string Sentence(string s)
    {
        s = s.Trim().TrimEnd('.');
        return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    /// <summary>The card as text for the CLI: headline, then each group's rows with a mark, the how-line, and Expected /
    /// Saw for failures.</summary>
    public static string Text(Card card, bool details = false)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(card.Headline);
        if (card.Subline.Length > 0) sb.AppendLine("  " + card.Subline);
        foreach (var group in card.Groups)
        {
            sb.AppendLine();
            if (group.Label.Length > 0) sb.AppendLine(group.Label);
            foreach (var row in group.Rows)
            {
                string mark = row.Mark switch { Mark.Passed => "✓", Mark.Looked => "◉", Mark.Failed => "✗", Mark.Pending => "…", _ => "·" };
                sb.AppendLine($"  {mark} {row.What}");
                sb.AppendLine($"      {row.How}");
                if (row.Expected != null) sb.AppendLine($"      Expected  {row.Expected}");
                if (row.Saw != null) sb.AppendLine($"      Saw       {row.Saw}");
                if (details && row.Details.Length > 0) sb.AppendLine($"      {row.Details}");
            }
        }
        if (card.Replaced.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Replaced by a later request ({card.Replaced.Count})");
            foreach (var r in card.Replaced) sb.AppendLine("  " + r);
        }
        return sb.ToString().TrimEnd();
    }
}
