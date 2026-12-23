using Mason.Code;

/// <summary>
/// Prints a live turn into scrollback as it happens (live-runs.md): answer text line by line with the same Markdown
/// styling, holding back only an unfinished line, an open code fence or an open table; "Thought for 8s" and the thinking
/// itself, dim, once thinking ends; tool and check rows as ✓ / ✗ lines when they finish. The row that is still working lives on the status line.
/// When output is not a terminal, text goes straight through as it arrives.
/// </summary>
internal sealed class LivePrinter(Func<Guid, CodeActivity?>? activity = null, Action<CodeActivity>? details = null)
{
    /// <summary>A command's nonzero exit code, or null: for a call that could not run, or anything but a command.</summary>
    internal static int? NonzeroExit(CodeActivity a) =>
        a.Tool is "run_command" or "run_shell" or "run_workflow" && a.State is "Completed" or "Failed" && (a.ExitCode ?? CodeScenes.Command(a).ExitCode) is { } code && code != 0 ? code : null;
    readonly Dictionary<int, int> printed = [];
    readonly HashSet<int> closed = [];
    readonly List<string> texts = [];
    /// <summary>Whether this text was already printed as a live text item, so the closing summary does not repeat it.</summary>
    public bool Printed(string text) => texts.Any(t => t.Trim() == text.Trim());
    public bool Any => printed.Count > 0 || closed.Count > 0;

    public void Pump(IReadOnlyList<CodeLiveView> items, bool final = false)
    {
        foreach (var item in items)
        {
            if (closed.Contains(item.Id)) continue;
            bool done = item.Done || final;
            switch (item.Kind)
            {
                case CodeLiveKind.Ready:
                    if (!done) return;
                    closed.Add(item.Id); break;
                // run-fixes.md §2: a line typed during the run was printed when it was sent ("› text (Mason reads this…)").
                case CodeLiveKind.Steer:
                    closed.Add(item.Id); break;
                case CodeLiveKind.Thinking:
                    if (!done) return;
                    // The thinking itself is printed, dim, above the reply it led to (Codex and Claude show it too).
                    Term.Line(Term.Paint(Term.Dim, "  Thought for " + CodeLiveTurn.Elapsed(Math.Max(1, item.Seconds))));
                    if (CodeReasoning.Keep(item.Text) is { Length: > 0 } thought)
                        foreach (var line in thought.Split('\n')) Term.Line(Term.Paint(Term.Dim, "    " + line.TrimEnd('\r')));
                    closed.Add(item.Id); break;
                case CodeLiveKind.Text:
                    var text = item.Text; int from = printed.GetValueOrDefault(item.Id);
                    if (!Term.Ansi)
                    {
                        if (from == 0 && text.Length > 0) Term.Raw(Environment.NewLine);
                        // The first half of a line break waits for the second.
                        int whole = !done && text.EndsWith('\r') ? text.Length - 1 : text.Length;
                        if (whole > from) { Term.Raw(text[from..whole]); printed[item.Id] = whole; }
                        if (!done) return;
                        Term.Raw(Environment.NewLine); texts.Add(text); closed.Add(item.Id); break;
                    }
                    int upTo = done ? text.Length : CodeStreamText.LineBoundary(text);
                    if (upTo > from)
                    {
                        var chunk = text[from..upTo];
                        if (chunk.EndsWith('\n')) chunk = chunk[..^1];
                        var lines = Term.Markdown(chunk).Select(l => "  " + l).ToList();
                        if (from == 0) lines.Insert(0, "");
                        Term.Lines(lines); printed[item.Id] = upTo;
                    }
                    if (!done) return;
                    texts.Add(text); closed.Add(item.Id); break;
                default:
                    if (!done) return;
                    var found = item.Activity is { } id ? activity?.Invoke(id) : null;
                    if (found is { Tool: CodeTrust.LeftOutTool }) { Interactive.SayLeftOut(); closed.Add(item.Id); break; }
                    // A command that ran and exited nonzero is a result, "Exit N"; ✗ is for calls that could not run (harness-speed §6).
                    var exit = found == null ? null : NonzeroExit(found);
                    var mark = exit != null ? Term.Paint(Term.Yellow, "•") : item.Failed ? Term.Paint(Term.Red, "✗") : Term.Paint(Term.Green, "✓");
                    string exitNote = exit is { } code ? "  Exit " + code : "";
                    Term.Line("  " + mark + " " + Term.Clip(item.Label, Math.Max(20, Term.Width - 6 - exitNote.Length)) + Term.Paint(Term.Dim, exitNote));
                    if (found != null) details?.Invoke(found);
                    // harness-parity §10: update_plan's list is printed whole each time it changes.
                    if (found is { Tool: CodePlanStep.Tool, State: "Completed" }) PrintPlan(found.Result);
                    closed.Add(item.Id); break;
            }
        }
    }
    /// <summary>The plan's step in progress, for the status line.</summary>
    string? planStep;
    void PrintPlan(string result)
    {
        var lines = result.Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 4 && l[0] == '[' && l[2] == ']').ToArray();
        if (lines.Length == 0) return;
        planStep = lines.FirstOrDefault(l => l.StartsWith("[~] ", StringComparison.Ordinal))?[4..];
        Term.Line("  " + Term.Paint(Term.Bold, "Plan"));
        foreach (var line in lines) Term.Line(line.StartsWith("[~] ", StringComparison.Ordinal) ? "  " + line : Term.Paint(Term.Dim, "  " + line));
    }
    /// <summary>The one status line: the phase (Getting ready, Thinking, Writing, Working, Checking) with a spinner and its time at a fixed width; the rows carry their own words.</summary>
    public string Status(IReadOnlyList<CodeLiveView> items, string idle)
    {
        var open = items.FirstOrDefault(i => !closed.Contains(i.Id) && !i.Done && i.Kind is not (CodeLiveKind.Text or CodeLiveKind.Steer))
            ?? items.LastOrDefault(i => !i.Done && i.Kind != CodeLiveKind.Steer);
        if (open == null) return $"  {Term.Spinner}        {idle}";
        string words = open.Kind switch
        {
            CodeLiveKind.Ready => "Getting ready",
            CodeLiveKind.Thinking => "Thinking",
            CodeLiveKind.Text => "Writing",
            CodeLiveKind.Check => "Checking",
            _ => "Working"
        };
        if (planStep != null) words += " · " + planStep;
        return $"  {Term.Spinner} {Term.Clock(open.Seconds)}  {words}";
    }
}
