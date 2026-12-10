using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>The engine side of the model-abilities build: path aliases (A3), head-and-tail command output (A4), messages that
/// say what to do next (A5), single-escaped tool receipts (A1), nested AGENTS.md only (A6), check_page (A2), the visual
/// judgement (A8), the "Mason caught" ledger (C1) and the assists switch (C3).</summary>
static class EngineBuildChecks
{
    static CodeAction Tool(string name, object arguments) => new("Fixture action.", name, JsonSerializer.SerializeToElement(arguments));
    static CodeAction Done(string message = "Finished.") => new(message, null, default);
    static string Hash(string path) => CodeProtocol.Hash(File.ReadAllBytes(path));

    sealed class Steps(Func<IReadOnlyList<CodeMessage>, CodeAction>[] steps, Func<string, string[], List<AcceptanceCheck>>? plan = null) : ICodeModel, ICodeAcceptancePlanner
    {
        public int Calls { get; private set; }
        public Task<List<AcceptanceCheck>> PlanAcceptance(string request, string[] units, CodeFiles files, CancellationToken ct) => Task.FromResult(plan?.Invoke(request, units) ?? []);
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation) => Task.FromResult(steps[Calls++](messages));
    }

    sealed class Judge(Func<IReadOnlyList<CodeMessage>, CodeAction>[] steps, Func<string, string[], List<AcceptanceCheck>> plan, string? name, params CodeVisualVerdict[] verdicts)
        : ICodeModel, ICodeAcceptancePlanner, ICodeVisualJudge
    {
        int call, look;
        public List<string[]> Asked { get; } = [];
        public Task<List<AcceptanceCheck>> PlanAcceptance(string request, string[] units, CodeFiles files, CancellationToken ct) => Task.FromResult(plan(request, units));
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation) => Task.FromResult(steps[call++](messages));
        public Task<string?> VisualJudge(CancellationToken ct) => Task.FromResult(name);
        public Task<CodeVisualVerdict> JudgePage(string request, IReadOnlyList<string> unverified, DesktopFrame frame, CancellationToken ct)
        {
            if (frame.Width != 1280 || frame.Image.Length == 0) throw new InvalidDataException("Expected a 1280 px picture.");
            Asked.Add(unverified.ToArray());
            return Task.FromResult(verdicts[look++]);
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, $"engine-build-{Guid.NewGuid():N}");
        var project = Directory.CreateDirectory(Path.Combine(area, "shop")).FullName;
        using var store = new CodeStore(Path.Combine(area, "state"));
        var scope = new CodeWorkspace(project);

        // ── A3 path aliases ──────────────────────────────────────────────────────────────────────────
        var rootSlash = scope.Root.Replace('\\', '/');
        check(scope.Alias("/") == "." && scope.Alias("/workspace") == "." && scope.Alias("/workspace/") == "." && scope.Alias("/workspace/src/app.js") == "src/app.js" &&
              scope.Alias(scope.Root) == "." && scope.Alias(scope.Root + "\\src\\app.js") == "src/app.js" && scope.Alias(rootSlash + "/index.html") == "index.html",
            "/, /workspace, /workspace/REST, the absolute root and ROOT/REST are read as workspace-relative paths");
        check(scope.Alias("./") == null && scope.Alias("src/app.js") == null && scope.Alias("/etc/passwd") == null && scope.Alias(scope.Root + "-other/x") == null,
            "relative paths and other absolute paths are not aliased");
        check(scope.Resolve("/workspace/index.html") == Path.Combine(scope.Root, "index.html") && scope.Resolve(scope.Root) == scope.Root, "an aliased path resolves inside the workspace");
        bool rejected = false; try { scope.Resolve("C:\\Windows\\win.ini"); } catch (UnauthorizedAccessException) { rejected = true; }
        bool rejectedUnix = false; try { scope.Resolve("/etc/passwd"); } catch (UnauthorizedAccessException) { rejectedUnix = true; }
        check(rejected && rejectedUnix, "nothing else absolute is accepted");
        var nested = scope.Create("assets/css/site.css", "body{}");
        check(nested.Path == "assets/css/site.css" && File.Exists(Path.Combine(project, "assets", "css", "site.css")), "create_file creates missing parent folders inside the workspace");
        bool excluded = false; try { scope.Create(".git/x/y.js", "1"); } catch (UnauthorizedAccessException) { excluded = true; }
        check(excluded && !Directory.Exists(Path.Combine(project, ".git", "x")), "creating parents still refuses Git's internals");

        // ── A4 head and tail ─────────────────────────────────────────────────────────────────────────
        var big = new StringBuilder();
        for (int i = 1; i <= 4000; i++) big.Append("line ").Append(i).Append(" of the long output\n");
        var bytes = Encoding.UTF8.GetBytes(big.ToString());
        var (clipped, cut) = await CodeCommand.ReadHeadAndTail(new MemoryStream(bytes), default);
        long omitted = bytes.Length - 2 * CodeCommand.OutputEnd;
        check(cut && clipped.StartsWith("line 1 of the long output\n", StringComparison.Ordinal) && clipped.TrimEnd().EndsWith("line 4000 of the long output", StringComparison.Ordinal) &&
              clipped.Contains($"\n[… {(omitted + 512) / 1024} KiB omitted …]\n", StringComparison.Ordinal),
            "long command output keeps the first and last 32 KiB with the omitted size between");
        var (whole, notCut) = await CodeCommand.ReadHeadAndTail(new MemoryStream(Encoding.UTF8.GetBytes("ok\n")), default);
        check(whole == "ok\n" && !notCut, "short command output is returned whole");

        // ── A5 messages ──────────────────────────────────────────────────────────────────────────────
        File.WriteAllText(Path.Combine(project, "app.js"), "let a = 1;\nlet a2 = 1;\nlet b = 2;\n");
        var app = scope.Read("app.js");
        string Error(Action act) { try { act(); return ""; } catch (Exception e) { return e.Message; } }
        check(Error(() => scope.Edit("app.js", app.Sha256, "let c = 3;", "x", (_, _) => { })).StartsWith("old_text was not found in app.js", StringComparison.Ordinal),
            "a snippet that is not in the file says it was not found");
        check(Error(() => scope.Edit("app.js", app.Sha256, " = 1;", "x", (_, _) => { })).StartsWith("old_text matches 2 places in app.js", StringComparison.Ordinal),
            "a snippet found several times says how many places it matches");
        check(Error(() => scope.Edit("app.js", app.Sha256, "1\tlet a = 1;\n2\tlet a2 = 1;", "x", (_, _) => { })).Contains("old_text starts with line numbers from read_file; copy the text without them", StringComparison.Ordinal) &&
              Error(() => scope.Edit("app.js", app.Sha256, "3: let b = 2;", "x", (_, _) => { })).Contains("starts with line numbers", StringComparison.Ordinal),
            "a snippet copied with line-number prefixes says to copy the text without them");
        check(Error(() => scope.Edit("app.js", new string('0', 64), "let b", "let c", (_, _) => { })).Contains("current sha256 is " + app.Sha256, StringComparison.Ordinal),
            "a stale hash message includes the file's current sha256");
        File.WriteAllBytes(Path.Combine(project, "huge.txt"), Encoding.UTF8.GetBytes(new string('a', CodeWorkspace.FileLimit + 10)));
        check(Error(() => scope.Read("huge.txt")).Contains("read_file offset=1 limit=200", StringComparison.Ordinal) && !Error(() => scope.Read("huge.txt")).Contains("editor", StringComparison.Ordinal),
            "a file too large to read whole points at read_file offset and limit");
        File.Delete(Path.Combine(project, "huge.txt"));
        var receiptPlan = new CodeAcceptancePlan
        {
            Results = [
                new(new(1, "Heading", "browser_heading", "index.html", "", "Shop"), true, "index.html · Edge"),
                new(new(2, "Add button", "browser_click", "index.html", "Add", "Added"), false, "index.html · never displayed 'Added'"),
                new(new(3, "Feels friendly", "unverified", "", "", "A measurable acceptance criterion is needed."), false, "A measurable acceptance criterion is needed.")]
        };
        var receiptLines = CodeAcceptance.Receipt(receiptPlan).Split('\n');
        check(receiptLines[0].StartsWith("PASS · Heading", StringComparison.Ordinal) &&
              receiptLines[1] == "FAIL · Add button [browser_click] · expected: clicking 'Add' shows 'Added' · observed: index.html · never displayed 'Added'" &&
              receiptLines[2].StartsWith("UNVERIFIED · Feels friendly", StringComparison.Ordinal),
            "the acceptance receipt says PASS or FAIL with expected and observed, and UNVERIFIED only for checks that could not run");
        var flow = new AcceptanceResult(new(4, "Discount", "browser_flow", "index.html", "s1", "All scenario assertions pass"), false,
            "index.html · All scenario assertions pass · Step 2 after fill #qty 3, money #total: expected '27.00', observed '$30.00' (1 visible).");
        check(CodeAcceptance.ReceiptLine(flow) == "FAIL · Discount [browser_flow] · expected: every step of the scenario passes · observed: index.html · Step 2 after fill #qty 3, money #total: expected '27.00', observed '$30.00' (1 visible).",
            "a failed check's observed part does not repeat what was expected");

        // ── A1, A6, C1: one scripted run that trips most of the ledger ───────────────────────────────
        File.WriteAllText(Path.Combine(project, "AGENTS.md"), "Root rule.");
        Directory.CreateDirectory(Path.Combine(project, "notes"));
        File.WriteAllText(Path.Combine(project, "notes", "AGENTS.md"), "Notes rule.");
        const string noteText = "line one <b>\"x\"</b>\nline two";
        File.WriteAllText(Path.Combine(project, "notes", "n.txt"), noteText);
        var session = store.New(project);
        session.Mode = "build"; session.Permission = CodePermission.WorkspaceEdits;
        const string escaped = "<!doctype html>\\n<html>\\n<body>\\n  <h1>Hi</h1>\\n</body>\\n</html>";
        var run = new Steps([
            _ => throw new CodeResponseException("Invalid action JSON: unexpected end.", "{\"version\":1"),
            _ => Tool("create_file", new { path = "/workspace/deep/er/a.txt", content = "made" }),
            _ => Tool("edit_file", new { path = "deep/er/a.txt", expected_sha256 = new string('0', 64), old_text = "made", new_text = "remade" }),
            _ => Tool("create_file", new { path = "page.html", content = escaped }),
            _ => new CodeAction("Fixture action.", "read_file", JsonSerializer.SerializeToElement(new { path = "notes/n.txt" })) { RecoveredToolCall = true },
            _ => Tool("read_file", new { path = "C:\\Windows\\win.ini" }),
            _ => Tool("list_files", new { path = ".", limit = 50 }),
            _ => Tool("list_files", new { path = ".", limit = 50 }),
            _ => Tool("list_files", new { path = ".", limit = 50 }),
        ]);
        await new CodeEngine(store, run, (_, _) => Task.FromResult(true), () => { }).Run(session, "Make the notes.", default);
        var kinds = CodeCaught.LatestRequest(session).Select(c => c.Kind).ToHashSet();
        check(File.ReadAllText(Path.Combine(project, "deep", "er", "a.txt")) == "made", "create_file through /workspace/... creates the file and its parent folders");
        // agent-loop.md §1: an answer without a change is no longer an early finish, so EarlyFinish is never recorded.
        foreach (var kind in new[] { CodeCaught.Format, CodeCaught.PathFix, CodeCaught.StaleEdit, CodeCaught.EscapedWrite, CodeCaught.RecoveredCall, CodeCaught.Loop })
            check(kinds.Contains(kind), "the ledger records " + kind + " (" + CodeCaught.Label(kind) + ")");
        check(session.Caught.Where(c => c.Kind != CodeCaught.Format && c.Kind != CodeCaught.EarlyFinish).All(c => c.ActivityId is Guid id && session.Activities.Any(a => a.Id == id)) &&
              session.Caught.All(c => c.Detail.Length is > 0 and <= 300),
            "ledger entries point at their activity and carry a short detail");
        check(session.Caught.Count(c => c.Kind == CodeCaught.PathFix && c.Detail.Contains("/workspace/deep/er/a.txt")) == 1 &&
              session.Caught.Any(c => c.Kind == CodeCaught.PathFix && c.Detail.StartsWith("Rejected", StringComparison.Ordinal)),
            "a corrected path and a rejected path are both recorded as path");
        check(session.State == "Stopped" && session.Ending?.Code == CodeRunEnding.ModelLoop, "the loop still stops the run");
        var readReceipt = session.Messages.First(m => m.Role == "user" && m.Content.StartsWith("{\"tool_result\":\"read_file\"", StringComparison.Ordinal) && m.Content.Contains("line one"));
        using (var envelope = JsonDocument.Parse(readReceipt.Content))
        {
            var result = envelope.RootElement.GetProperty("result");
            check(result.ValueKind == JsonValueKind.String && result.GetString()!.StartsWith("1\t" + noteText.Replace("\n", "\n2\t"), StringComparison.Ordinal),
                "a read_file receipt carries the exact text as numbered lines");
            check(readReceipt.Content.Contains("<b>\\\"x\\\"</b>\\n2\\tline two", StringComparison.Ordinal) && !readReceipt.Content.Contains("\\u003C", StringComparison.Ordinal) && !readReceipt.Content.Contains("\\\\n", StringComparison.Ordinal),
                "file text in a receipt is escaped once, with < and line breaks as the model would write them");
            var instructions = result.GetString()!;
            check(instructions.Contains("Notes rule.") && !instructions.Contains("Root rule."), "read_file attaches nested AGENTS.md only; the root one is already in the system prompt");
        }
        check(session.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("<!doctype html>\\\\n<html>", StringComparison.Ordinal)),
            "the model's own earlier actions are stored with relaxed escaping");
        var loopWarning = session.Messages.Last(m => m.Role == "user" && m.Content.Contains("\"state\":\"Completed\"") && m.Content.StartsWith("{\"tool_result\":\"list_files\"", StringComparison.Ordinal));
        using (var warned = JsonDocument.Parse(loopWarning.Content))
            check(warned.RootElement.GetProperty("result").ValueKind == JsonValueKind.Object && warned.RootElement.GetProperty("mason_note").GetString()!.Contains("will not run this exact call a third time"),
                "a loop warning travels beside the result, which stays a JSON object");
        var saved = Directory.GetFiles(store.Root, session.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single();
        var reloaded = JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(saved))!;
        check(reloaded.Caught.Count == session.Caught.Count && reloaded.Turns.Last(t => t.Role == "user").FirstCaught == session.Turns.Last(t => t.Role == "user").FirstCaught,
            "the ledger and each request's start in it survive a reload");
        var legacy = JsonSerializer.Deserialize<CodeSession>("{\"Workspace\":\"x\"}")!;
        check(legacy.Caught.Count == 0 && CodeCaught.LatestRequest(legacy).Count == 0, "a session saved before the ledger loads with an empty one");
        check(CodeCaught.Kinds.Length == 13 && CodeCaught.Kinds.All(k => CodeCaught.Label(k) != k.Replace('_', ' ')) &&
              CodeCaught.Label("format") == "Fixed a malformed reply" && CodeCaught.Label("loop") == "Stopped a loop" && CodeCaught.Label("visual_no") == "Visual check said no" &&
              CodeCaught.Label("regression") == "Blocked a change that broke a check" && CodeCaught.Label("compaction") == "Compacted the context",
            "every ledger kind has its user label");

        // A failed check handed back, then repaired.
        var handed = store.New(project); handed.Mode = "build"; handed.Permission = CodePermission.WorkspaceEdits;
        await new CodeEngine(store, new Steps([
            _ => Tool("create_file", new { path = "status.md", content = "draft" }),
            _ => Done(),
            _ => Tool("replace_file", new { path = "status.md", expected_sha256 = Hash(Path.Combine(project, "status.md")), content = "ready" }),
            _ => Done()], (_, _) => [new(1, "Status says ready", "document_text", "status.md", "", "ready")]),
            (_, _) => Task.FromResult(true), () => { }).Run(handed, "Write status.md saying ready. Check it yourself.", default);
        check(handed.State == "Completed" && CodeCaught.LatestRequest(handed).Count(c => c.Kind == CodeCaught.CheckFailed) == 1, "the ledger records check_failed when a failed check is handed back");

        // A JavaScript error found when the edited page loads, sent back for repair.
        var scripted = store.New(Directory.CreateDirectory(Path.Combine(area, "bug")).FullName); scripted.Mode = "build"; scripted.Permission = CodePermission.Auto;
        await new CodeEngine(store, new Steps([
            _ => Tool("create_file", new { path = "index.html", content = "<!doctype html><h1>Bug Shop</h1><script>\nbroken();\n</script>" }),
            _ => Tool("replace_file", new { path = "index.html", expected_sha256 = Hash(Path.Combine(scripted.Workspace, "index.html")), content = "<!doctype html><h1>Bug Shop</h1>" }),
            _ => Done(), _ => Done(), _ => Done()]),
            (_, _) => Task.FromResult(true), () => { }).Run(scripted, "In index.html show a heading named \"Bug Shop\". It feels calm.", default);
        // agent-loop.md §9: writing an HTML file does not start a browser check by itself.
        check(!scripted.Activities.Any(a => a.Tool == "browser_load") && !CodeCaught.LatestRequest(scripted).Any(c => c.Kind == CodeCaught.ScriptError) && scripted.State == "Completed",
            "writing a page starts no automatic browser check: " + scripted.State + " · " + scripted.Detail);

        // ── A4 through the engine: clipped output is not a failure ───────────────────────────────────
        var commands = store.New(project);
        commands.Mode = "build"; commands.Permission = CodePermission.WorkspaceEdits;
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        await new CodeEngine(store, new Steps([
            _ => Tool("run_command", new { executable = cmd, arguments = new[] { "/d", "/c", "for /L %i in (1,1,4000) do @echo line %i of the long output" }, directory = "." }),
            _ => Done()]), (_, _) => Task.FromResult(true), () => { }).Run(commands, "Print the long output.", default);
        var printed = commands.Activities.Single(a => a.Tool == "run_command");
        using (var output = JsonDocument.Parse(printed.Result))
            check(printed.State == "Completed" && output.RootElement.GetProperty("Truncated").GetBoolean() && output.RootElement.GetProperty("ExitCode").GetInt32() == 0 &&
                  output.RootElement.GetProperty("Output").GetString()!.Contains("KiB omitted …]") && output.RootElement.GetProperty("Output").GetString()!.Contains("line 4000 of the long output"),
                "a command with clipped output that exits 0 is a completed command, and its last lines are kept");

        // ── A2 check_page ────────────────────────────────────────────────────────────────────────────
        var steps = CodePageCheck.ParseSteps("[{\"action\":\"click\",\"text\":\"Add\"},{\"action\":\"expect_text\",\"text\":\"Added\"},{\"action\":\"expect_heading\",\"text\":\"Shop\"}]");
        check(steps.Length == 3 && CodePageCheck.ParseSteps("[]").Length == 0 && Error(() => CodePageCheck.ParseSteps("{\"action\":\"click\"}")).StartsWith("steps_json must be a JSON array", StringComparison.Ordinal) &&
              Error(() => CodePageCheck.ParseSteps("[{\"action\":\"hover\"}]")).Contains("Unknown check_page action"),
            "check_page reads steps_json and refuses anything that is not a list of known steps");
        File.WriteAllText(Path.Combine(project, "index.html"), "<!doctype html><title>Shop</title><h1>Shop</h1><button id=\"add\">Add</button><p id=\"out\"></p><script>document.getElementById('add').onclick=()=>{document.getElementById('out').textContent='Added';};</script>");
        var good = await CodePageCheck.Run(scope, "index.html", steps, default);
        var goodReport = CodePageCheck.Report(good, "index.html");
        check(good.Passed && goodReport.StartsWith("PASSED: index.html  ·  title: Shop\n1. click: ok\n2. expect_text: ok\n3. expect_heading: ok\n", StringComparison.Ordinal) &&
              goodReport.Contains("Controls (selector | kind | label):\n  #add | button | Add") && goodReport.Contains("What the page shows:\nShop"),
            "check_page carries out the steps in Edge and lists the controls and visible text");
        File.WriteAllText(Path.Combine(project, "broken.html"), "<!doctype html><h1>Broken</h1><canvas id=\"c\" width=\"40\" height=\"40\"></canvas><script>\nconst ctx=document.getElementById('c').getContext('2d');ctx.fillStyle='#f00';ctx.fillRect(0,0,20,40);ctx.fillStyle='#00f';ctx.fillRect(20,0,20,40);\nmissingFunction();\n</script>");
        var broken = await CodePageCheck.Run(scope, "broken.html", CodePageCheck.ParseSteps("[{\"action\":\"expect_text\",\"text\":\"Nowhere\"}]"), default);
        var brokenReport = CodePageCheck.Report(broken, "broken.html");
        check(!broken.Passed && brokenReport.StartsWith("FAILED: broken.html", StringComparison.Ordinal) && brokenReport.Contains("1. expect_text: FAILED (the page does not show it)") &&
              brokenReport.Contains("Script errors:\n  JavaScript error at broken.html:3:") && brokenReport.Contains("Canvas: canvas #c draws"),
            "check_page reports failed steps, script errors with path:line:col and a canvas sample");
        var asking = store.New(project); asking.Mode = "ask";
        check(CodeSchema.Available(asking).Contains("check_page") && CodeToolCatalog.Find("check_page") is { Group: "browser" } && CodeScenes.KindOf("check_page") == CodeSceneKind.Page && CodeScenes.KindOf("visual_check") == CodeSceneKind.Page,
            "check_page is offered in every mode, is in the catalogue and is a Page moment");
        await new CodeEngine(store, new Steps([_ => Tool("check_page", new { path = "index.html", steps_json = "[]" }), _ => Done("Looked.")]), (approval, _) => Task.FromResult(false), () => { }).Run(asking, "Check the page.", default);
        check(asking.Activities.Single(a => a.Tool == "check_page").State == "Denied", "outside Auto check_page asks first, and a declined check does not run");

        // ── A8 visual judgement ──────────────────────────────────────────────────────────────────────
        static List<AcceptanceCheck> Plan(string request, string[] units) =>
            units.Select((u, i) => new AcceptanceCheck(i + 1, u, "unverified", "", "", "Needs someone to look at it.")).Where(c => c.Feature.Contains("dark", StringComparison.OrdinalIgnoreCase)).ToList();
        var lightPage = "<!doctype html><html><body style=\"background:#fff\"><h1>Moon Shop</h1></body></html>";
        var darkPage = "<!doctype html><html><body style=\"background:#111;color:#eee\"><h1>Moon Shop</h1></body></html>";
        var visualProject = Directory.CreateDirectory(Path.Combine(area, "moon")).FullName;
        var looked = store.New(visualProject); looked.Mode = "build"; looked.Permission = CodePermission.Auto;
        var judge = new Judge([
            _ => Tool("create_file", new { path = "index.html", content = lightPage }),
            _ => Done(),
            _ => Tool("replace_file", new { path = "index.html", expected_sha256 = Hash(Path.Combine(visualProject, "index.html")), content = darkPage }),
            _ => Done()], Plan, "test-eyes",
            new CodeVisualVerdict("no", "The page is light, not dark.", "A dark background."), new CodeVisualVerdict("yes", "Dark background with the heading.", ""));
        await new CodeEngine(store, judge, (_, _) => Task.FromResult(true), () => { }).Run(looked, "In index.html show a heading named \"Moon Shop\". The page uses a dark theme. Check it yourself.", default);
        var looks = looked.Activities.Where(a => a.Tool == CodeVisualCheck.Tool).ToArray();
        check(judge.Asked.Count == 2 && judge.Asked[0].SequenceEqual(["The page uses a dark theme"]), "the judge is asked with the requirements still unverified");
        check(looks.Length == 2 && looks[0].State == "Failed" && looks[1].State == "Completed" &&
              looks.All(a => CodeScenes.Argument(a, "screenshot") is { } shot && File.Exists(shot) && shot.EndsWith(".jpg", StringComparison.Ordinal)),
            "each verdict is a visual_check activity with its screenshot");
        check(looked.Caught.Count(c => c.Kind == CodeCaught.VisualNo) == 1 && looked.Messages.Any(m => m.Content.Contains("A model that looked at the page says it does not match yet: The page is light, not dark. Missing: A dark background.")),
            "a no goes back to the coding model with the reason and what is missing");
        var finalPlan = looked.Turns.Last(t => t.Acceptance != null).Acceptance!;
        check(looked.State == "Completed" && finalPlan.Results.Single(r => r.Check.Kind == "unverified").Passed &&
              CodeAcceptance.Receipt(finalPlan).Contains("checked by looking · test-eyes looked at the page"),
            "a yes counts the unverified visual requirement as checked by looking");

        var blind = store.New(Directory.CreateDirectory(Path.Combine(area, "blind")).FullName); blind.Mode = "build"; blind.Permission = CodePermission.Auto;
        await new CodeEngine(store, new Judge([_ => Tool("create_file", new { path = "index.html", content = darkPage }), _ => Done()], Plan, null),
            (_, _) => Task.FromResult(true), () => { }).Run(blind, "In index.html show a heading named \"Moon Shop\". The page uses a dark theme. Check it yourself.", default);
        check(blind.Activities.Single(a => a.Tool == CodeVisualCheck.Tool).Result == "No model that reads images is set, so the page was not looked at." && blind.State == "Completed" &&
              blind.Turns.Last(t => t.Acceptance != null).Acceptance!.Results.Any(r => r.Check.Kind == "unverified" && !r.Passed),
            "with no model that reads images the page is not looked at, it says so, and the requirement stays for you to try");

        // ── C3 assists off ───────────────────────────────────────────────────────────────────────────
        var bare = store.New(project); bare.Mode = "build"; bare.Permission = CodePermission.WorkspaceEdits;
        await new CodeEngine(store, new Steps([_ => Done("Nothing to do.")]), (_, _) => Task.FromResult(true), () => { }) { Assists = false }.Run(bare, "Make the notes.", default);
        check(!bare.Activities.Any(a => a.Tool == "completion_check") && CodeCaught.LatestRequest(bare).Count == 0 && bare.State != "Running",
            "with assists off an early finish is not rejected and nothing is caught");
        var bareFormat = store.New(project); bareFormat.Mode = "build"; bareFormat.Permission = CodePermission.WorkspaceEdits;
        await new CodeEngine(store, new Steps([_ => throw new CodeResponseException("Invalid action JSON.", "{")]), (_, _) => Task.FromResult(true), () => { }) { Assists = false }.Run(bareFormat, "Make the notes.", default);
        check(bareFormat.State == "Failed" && bareFormat.Activities.Count(a => a.Tool == "model_response") == 1 && !bareFormat.Messages.Any(m => m.Content.StartsWith(CodeProtocol.ResponseRepairPrefix, StringComparison.Ordinal)),
            "with assists off a malformed reply is not repaired");
        check(ModelBenchmarkModes("both").SequenceEqual([true, false]) && ModelBenchmarkModes(null).SequenceEqual([true]) && ModelBenchmarkModes("off").SequenceEqual([false]),
            "the benchmark measures with assists, without, or both");
    }

    static bool[] ModelBenchmarkModes(string? setting) => ModelBenchmark.AssistModes(setting);
}
