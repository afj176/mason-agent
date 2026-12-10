using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>harness-speed: the frozen prompt prefix, several calls per response, edits without hashes, staleness,
/// forgiving matches, changed-region results, search on a file, sandbox findings, the step limit with Continue and
/// the build-before-finishing note.</summary>
static class HarnessSpeedChecks
{
    static CodeAction Tool(string name, object args, string message = "") => new(message, name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public readonly List<string> Systems = [];
        public readonly List<string> Lasts = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Systems.Add(messages[0].Content); Lasts.Add(CodeProtocol.LastSaved(messages)?.Content ?? "");
            if (step > 40) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "harness-speed"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string> files, string mode = "build")
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files) { var full = Path.Combine(workspace, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = mode; return session;
        }
        CodeEngine Engine(ICodeModel model) => new(store, model, (_, _) => Task.FromResult(true), () => { });

        check(new CodeSession().ActionLimit == 200 && CodeSession.DefaultActionLimit == 200 && CodeSession.MaxActionLimit == 500, "a request takes up to 200 steps by default and 500 at most");

        // §1 frozen prefix: the system message is byte-identical on every step; step guidance is a transient end note.
        var frozen = Fresh("frozen", new() { ["a.txt"] = "alpha\n", ["b.txt"] = "beta\n" }, "ask");
        var frozenModel = new StepModel((_, step) => step switch { 0 => Tool("read_file", new { path = "a.txt" }), 1 => Tool("read_file", new { path = "b.txt" }), 2 => Tool("list_files", new { }), _ => Done("a.txt says alpha and b.txt says beta.") });
        await Engine(frozenModel).Run(frozen, "What do the files say?", default);
        check(frozenModel.Systems.Count >= 4 && frozenModel.Systems.Distinct().Count() == 1, "the system message stays byte-identical across every step of a request");
        check(!frozen.Messages.Any(m => m.Content.StartsWith(CodeProtocol.StepNotePrefix, StringComparison.Ordinal)), "step notes are sent at the end and never saved in the history");

        // §3 read_file: numbered lines with offset and limit.
        var reading = Fresh("reading", new() { ["long.txt"] = string.Join("\n", Enumerable.Range(1, 30).Select(i => "line " + i)) + "\n" }, "ask");
        await Engine(new StepModel((_, step) => step == 0 ? Tool("read_file", new { path = "long.txt", offset = 10, limit = 5 }) : Done("Read it."))).Run(reading, "Read lines 10 to 14.", default);
        var part = reading.Activities.First(a => a.Tool == "read_file").Result;
        check(part.StartsWith("10\tline 10\n", StringComparison.Ordinal) && part.Contains("14\tline 14") && !part.Contains("15\tline 15") && part.Contains("offset=15"), "read_file returns numbered lines from offset for limit lines and says where to go on");

        // §2 several calls in one response run in order and persist as one response.
        var batch = Fresh("batch", new() { ["one.txt"] = "1\n", ["two.txt"] = "2\n", ["three.txt"] = "3\n" }, "ask");
        await Engine(new StepModel((_, step) => step == 0 ? Tool("read_file", new { path = "one.txt" }) with { More = [Tool("read_file", new { path = "two.txt" }), Tool("read_file", new { path = "three.txt" })] } : Done("They hold 1, 2 and 3."))).Run(batch, "Read the three files.", default);
        var reads = batch.Activities.Where(a => a.Tool == "read_file").ToArray();
        check(reads.Length == 3 && reads.All(a => a.State == "Completed") && reads[0].Result.Contains("1\t1") && reads[2].Result.Contains("1\t3") &&
            batch.Messages.Count(m => m.Continues) == 2, "several tool calls in one response run in order, each with its own result");
        var projected = CodeNativeProtocol.Project(batch.Messages);
        var grouped = projected.FirstOrDefault(m => m.ToolCalls is { Count: 3 });
        check(grouped != null && projected.SkipWhile(m => m != grouped).Skip(1).Take(3).All(m => m.Role == "tool"), "a saved several-call response goes back to the model as one assistant message and its three results");

        // A refused call stops the rest of its response.
        var stopped = Fresh("stopped", new() { ["keep.txt"] = "keep\n" }, "ask");
        await Engine(new StepModel((_, step) => step == 0 ? Tool("write_file", new { path = "keep.txt", content = "x" }) with { More = [Tool("read_file", new { path = "keep.txt" })] } : Done("Plan only."))).Run(stopped, "Explain keep.txt.", default);
        check(stopped.Activities.Count(a => a.Tool == "read_file") == 0 && stopped.Messages.Any(m => m.Content.Contains("Not run: an earlier call", StringComparison.Ordinal)), "a refused call stops the remaining calls of the same response");

        // §3 edits: no hash, a forgiving match, the numbered changed region, and staleness from what the model saw.
        var edits = Fresh("edits", new() { ["app.js"] = "function f() {\n    return 1;\n}\nconst x = 2;\n" });
        string? staleResult = null;
        await Engine(new StepModel((messages, step) =>
        {
            switch (step)
            {
                case 0: return Tool("read_file", new { path = "app.js" });
                case 1: return Tool("edit_file", new { path = "app.js", old_text = "function f() {\n  return 1;\n}", new_text = "function f() {\n  return 10;\n}" });
                case 2: File.WriteAllText(Path.Combine(edits.Workspace, "app.js"), File.ReadAllText(Path.Combine(edits.Workspace, "app.js")) + "// user line\n");
                    return Tool("edit_file", new { path = "app.js", old_text = "const x = 2;", new_text = "const x = 3;" });
                case 3: return Tool("edit_file", new { path = "app.js", old_text = "const x = 2;", new_text = "const x = 3;" });
                case 4: return Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "exit 0" }, directory = "." });
                default: return Done("Updated f and x.");
            }
        })).Run(edits, "Make f return 10 and x 3.", default);
        var editActs = edits.Activities.Where(a => a.Tool == "edit_file").ToArray();
        staleResult = editActs.Length > 1 ? editActs[1].Result : null;
        check(editActs.Length == 3 && editActs[0].State == "Completed" && editActs[0].Result.StartsWith("Edited app.js (+1 −1); old_text matched ignoring whitespace.", StringComparison.Ordinal), "edit_file needs no hash and matches ignoring indentation, saying so");
        check(editActs[0].Result.Contains("2\t    return 10;") && editActs[0].Result.Contains("1\tfunction f() {"), "an edit result shows the numbered changed region, reindented to the file");
        check(staleResult != null && editActs[1].State == "Failed" && staleResult.Contains("changed since you last read it") && staleResult.Contains("5\t// user line"), "an edit to a file changed on disk since the model saw it is refused with the current text");
        check(editActs[2].State == "Completed" && File.ReadAllText(Path.Combine(edits.Workspace, "app.js")) == "function f() {\n    return 10;\n}\nconst x = 3;\n// user line\n", "after a stale refusal the next edit applies and keeps the user's change");

        // CodeEdits directly: ambiguity and no match explain themselves.
        try { CodeEdits.Apply("a.txt", "x\nx\n", [new("x", "y", false)]); check(false, "an ambiguous old_text is refused"); }
        catch (CodeSnippetMismatchException e) { check(e.Message.Contains("matches 2 places") && e.Message.Contains("replace_all"), "an ambiguous old_text is refused with its line numbers and replace_all"); }
        check(CodeEdits.Apply("a.txt", "x\nx\n", [new("x", "y", true)]).Content == "y\ny\n", "replace_all changes every match");
        check(CodeEdits.Apply("a.txt", "a\r\nb\r\n", [new("a\nb", "c\nd", false)]).Content == "c\r\nd\r\n", "old_text written with LF matches a CRLF file and keeps CRLF");

        // write_file creates, and refuses to overwrite a file the model never read.
        var writes = Fresh("writes", new() { ["exists.txt"] = "old\n" });
        await Engine(new StepModel((_, step) => step switch { 0 => Tool("write_file", new { path = "deep/new.txt", content = "hi\n" }), 1 => Tool("write_file", new { path = "exists.txt", content = "new\n" }), 2 => Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "exit 0" }, directory = "." }), _ => Done("Wrote deep/new.txt.") })).Run(writes, "Create deep/new.txt.", default);
        var writeActs = writes.Activities.Where(a => a.Tool == "write_file").ToArray();
        check(writeActs[0].State == "Completed" && writeActs[0].Result.StartsWith("Created deep/new.txt (+1 −0).") && File.Exists(Path.Combine(writes.Workspace, "deep", "new.txt")), "write_file creates parent folders and reports Created");
        check(writeActs[1].State == "Failed" && writeActs[1].Result.Contains("have not read it") && File.ReadAllText(Path.Combine(writes.Workspace, "exists.txt")) == "old\n", "write_file does not overwrite a file the model has not read");

        // §3 search_files on one file path and with a glob.
        var search = Fresh("search", new() { ["src/a.cs"] = "needle\n", ["src/b.cs"] = "needle\n", ["notes.md"] = "needle\n" }, "ask");
        await Engine(new StepModel((_, step) => step switch { 0 => Tool("search_files", new { query = "needle", path = "src/a.cs" }), 1 => Tool("search_files", new { query = "needle", glob = "*.cs" }), _ => Done("Found it.") })).Run(search, "Find needle.", default);
        var found = search.Activities.Where(a => a.Tool == "search_files").ToArray();
        check(found.Length == 2 && found[0].Result.Contains("a.cs") && !found[0].Result.Contains("b.cs") && !found[0].Result.Contains("notes.md"), "search_files with a file path searches only that file");
        check(found[1].Result.Contains("a.cs") && found[1].Result.Contains("b.cs") && !found[1].Result.Contains("notes.md"), "search_files with a glob searches only matching files");
        check(!CodeSchema.Available(new CodeSession()).Contains("create_directory") && CodeSchema.Canonical("search_text") == "search_files" && CodeSchema.Canonical("create_file") == "write_file", "create_directory is not offered and older tool names map to the new ones");

        // §6 sandbox findings come from the output, not from the model.
        var net = CodeSandboxFailure.Detect("dotnet restore", "error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.", @"C:\work");
        check(net is { Network: true, Host: "api.nuget.org", Title: "This needs the internet" } && net.Detail.Contains("couldn't reach api.nuget.org"), "a sandboxed command that could not reach a host is found as needing the internet");
        var write = CodeSandboxFailure.Detect("npm install -g x", "Error: EACCES: permission denied, mkdir 'C:\\Program Files\\nodejs\\x'", @"C:\work");
        check(write is { Network: false, Title: "This was blocked by the sandbox" }, "a write outside the project from the sandbox is found as a sandbox block");
        check(CodeSandboxFailure.Detect("npm test", "Error: expected 2 but got 3", @"C:\work") == null && CodeSandboxFailure.Detect("x", "Access to the path 'C:\\work\\obj\\a' is denied.", @"C:\work") == null, "an ordinary failure or a write inside the project is not a sandbox finding");
        check(CodeSandboxFailure.NetworkChoices.SequenceEqual(["Allow internet for this project", "Run outside the sandbox", "Keep blocked"]), "the sandbox question offers three choices, the project allowance first");
        check(CodeSandboxFailure.Choices(net!, false)[0] == "Allow api.nuget.org for this project" && CodeSandboxFailure.AllowsNetwork(CodeSandboxFailure.Choices(net!, false)[0]) && CodeSandboxFailure.Choices(net!, true).SequenceEqual(CodeSandboxFailure.BlockedChoices), "the network question names the host, and only when commands do not already ask per host");
        var toolCache = Path.Combine(root, "tool-cache", "v1"); Directory.CreateDirectory(toolCache);
        var refusedWrite = CodeSandboxFailure.Detect("tool --cache", "error: permission denied writing the cache", Path.Combine(root, "project"), refused: [Path.Combine(toolCache, "a.bin")]);
        var firstChoice = refusedWrite == null ? "" : CodeSandboxFailure.Choices(refusedWrite, false)[0];
        check(refusedWrite?.Folder is { } offered && firstChoice == "Allow writing to " + offered + " for this project" && CodeSandboxFailure.AllowedFolder(firstChoice) == offered && !CodeSandboxFailure.AllowsNetwork(firstChoice), "a write the sandbox refused asks to allow writing to its folder for this project: " + firstChoice);

        // §8 run_shell/run_command take timeout_seconds (1–600, 120 by default) like Linux and macOS; timeout_ms is accepted too.
        static TimeSpan T(string json) => CodeCommand.Timeout(System.Text.Json.JsonDocument.Parse(json).RootElement);
        static bool Refused(string json) { try { T(json); return false; } catch (ArgumentException) { return true; } }
        check(T("{}") == TimeSpan.FromSeconds(120) && T("{\"timeout_seconds\":5}") == TimeSpan.FromSeconds(5) && T("{\"timeout_ms\":2500}") == TimeSpan.FromSeconds(2.5) && T("{\"timeout_seconds\":600}") == TimeSpan.FromMinutes(10)
            && Refused("{\"timeout_seconds\":0}") && Refused("{\"timeout_seconds\":601}"), "commands take timeout_seconds from 1 to 600, 120 when left out, and timeout_ms");
        // §6 a nonzero exit is a completed step for the model with "exit N" first, and the exit code for the UI.
        var exits = Fresh("exits", new() { ["x.txt"] = "x\n" });
        exits.Permission = CodePermission.Auto;
        var exitModel = new StepModel((_, step) => step == 0 ? Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "exit 3" }, directory = "." }) : Done("The command exits 3; nothing to change."));
        await Engine(exitModel).Run(exits, "Run the check.", default);
        var exitAct = exits.Activities.FirstOrDefault(a => a.Tool == "run_command");
        check(exitAct is { ExitCode: 3 } && exitModel.Lasts.Skip(1).Any(l => l.Contains("exit 3")), "a nonzero exit reaches the model as \"exit N\" and the activity keeps the exit code" + (exitAct is { ExitCode: 3 } && exitModel.Lasts.Skip(1).Any(l => l.Contains("exit 3")) ? "" : $" (saw exit {exitAct?.ExitCode}, state {exitAct?.State}: {exitAct?.Result?[..Math.Min(300, exitAct.Result.Length)]} | {exitModel.Lasts.Skip(1).FirstOrDefault()?[..Math.Min(300, exitModel.Lasts.Skip(1).First().Length)]})"));

        // agent-loop.md §2 replaced the build-first note: the prompt never asks for tests the user didn't request, and a
        // finished change is not sent back to build when nothing found a problem.
        var build = Fresh("build", new() { ["app.js"] = "const v = 1;\n" });
        await Engine(new StepModel((messages, step) => step switch
        {
            0 => Tool("read_file", new { path = "app.js" }),
            1 => Tool("edit_file", new { path = "app.js", old_text = "const v = 1;", new_text = "const v = 2;" }),
            _ => Done("Changed v to 2.")
        })).Run(build, "Set v to 2.", default);
        check(build.State == "Completed" && build.Turns.Last().Text == "Changed v to 2." && !build.Messages.Any(m => m.Content.Contains("did not build or run anything", StringComparison.Ordinal)), "finishing after a source change ends with the model's answer and no build-first note");

        // §8 the step limit pauses; Continue resumes the same request with a fresh budget.
        var limit = Fresh("limit", new() { ["a.txt"] = "a\n", ["b.txt"] = "b\n" }, "ask");
        limit.ActionLimit = 2;
        bool resumed = false;
        var limitModel = new StepModel((messages, step) => resumed ? Done("a.txt says a and b.txt says b.") : Tool("read_file", new { path = step % 2 == 0 ? "a.txt" : "b.txt" }));
        var limitEngine = Engine(limitModel);
        await limitEngine.Run(limit, "Read both files.", default);
        check(limit.Ending?.Code == CodeRunEnding.StepLimit && CodeEngine.CanContinue(limit), "a request that reaches its step limit pauses and can continue");
        resumed = true;
        await limitEngine.Continue(limit, default);
        check(limit.Ending?.Code != CodeRunEnding.StepLimit && !CodeEngine.CanContinue(limit) && limit.Turns.Last(t => t.Role == "user").Text == CodeEngine.ContinueRequest, "Continue resumes the paused request and finishes it");
    }
}
