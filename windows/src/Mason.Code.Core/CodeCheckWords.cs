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

    public sealed record Row(Mark Mark, string What, string How, string? Expected, string? Saw, string Details)
    {
        /// <summary>A requirement with no automatic check: for you to try. It never counts as failed.</summary>
        public bool ToTry { get; init; }
    }
    public sealed record Group(string Label, List<Row> Rows);
    public sealed record Card(Tone Tone, string Headline, string Subline, int Passed, int Failed, int Total, List<Group> Groups, List<string> Replaced);

    /// <param name="state">The session state: Running, Completed, Needs verification, Failed, Stopped…</param>
    /// <param name="detail">The session detail; its reason clause becomes the subline when the run needs a look.</param>
    public static Card Build(CodeAcceptancePlan plan, string state, string detail, bool running) => Build(plan, null, state, detail, running);

    /// <summary>The card for a request's checks and its test proof (docs/design/test-proof.md §5); either may be missing.</summary>
    public static Card Build(CodeAcceptancePlan? plan, TestProofResult? proof, string state, string detail, bool running)
    {
        var groups = new List<Group>();
        var seen = new HashSet<string>();
        int passed = 0, failed = 0, ran = 0;
        plan ??= new CodeAcceptancePlan();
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
        if (proof != null && Tests(proof) is { Rows.Count: > 0 } tests) { groups.Add(tests); ran++; }
        int total = groups.Sum(g => g.Rows.Count);
        int rowsPassed = groups.Sum(g => g.Rows.Count(r => r.Mark is Mark.Passed or Mark.Looked));
        int rowsFailed = groups.Sum(g => g.Rows.Count(r => r.Mark == Mark.Failed));
        var replaced = plan.Superseded.Select(Replaced).ToList();
        var (tone, headline, subline) = Headline(groups, rowsPassed, rowsFailed, total, ran, state, detail, running);
        return new Card(tone, headline, subline, rowsPassed, rowsFailed, total, groups, replaced);
    }

    /// <summary>The Tests group: one row per test that matters, and one row for the rest (docs/design/test-proof.md §5).</summary>
    public static Group Tests(TestProofResult proof)
    {
        var rows = new List<Row>();
        var names = proof.Suites.Select(s => s.Name).Distinct().ToArray();
        string Details(ProofTest t)
        {
            var suite = proof.Suites.FirstOrDefault(s => s.Key == t.Suite);
            var parts = new List<string>();
            if (t.Id.Length > 0) parts.Add(t.Id);
            if (suite != null) { parts.Add(suite.Name + (suite.Folder.Length > 0 ? " in " + suite.Folder : "")); }
            return string.Join(" · ", parts);
        }
        static string First(string message)
        {
            var line = message.Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            return line.Length > 140 ? line[..137].TrimEnd() + "…" : line.Length > 0 ? line : "It failed";
        }
        string Name(ProofTest t) => CodeTestProof.Display(t);
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.Broke))
            rows.Add(new(Mark.Failed, $"{Name(t)} broke", "Passed before your change", "Passes, as before", First(t.Message), Details(t)));
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.Fails))
            rows.Add(new(Mark.Failed, t.Id.Length == 0 ? "The project's tests fail" : $"{Name(t)} fails", "Ran after your change", "Passes", First(t.Message), Details(t)));
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.Proven))
            rows.Add(new(Mark.Passed, t.Id.Length == 0 ? "The project's tests prove the change" : $"{Name(t)} proves the change",
                t.Before == "missing" ? "Couldn't run before your change, passes now" : "Failed before your change, passes now", null, null, Details(t)));
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.New))
            rows.Add(new(Mark.Passed, $"{Name(t)} passes", "Added with the change", null, null, Details(t)));
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.DoesntProve))
            rows.Add(new(Mark.NotChecked, $"{Name(t)} passes with or without your change", "So it doesn't show the change works", null, null, Details(t)));
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.Flaky))
            rows.Add(new(Mark.NotChecked, $"{Name(t)} is flaky", "It has passed and failed on the same code", null, null, Details(t)));
        foreach (var t in proof.Tests.Where(t => t.Verdict == TestVerdicts.AlreadyFailing))
            rows.Add(new(Mark.NotChecked, t.Id.Length == 0 ? "The project's tests were already failing" : $"{Name(t)} was already failing", "It failed before your change too", null, null, Details(t)));
        int still = proof.Suites.Sum(s => s.StillPassing);
        if (still > 0)
        {
            bool compared = proof.Suites.Any(s => s.ComparedBefore);
            bool others = rows.Any(r => r.Mark == Mark.Passed);
            string what = still == 1 && proof.Tests.Count == 0 && proof.Suites.All(s => s.Reader == "exit") ? "The project's tests pass"
                : $"{still} {(others ? "other " : "")}{(still == 1 ? "test still passes" : "tests still pass")}";
            if (proof.OnlyTestsChanged) what = $"{still} {(still == 1 ? "test passes" : "tests pass")}";
            rows.Add(new(Mark.Passed, what, proof.OnlyTestsChanged ? "Only tests changed, so there's nothing to compare" : compared ? "Ran before and after your change" : "Ran after your change", null, null,
                string.Join(" · ", proof.Suites.Select(s => s.Name + (s.Folder.Length > 0 ? " in " + s.Folder : "")))));
        }
        foreach (var suite in proof.Suites)
        {
            string where = suite.Name + (suite.Folder.Length > 0 ? " in " + suite.Folder : "");
            if (suite.Problem.Length > 0)
                rows.Add(new(Mark.NotChecked, "The tests couldn't run", Problem(suite.Problem), null, null, where));
            else if (suite.Uncompared > 0)
                rows.Add(new(Mark.NotChecked, "The tests don't run on the old code", suite.BeforeProblem.Length > 0 ? "Usually because they use something the change adds" : "Nothing to compare", null, null, where + (suite.BeforeProblem.Length > 0 ? " · " + suite.BeforeProblem : "")));
        }
        if (proof.Conflicts.Count > 0)
            rows.Add(new(Mark.NotChecked, "Some files changed while the tests ran", "They were left as they were: " + string.Join(", ", proof.Conflicts.Take(3)), null, null, ""));
        return new(names.Length == 1 ? "Tests · " + names[0] : "Tests", rows);
    }

    static string Problem(string problem)
    {
        if (problem.StartsWith("timed out", StringComparison.Ordinal)) return "They ran for more than 10 minutes";
        if (problem.Contains("No module named", StringComparison.Ordinal)) return "A module they need isn't installed: " + problem[(problem.IndexOf("No module named", StringComparison.Ordinal) + 16)..].Trim(' ', '\'', '"');
        if (problem.Contains("not recognized", StringComparison.Ordinal) || problem.Contains("not found", StringComparison.Ordinal)) return "Their program isn't installed";
        return problem.Length > 120 ? problem[..117] + "…" : problem;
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
        int toTry = groups.Sum(g => g.Rows.Count(r => r.ToTry));
        if (state is "Needs verification" or "Stopped" or "Blocked" || passed + toTry < total)
        {
            string why = Reason(detail);
            string lead = $"{passed} {(passed == 1 ? "check" : "checks")} passed";
            return (Tone.Look, "Works, but take a look", why.Length > 0 ? lead + " · " + why : lead);
        }
        if (toTry > 0) return (Tone.Good, passed == 1 ? "1 check passed" : $"{passed} checks passed", CountLine(passed, toTry));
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
        // Drop a leading "N feature checks passed." (or the older "N/M feature checks passed.") and keep the next sentence.
        var text = Regex.Replace(detail, @"^\s*\d+(?:/\d+)? feature checks? passed\.?\s*", "");
        if (Regex.IsMatch(text, @"^See activity( for each result)?\.?$")) return "";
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
                ? Untried(check, what)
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
            return check.Kind == "unverified" ? Untried(check, what) : new Row(Mark.NotChecked, what, NotRunWhy(detail), null, null, "");
        return new Row(Mark.Failed, what, How(check, detail), Expected(check), Saw(check, detail), Details(check, detail));
    }

    /// <summary>A requirement with no automatic check is for you to try; one Mason could not plan a check for is a check
    /// that couldn't run (it is not handed to you as a task).</summary>
    static Row Untried(AcceptanceCheck check, string what) => check.Expected.StartsWith(CodeAcceptancePlan.PlanningFailed, StringComparison.Ordinal)
        ? new Row(Mark.NotChecked, what, "Mason couldn't plan a check for this", null, null, "")
        : new Row(Mark.NotChecked, what, "No automatic check for this", null, null, "") { ToTry = true };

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
        detail ??= "";
        // "Completed · 3 feature checks passed · 2 files changed" (older sessions): say "3 checked".
        detail = Regex.Replace(detail, @"· (?<n>\d+) feature checks? passed ·", m => "· " + m.Groups["n"].Value + " checked ·");
        var m = Regex.Match(detail, @"^\s*(?<n>\d+)(?:/(?<m>\d+))? feature checks? passed\.?\s*(?<rest>.*)$", RegexOptions.Singleline);
        if (!m.Success) return detail;
        int n = int.Parse(m.Groups["n"].Value);
        string why = Reason(detail);
        // Never "0 passed" or "0/5": with nothing passing, the line points at the result card instead.
        string lead = n == 0 ? "Nothing passed a check yet" : m.Groups["m"].Success ? $"{n} of {m.Groups["m"].Value} checked" : $"{n} {(n == 1 ? "check" : "checks")} passed";
        return lead + (why.Length > 0 ? " · " + why : "");
    }

    /// <summary>The result card's count line (docs/design/asks.md §3): "3 checked", or nothing when no check ran.
    /// Things for you to try are no longer counted.</summary>
    public static string CountLine(int checkedCount, int toTry = 0) => checkedCount > 0 ? checkedCount + " checked" : "";

    // ── The result card (docs/design/thread-first.md §2 and §4) ─────────────────────────────────────────────────

    public enum Outcome { Kept, Review, Failed, CouldNotCheck, NothingChanged, Running }

    /// <summary>One run's result: the pose, a headline that comes only from the checks, the count line, the rows and the
    /// size of the change. The app's card and the CLI's text both read from it.</summary>
    public sealed record Result(Outcome Outcome, string Pose, string Headline, string CountLine, List<Row> Rows, int Files, int Added, int Removed)
    {
        /// <summary>A project page the run made or checked, for Open preview; null when there is none.</summary>
        public string? Page { get; init; }
        /// <summary>Whether the thread shows a card at all: a run that changed no files ends with its reply alone.</summary>
        public bool Shown => Outcome != Outcome.NothingChanged;
        /// <summary>The header's change line: "14 files changed +1,284 −0".</summary>
        public string ChangeLine => Files == 0 ? "" : (Files == 1 ? "1 file changed" : Files + " files changed") + $" +{Added:N0} −{Removed:N0}";
        /// <summary>The checks that passed, as the footer's chips.</summary>
        public IEnumerable<Row> Ran => Rows.Where(r => r.Mark is Mark.Passed or Mark.Looked);
        public int Checked => Rows.Count(r => r.Mark is Mark.Passed or Mark.Looked);
        public int Failed => Rows.Count(r => r.Mark == Mark.Failed);
        public int ToTry => Rows.Count(r => r.ToTry);
        /// <summary>The actions for the state, in order; the first is the primary one where the state has one.</summary>
        public string[] Actions => Outcome switch
        {
            Outcome.Kept => Page != null ? ["See changes", "Undo run", "Open preview"] : ["See changes", "Undo run"],
            Outcome.Review => Page != null ? ["Review changes", "Keep all", "Undo all", "Commit…", "Open preview"] : ["Review changes", "Keep all", "Undo all", "Commit…"],
            Outcome.Failed => ["Fix it", "Review anyway"],
            _ => []
        };
        public bool PrimaryFirst => Outcome is Outcome.Review or Outcome.Failed;
    }

    /// <summary>Poses by name (the app maps them to images): ready-to-review, needs-attention, running-checks, connected.</summary>
    public const string PoseReady = "ready-to-review", PoseAttention = "needs-attention", PoseChecking = "running-checks", PoseConnected = "connected";

    /// <summary>The rows of a request: its acceptance checks, Mason's own page checks and its test proof, each once.</summary>
    public static List<Row> Rows(CodeAcceptancePlan? plan, IReadOnlyList<CodePageResult>? pages, TestProofResult? proof, bool running, IReadOnlyCollection<string>? triedOk = null)
    {
        var rows = new List<Row>();
        var seen = new HashSet<string>();
        // An item the user tried and marked "Looks right" counts as checked, by them.
        void Add(Row row)
        {
            if (row.ToTry && triedOk?.Contains(row.What) == true) row = row with { Mark = Mark.Passed, How = "you tried it", ToTry = false };
            if (seen.Add(row.Mark + "\n" + row.What)) rows.Add(row);
        }
        foreach (var check in plan?.Checks ?? [])
            Add(RowFor(check, CodeCheckEvidence.Result(plan!, check), running));
        foreach (var page in pages ?? [])
            Add(new Row(page.Passed ? Mark.Passed : Mark.Failed, page.What, page.How, page.Passed ? null : page.Expected, page.Passed ? null : page.Saw, page.Page));
        if (proof != null) foreach (var row in Tests(proof).Rows) Add(row);
        return rows;
    }

    /// <summary>The card for one run. <paramref name="keep"/> is "Keep automatically"; <paramref name="changes"/> are the
    /// files the run left changed.</summary>
    public static Result ResultFor(CodeAcceptancePlan? plan, IReadOnlyList<CodePageResult>? pages, TestProofResult? proof, string state, string detail, bool running,
        bool keep, (int Files, int Added, int Removed) changes, IReadOnlyCollection<string>? triedOk = null)
    {
        // docs/design/asks.md §3: only checks that ran are shown; nothing "for you to try" or "not run yet".
        var rows = Rows(plan, pages, proof, running, triedOk).Where(r => r.Mark is Mark.Passed or Mark.Looked or Mark.Failed || (running && r.Mark == Mark.Pending)).ToList();
        int passed = rows.Count(r => r.Mark is Mark.Passed or Mark.Looked), failed = rows.Count(r => r.Mark == Mark.Failed);
        string Files(int n) => n == 1 ? "1 file" : n + " files";
        string? page = pages?.Select(p => p.Page).FirstOrDefault(p => !string.IsNullOrEmpty(p))
            ?? plan?.Checks.Where(c => c.Kind.StartsWith("browser_", StringComparison.Ordinal)).Select(c => c.Path).FirstOrDefault(p => !string.IsNullOrEmpty(p));
        if (running) return new(Outcome.Running, PoseChecking, "Working…", CountLine(passed), rows, changes.Files, changes.Added, changes.Removed);
        if (failed > 0)
            return new(Outcome.Failed, PoseAttention, failed == 1 ? "1 check failed" : $"{failed} checks failed", passed > 0 ? passed + " passed" : "", rows, changes.Files, changes.Added, changes.Removed);
        if (changes.Files == 0)
            return new(Outcome.NothingChanged, PoseConnected, "Nothing changed", "", rows, 0, 0, 0);
        return keep
            ? new(Outcome.Kept, PoseReady, "Kept " + Files(changes.Files), CountLine(passed), rows, changes.Files, changes.Added, changes.Removed) { Page = page }
            : new(Outcome.Review, PoseReady, "Ready to review", CountLine(passed), rows, changes.Files, changes.Added, changes.Removed) { Page = page };
    }

    /// <summary>The folded activity line under a reply: "Worked 1m 12s · created 6 files · ran 1 command · checked in a browser".
    /// Counts completed work only; a run with nothing to count reads "Worked 12s".</summary>
    public static string Worked(IReadOnlyList<CodeActivity> items)
    {
        if (items.Count == 0) return "";
        static string? PathOf(CodeActivity a)
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(a.Arguments);
                return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && json.RootElement.TryGetProperty("path", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String
                    ? p.GetString()!.Replace('\\', '/').ToLowerInvariant() : null;
            }
            catch (System.Text.Json.JsonException) { return null; }
        }
        var done = items.Where(a => a.State == "Completed").ToArray();
        HashSet<string> Paths(params string[] tools) => done.Where(a => tools.Contains(a.Tool)).Select((a, i) => PathOf(a) ?? "\0" + a.Id).ToHashSet();
        var created = Paths("create_file"); created.UnionWith(done.Where(a => a.Tool == "write_file" && a.Result.StartsWith("Created ", StringComparison.Ordinal)).Select(a => PathOf(a) ?? "\0" + a.Id));
        var changed = Paths("edit_file", "apply_edits", "replace_file", "write_file"); changed.ExceptWith(created);
        var read = Paths("read_file", "open_file");
        int commands = done.Count(a => a.Tool is "run_command" or "run_shell");
        bool browser = done.Any(a => a.Tool is "check_page" or "browser_load" or "visual_check" || a.Tool.StartsWith("browser_", StringComparison.Ordinal));
        static string N(int n, string one, string many) => n + " " + (n == 1 ? one : many);
        var span = items[^1].At - items[0].At;
        string time = span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{Math.Max(1, (int)Math.Round(span.TotalSeconds))}s";
        var parts = new List<string> { "Worked " + time };
        if (created.Count > 0) parts.Add("created " + N(created.Count, "file", "files"));
        if (changed.Count > 0) parts.Add("changed " + N(changed.Count, "file", "files"));
        if (created.Count + changed.Count == 0 && read.Count > 0) parts.Add("read " + N(read.Count, "file", "files"));
        if (commands > 0) parts.Add("ran " + N(commands, "command", "commands"));
        if (browser) parts.Add("checked in a browser");
        return string.Join(" · ", parts);
    }

    /// <summary>The result as text for the CLI: the headline, the count line, then the rows.</summary>
    public static string Text(Result result)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(result.Headline);
        if (result.CountLine.Length > 0) sb.Append(" · ").Append(result.CountLine);
        if (result.Files > 0) sb.Append($"  ({(result.Files == 1 ? "1 file" : result.Files + " files")} +{result.Added} −{result.Removed})");
        sb.AppendLine();
        foreach (var row in result.Rows)
        {
            string mark = row.Mark switch { Mark.Passed => "✓", Mark.Looked => "◉", Mark.Failed => "✗", Mark.Pending => "…", _ => "·" };
            sb.AppendLine($"  {mark} {row.What}  · {row.How}");
            if (row.Expected != null) sb.AppendLine($"      Expected  {row.Expected}");
            if (row.Saw != null) sb.AppendLine($"      Saw       {row.Saw}");
        }
        return sb.ToString().TrimEnd();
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
