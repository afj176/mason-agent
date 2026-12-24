using System.Text.Json;
using Mason.Code;

/// <summary>Helpers (delegate_task) and background runs: file scope with the exact refusal, the report's shape, depth 1,
/// never more permission than the parent, caught entries and the "helper" record job; worktrees from a dirty checkout,
/// state changes with a fake notifier, apply and discard, schedules, GPU turns, and the CLI's /bg words.
/// Everything is written under the checks root; Git runs only in repositories made there.</summary>
internal static class AgentsChecks
{
    static CodeAction Call(string tool, object arguments, string message = "Working.") => new(message, tool, JsonSerializer.SerializeToElement(arguments));
    static CodeAction Finish(string text) => new(text, null, default);

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "agents");
        Directory.CreateDirectory(area);
        await Helpers(Path.Combine(area, "helpers"), check);
        await Background(Path.Combine(area, "background"), check);
        await GpuTurns(Path.Combine(area, "gpu"), check);
    }

    // ── H1 helpers ─────────────────────────────────────────────────────────────────────────────────────────────────
    static async Task Helpers(string area, Action<bool, string> check)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(area, "workspace")).FullName;
        File.WriteAllText(Path.Combine(workspace, "notes.md"), "Project notes\n");
        var tool = CodeSchema.NativeTools().EnumerateArray().Select(t => t.GetProperty("function")).Single(f => f.GetProperty("name").GetString() == "delegate_task");
        var parameters = tool.GetProperty("parameters");
        check(parameters.GetProperty("required").EnumerateArray().Select(r => r.GetString()).SequenceEqual(["task", "files"]) &&
              parameters.GetProperty("properties").GetProperty("files").GetProperty("maxItems").GetInt32() == 12 &&
              parameters.GetProperty("properties").GetProperty("task").GetProperty("maxLength").GetInt32() == 2000 &&
              parameters.GetProperty("properties").GetProperty("check").GetProperty("maxLength").GetInt32() == 500,
            "delegate_task takes task (≤2000), files (1–12) and an optional check (≤500)");
        check(CodeToolCatalog.Find("delegate_task")?.Group == "code", "delegate_task is in the code tool group");

        using var store = new CodeStore(Path.Combine(area, "profile"));
        var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
        var model = new ScriptedModel(
            Call("enable_tools", new { group = "code" }),
            Call("delegate_task", new { task = "Write a.txt with hello.\nDone means a.txt says hello.", files = new[] { "a.txt" }, check = "a.txt says hello" }),
            // the helper, with a fresh context
            Call("create_file", new { path = "b.txt", content = "outside\n" }),
            Call("create_file", new { path = "/workspace/a.txt", content = "hello\n" }),
            Call("delegate_task", new { task = "nested", files = new[] { "a.txt" } }),
            Finish("Wrote a.txt with hello."),
            // the main run again
            Finish("The helper wrote a.txt."));
        await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { }) { ModelName = "fake-coder" }.Run(session, "Use a helper to write a.txt.", default);
        var helper = session.Helpers.SingleOrDefault();
        var refused = helper?.Activities.FirstOrDefault(a => a.Tool == "write_file" && CodeScenes.PathOf(a) == "b.txt");
        check(helper != null && refused?.State == "Denied" && refused.Result == "Not written: this helper may only change a.txt." && !File.Exists(Path.Combine(workspace, "b.txt")),
            "a helper's write outside its files is refused with the exact words: " + refused?.Result);
        check(File.ReadAllText(Path.Combine(workspace, "a.txt")) == "hello\n", "a helper may write the files it was given");
        var nested = helper?.Activities.FirstOrDefault(a => a.Tool == "delegate_task");
        check(nested?.State == "Denied" && nested.Result == "Helpers cannot start helpers.", "helpers cannot start helpers (depth 1)");
        var call = session.Activities.Single(a => a.Tool == "delegate_task");
        using (var report = JsonDocument.Parse(call.Result))
        {
            var r = report.RootElement;
            var file = r.GetProperty("files_changed").EnumerateArray().Single();
            check(r.GetProperty("done").GetBoolean() && r.GetProperty("summary").GetString() == "Wrote a.txt with hello." &&
                  file.GetProperty("path").GetString() == "a.txt" && file.GetProperty("added").GetInt32() == 1 && file.GetProperty("removed").GetInt32() == 0 &&
                  r.GetProperty("checks").ValueKind == JsonValueKind.Array && r.GetProperty("caught").GetInt32() >= 1 && r.GetProperty("steps").GetInt32() == 4 &&
                  !r.TryGetProperty("stopped_because", out _),
                "the report is {done, summary, files_changed[{path,added,removed}], checks, caught, steps}: " + call.Result);
        }
        check(helper!.Model == "fake-coder" && helper.Permission == CodePermission.WorkspaceEdits && helper.Files.SequenceEqual(["a.txt"]) && helper.Task.StartsWith("Write a.txt"),
            "the helper uses the same model and the parent's permission");
        check(session.Caught.Any(c => c.Kind == CodeCaught.PathFix && c.ActivityId == call.Id && c.Detail.StartsWith("Helper: ")) && helper.Caught.Any(c => c.Kind == CodeCaught.PathFix),
            "what Mason caught in the helper is recorded in its card and in the run's ledger");
        check(session.Changes.Any(c => c.Path == "a.txt") && session.Turns.First(t => t.Role == "user").Edits.Any(e => e.Path == "a.txt"),
            "the helper's change is the run's change (diff and undo include it)");
        var run = ModelRecords.FromRun(session, 0);
        var record = new ModelRecord();
        ModelRecords.Apply(record, run);
        check(run.HelperRuns == 1 && run.HelperDone == 1 && record.Jobs.Helper is { Runs: 1, Done: 1 } && record.Tools.GetValueOrDefault("edit") is { Ok: >= 1 } &&
              ModelRecords.Serialize(new ModelRecordFile { Models = { ["fake"] = record } }).Contains("\"helper\": {"),
            "the model's record counts the helper under job \"helper\" and its edits in the model's tool families");
        check(CodeScenes.KindOf("delegate_task") == CodeSceneKind.Helper && CodeScenes.KindOf("delegate_readonly") == CodeSceneKind.Read,
            "a helper is its own moment; delegate_readonly shows as a Read scene");
        var reloaded = JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(Directory.GetFiles(store.Root, session.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single()))!;
        check(reloaded.Helpers.Single().Report?.Done == true && Directory.GetFiles(Path.Combine(store.Root, "code-sessions"), "*.json").Length == 1,
            "the helper is saved inside the parent session, never as a session of its own");

        // Approvals go through the parent's path; a review run's helper asks before each edit.
        var asked = new List<CodeApproval>();
        var review = store.New(workspace); review.Permission = CodePermission.ReviewEdits; review.Mode = "build";
        await new CodeEngine(store, new ScriptedModel(
            Call("enable_tools", new { group = "code" }),
            Call("delegate_task", new { task = "Write c.txt.", files = new[] { "c.txt" } }),
            Call("create_file", new { path = "c.txt", content = "c\n" }),
            Finish("Wrote c.txt."),
            Finish("Done.")), (request, _) => { asked.Add(request); return Task.FromResult(true); }, () => { }).Run(review, "Use a helper for c.txt.", default);
        check(asked.Any(a => a.Tool == "write_file" && a.Description.StartsWith("Helper · ")) && review.Helpers.Single().Permission == CodePermission.ReviewEdits,
            "a helper never has more permission than its parent: in Review its edits ask through the parent's approval path");

        // A read-only (Ask) run cannot start a helper at all.
        var ask = store.New(workspace); ask.Mode = "ask";
        await new CodeEngine(store, new ScriptedModel(Call("delegate_task", new { task = "Change a.txt.", files = new[] { "a.txt" } }), Finish("I can't change files here.")),
            (_, _) => Task.FromResult(true), () => { }).Run(ask, "Change a.txt.", default);
        check(ask.Activities.Single().State == "Denied" && ask.Helpers.Count == 0, "a run that cannot edit cannot start a helper");
        check(CodeHelpers.StoppedBecause(new CodeRunEnding(CodeRunEnding.StepLimit, 0), "Stopped") == "step limit" && CodeHelpers.StoppedBecause(new CodeRunEnding(CodeRunEnding.ModelLoop, 0), "Stopped") == "loop" &&
              new CodeHelperRun().StepLimit == null, "a helper that stops early says why (step limit, loop); it has no step limit unless the user set one (harness-like-codex-claude §1)");
    }

    // ── B background runs ──────────────────────────────────────────────────────────────────────────────────────────
    static async Task<string> Git(string folder, params string[] args) => await CodeOwnedHelper.Run(CodeCommand.ResolveExecutable("git", folder), args, "", folder, default);

    static async Task Background(string area, Action<bool, string> check)
    {
        var project = Directory.CreateDirectory(Path.Combine(area, "project")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(area, "home")).FullName;
        await Git(project, "init", "-b", "main");
        File.WriteAllText(Path.Combine(project, "app.txt"), "v1\n");
        await Git(project, "add", "--", "app.txt");
        await Git(project, "-c", "user.name=QA", "-c", "user.email=qa@localhost", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=NUL", "commit", "-m", "baseline");
        File.WriteAllText(Path.Combine(project, "app.txt"), "v2\n");            // uncommitted
        File.WriteAllText(Path.Combine(project, "notes.txt"), "untracked\n");   // untracked

        const string request = "Add a footer";
        var place = await CodeBackground.Prepare(project, home, request, sameFolder: false, default);
        check(place.InWorktree && place.Branch!.StartsWith("mason/add-a-footer-") && place.Workspace != new CodeWorkspace(project).Root &&
              File.ReadAllText(Path.Combine(place.Workspace, "app.txt")).Trim() == "v2" && File.ReadAllText(Path.Combine(place.Workspace, "notes.txt")).Trim() == "untracked",
            "a background run gets a worktree on mason/SLUG from the project as it is, uncommitted and untracked files included");
        // A project folder inside a larger checkout (a monorepo package, or this suite's own folder on GitHub's runner) is not
        // the root of a repository: it runs in place with the warning, instead of failing to make a worktree.
        var inner = Directory.CreateDirectory(Path.Combine(project, "packages", "site")).FullName;
        var nested = await CodeBackground.Prepare(inner, home, request, false, default);
        check(!nested.InWorktree && nested.Warning == CodeBackground.NoGitWarning, "a folder inside another repository runs in place with the warning");
        var plain = Directory.CreateDirectory(Path.Combine(area, "no-git")).FullName;
        var folder = await CodeBackground.Prepare(plain, home, request, false, default);
        check(folder.Workspace == new CodeWorkspace(plain).Root && folder.Warning == "No git repository: this run edits your project folder directly" && !folder.InWorktree,
            "a folder without Git runs in place, with the warning");
        CodeBackground.RememberRunsInFolder(home, plain);
        check(CodeBackground.RunsInFolder(home, plain) && !CodeBackground.RunsInFolder(home, project), "the answer for a folder without Git is asked once and remembered");

        var tasks = new LocalTasks(home);
        var id = tasks.Register(place.Workspace, request, "fake-coder", CodePermission.ReviewEdits, place);
        var spec = tasks.Spec(id);
        check(spec.Home == new CodeWorkspace(project).Root && spec.Name == "Background: Add a footer" && spec.Branch == place.Branch, "the run is titled \"Background: REQUEST\" and listed under its project");
        var notified = new List<(Guid, string)>();
        var watcher = new CodeBackground.Watcher(tasks, (run, kind) => notified.Add((run, kind)));
        watcher.Poll();
        var worker = new BackgroundWorker(tasks, id);
        using (var journal = new CodeStore(tasks.Journal(id), home))
        {
            var session = worker.Begin(journal, spec);
            var model = new ScriptedModel(Call("create_file", new { path = "footer.html", content = "<footer>Made here</footer>\n" }), Finish("Added the footer."));
            var running = worker.Run(journal, model, request, default, "fake-coder");
            var seen = new List<string>(); var decided = new HashSet<Guid>();
            for (int i = 0; i < 600 && tasks.Status(id).Active; i++)
            {
                var status = tasks.Status(id); var word = CodeBackground.State(status);
                if (seen.LastOrDefault() != word) seen.Add(word);
                watcher.Poll();
                if (word == CodeBackground.NeedsOk && status.Decision is { } pending && decided.Add(pending.Id))
                {
                    check(CodeBackground.Line(status).StartsWith("Needs your OK · ") && pending.Approval.Tool == "write_file", "Needs your OK says what the run wants to do");
                    tasks.Decide(id, pending.Id, true);
                }
                await Task.Delay(50);
            }
            await running;
            watcher.Poll();
            var final = tasks.Status(id);
            var phases = tasks.Tail(id).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString()).Where(t => t != "tool.result").ToArray();
            check(phases.SkipWhile(p => p != "Running").Take(3).SequenceEqual(["Running", "Waiting for approval", "Running"]) && CodeBackground.State(final) == CodeBackground.Done,
                "states go Running → Needs your OK → Running → Done: " + string.Join(", ", phases) + " / " + CodeBackground.Line(final));
            check(seen.Contains(CodeBackground.NeedsOk) && final.Files == 1 && CodeBackground.Line(final).StartsWith("Done · 1 file changed"), "the Done line counts the files: " + CodeBackground.Line(final));
            check(notified.Any(n => n == (id, CodeBackground.Watcher.NeedsOkKind)) && notified.Any(n => n == (id, CodeBackground.Watcher.DoneKind)) &&
                  CodeBackground.Watcher.Words(spec.Name, "done") == "Background: Add a footer is done" && CodeBackground.Watcher.Words(spec.Name, "needs") == "Background: Add a footer needs your OK",
                "the notifier is told when the run needs an OK and when it is done");
            check(File.Exists(Path.Combine(place.Workspace, "footer.html")) && !File.Exists(Path.Combine(project, "footer.html")), "the run's edits land only in its worktree");
            check(session.Title == "Background: Add a footer" && session.ListedUnder == spec.Home && session.BackgroundTask == id, "the worker's session is the background session");
        }

        // B3: the run joins the app's (or the CLI's) session list and can be opened there.
        using (var app = new CodeStore(Path.Combine(area, "app")))
        {
            var synced = CodeBackground.Sync(app, tasks);
            var mirrored = synced.SingleOrDefault();
            check(mirrored != null && mirrored.Title == "Background: Add a footer" && mirrored.BackgroundSettled && mirrored.Workspace == place.Workspace &&
                  app.ProjectForWorkspace(project) is { } owner && app.SessionsFor(owner.Id).Contains(mirrored) && mirrored.Activities.Any(a => a.Tool == "write_file"),
                "a background run is a session in the list, under its project, with its moments");
            check(CodeBackground.Sync(app, tasks).Count == 0, "a settled run is not copied again; from then on it is an ordinary session");
        }

        // Two terminals in the project: each has a copy of the run's session in its store.
        using (var one = CodeTerminalStores.Open(home, project)) using (var two = CodeTerminalStores.Open(home, project))
        {
            var listedUnder = new CodeWorkspace(project).Root; CodeBackground.Sync(one, tasks, project); var there = CodeBackground.Sync(two, tasks, project).Single();
            string[] Listed() => CodeTerminalStores.List(one, home, listedUnder, Guid.Empty, out _).Select(l => l.Row.Id + (l.Root == one.Root ? " here" : " there")).ToArray();
            check(Listed().SequenceEqual([there.Id + " here"]), "/resume lists a run once: " + string.Join(" ", Listed()));
            there.Turns.Add(new() { Text = "Go on" }); there.State = "Blocked"; there.Updated = DateTimeOffset.UtcNow; two.Save(there);
            check(Listed().SequenceEqual([there.Id + " there"]), "a run that went on in the other terminal is listed as it is there: " + string.Join(" ", Listed()));
            var mark = Path.Combine(home, "background-tasks", id.ToString("N"), "session-deleted"); two.Delete(there.Id); one.Delete(there.Id);
            check(File.Exists(mark) && Listed().Length == 0, "deleted, it is gone from the list"); File.Delete(mark);
        }

        // The CLI's /resume: only this project's runs join its store, and a finished one can be continued in its worktree.
        using (var cli = new CodeStore(Path.Combine(area, "cli"), home))
        {
            check(CodeBackground.Sync(cli, tasks, plain).Count == 0, "/resume in another project does not list this project's runs");
            var continued = CodeBackground.Sync(cli, tasks, project).SingleOrDefault();
            check(continued is { BackgroundSettled: true } && continued.Workspace == place.Workspace && CodeStore.Home(continued) == new CodeWorkspace(project).Root,
                "/resume lists a finished background run under its project, ready to continue in its worktree");
            var own = cli.New(project); own.Turns.Add(new() { Text = "Tidy the page" }); cli.Save(own);
            check(cli.Numbered(project, own.Id).Select(r => r.Id).ToHashSet().SetEquals([own.Id, continued!.Id]) && cli.Numbered(project, own.Id).Select(r => r.Updated).SequenceEqual(cli.Numbered(project, own.Id).Select(r => r.Updated).OrderDescending()) && cli.Numbered(plain, own.Id).Count == 0,
                "the numbers in /sessions count this project's background runs, newest first, and no other project's");
            check(cli.Delete(continued.Id) && CodeBackground.Sync(cli, tasks, project).Count == 0 && cli.Numbered(project, own.Id).Select(r => r.Id).SequenceEqual([own.Id]) && tasks.Everything().Contains(id),
                "a background session that is deleted stays deleted, and its run stays in /bg");
        }
        using (var later = new CodeStore(Path.Combine(area, "cli"), home))
        {
            check(CodeBackground.Sync(later, tasks, project).Count == 0 && later.Summaries.Count == 1, "also in the next mason");
        }
        check(new CodeTab { Kind = "run", Target = Guid.NewGuid().ToString(), DisplayTitle = "Background: Add a footer" }.Title == "Background: Add a footer" && new CodeTab { Kind = "tasks" }.Title == "Background",
            "a background run opens read-only in a tab named after it, beside a run in progress");

        // /bg in the CLI: the same list words, then the apply flow.
        var list = CodeBackground.ListText(tasks, project);
        check(list.Contains(" 1  Background: Add a footer") && list.Contains("Done · 1 file changed") && list.Contains("in worktree " + place.Branch) && list.Contains("/bg apply 1"),
            "/bg lists runs with numbers and the same state words: " + list);
        var files = await CodeBackground.Files(spec, CodeBackground.Journal(tasks, id), default);
        check(files.Length == 1 && files[0] is { Path: "footer.html", Added: 1, Removed: 0, Hunks: 1 }, "the Done card lists each file with +/− and its hunks");
        check(CodeBackground.Chosen("", files).Length == 0 && CodeBackground.Chosen("a", files).SequenceEqual(["footer.html"]) && CodeBackground.Chosen("1", files).SequenceEqual(["footer.html"]) && CodeBackground.Chosen("2", files).Length == 0,
            "/bg apply takes all, chosen numbers, or nothing");
        var applied = await CodeBackground.Apply(spec, CodeBackground.Chosen("all", files), default);
        check(applied.SequenceEqual(["Applied footer.html"]) && File.ReadAllText(Path.Combine(project, "footer.html")).Contains("Made here") && File.ReadAllText(Path.Combine(project, "app.txt")) == "v2\n",
            "applying copies the chosen files back and leaves the project's own changes alone");
        check(CodeBackground.DoneLine(spec, tasks.Status(id)).StartsWith("In worktree " + place.Branch + " · Mason caught "), "the Done card says where it worked and what Mason caught");
        // The run's turns left undo snapshots for the worktree and for nothing else; the project's own are made here.
        CodeSnapshots.Capture(home, project);
        bool snapshotted = Directory.Exists(CodeSnapshots.Folder(home, place.Workspace));
        await CodeBackground.Discard(tasks, id, default);
        var branches = await Git(project, "branch", "--list", place.Branch!);
        check(!Directory.Exists(place.Workspace) && branches.Length == 0 && !tasks.Everything().Contains(id), "discard removes the worktree and the branch, and the run leaves the list");
        check(snapshotted && !Directory.Exists(CodeSnapshots.Folder(home, place.Workspace)) && Directory.Exists(CodeSnapshots.Folder(home, project)),
            "discard removes the undo snapshots of the worktree it removed, and no other project's");

        // B6: a due schedule starts a background run through the same path (its own worktree, the schedule's permission).
        var scheduleHome = Directory.CreateDirectory(Path.Combine(area, "schedule-home")).FullName;
        var schedule = new CodeSchedule(Guid.NewGuid(), "nightly", project, "Nightly tidy", Guid.NewGuid(), true, ScheduleCadence.Daily, new TimeOnly(2, 0));
        var program = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        CodeSchedules.Start(scheduleHome, schedule, program, _ => new TaskModelConnection("http://127.0.0.1:1/", "fake-coder", "", null));
        var started = new LocalTasks(scheduleHome).Everything().Select(new LocalTasks(scheduleHome).Spec).SingleOrDefault();
        check(started is { Schedule: "nightly", Permission: CodePermission.Auto } && started.Branch?.StartsWith("mason/nightly-tidy-") == true && started.Home == new CodeWorkspace(project).Root && Directory.Exists(started.Workspace),
            "a due schedule starts a background run in its own worktree with the schedule's permission");

        // B7 words: a run waiting for its turn on the GPU, or for a model that is not free.
        check(CodeBackground.State(new LocalTaskStatus("Running", "", 0, 0, GpuWait: true)) == "Waiting for the GPU" &&
              CodeBackground.Line(new LocalTaskStatus("Running", "", 0, 0, WaitingFor: "qwen3-coder")) == "Waiting for qwen3-coder to be free" &&
              CodeBackground.Line(new LocalTaskStatus("Running", "", 0, 0, Step: 4, Caught: 1)) == "Running · step 4 · Mason caught 1" &&
              CodeBackground.State(new LocalTaskStatus("Stopped", "", 0, 0, Ending: CodeRunEnding.StepLimit)) == "Stopped" && CodeBackground.State(new LocalTaskStatus("Failed", "", 0, 0, Ending: CodeRunEnding.Failed)) == "Failed",
            "the state words are Running, Waiting for the GPU, Needs your OK, Done, Stopped and Failed");
    }

    // ── B7 GPU turns ───────────────────────────────────────────────────────────────────────────────────────────────
    static async Task GpuTurns(string area, Action<bool, string> check)
    {
        var profile = Directory.CreateDirectory(area).FullName;
        var spans = new List<(string Who, DateTime Start, DateTime End)>();
        async Task Request(string who, bool background, int ms, Action<bool>? waiting = null)
        {
            using (await CodeGpuTurns.Take(profile, background, waiting, default))
            {
                var start = DateTime.UtcNow; await Task.Delay(ms); lock (spans) spans.Add((who, start, DateTime.UtcNow));
            }
        }
        await Task.WhenAll(Request("one", true, 150), Request("two", true, 150), Request("three", true, 150));
        var ordered = spans.OrderBy(s => s.Start).ToArray();
        check(ordered.Length == 3 && ordered.Zip(ordered.Skip(1)).All(p => p.First.End <= p.Second.Start), "two background runs take turns on the GPU: one model request at a time");

        spans.Clear();
        bool told = false;
        var holder = Request("holder", true, 300);
        await Task.Delay(60);
        var foreground = Request("foreground", false, 50);
        await Task.Delay(60);
        var later = Request("background", true, 50, waiting => { if (waiting) told = true; });
        await Task.WhenAll(holder, foreground, later);
        var order = spans.OrderBy(s => s.Start).Select(s => s.Who).ToArray();
        check(order.SequenceEqual(["holder", "foreground", "background"]) && told, "a queued foreground request goes before a waiting background one, which shows Waiting for the GPU: " + string.Join(", ", order));
    }
}
