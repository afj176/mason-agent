using Mason.Code;

/// <summary>What a question shows, "Always allow…" and /rules (docs/design/review-fixes.md §1 and §22).</summary>
internal sealed partial class Interactive
{
    static readonly (string, string)[] RulesHelp =
    [
        ("/rules [revoke NUMBER]", "Saved rules for this project, or remove one"),
        ("/rules allow|deny COMMAND", "Never ask about commands that start with it, or never run them: /rules deny git push"),
        ("/rules allow|deny edits PATH", "The same for changes to a file or a folder: /rules deny edits secrets/"),
    ];

    /// <summary>What is asked about. A command is shown whole, wrapped to the window; a long edit says how much it leaves out.</summary>
    static void ShowRequest(CodeApproval request)
    {
        string bar = Term.Paint(Term.Yellow, "  ▌ "); int width = Math.Max(20, Term.Width - 6);
        bool edit = CodeEditRules.IsEditTool(request.Tool), command = CodeCommandRules.IsCommandTool(request.Tool);
        foreach (var line in CodeVisible.Wrap(request.Description, width)) Term.Line(bar + line);
        var detail = (edit ? EditRows(request, 40).Select(l => Term.Clip(l, width)) : CodeVisible.Wrap(request.Detail, width)).ToArray();
        int shown = command || edit ? detail.Length : Math.Min(40, detail.Length);
        foreach (var line in detail.Take(shown)) Term.Line(bar + Term.Paint(!edit ? Term.Dim : line.StartsWith('+') ? Term.Green : line.StartsWith('-') ? Term.Red : Term.Dim, line));
        if (detail.Length - shown is > 0 and var more) Term.Line(bar + Term.Paint(Term.Dim, $"… {more} more line{(more == 1 ? "" : "s")}"));
    }

    static IReadOnlyList<string> EditRows(CodeApproval request, int most) => CodeEditRows.Cut(CodeVisible.Text(request.Detail).Replace("\r\n", "\n").Split('\n'), most);

    /// <summary>The same for /task show, which has room for a few lines.</summary>
    static IReadOnlyList<string> FirstRows(CodeApproval request, int most)
    {
        if (CodeEditRules.IsEditTool(request.Tool)) return EditRows(request, most);
        var lines = request.Detail.ReplaceLineEndings("\n").Split('\n'); int more = lines.Length - most;
        return more <= 0 ? lines : [.. lines.Take(most), $"… {more} more line{(more == 1 ? "" : "s")}"];
    }

    /// <summary>"Always allow…": what was offered, or what the user types instead. True when the rule is saved.</summary>
    bool SaveRule(CodeApproval request)
    {
        string what = request.Files != null ? "Allow changes to" : "Allow " + request.Tool.Replace('_', ' ') + (CodeCommandRules.IsCommandTool(request.Tool) ? " when it starts with" : " for");
        Term.Write($"  {what} [{Term.Paint(Term.Cyan, request.Offer ?? "")}] (Enter keeps it, a single - cancels): ");
        var typed = Console.ReadLine();
        if (typed is null || typed.Trim() == "-") return false;
        return AddRule(CodeApprovalRules.Make(request, typed, scope.Root));
    }

    bool AddRule((CodeApprovalRule? Rule, string? Problem) made)
    {
        if (made.Rule is not { } rule) { Term.Line(Term.Paint(Term.Red, "  " + made.Problem)); return false; }
        try { CodeApprovalRules.Add(host, CodeApprovalRules.Home(session), rule); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Red, "  " + e.Message)); return false; }
        Term.Line(Term.Paint(Term.Green, "  Saved: " + rule.Label) + Term.Paint(Term.Dim, "  ·  /rules lists and removes them"));
        return true;
    }

    void Rules(string rest)
    {
        string home = CodeApprovalRules.Home(session);
        var (rules, unreadable) = CodeApprovalRules.Read(host, home);
        var words = rest.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        string verb = words.Length > 0 ? words[0].ToLowerInvariant() : "", given = words.Length > 1 ? words[1].Trim() : "";
        switch (verb)
        {
            case "":
                if (unreadable != null) { Term.Line(Term.Paint(Term.Red, "  " + unreadable)); return; }
                if (rules.Count == 0) { Term.Line(Term.Paint(Term.Dim, "  No saved rules. Add one with /rules allow COMMAND or /rules deny COMMAND; for changes to files, /rules allow edits PATH or /rules deny edits PATH.")); return; }
                Term.Line();
                for (int i = 0; i < rules.Count; i++)
                    Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {(rules[i].Allow ? Term.Paint(Term.Green, "allow") : Term.Paint(Term.Red, "deny "))}  {rules[i].Tool.Replace('_', ' ')}  {Term.Paint(Term.Cyan, rules[i].Subject.Length > 0 ? rules[i].Subject : rules[i].Idle ? "(any, no longer used)" : "(any)")}");
                Term.Line(Term.Paint(Term.Dim, "  Remove one with /rules revoke NUMBER. Rules are shared with the desktop app."));
                return;
            case "revoke":
                rules = CodeApprovalRules.ToChange(host, home);
                if (!int.TryParse(given, out var number) || number < 1 || number > rules.Count) throw new ArgumentException("Use /rules revoke NUMBER from the /rules list.");
                CodeApprovalRules.Remove(host, home, rules[number - 1]);
                Term.Line(Term.Paint(Term.Dim, "  Revoked: " + rules[number - 1].Label)); return;
            case "allow" or "deny":
                bool edits = given.Equals("edits", StringComparison.OrdinalIgnoreCase) || given.StartsWith("edits ", StringComparison.OrdinalIgnoreCase);
                AddRule(CodeApprovalRules.Make(edits ? CodeEditRules.Tool : "run_command", verb == "allow", edits ? given[5..] : given, scope.Root)); return;
            default: throw new ArgumentException("Use /rules, /rules allow or deny COMMAND, /rules allow or deny edits PATH, or /rules revoke NUMBER.");
        }
    }
}
