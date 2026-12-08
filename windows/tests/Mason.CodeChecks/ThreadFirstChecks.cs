using Mason.Code;
using Words = Mason.Code.CodeCheckWords;

/// <summary>docs/design/thread-first.md §4–5: the result card's headline comes only from the checks, requirements with no
/// automatic check are for you to try (never failed, never "0 passed"), Mason's own page checks count, and keeping and
/// undoing a file, a part of a file or a run leave files someone changed since alone.</summary>
static class ThreadFirstChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var heading = new AcceptanceCheck(1, "About page", "browser_heading", "about.html", "", "About");
        var feel = new AcceptanceCheck(2, "Each page feels like its part of the Earth", "unverified", "", "", "No automatic assertion");
        var plan = new CodeAcceptancePlan
        {
            Units = ["An about page", "Make it feel like the Earth"], Checks = [heading, feel],
            Results = [new(heading, true, "about.html · Edge 1 · 390px and 1280px · About"), new(feel, false, "No automatic assertion")]
        };
        var review = Words.ResultFor(plan, null, null, "Completed", "Completed · 1 checked · 1 for you to try · 2 files changed", false, keep: false, (2, 40, 3));
        // asks.md §3: only checks that ran are on the card; a for-you-to-try requirement is not shown and never fails.
        check(review.Outcome == Words.Outcome.Review && review.Headline == "Ready to review" && review.CountLine == "1 checked" && review.Failed == 0 &&
              review.Rows.Count == 1 && !review.Rows.Any(r => r.ToTry) && review.Ran.Single().How.Length > 0 && review.Pose == Words.PoseReady && review.ChangeLine == "2 files changed +40 −3",
            "the card shows only checks that ran; review when done reads Ready to review: " + review.Headline + " / " + review.CountLine + " / " + review.ChangeLine);
        var kept = Words.ResultFor(plan, null, null, "Completed", "", false, keep: true, (6, 620, 0));
        check(kept.Headline == "Kept 6 files" && kept.CountLine == "1 checked" && kept.Page == "about.html" && kept.Actions.SequenceEqual(["See changes", "Undo run", "Open preview"]),
            "keep automatically reads Kept N files with See changes, Undo run and, with a page, Open preview: " + kept.Headline + " / " + string.Join(", ", kept.Actions));
        check(review.Actions.SequenceEqual(["Review changes", "Keep all", "Undo all", "Commit…", "Open preview"]) && review.PrimaryFirst, "review when done offers Review changes first, then Keep all, Undo all, Commit… and Open preview");

        // Only for-you-to-try, nothing checked: no "Couldn't check", no "Try it", no "0 passed"; just the changes.
        var onlyTry = new CodeAcceptancePlan { Units = ["Feel"], Checks = [feel], Results = [new(feel, false, "No automatic assertion")] };
        var none = Words.ResultFor(onlyTry, null, null, "Completed", "Completed · 1 for you to try · 1 file changed", false, keep: false, (1, 4, 0));
        check(none.Outcome == Words.Outcome.Review && none.Headline == "Ready to review" && none.CountLine == "" && none.Rows.Count == 0 && none.Page == null &&
              none.Actions.SequenceEqual(["Review changes", "Keep all", "Undo all", "Commit…"]) && none.ChangeLine == "1 file changed +4 −0",
            "a run with no check that ran is just its changes: " + none.Headline + " / " + none.CountLine);
        var nothing = Words.ResultFor(plan, null, null, "Completed", "", false, keep: false, (0, 0, 0));
        check(!nothing.Shown, "a run that changed no files gets no card");

        // Mason's own page checks count: one row per page, the newest wins; a failing one is a failed row.
        var request = new CodeTurn();
        CodePageResult.Record(request, new("index.html", false, 0, null, "The page opens with no errors", "The page showed a script error"));
        CodePageResult.Record(request, new("index.html", true, 0, null, null, null));
        CodePageResult.Record(request, new("water.html", true, 12, "Evaporation", null, null));
        var pages = Words.ResultFor(null, request.PageChecks, null, "Completed", "", false, keep: false, (2, 10, 0));
        check(request.PageChecks.Count == 2 && pages.Checked == 2 && pages.Headline == "Ready to review" && pages.CountLine == "2 checked" &&
              pages.Rows.Any(r => r.What == "index.html opens with no errors" && r.How == "browser") && pages.Rows.Any(r => r.What == "Clicking “Evaporation” works on water.html" && r.How == "12 clicks tried"),
            "passing check_page results are checked rows, one per page, newest first: " + string.Join(" | ", pages.Rows.Select(r => r.What + " · " + r.How)));
        var failingPage = new CodeTurn();
        CodePageResult.Record(failingPage, new("cart.html", false, 1, "Add", "Clicking “Add”", "Nothing on the page matched “Add”"));
        var failedPages = Words.ResultFor(plan, failingPage.PageChecks, null, "Needs verification", "1 check failed · 1 passed.", false, keep: false, (1, 2, 0));
        check(failedPages.Outcome == Words.Outcome.Failed && failedPages.Headline == "1 check failed" && failedPages.CountLine == "1 passed" &&
              failedPages.Rows.Single(r => r.Mark == Words.Mark.Failed).Saw == "Nothing on the page matched “Add”" && failedPages.Actions[0] == "Fix it",
            "a failing page check is a failed row with what was expected and seen");

        // No raw "0/5" anywhere.
        foreach (var legacy in new[] { "0/5 feature checks passed. See activity for each result.", "0/5 feature checks passed.", "Completed · 3 feature checks passed · 2 files changed", "2/5 feature checks passed. See activity for each result." })
        {
            var line = Words.StatusLine(legacy); var reason = Words.Reason(legacy);
            check(!line.Contains("0/5") && !line.Contains("2/5") && !line.Contains("feature check") && !reason.Contains("0/5") && !line.StartsWith("0 "),
                "status lines never show the raw N/M count: " + legacy + " → " + line + " / " + reason);
        }
        var text = Words.Text(none) + Words.Text(review) + Words.Text(failedPages);
        check(!text.Contains("0/") && !text.Contains("unverified") && !text.Contains("browser_"), "the CLI's result text keeps to plain words: " + text);

        // Keep, undo a file, undo a part, and the changed-since conflict.
        var home = Path.Combine(root, "thread-first-keep"); var project = Path.Combine(home, "project");
        Directory.CreateDirectory(project);
        using var store = new CodeStore(Path.Combine(home, "data"));
        var session = store.New(project);
        check(CodeChangesSettings.ModeOf(session, store.SettingsRoot) == CodeChangesSettings.Review && !CodeChangesSettings.CommitOf(session, store.SettingsRoot),
            "a new session reviews when done and does not commit by default");
        string Lines(params string[] lines) => string.Join("\n", lines) + "\n";
        var original = Lines("a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l");
        var edited = Lines("a", "B", "c", "d", "e", "f", "g", "h", "i", "j", "K", "l");
        File.WriteAllText(Path.Combine(project, "notes.txt"), edited);
        File.WriteAllText(Path.Combine(project, "new.txt"), "fresh\n");
        File.WriteAllText(Path.Combine(project, "kept.txt"), "mine\n");
        File.WriteAllText(Path.Combine(project, "theirs.txt"), "changed by you\n");
        var scope = new CodeWorkspace(project);
        session.Changes.Add(new CodeChange { Path = "notes.txt", Before = original, After = edited, AfterHash = scope.Read("notes.txt").Sha256 });
        session.Changes.Add(new CodeChange { Path = "new.txt", Before = null, After = "fresh\n", AfterHash = scope.Read("new.txt").Sha256 });
        session.Changes.Add(new CodeChange { Path = "kept.txt", Before = "", After = "mine\n", AfterHash = scope.Read("kept.txt").Sha256 });
        session.Changes.Add(new CodeChange { Path = "theirs.txt", Before = "old\n", After = "Mason's\n", AfterHash = CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes("Mason's\n")) });
        store.Save(session);

        CodeChangeDecisions.Keep(store, session, "kept.txt");
        check(session.Changes.Single(c => c.Path == "kept.txt").Decision == CodeChangeDecisions.Kept && File.ReadAllText(Path.Combine(project, "kept.txt")) == "mine\n",
            "keeping a file records the decision and changes nothing on disk");

        var parts = CodeChangeDecisions.Hunks(session.Changes.Single(c => c.Path == "notes.txt"));
        check(parts.Count == 2 && parts[0].Title == "Changed · line 2" && parts[1].Title == "Changed · line 11", "a change splits into its parts: " + string.Join(", ", parts.Select(p => p.Title)));
        CodeChangeDecisions.UndoPart(store, session, "notes.txt", 1);
        check(File.ReadAllText(Path.Combine(project, "notes.txt")) == Lines("a", "B", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l") && !session.Changes.Single(c => c.Path == "notes.txt").Restored,
            "undoing one part reverts only that part");
        CodeChangeDecisions.UndoPart(store, session, "notes.txt", 0);
        check(File.ReadAllText(Path.Combine(project, "notes.txt")) == original && session.Changes.Single(c => c.Path == "notes.txt").Decision == CodeChangeDecisions.Undone,
            "undoing the last part puts the file back and marks it undone");

        CodeChangeDecisions.Undo(store, session, "new.txt");
        check(!File.Exists(Path.Combine(project, "new.txt")) && session.Changes.Single(c => c.Path == "new.txt").Decision == CodeChangeDecisions.Undone, "undoing a file Mason created removes it");

        string? conflict = null;
        try { CodeChangeDecisions.Undo(store, session, "theirs.txt"); } catch (IOException e) { conflict = e.Message; }
        check(conflict == "theirs.txt changed after Mason's edit, so it was left as it is." && File.ReadAllText(Path.Combine(project, "theirs.txt")) == "changed by you\n",
            "a file changed after Mason's edit is a conflict and is left alone: " + conflict);
        conflict = null;
        try { CodeChangeDecisions.UndoPart(store, session, "theirs.txt", 0); } catch (IOException e) { conflict = e.Message; }
        check(conflict != null && File.ReadAllText(Path.Combine(project, "theirs.txt")) == "changed by you\n", "undoing a part of a file changed since is refused the same way");

        check(CodeChangeDecisions.Tally(session) == "1 kept · 2 undone · 1 to go. Nothing is final until you commit." && CodeChangeDecisions.Listed(session).Count == 4,
            "the panel's foot counts kept, undone and to go: " + CodeChangeDecisions.Tally(session));
        int all = CodeChangeDecisions.KeepAll(store, session);
        var reread = System.Text.Json.JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(Directory.GetFiles(Path.Combine(home, "data"), session.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single()))!;
        check(all == 1 && reread.Changes.Count(c => c.Decision == CodeChangeDecisions.Kept) == 2 && reread.Changes.Count(c => c.Decision == CodeChangeDecisions.Undone) == 2,
            "decisions are saved with the session");

        // access.md: /changes ask is the Ask before changes level; review and keep are the switch and never change the level.
        session.Permission = CodePermission.Auto;
        CodeChangesSettings.Apply(session, CodeChangesSettings.Keep);
        check(session.Permission == CodePermission.Auto && CodeChangesSettings.ModeOf(session, store.SettingsRoot) == CodeChangesSettings.Keep, "keep automatically leaves Access as it was");
        CodeChangesSettings.Command("ask", session, store.SettingsRoot);
        check(session.Permission == CodePermission.ReviewEdits && CodeChangesSettings.ModeOf(session, store.SettingsRoot) == CodeChangesSettings.Ask, "/changes ask is the review-edits permission");
        CodeChangesSettings.Command("review", session, store.SettingsRoot);
        CodeChangesSettings.Command("commit on", session, store.SettingsRoot);
        check(session.Permission == CodePermission.ReviewEdits && session.ChangesMode == CodeChangesSettings.Review && session.CommitAfterRun == true && CodeChangesSettings.ReviewOf(session, store.SettingsRoot),
            "/changes review only sets the review switch and keeps the access level; /changes commit on turns the commit switch on");
        CodeChangesSettings.Write(store.SettingsRoot, new(CodeChangesSettings.Keep, true));
        var fresh = store.New(project);
        check(fresh.ChangesMode == CodeChangesSettings.Keep && fresh.CommitAfterRun == true, "a new session takes the default from Settings");

        check(CodeActivityText.Command(new CodeActivity { Tool = "verify_acceptance", Arguments = "{}" }) == "Checked the request", "verify_acceptance reads as Checked the request");

        // "Looks right" from older sessions still makes an item a checked row, by you.
        var tried = Words.ResultFor(plan, null, null, "Completed", "", false, keep: false, (2, 40, 3), ["Each page feels like its part of the Earth"]);
        check(tried.ToTry == 0 && tried.Checked == 2 && tried.CountLine == "2 checked" && tried.Rows.Any(r => r.How == "you tried it"),
            "an item you marked Looks right counts as checked: " + tried.CountLine);

        // The folded activity line.
        var start = DateTimeOffset.UtcNow;
        CodeActivity A(string tool, string args, int seconds, string state = "Completed") => new() { Tool = tool, Arguments = args, At = start.AddSeconds(seconds), State = state };
        var worked = Words.Worked([A("read_file", "{\"path\":\"a.html\"}", 0), A("create_file", "{\"path\":\"a.html\"}", 10), A("create_file", "{\"path\":\"b.html\"}", 20),
            A("edit_file", "{\"path\":\"a.html\"}", 30), A("run_command", "{}", 40), A("check_page", "{\"path\":\"a.html\"}", 72), A("create_file", "{\"path\":\"c.html\"}", 72, "Failed")]);
        check(worked == "Worked 1m 12s · created 2 files · ran 1 command · checked in a browser", "the Worked line counts what was done: " + worked);
        check(Words.Worked([A("read_file", "{\"path\":\"a.html\"}", 0), A("read_file", "{\"path\":\"b.html\"}", 5)]) == "Worked 5s · read 2 files", "a read-only run says what it read");
    }
}
