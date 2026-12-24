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
        if (mine == null) { Lines(tasks.IsSessionDeleted(id) ? CodeBackground.SessionDeleted : "Its session could not be read yet. /resume lists it once it can."); return false; }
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
                var status = tasks.Status(id);
                Term.Line(Term.Paint(Term.Yellow, "  Approval for " + spec.Name) + Term.Paint(Term.Dim, $"  ·  {CodeBackground.HowToAnswer(n, status)}  ·  /bg open {n} goes to it"));
                if (status.Decision is { } waiting) ShowRequest(waiting.Approval);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { }
        });
        try { backgroundWatcher.Poll(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Said on leaving: the programs the model started that go on running.</summary>
    void StillRunning()
    {
        try { foreach (var line in CodeBackground.StillRunning(new LocalTasks(host), projectScope.Root)) Term.Line("  " + Term.Clip(line, 110)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    async Task Background(string rest)
    {
        var tasks = new LocalTasks(host);
        var runs = CodeBackground.List(tasks, projectScope.Root);
        var terminals = CodeBackground.OpenTerminals(tasks, projectScope.Root);
        var command = BackgroundCommand.Read(rest, runs.Length + terminals.Length);
        if (command.Verb != "stop" && (command.Verb == "pick" ? command.Numbers[..1] : command.Numbers).FirstOrDefault(n => n > runs.Length) is > 0 and var terminal)
            throw new ArgumentException(terminal + " is an open terminal. /bg stop " + terminal + " stops it.");
        switch (command.Verb)
        {
            case "list": Lines(CodeBackground.ListText(tasks, projectScope.Root)); return;
            case "help": Lines(CodeBackground.Usage); return;
            case "allow" or "deny":
                foreach (var said in CodeBackground.Answer(tasks, runs, command.Numbers, command.Verb == "allow")) Lines(Term.Clip(said, 110));
                return;
            case "pick": Lines(Term.Clip(CodeBackground.Pick(tasks, runs, command.Numbers[0], command.Numbers[1]), 110)); return;
            case "open": await OpenBackground(tasks, runs[command.Numbers[0] - 1]); return;
            case "apply": await ApplyBackground(tasks, runs[command.Numbers[0] - 1]); return;
            case "stop":
                foreach (var id in command.Numbers.Select(n => n <= runs.Length ? runs[n - 1] : terminals[n - runs.Length - 1]))
                {
                    bool active = tasks.Status(id).Active; var name = CodeBackground.ListName(tasks.Spec(id));
                    tasks.Cancel(id);
                    Lines(active ? "Stop " + name + ": asked it to stop." : name + " is not running.");
                }
                return;
            case "discard":
                foreach (var n in command.Numbers) await DiscardBackground(tasks, runs[n - 1], n);
                return;
        }
        if (command.Doubtful)
        {
            Term.Write("  There is no /bg " + command.Request + ". Start it as a request?  y/n › ");
            if (Choose("yn\x1b", CancellationToken.None) != 'y') { Term.Line("no"); Term.Line(Term.Paint(Term.Dim, "  Nothing was started. /bg help lists the commands.")); return; }
            Term.Line("yes");
        }
        await StartBackground(tasks, command.Request, command.SameFolder);
    }

    /// <summary>/bg discard N: asks, then removes the run's worktree and branch.</summary>
    async Task DiscardBackground(LocalTasks tasks, Guid id, int number)
    {
        var spec = tasks.Spec(id);
        if (tasks.Status(id).Active) { Lines("Stop " + spec.Name + " first with /bg stop " + number + "."); return; }
        Term.Write("  " + (spec.Branch != null ? "Remove the worktree " + spec.Workspace + " and branch " + spec.Branch + "? Changes you did not apply are lost." : "Remove " + spec.Name + " from the list? Its edits stay in your project folder.") + "  y/n › ");
        if (Choose("yn\x1b", CancellationToken.None) != 'y') { Term.Line("kept"); return; }
        Term.Line("yes");
        await Busy("Discarding", async token => { await CodeBackground.Discard(tasks, id, token); return true; });
        Lines("Discarded " + spec.Name + ".");
    }

    /// <summary>The model in use, as a background run reaches it: the same server, kept alive while the run needs it.</summary>
    TaskModelOptions BackgroundModel()
    {
        string secret = InUse != null ? "" : Saved().FirstOrDefault(p => p.Id == profile!.Id)?.Secret ?? (key.Length > 0 ? Store.Protect(key) : "");
        return new(new(LocalAiClient.ValidateEndpoint(profile!.Endpoint).AbsoluteUri, profile.Model, secret, InUse?.Owner.Lifetime), CodeThinking.ForCode(session));
    }

    /// <summary>B1: /bg REQUEST. Works in its own worktree; a folder without Git asks once whether to initialise it.</summary>
    async Task StartBackground(LocalTasks tasks, string request, bool sameFolder = false)
    {
        if (request.Length is 0 or > 16000) throw new ArgumentException("Describe the request in 1–16,000 characters.");
        if (!Enter(host, projectScope.Root) || !await EnsureModel()) return;
        var models = BackgroundModel(); var main = models.Main;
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
            if (CodeBackground.State(status) == CodeBackground.NeedsOk && line != said)
            {
                int n = Array.IndexOf(CodeBackground.List(tasks, projectScope.Root), id) + 1;
                Term.Status(""); Term.Line("  " + Term.Paint(Term.Yellow, CodeBackground.NeedsOk) + Term.Paint(Term.Dim, "  ·  " + CodeBackground.HowToAnswer(n, status))); said = line;
                if (status.Decision is { } waiting) ShowRequest(waiting.Approval);
            }
            Term.Status($"  {"⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"[frame++ / 2 % 10]} {Term.Clip(line, Math.Max(20, Term.Width - 30))}  ·  Esc stops watching");
            if (EscapePressed()) { Term.Status(""); Term.Line(Term.Paint(Term.Dim, "  Still running in the background. /bg lists it.")); return; }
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
        var answer = AnswerLine() ?? "";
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
        Term.Line(Term.Paint(Term.Dim, "    ↳ helper · " + Term.Clip(helper.Headline, 60) + " · " + string.Join(", ", helper.Files) + " only · " + (helper.Model.Length > 0 ? helper.Model + " · " : "") + "fresh context " + ContextSizes.Label(helper.ContextTokens)));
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
