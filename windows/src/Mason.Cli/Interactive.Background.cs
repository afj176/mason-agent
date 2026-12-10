using System.Diagnostics;
using Mason;
using Mason.Code;

/// <summary>B1–B5 in the terminal: /bg starts a request in the background (in its own worktree), lists this project's
/// runs with the same state words as the app, and allows, opens, applies, discards or stops one by its number.</summary>
internal sealed partial class Interactive
{
    CodeBackground.Watcher? backgroundWatcher;
    static bool BackgroundLive(CodeSession s) => s is { BackgroundTask: not null, BackgroundSettled: false };
    /// <summary>B3 in the terminal: copies this project's background runs into the session list (/resume).</summary>
    void SyncBackground()
    {
        try { CodeBackground.Sync(store, new LocalTasks(host), projectScope.Root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Continues a finished background run here: its session becomes current and works in its worktree.</summary>
    bool ContinueBackground(LocalTasks tasks, Guid id)
    {
        SyncBackground();
        var status = tasks.Status(id);
        var mine = status.Session is { } mirror ? store.Find(mirror) : null;
        if (mine == null) { Lines("Its session could not be read yet. /resume lists it once it can."); return false; }
        Switch(mine);
        Lines("Continuing " + mine.Title + (mine.Workspace != projectScope.Root ? " in " + mine.Workspace : "") + ". Your next message goes to it; /bg apply brings its files back.");
        return true;
    }

    /// <summary>B5 in the terminal: between requests, a line when a background run is done or needs an OK.</summary>
    void BackgroundNews()
    {
        var tasks = new LocalTasks(host);
        backgroundWatcher ??= new CodeBackground.Watcher(tasks, (id, kind) =>
        {
            try
            {
                var spec = tasks.Spec(id);
                if (!spec.Home.Equals(projectScope.Root, StringComparison.OrdinalIgnoreCase)) return;
                int n = Array.IndexOf(CodeBackground.List(tasks, projectScope.Root), id) + 1;
                if (kind == CodeBackground.Watcher.DoneKind) { Term.Line(Term.Paint(Term.Accent, "  " + CodeBackground.Watcher.Words(spec.Name, kind)) + Term.Paint(Term.Dim, $"  ·  /bg apply {n} reviews its files")); return; }
                // The run asking is named, so an OK is never given to the wrong request.
                var asking = tasks.Status(id).Decision?.Approval.Description.ReplaceLineEndings(" ") ?? "";
                Term.Line(Term.Paint(Term.Yellow, "  Approval for " + spec.Name) + Term.Paint(Term.Dim, (asking.Length > 0 ? ": " + Term.Clip(asking, 70) : "") + $"  ·  /bg allow {n} or /bg deny {n}  ·  /bg open {n} goes to it"));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { }
        });
        try { backgroundWatcher.Poll(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    async Task Background(string rest)
    {
        var tasks = new LocalTasks(host);
        rest = rest.Trim();
        var words = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string verb = words.Length == 0 ? "" : words[0].ToLowerInvariant();
        Guid Numbered()
        {
            var runs = CodeBackground.List(tasks, projectScope.Root);
            if (words.Length < 2 || !int.TryParse(words[1], out var n) || n < 1 || n > runs.Length)
                throw new ArgumentException(runs.Length == 0 ? "No background runs in this project. /bg REQUEST starts one." : "Choose a run from 1 to " + runs.Length + ". /bg lists them.");
            return runs[n - 1];
        }
        switch (verb)
        {
            case "": case "list": Lines(CodeBackground.ListText(tasks, projectScope.Root)); return;
            case "help": Lines(CodeBackground.Usage); return;
            case "allow" or "deny" when words.Length is 2 or 3 && int.TryParse(words[1], out _):
            {
                var id = Numbered(); var status = tasks.Status(id);
                if (status.Decision is not { } waiting || !status.Active) throw new ArgumentException("Run " + words[1] + " is not waiting for an OK.");
                var answered = CodeBackground.Answer(tasks, id, waiting, verb == "allow", words.Length == 3 ? words[2] : null, "/bg allow " + words[1]);
                Lines(answered + ": " + Term.Clip(waiting.Approval.Description.ReplaceLineEndings(" "), 90));
                return;
            }
            case "stop" when words.Length == 2 && int.TryParse(words[1], out _):
            {
                var id = Numbered(); tasks.Cancel(id);
                Lines("Stop " + tasks.Spec(id).Name + ": asked it to stop.");
                return;
            }
            case "open" when words.Length == 2 && int.TryParse(words[1], out _): await OpenBackground(tasks, Numbered()); return;
            case "apply" when words.Length == 2 && int.TryParse(words[1], out _): await ApplyBackground(tasks, Numbered()); return;
            case "discard" when words.Length == 2 && int.TryParse(words[1], out _):
            {
                var id = Numbered(); var spec = tasks.Spec(id);
                if (tasks.Status(id).Active) throw new ArgumentException("Stop it first with /bg stop " + words[1] + ".");
                Term.Write("  " + (spec.Branch != null ? "Remove the worktree " + spec.Workspace + " and branch " + spec.Branch + "? Changes you did not apply are lost." : "Remove " + spec.Name + " from the list? Its edits stay in your project folder.") + "  y/n › ");
                if (Choose("yn\x1b", CancellationToken.None) != 'y') { Term.Line("kept"); return; }
                Term.Line("yes");
                await Busy("Discarding", async token => { await CodeBackground.Discard(tasks, id, token); return true; });
                Lines("Discarded " + spec.Name + ".");
                return;
            }
        }
        if (rest.StartsWith("--same-folder ", StringComparison.OrdinalIgnoreCase)) { await StartBackground(tasks, rest["--same-folder ".Length..].Trim(), sameFolder: true); return; }
        await StartBackground(tasks, rest);
    }

    /// <summary>B1: /bg REQUEST. Works in its own worktree; a folder without Git asks once whether to initialise it.</summary>
    async Task StartBackground(LocalTasks tasks, string request, bool sameFolder = false)
    {
        if (request.Length is 0 or > 16000) throw new ArgumentException("Describe the request in 1–16,000 characters.");
        if (profile == null && !await SelectModel(null)) return;
        var all = Connections();
        TaskModelConnection Binding(Guid id)
        {
            var chosen = all.SingleOrDefault(p => p.Id == id) ?? throw new InvalidOperationException("A selected model connection was removed. Choose again with /roles.");
            var live = served is { Owner.IsRunning: true } && served.Profile.Id == id ? served : null;
            return new(LocalAiClient.ValidateEndpoint(chosen.Endpoint).AbsoluteUri, chosen.Model, chosen.Secret, live?.Owner.Lifetime);
        }
        var main = all.Any(p => p.Id == profile!.Id) ? Binding(profile!.Id) : new TaskModelConnection(LocalAiClient.ValidateEndpoint(profile!.Endpoint).AbsoluteUri, profile.Model, key.Length > 0 ? Store.Protect(key) : "", null);
        var models = new TaskModelOptions(main, session.ReviewerModel is { } reviewer ? Binding(reviewer) : null, session.VisualModel is { } visual ? Binding(visual) : null,
            session.Reasoning, session.RoleCallLimit, session.RecordModelDecisions);
        var permission = session.Mode == "ask" ? CodePermission.ReadOnly : session.Permission;
        sameFolder |= permission == CodePermission.ReadOnly || CodeBackground.RunsInFolder(host, projectScope.Root);
        if (!sameFolder && !await CodeBackground.IsRepository(projectScope.Root, CancellationToken.None))
        {
            Term.Line("  " + CodeBackground.NoGitQuestion);
            Term.Write($"  {Term.Paint(Term.Accent, "g")} initialise Git   {Term.Paint(Term.Accent, "f")} run in the project folder   {Term.Paint(Term.Accent, "Esc")} cancel  › ");
            char choice = Choose("gf\x1b", CancellationToken.None);
            if (choice == 'g') { Term.Line("initialise Git"); await Busy("Initialising Git", async token => { await CodeBackground.InitRepository(projectScope.Root, token); return true; }); }
            else if (choice == 'f') { Term.Line("project folder"); CodeBackground.RememberRunsInFolder(host, projectScope.Root); sameFolder = true; }
            else { Term.Line("cancelled"); return; }
        }
        var place = await Busy("Copying the project into a worktree", token => CodeBackground.Prepare(projectScope.Root, host, request, sameFolder, token));
        var id = tasks.Start(OwnProgram, place.Workspace, request, main.Endpoint, main.Model, permission, main.Lifetime, models: models, place: place, connection: profile!.Id);
        int n = Array.IndexOf(CodeBackground.List(tasks, projectScope.Root), id) + 1;
        BackgroundNews();
        Lines(CodeBackground.Title(request) + (place.Branch != null ? "\nIn worktree " + place.Branch + " · " + CodeBackground.Caption : "\n" + (place.Warning ?? "Runs in the project folder.")) +
            "\n" + (permission == CodePermission.Auto ? "Auto: it edits without asking; each command waits for /bg allow " + n + " unless a saved rule allows it." : permission == CodePermission.ReadOnly ? "Plan: it reads and answers, and changes nothing." : "Each edit and command waits for /bg allow " + n + ".") +
            " /bg open " + n + " watches it.");
    }

    /// <summary>/bg open N: what the run did so far, then each step live until it ends (Esc stops watching, not the run).</summary>
    async Task OpenBackground(LocalTasks tasks, Guid id)
    {
        var spec = tasks.Spec(id);
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold, spec.Name) + Term.Paint(Term.Dim, spec.Branch != null ? "  ·  in worktree " + spec.Branch : spec.Warning != null ? "  ·  " + spec.Warning : ""));
        int shown = 0; string said = ""; int frame = 0;
        while (true)
        {
            var status = tasks.Status(id);
            if (CodeBackground.Journal(tasks, id, status) is { } journal)
                while (shown < journal.Activities.Count && journal.Activities[shown].State is not ("Pending" or "Running")) Show(journal, journal.Activities[shown++]);
            var line = CodeBackground.Line(status);
            if (!status.Active)
            {
                Term.Status("");
                Term.Line("  " + Term.Paint(CodeBackground.State(status) == CodeBackground.Done ? Term.Green : CodeBackground.State(status) == CodeBackground.Failed ? Term.Red : Term.Yellow, line));
                if (CodeBackground.State(status) == CodeBackground.Done && spec.Branch != null) Term.Line(Term.Paint(Term.Dim, "  /bg apply " + (Array.IndexOf(CodeBackground.List(tasks, projectScope.Root), id) + 1) + " reviews and applies its files."));
                // A finished run can be continued here, like any session.
                if (Term.Interactive)
                {
                    Term.Write($"  Continue it here?  {Term.Paint(Term.Accent, "y")} yes   {Term.Paint(Term.Accent, "n")} no  › ");
                    if (Choose("yn\x1b", CancellationToken.None) == 'y') { Term.Line("yes"); ContinueBackground(tasks, id); } else Term.Line("no");
                }
                else Term.Line(Term.Paint(Term.Dim, "  /resume lists it to continue."));
                return;
            }
            if (CodeBackground.State(status) == CodeBackground.NeedsOk && line != said) { Term.Status(""); Term.Line("  " + Term.Paint(Term.Yellow, line)); said = line; }
            Term.Status($"  {"⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"[frame++ / 2 % 10]} {Term.Clip(line, Math.Max(20, Term.Width - 30))}  ·  Esc stops watching");
            if (Term.Interactive && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape) { Term.Status(""); Term.Line(Term.Paint(Term.Dim, "  Still running in the background. /bg lists it.")); return; }
            if (!Term.Interactive) { Term.Line("  " + line); return; }
            await Task.Delay(250);
        }
    }

    /// <summary>B5: /bg apply N lists the run's files with +/− and hunks, then applies all of them or the chosen ones.</summary>
    async Task ApplyBackground(LocalTasks tasks, Guid id)
    {
        var spec = tasks.Spec(id); var status = tasks.Status(id);
        if (status.Active) throw new ArgumentException("It is still running. Apply its files when it is done.");
        if (spec.Branch == null) { Lines(spec.Name + " edited the project folder directly, so its changes are already here. /diff shows them."); return; }
        var journal = CodeBackground.Journal(tasks, id, status);
        var files = await Busy("Reading what it changed", token => CodeBackground.Files(spec, journal, token));
        Term.Line("  " + Term.Paint(Term.Bold, spec.Name));
        Term.Line(Term.Paint(Term.Dim, "  " + CodeBackground.DoneLine(spec, status)));
        if (files.Length == 0) { Lines("It did not change any files."); return; }
        for (int i = 0; i < files.Length; i++)
            Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {files[i].Path}  {Term.Paint(Term.Green, "+" + files[i].Added)} {Term.Paint(Term.Red, "−" + files[i].Removed)}" +
                Term.Paint(Term.Dim, "  " + files[i].Hunks + (files[i].Hunks == 1 ? " hunk" : " hunks")));
        Term.Write($"  Apply {Term.Paint(Term.Accent, "a")}ll {files.Length} files, or type their numbers (1 3), or Enter to cancel › ");
        var answer = Term.Interactive ? Console.ReadLine() ?? "" : "";
        var chosen = CodeBackground.Chosen(answer, files);
        if (chosen.Length == 0) { Lines("Nothing applied."); return; }
        var results = await Busy("Applying " + chosen.Length + (chosen.Length == 1 ? " file" : " files"), token => CodeBackground.Apply(spec, chosen, token));
        Lines(string.Join("\n", results));
    }

    /// <summary>H2 in the terminal: a helper's line while it runs.</summary>
    static string? HelperDoing(CodeSession owner, CodeActivity active)
    {
        if (active.Tool != "delegate_task") return null;
        var helper = owner.Helpers.LastOrDefault(h => h.ActivityId == active.Id);
        if (helper == null) return "↳ helper · starting";
        return "↳ helper · " + helper.Headline + " · " + string.Join(", ", helper.Files) + " only · running step " + Math.Max(1, helper.Step + (helper.Running ? 1 : 0));
    }

    /// <summary>H2 in the terminal: the helper's own rows, indented, then what it reported back.</summary>
    static void ShowHelper(CodeSession owner, CodeActivity activity)
    {
        var helper = owner.Helpers.LastOrDefault(h => h.ActivityId == activity.Id);
        if (helper == null) return;
        Term.Line(Term.Paint(Term.Dim, "    ↳ helper · " + Term.Clip(helper.Headline, 60) + " · " + string.Join(", ", helper.Files) + " only · " + (helper.Model.Length > 0 ? helper.Model + " · " : "") + "fresh context " + ModelDeclaration.Tokens(helper.ContextTokens)));
        foreach (var step in helper.Activities)
        {
            var exit = LivePrinter.NonzeroExit(step);
            string mark = exit != null ? Term.Paint(Term.Yellow, "•") : step.State switch { "Completed" => Term.Paint(Term.Green, "✓"), "Failed" => Term.Paint(Term.Red, "✗"), "Denied" => Term.Paint(Term.Yellow, "⊘"), "Skipped" => Term.Paint(Term.Yellow, "↻"), _ => Term.Paint(Term.Dim, "·") };
            var changed = CodeScenes.PathOf(step) is { } path ? helper.Changed.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) : null;
            string counts = CodeScenes.KindOf(step.Tool) == CodeSceneKind.Edit && changed != null && step.State == "Completed" ? "  " + Term.Paint(Term.Green, "+" + changed.Added) + " " + Term.Paint(Term.Red, "−" + changed.Removed) : "";
            string note = exit is { } code ? Term.Paint(Term.Dim, "  Exit " + code) : step.State == "Denied" ? "  " + Term.Paint(Term.Yellow, Term.Clip(step.Result, 80)) : "";
            Term.Line($"      {mark} {Label(step)} {Term.Clip(Subject(step), Math.Max(10, Term.Width - 40))}{counts}{note}");
        }
        foreach (var caught in helper.Caught) Term.Line("      " + Term.Paint(Term.Accent, "Mason caught · " + CodeCaught.Label(caught.Kind)) + Term.Paint(Term.Dim, " · " + Term.Clip(caught.Detail, 70)));
        if (helper.Report is { } report)
        {
            foreach (var check in report.Checks) Term.Line("      " + (check.Passed ? Term.Paint(Term.Green, "✓ check ") : Term.Paint(Term.Red, "✗ check ")) + Term.Clip(check.What, 70));
            Term.Line(Term.Paint(Term.Dim, "    Report sent back to the main run: ") + Term.Clip(report.Summary.ReplaceLineEndings(" "), Math.Max(20, Term.Width - 40)) +
                Term.Paint(Term.Dim, report.Done ? "" : " · stopped: " + report.StoppedBecause));
        }
    }
}
