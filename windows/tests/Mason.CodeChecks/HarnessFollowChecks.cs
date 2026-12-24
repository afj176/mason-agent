using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>harness-speed, the app and CLI side: questions with choices, Continue, the step limit setting, the
/// session index at startup (and its fallback), the long-lived language helper and checks that run beside the model.</summary>
static class HarnessFollowChecks
{
    static CodeAction Tool(string name, object args, string message = "") => new(message, name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step > 40) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "harness-follow"); Directory.CreateDirectory(root);
        await Review(Path.Combine(root, "review"), check);

        // A question with choices: the surfaces set Chosen and answer true for any choice but the last.
        string[] three = ["Use the cache", "Download again", "Keep it as it is"], two_ = ["Try again", "Keep it as it is"];
        var network = new CodeApproval("question", "Which copy?", "restore found an older copy") { Title = "Which copy?", Choices = three };
        var shown = CodeApprovalChoices.Of(network);
        check(shown.Length == 3 && CodeApprovalChoices.Title(network) == "Which copy?", "the app and CLI show the engine's title and three choices");
        bool outside = CodeApprovalChoices.Choose(network, 0, shown.Length);
        check(outside && network.Chosen == 0 && shown[0] == three[0], "the first choice records choice 0 and allows");
        bool internet = CodeApprovalChoices.Choose(network, 1, shown.Length);
        check(internet && network.Chosen == 1 && shown[1] == three[1], "the second choice records choice 1 and allows");
        bool kept = CodeApprovalChoices.Choose(network, 2, shown.Length);
        check(!kept && network.Chosen == 2, "the last choice records itself and declines");
        var blocked = new CodeApproval("question", "Try again?", "") { Title = "Try again?", Choices = two_ };
        var two = CodeApprovalChoices.Of(blocked);
        check(two.Length == 2 && CodeApprovalChoices.Choose(blocked, 0, two.Length) && blocked.Chosen == 0 && !CodeApprovalChoices.Choose(blocked, 1, two.Length) && blocked.Chosen == 1,
            "a two-choice question allows with the first and declines with the second");
        check(CodeApprovalChoices.Of(new CodeApproval("run_command", "npm test", "")).Length == 0 && CodeApprovalChoices.Title(new CodeApproval("run_command", "npm test", "")) == null, "an ordinary approval has no choices and no title");

        // §8 Continue: offered exactly when the engine can continue, with the engine's request.
        var paused = new CodeSession { State = "Stopped", Turns = [new() { Role = "user", Text = "Build it." }] };
        bool Offered(string code, string state = "Stopped") { paused.State = state; paused.Ending = new(code, 0); return CodeContinue.Offered(paused) == CodeEngine.CanContinue(paused) && CodeContinue.Offered(paused); }
        check(Offered(CodeRunEnding.StepLimit) && Offered(CodeRunEnding.TimeLimit) && Offered(CodeRunEnding.Stopped), "Continue shows for a step limit, a time limit and a stop, as the engine allows");
        check(!Offered(CodeRunEnding.StepLimit, "Running") && !Offered(CodeRunEnding.StepLimit, "Awaiting review") && !CodeContinue.Offered(null), "Continue never shows while a run is going");
        // The terminal names /continue once after each of these endings, and speaks of a step budget at none of them.
        foreach (var code in new[] { CodeRunEnding.StepLimit, CodeRunEnding.TimeLimit, CodeRunEnding.Stopped, CodeRunEnding.ModelDropped, CodeRunEnding.EmptyReply })
        {
            check(Offered(code), "Continue shows after " + code);
            var said = CodeRunEnding.Hint(code) + "\n" + CodeContinue.HintFor(paused);
            check(said.Split(CodeContinue.Command).Length == 2 && !said.Contains("budget"), "the terminal says once how to go on after " + code);
        }
        paused.State = "Completed"; paused.Ending = new(CodeRunEnding.Done, 0);
        check(!CodeContinue.Offered(paused) && CodeContinue.HintFor(paused) == null && CodeContinue.Request == CodeEngine.ContinueRequest, "a finished request offers no Continue; the words are the engine's");

        // harness-like-codex-claude.md §1 step limit: shared by Settings › General and /steps; none by default, 1 to 500 when set.
        var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
        check(CodeStepLimit.Saved(data) == null && CodeStepLimit.ForRun(data) == null,
            "no step limit until the user chooses one, for attended and unattended runs alike");
        File.WriteAllText(Path.Combine(data, CodeStepLimit.FileName), "200");
        check(CodeStepLimit.Saved(data) == null && CodeStepLimit.Words(CodeStepLimit.Saved(data)) == "Step limit: none", "a saved step-limit.txt holding exactly 200 (the old default) reads as no limit");
        CodeStepLimit.Save(data, 350);
        check(CodeStepLimit.Saved(data) == 350 && CodeStepLimit.ForRun(data) == 350 && CodeStepLimit.Words(350) == "Step limit: 350" &&
              CodeStepLimit.Parse("350") == 350 && CodeStepLimit.Parse("0") == null && CodeStepLimit.Parse("501") == null && CodeStepLimit.Parse("ten") == null, "/steps N saves 1 to 500 for every run and refuses anything else");
        CodeStepLimit.Save(data, 200);
        check(CodeStepLimit.Saved(data) == 200, "a 200 the user chose is kept as a limit");
        CodeStepLimit.Save(data, null);
        check(CodeStepLimit.Saved(data) == null && !File.Exists(Path.Combine(data, CodeStepLimit.FileName)), "/steps off clears the limit");
        check(CodeStepLimit.LimitsLine(37, null, TimeSpan.FromMinutes(4), null) == null &&
              CodeStepLimit.LimitsLine(37, 200, TimeSpan.FromMinutes(4.5), TimeSpan.FromMinutes(10)) == "Limits: step 37 of 200 · 4 of 10 minutes." &&
              CodeStepLimit.LimitsLine(37, 200, TimeSpan.Zero, null) == "Limits: step 37 of 200." &&
              CodeStepLimit.LimitsLine(180, 200, TimeSpan.Zero, null) == "Limits: step 180 of 200. Close to the limit: finish the current part and summarise what is left." &&
              CodeStepLimit.LimitsLine(3, null, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10)) == "Limits: 9 of 10 minutes. Close to the limit: finish the current part and summarise what is left.",
            "the model sees Limits: step S of N · U of L minutes only when a limit is set, and the 90% sentence once 90% is used");

        // §9 the session index: a lazy store opens from it and reads a session only when it is opened.
        var profile = Path.Combine(root, "index-profile"); var project = Path.Combine(root, "index-project"); Directory.CreateDirectory(project);
        Guid first, last;
        using (var store = new CodeStore(profile))
        {
            var made = Enumerable.Range(0, 6).Select(i => { var s = store.New(project); s.Title = "Session " + i; s.Turns.Add(new() { Role = "user", Text = "hi " + i }); store.Save(s); return s; }).ToList();
            first = made[0].Id; last = made[^1].Id;
        }
        using (var lazy = new CodeStore(profile, lazy: true))
        {
            check(!lazy.AllLoaded && lazy.LoadedCount == 0 && lazy.Summaries.Count == 6 && lazy.Summaries.All(s => s.Talked && s.Home != null), "a lazy store opens from the index without reading a session");
            var listed = lazy.SummariesFor(lazy.Projects.Single().Id);
            check(listed.Count == 6 && listed[0].Title == "Session 5" && lazy.LoadedCount == 0, "the session list comes from the index, newest first, still without reading a session");
            var opened = lazy.Find(first);
            check(opened?.Title == "Session 0" && opened.Turns.Count == 1 && lazy.LoadedCount == 1 && lazy.Find(first) == opened, "opening a session reads that one, once");
            var selected = lazy.SelectedSession;
            check(selected != null && lazy.LoadedCount <= 2, "the selected session is read without the others");
            opened.Title = "Renamed"; lazy.Save(opened);
            check(lazy.Summaries.Single(s => s.Id == first).Title == "Renamed", "a saved change shows in the list");
            check(lazy.Sessions.Count == 6 && lazy.AllLoaded && lazy.Sessions.Contains(opened), "what needs every session still gets them all, keeping the ones already open");
        }
        using (var lazy = new CodeStore(profile, lazy: true))
        {
            check(!lazy.AllLoaded && lazy.Summaries.Single(s => s.Id == first).Title == "Renamed", "the index written on close carries the rename");
            check(lazy.Delete(last) && lazy.Summaries.Count == 5 && lazy.Find(last) == null, "deleting from a lazy store removes it from the list");
            var added = lazy.New(project);
            check(lazy.Summaries.Count == 6 && !lazy.AllLoaded, "a new session joins the list without reading the rest");
        }
        File.Delete(Path.Combine(profile, CodeStore.IndexFile));
        using (var noIndex = new CodeStore(profile, lazy: true))
            check(noIndex.AllLoaded && noIndex.Sessions.Count == 6, "without an index every session is read, as before");
        using (var again = new CodeStore(profile, lazy: true)) check(!again.AllLoaded, "the full read writes the index, so the next start is lazy again");
        var oldIndex = JsonSerializer.Serialize(Directory.EnumerateFiles(Path.Combine(profile, "code-sessions"), "*.json").Select(f => new { Id = Guid.ParseExact(Path.GetFileNameWithoutExtension(f), "N"), Title = "t", State = "Ready", Updated = DateTimeOffset.UtcNow, Workspace = project }));
        File.WriteAllText(Path.Combine(profile, CodeStore.IndexFile), oldIndex);
        using (var older = new CodeStore(profile, lazy: true)) check(older.AllLoaded, "an index from an older Mason (no home folder) is not trusted");
        var anySession = Directory.EnumerateFiles(Path.Combine(profile, "code-sessions"), "*.json").First();
        File.SetLastWriteTimeUtc(anySession, DateTime.UtcNow.AddMinutes(5));
        using (var newer = new CodeStore(profile, lazy: true)) check(newer.AllLoaded, "a session file newer than the index (written by another Mason) makes it read every session");

        // §9 the long-lived language helper: one per workspace, reused across checks, sent only what changed.
        var node = Path.Combine(AppContext.BaseDirectory, ".playwright", "node", "win32_x64", "node.exe");
        var tools = Path.Combine(AppContext.BaseDirectory, "language-tools");
        if (File.Exists(node) && File.Exists(Path.Combine(tools, "typescript", "typescript.js")))
        {
            var ws = Path.Combine(root, "helper-js"); Directory.CreateDirectory(ws);
            File.WriteAllText(Path.Combine(ws, "lib.js"), "export function add(a, b) { return a + b; }\n");
            File.WriteAllText(Path.Combine(ws, "main.js"), "const x = ;\n");
            var scope = new CodeWorkspace(ws);
            CodeLanguageHelper.StopAll();
            int before = CodeLanguageHelper.Started;
            var bad = await CodeSemantic.Query(scope, "main.js", 1, 1, "diagnostics", default);
            File.WriteAllText(Path.Combine(ws, "main.js"), "import { add } from './lib.js';\nexport const y = add(1, 2);\n");
            var good = await CodeSemantic.Query(scope, "main.js", 1, 1, "diagnostics", default);
            var definition = await CodeSemantic.Query(scope, "main.js", 2, 18, "definitions", default);
            check(bad.Contains("Expression expected") && good.Contains("\"results\":[]") && definition.Contains("lib.js"), "the helper answers diagnostics and definitions after each change: " + definition);
            check(CodeLanguageHelper.Started - before == 1 && CodeLanguageHelper.Running == 1, "three questions about one workspace use one long-lived TypeScript helper");
            CodeLanguageHelper.Stop(ws);
            check(CodeLanguageHelper.Running == 0, "closing the workspace stops its helper");
            CodeLanguageHelper.Enabled = false;
            try
            {
                var oneShot = await CodeSemantic.Query(scope, "main.js", 1, 1, "diagnostics", default);
                check(oneShot.Contains("\"results\":[]") && CodeLanguageHelper.Started - before == 1, "without the helper the one-shot check gives the same answer");
            }
            finally { CodeLanguageHelper.Enabled = true; }

            // The check runs beside the model's next step: the edit's result goes back at once, its findings with the next result.
            using var store = new CodeStore(Path.Combine(root, "checks-profile"));
            var session = store.New(ws); session.Permission = CodePermission.WorkspaceEdits;
            var model = new StepModel((_, step) => step switch
            {
                0 => Tool("write_file", new { path = "broken.js", content = "const z = ;\n" }),
                1 => Tool("read_file", new { path = "lib.js" }),
                2 => Tool("write_file", new { path = "later.js", content = "let q = ;\n" }),
                3 => Tool("list_files", new { }),
                _ => Done("Done."),
            });
            await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { }).Run(session, "Write the files.", default);
            var writes = session.Activities.Where(a => a.Tool == "write_file").ToArray();
            int writeMessage = session.Messages.FindIndex(m => m.Role == "user" && m.Content.Contains("broken.js") && m.Content.Contains("write_file"));
            var nextResult = session.Messages.Skip(writeMessage + 1).FirstOrDefault(m => m.Role == "user" && m.Content.Contains("read_file"));
            check(writes.Length == 2 && !writes[0].Result.Contains("after this edit") && nextResult != null && nextResult.Content.Contains("reports 1 error in broken.js after this edit"),
                "an edit's language findings go back with the next tool result, not its own: " + (nextResult?.Content ?? "no next result"));
            var later = session.Messages.FirstOrDefault(m => m.Role == "user" && m.Content.Contains("list_files") && m.Content.Contains("later.js after this edit"));
            check(later != null && session.Caught.Count(c => c.Kind == CodeCaught.TypeNote) == 2, "each edit's findings arrive once and go on the ledger");

            var finalModel = new StepModel((_, step) => step switch
            {
                0 => Tool("write_file", new { path = "final.js", content = "const v = ;\n" }),
                _ => Done("Done."),
            });
            var finishing = store.New(ws); finishing.Permission = CodePermission.WorkspaceEdits;
            await new CodeEngine(store, finalModel, (_, _) => Task.FromResult(true), () => { }).Run(finishing, "Write the last file.", default);
            check(finishing.Messages.Any(m => m.Role == "user" && m.Content.StartsWith("Mason checked your work and found this:", StringComparison.Ordinal) && m.Content.Contains("final.js after this edit")),
                "findings still out when the model answers go back once before the request finishes");

            // The model fixes a file before the check of its broken version came back: that check describes text that is
            // gone, so it is dropped and only the fixed version's check counts.
            var refix = store.New(ws); refix.Permission = CodePermission.WorkspaceEdits;
            await new CodeEngine(store, new StepModel((_, step) => step switch
            {
                0 => Tool("write_file", new { path = "again.js", content = "const r = ;\n" }),
                1 => Tool("write_file", new { path = "again.js", content = "export const r = 1;\n" }),
                2 => Tool("list_files", new { }),
                _ => Done("Done."),
            }), (_, _) => Task.FromResult(true), () => { }).Run(refix, "Write again.js.", default);
            check(refix.Activities.Count(a => a.Tool == "write_file" && a.State == "Completed") == 2 && !refix.Messages.Any(m => m.Role == "user" && m.Content.Contains("again.js after this edit")) &&
                !refix.Caught.Any(c => c.Kind == CodeCaught.TypeNote), "a check of a file the model has since rewritten is dropped, not attached to the next edit");
            CodeLanguageHelper.StopAll();
        }
        else Console.WriteLine("SKIP the long-lived TypeScript helper: node or the TypeScript that ships with Mason is not in the test output");

        string? python = null;
        try { python = CodeCommand.ResolveExecutable("python", root); } catch (ArgumentException) { }
        if (python != null && Directory.Exists(Path.Combine(tools, "python", "jedi")))
        {
            var ws = Path.Combine(root, "helper-py"); Directory.CreateDirectory(ws);
            File.WriteAllText(Path.Combine(ws, "util.py"), "def twice(x):\n    return 2 * x\n");
            File.WriteAllText(Path.Combine(ws, "app.py"), "def f(:\n    pass\n");
            var scope = new CodeWorkspace(ws);
            int before = CodeLanguageHelper.Started;
            var bad = await CodeSemantic.Query(scope, "app.py", 1, 1, "diagnostics", default);
            File.WriteAllText(Path.Combine(ws, "app.py"), "from util import twice\nprint(twice(2))\n");
            var definition = await CodeSemantic.Query(scope, "app.py", 2, 7, "definitions", default);
            check(bad.Contains("SyntaxError") && definition.Contains("util.py") && CodeLanguageHelper.Started - before == 1, "one long-lived Jedi helper answers both questions after the change: " + definition);
            CodeLanguageHelper.StopAll();
            check(CodeLanguageHelper.Running == 0, "the app or CLI closing stops every helper");
        }
        else Console.WriteLine("SKIP the long-lived Jedi helper: no python or Jedi in the test output");
    }

    /// <summary>The independent review's findings: batches on the last step and before a question, tool names in
    /// policies and rules, the model's own changes and staleness, edits in CRLF files and deletions.</summary>
    static async Task Review(string root, Action<bool, string> check)
    {
        Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string> files)
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files) File.WriteAllText(Path.Combine(workspace, path), text);
            var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; return session;
        }
        CodeEngine Engine(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) => new(store, new StepModel(next), (_, _) => Task.FromResult(true), () => { });

        // 1. A response is one step: on the last allowed step every call in it still runs.
        var last = Fresh("last-step", new() { ["one.txt"] = "1\n", ["two.txt"] = "2\n", ["three.txt"] = "3\n" });
        last.ActionLimit = 1;
        await Engine((_, step) => step == 0 ? Tool("read_file", new { path = "one.txt" }) with { More = [Tool("read_file", new { path = "two.txt" }), Tool("read_file", new { path = "three.txt" })] } : Done("Read.")).Run(last, "Read the three files.", default);
        var lastReads = last.Activities.Where(a => a.Tool == "read_file").ToArray();
        check(lastReads.Length == 3 && lastReads.All(a => a.State == "Completed") && last.Ending?.Code == CodeRunEnding.StepLimit && CodeEngine.CanContinue(last),
            "a response with three calls on the last allowed step runs all three, then pauses");
        var asking = Fresh("ask-batch", new() { ["one.txt"] = "1\n", ["two.txt"] = "2\n" });
        await Engine((_, step) => step == 0 ? Tool("read_file", new { path = "one.txt" }) with { More = [Tool("ask_user", new { question = "Which one?" }), Tool("read_file", new { path = "two.txt" })] } : Done("Read.")).Run(asking, "Read and ask.", default);
        int askAt = asking.Messages.FindIndex(m => m.Role == "user" && m.Content.StartsWith("{\"tool_result\":\"ask_user\"", StringComparison.Ordinal) && m.Content.Contains(CodeAsks.Asked, StringComparison.Ordinal));
        var askSent = CodeNativeProtocol.Project(asking.Messages);
        check(askSent.Count(m => m.Role == "tool") == 3 && askSent.Where(m => m.Role == "assistant").SelectMany(m => m.ToolCalls ?? []).All(c => askSent.Any(m => m.Role == "tool" && m.ToolCallId == c.Id)) &&
            askSent.All(m => m.Content != CodeNativeProtocol.NoResult), "a question is saved with a result like every other call, so all three calls of the response go back with theirs");
        int notRunAt = asking.Messages.FindIndex(m => m.Role == "user" && m.Content.Contains("Not run") && m.Content.Contains("asked the user first"));
        check(asking.State == "Waiting for input" && askAt >= 0 && notRunAt > askAt && asking.Activities.Count(a => a.Tool == "read_file") == 1 &&
            asking.Messages.Count(m => m.Continues) == 2, "a call after a question in the same response gets a Not run result instead of none");

        // 2. Tool names: a policy or rule written with an older name covers the tool it now is, and the other way round.
        var policyWorkspace = new CodeWorkspace(Directory.CreateDirectory(Path.Combine(root, "policy")).FullName).Root;
        CodeProjectPolicy.Set(store.SettingsRoot, policyWorkspace, new("old names", policyWorkspace, ["create_file"], null, null));
        var policy = CodeProjectPolicy.Load(store.SettingsRoot, policyWorkspace)!;
        bool Refused(string tool) { try { policy.Check(tool); return false; } catch (UnauthorizedAccessException) { return true; } }
        check(policy.DisabledTools.SequenceEqual(["write_file"]) && Refused("write_file") && Refused("replace_file") && Refused("create_file") && !Refused("edit_file"),
            "a policy that switched off create_file also blocks write_file and replace_file, the same tool now");
        var off = CodeProjectPolicy.Off(policy.DisabledTools);
        check(off.Contains("write_file") && off.Contains("create_file") && off.Contains("replace_file") && !off.Contains("edit_file"), "Settings shows write_file and its older names off together");
        CodeProjectPolicy.SwitchTool(store.SettingsRoot, policyWorkspace, "replace_file", true);
        check(CodeProjectPolicy.Load(store.SettingsRoot, policyWorkspace)!.DisabledTools.Length == 0, "switching an older name back on switches the tool on");
        CodeProjectPolicy.SwitchTool(store.SettingsRoot, policyWorkspace, "write_file", false);
        check(CodeProjectPolicy.Load(store.SettingsRoot, policyWorkspace)!.Disables("create_file"), "switching write_file off also turns off create_file");
        CodeProjectPolicy.Set(store.SettingsRoot, policyWorkspace, null);
        CodeApprovalRules.Save(store.SettingsRoot, policyWorkspace, [new("create_file", "src/", true, DateTimeOffset.UtcNow)]);
        var rules = CodeApprovalRules.Load(store.SettingsRoot, policyWorkspace);
        check(CodeApprovalRules.Match(rules, "write_file", "src/app.js")?.Allow == true && CodeApprovalRules.Match(rules, "edit_file", "src/app.js") == null,
            "an Always allow saved under create_file applies to write_file");
        CodeApprovalRules.Add(store.SettingsRoot, policyWorkspace, new("replace_file", "src/", false, DateTimeOffset.UtcNow));
        rules = CodeApprovalRules.Load(store.SettingsRoot, policyWorkspace);
        check(rules.Count == 1 && rules[0].Tool == "write_file" && !rules[0].Allow, "a new rule is saved under the current name and replaces the older name's rule");

        // 3. The model's own command changes a file it read: its next edit is not refused as stale.
        var own = Fresh("own-change", new() { ["notes.txt"] = "alpha\n" });
        await Engine((_, step) => step switch
        {
            0 => Tool("read_file", new { path = "notes.txt" }),
            1 => Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "echo beta>>notes.txt" }, directory = "." }),
            2 => Tool("edit_file", new { path = "notes.txt", old_text = "alpha", new_text = "ALPHA" }),
            _ => Done("Done."),
        }).Run(own, "Add beta, then capitalise alpha.", default);
        var ownEdit = own.Activities.Single(a => a.Tool == "edit_file");
        check(ownEdit.State == "Completed" && File.ReadAllText(Path.Combine(own.Workspace, "notes.txt")).Replace("\r\n", "\n") == "ALPHA\nbeta\n",
            "after the model's own command changed a file it read, its edit applies: " + ownEdit.Result.Split('\n')[0]);
        var user = Fresh("user-change", new() { ["notes.txt"] = "alpha\n" });
        await Engine((_, step) =>
        {
            if (step == 1) File.AppendAllText(Path.Combine(user.Workspace, "notes.txt"), "gamma\n");
            return step switch { 0 => Tool("read_file", new { path = "notes.txt" }), 1 => Tool("edit_file", new { path = "notes.txt", old_text = "alpha", new_text = "ALPHA" }), _ => Done("Done.") };
        }).Run(user, "Capitalise alpha.", default);
        var userEdit = user.Activities.Single(a => a.Tool == "edit_file");
        check(userEdit.State == "Failed" && userEdit.Result.StartsWith("notes.txt changed since you last read it, so nothing was written.", StringComparison.Ordinal),
            "a change the model did not make is still refused, in neutral words");

        // 6. Edits keep a CRLF file's line endings, deleting lines leaves no blank line, and replace_all re-indents each match.
        var crlf = CodeEdits.Apply("a.cs", "one\r\ntwo\r\n", [new("two\r\n", "two\nthree\n")]).Content;
        check(crlf == "one\r\ntwo\r\nthree\r\n", "an exact match in a CRLF file gets new_text with CRLF line endings");
        var deleted = CodeEdits.Apply("a.cs", "a\n    b\nc\n", [new("\tb\n", "")]).Content;
        check(deleted == "a\nc\n", "deleting a line matched ignoring indentation takes its line break too: " + JsonSerializer.Serialize(deleted));
        var deletedCrlf = CodeEdits.Apply("a.cs", "a\r\n    b\r\nc\r\n", [new("\tb", "")]).Content;
        check(deletedCrlf == "a\r\nc\r\n", "the same in a CRLF file");
        var everywhere = CodeEdits.Apply("a.cs", "  f();\n    f();\n", [new("      f();", "      f();\n      h();", ReplaceAll: true)]).Content;
        check(everywhere == "  f();\n  h();\n    f();\n    h();\n", "replace_all re-indents each match from its own lines: " + JsonSerializer.Serialize(everywhere));

        // 8. The list_files narrowing of a flat root changes at most once in a request: when the request makes a folder.
        var flags = new List<bool>();
        var flat = Fresh("flat-root", new());
        await Engine((messages, step) =>
        {
            flags.Add(messages[0].RootIsOnlyDirectory);
            return step switch { 0 => Tool("write_file", new { path = "src/a.txt", content = "a\n" }), 1 => Tool("list_files", new { }), _ => Done("Done.") };
        }).Run(flat, "Make src/a.txt.", default);
        check(File.Exists(Path.Combine(flat.Workspace, "src", "a.txt")) && flags.Count >= 3 && flags[0] && flags.Skip(1).All(f => !f), "the list_files narrowing ends once, when the request makes a folder, and stays ended");

        var computer = CodeNetworkSettings.Computer(store.SettingsRoot);
        CodeNetworkSettings.SetComputer(store.SettingsRoot, CodeNetworkMode.Off);
        try
        {
            var internetProject = Fresh("internet", new()).Workspace;
            check(store.New(internetProject).Network == CodeNetworkMode.Off, "a project follows the computer's internet setting until it is chosen");
            store.SetProjectInternet(internetProject, CodeNetworkMode.Default);
            check(store.New(internetProject).Network == CodeNetworkMode.Default && store.ProjectForWorkspace(internetProject)?.Internet == CodeNetworkMode.Default,
                "a project's chosen internet setting is kept for its new sessions");
        }
        finally { CodeNetworkSettings.SetComputer(store.SettingsRoot, computer); }

        var home = Path.Combine(root, "tasks-home"); Directory.CreateDirectory(home);
        var tasks = new LocalTasks(home);
        async Task<(bool Allowed, CodeApproval Question, string? Refusal)> Background(Func<Guid, TaskDecision, string?> answer)
        {
            var id = tasks.Register(policyWorkspace, "Restore packages", "fake-coder", CodePermission.Auto);
            var worker = new BackgroundWorker(tasks, id);
            var question = new CodeApproval("question", "Which copy?", "restore found an older copy") { Title = "Which copy?", Choices = new[] { "Use the cache", "Download again", "Keep it as it is" } };
            var waiting = worker.Approve(question, default);
            TaskDecision? pending = null;
            for (int i = 0; i < 100 && (pending = tasks.Status(id).Decision) == null; i++) await Task.Delay(20);
            var refusal = answer(id, pending!);
            return (await waiting.WaitAsync(TimeSpan.FromSeconds(10)), question, refusal);
        }
        var picked = await Background((id, p) => { CodeBackground.Answer(tasks, id, p, true, "2", "/bg pick 1"); return null; });
        check(picked.Allowed && picked.Question.Chosen == 1, "/bg pick N 2 answers a background run's question with its second choice");
        var bare = await Background((id, p) =>
        {
            string? said = null;
            try { CodeBackground.Answer(tasks, id, p, true, null, "/bg pick 1"); } catch (ArgumentException e) { said = e.Message; }
            tasks.Decide(id, p.Id, true);
            return said;
        });
        check(bare.Refusal?.Contains("1) Use the cache") == true && bare.Refusal.Contains("2) Download again") && !bare.Allowed && bare.Question.Chosen == 2,
            "a bare allow of a question with choices asks for a choice, and never picks one by itself");
    }
}
