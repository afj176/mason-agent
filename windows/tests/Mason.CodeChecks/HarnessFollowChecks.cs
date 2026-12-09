using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>harness-speed, the app and CLI side: the sandbox question's choices, Continue, the step limit setting, the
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

        // §6 the sandbox question: the surfaces set Chosen and answer true for any choice but the last.
        var network = new CodeApproval("sandbox", "This needs the internet", "dotnet restore couldn't reach api.nuget.org") { Title = "This needs the internet", Choices = CodeSandboxFailure.NetworkChoices };
        var shown = CodeApprovalChoices.Of(network);
        check(shown.Length == 3 && CodeApprovalChoices.Title(network) == "This needs the internet", "the app and CLI show the engine's title and three choices");
        bool outside = CodeApprovalChoices.Choose(network, 0, shown.Length);
        check(outside && network.Chosen == 0, "Run outside the sandbox records choice 0 and allows");
        bool internet = CodeApprovalChoices.Choose(network, 1, shown.Length);
        check(internet && network.Chosen == 1, "Allow internet records choice 1 and allows");
        bool kept = CodeApprovalChoices.Choose(network, 2, shown.Length);
        check(!kept && network.Chosen == 2, "Keep blocked records the last choice and declines");
        var blocked = new CodeApproval("sandbox", "This was blocked by the sandbox", "") { Title = "This was blocked by the sandbox", Choices = CodeSandboxFailure.BlockedChoices };
        var two = CodeApprovalChoices.Of(blocked);
        check(two.Length == 2 && CodeApprovalChoices.Choose(blocked, 0, two.Length) && blocked.Chosen == 0 && !CodeApprovalChoices.Choose(blocked, 1, two.Length) && blocked.Chosen == 1,
            "a block that is not about the network offers Run outside and Keep blocked, and the second keeps it blocked");
        check(CodeApprovalChoices.Of(new CodeApproval("run_command", "npm test", "")).Length == 0 && CodeApprovalChoices.Title(new CodeApproval("run_command", "npm test", "")) == null, "an ordinary approval has no choices and no title");

        // §8 Continue: offered exactly when the engine can continue, with the engine's request.
        var paused = new CodeSession { State = "Stopped", Turns = [new() { Role = "user", Text = "Build it." }] };
        bool Offered(string code, string state = "Stopped") { paused.State = state; paused.Ending = new(code, 0); return CodeContinue.Offered(paused) == CodeEngine.CanContinue(paused) && CodeContinue.Offered(paused); }
        check(Offered(CodeRunEnding.StepLimit) && Offered(CodeRunEnding.TimeLimit) && Offered(CodeRunEnding.Stopped), "Continue shows for a step limit, a time limit and a stop, as the engine allows");
        check(!Offered(CodeRunEnding.StepLimit, "Running") && !Offered(CodeRunEnding.StepLimit, "Awaiting review") && !CodeContinue.Offered(null), "Continue never shows while a run is going");
        paused.State = "Completed"; paused.Ending = new(CodeRunEnding.Done, 0);
        check(!CodeContinue.Offered(paused) && CodeContinue.Request == CodeEngine.ContinueRequest, "a finished request offers no Continue; the words are the engine's");

        // §8 step limit: shared by Settings › General and /steps, 1 to 500, 200 by default.
        var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
        check(CodeStepLimit.Saved(data) == 200, "the step limit is 200 until the user chooses");
        CodeStepLimit.Save(data, 350);
        check(CodeStepLimit.Saved(data) == 350 && CodeStepLimit.Parse("350") == 350 && CodeStepLimit.Parse("0") == null && CodeStepLimit.Parse("501") == null && CodeStepLimit.Parse("ten") == null, "/steps N saves 1 to 500 and refuses anything else");
        CodeStepLimit.Save(data, 200);
        check(CodeStepLimit.Saved(data) == 200 && !File.Exists(Path.Combine(data, CodeStepLimit.FileName)), "choosing 200 again goes back to the default");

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
            check(finishing.Messages.Any(m => m.Role == "user" && m.Content.StartsWith("Mason checked your last edits:", StringComparison.Ordinal) && m.Content.Contains("final.js after this edit")),
                "findings still out when the model answers go back once before the request finishes");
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
}
