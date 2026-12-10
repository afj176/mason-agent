using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/agent-loop.md on Windows: the loop runs the model's way, Mason's checks hand back at most once, the
/// answer is the answer, nobody to ask in unattended runs, steering without cancelling, time that leaves out waits,
/// read tracking across requests, lean prompts and commands without hidden limits.</summary>
static class AgentLoopChecks
{
    static CodeAction Tool(string name, object args, string message = "") => new(message, name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CancellationToken, Task<CodeAction>> next) : ICodeModel
    {
        int step;
        public int Calls => step;
        public readonly List<string> Systems = [];
        public readonly List<IReadOnlyList<CodeMessage>> Seen = [];
        public StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : this((m, s, _) => Task.FromResult(next(m, s))) { }
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Systems.Add(messages[0].Content); Seen.Add(messages.ToArray());
            if (step > 30) throw new InvalidOperationException("The scripted run did not finish.");
            return next(messages, step++, ct);
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "agent-loop"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string> files, string mode = "build")
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files) { var full = Path.Combine(workspace, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = mode; return session;
        }

        // §1 and §11: a Build request that changes nothing may finish; no acceptance planning without a contract or an ask.
        var plain = Fresh("plain", new() { ["a.txt"] = "alpha\n" });
        var plainModel = new StepModel((_, step) => step == 0 ? Tool("read_file", new { path = "a.txt" }) : Done("a.txt already says alpha; nothing to change."));
        await new CodeEngine(store, plainModel, (_, _) => Task.FromResult(true), () => { }).Run(plain, "Make sure a.txt says alpha.", default);
        check(plain.State == "Completed" && plain.Turns.Last().Text == "a.txt already says alpha; nothing to change." && plainModel.Calls == 2,
            "§1 a Build request may finish without a change, and the model's answer is what the user gets: " + plain.State + " · " + plain.Turns.Last().Text);
        check(plain.Turns.First(t => t.Role == "user").Acceptance == null && !plain.Activities.Any(a => a.Tool is "acceptance_checks" or "completion_check"),
            "§1 no acceptance checks are planned when the project has no mason.acceptance.json and the user did not ask");
        check(CodeAcceptance.UserAsks("Add a button. Check it yourself.") && CodeAcceptance.UserAsks("write acceptance tests first") && !CodeAcceptance.UserAsks("Add a test for the parser"),
            "§1 acceptance checks run when the user asks for them in so many words");

        // §1: a failed command does not hold the run open; the model decides what it means.
        var failing = Fresh("failing", new() { ["x.txt"] = "x\n" });
        await new CodeEngine(store, new StepModel((_, step) => step == 0 ? Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "exit 3" } }) : Done("The check exits 3 because the tool is not installed here.")),
            (_, _) => Task.FromResult(true), () => { }).Run(failing, "Run the check.", default);
        check(failing.State == "Completed" && failing.Turns.Last().Text.StartsWith("The check exits 3", StringComparison.Ordinal),
            "§1 a command that failed never gates the end of the run (no Needs verification): " + failing.State + " · " + failing.Detail);

        // §14: directory is optional, and the approval shows the command's real time limit.
        var approvals = new List<CodeApproval>();
        var noDir = Fresh("nodir", new() { ["x.txt"] = "x\n" });
        await new CodeEngine(store, new StepModel((_, step) => step == 0 ? Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "echo here" }, timeout_seconds = 5 }) : Done("Ran it.")),
            (a, _) => { approvals.Add(a); return Task.FromResult(true); }, () => { }).Run(noDir, "Run echo.", default);
        var ran = noDir.Activities.FirstOrDefault(a => a.Tool == "run_command");
        check(ran is { State: "Completed", ExitCode: 0 } && ran.Result.Contains("here"), "§14 run_command runs from the workspace root without a directory: " + ran?.State + " " + ran?.Result);
        check(approvals.Count == 1 && approvals[0].Detail.Contains("Deadline: 5 seconds", StringComparison.Ordinal) && !approvals[0].Detail.Contains("120 seconds"),
            "§14 the approval shows the real time limit: " + (approvals.FirstOrDefault()?.Detail ?? "no approval"));
        check(CodeStepOut.Detail("why", ".", TimeSpan.FromMinutes(10)).Contains("Deadline: 10 minutes") && CodeStepOut.Deadline(TimeSpan.FromSeconds(120)) == "2 minutes",
            "§14 the run-outside approval shows the real time limit too");

        // §12: unattended runs answer their own questions and remember a refusal for the run.
        var alone = Fresh("alone", new() { ["a.txt"] = "a\n" });
        var aloneModel = new StepModel((_, step) => step switch
        {
            0 => Tool("ask_user", new { question = "Which colour?", options = new[] { "red", "blue" } }),
            1 => Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "echo one" } }),
            2 => Tool("run_command", new { executable = "cmd", arguments = new[] { "/c", "echo one" } }),
            _ => Done("I assumed blue, and the command was refused.")
        });
        int asked = 0;
        await new CodeEngine(store, aloneModel, (_, _) => { asked++; return Task.FromResult(false); }, () => { }) { Unattended = true }.Run(alone, "Pick a colour and run echo.", default);
        var answer = alone.Messages.FirstOrDefault(m => m.Content.Contains(CodeAsks.NobodyToAsk, StringComparison.Ordinal));
        check(CodeAsks.NobodyToAsk == "No one can answer during this run; decide yourself and say what you assumed." && answer != null && alone.Ask == null && alone.State == "Completed" &&
            alone.Turns.Last().Text == "I assumed blue, and the command was refused.", "§12 an unattended run answers ask_user with the standard reply and carries on: " + alone.State);
        check(asked == 1, "§12 a refused approval is remembered for the run, so the same command is not asked about again: asked " + asked);
        var attended = Fresh("attended", new() { ["a.txt"] = "a\n" });
        await new CodeEngine(store, new StepModel((_, step) => Tool("ask_user", new { question = "Which colour?" })), (_, _) => Task.FromResult(true), () => { }).Run(attended, "Pick a colour.", default);
        check(attended.State == "Waiting for input" && attended.Ask != null, "§12 with someone watching, ask_user still waits for the user");

        // §7: a steering message joins the conversation before the next model call, without cancelling the run.
        var steer = Fresh("steer", new() { ["a.txt"] = "a\n" });
        CodeEngine? steerEngine = null;
        var steerModel = new StepModel((messages, step) =>
        {
            if (step == 0) { steerEngine!.SendWhileRunning(steer, "Also mention b.", true); return Tool("read_file", new { path = "a.txt" }); }
            return Done(messages.Any(m => m.Content == CodeEngine.SteerLead + "Also mention b.") ? "a.txt says a; and b." : "a.txt says a.");
        });
        steerEngine = new CodeEngine(store, steerModel, (_, _) => Task.FromResult(true), () => { });
        await steerEngine.Run(steer, "What does a.txt say?", default);
        check(steer.State == "Completed" && steer.Turns.Last().Text == "a.txt says a; and b." && steer.Activities.Single(a => a.Tool == "read_file").State == "Completed" &&
            steer.Turns.Count(t => t.Role == "user") == 1 && steer.Turns.First(t => t.Role == "user").Steering?.SequenceEqual(["Also mention b."]) == true,
            "§7 steering is added before the next model call and nothing is cancelled: " + steer.State + " · " + steer.Turns.Last().Text);

        // §8: no time limit by default; waiting for the user never counts; a set limit pauses work.
        var settingsRoot = Path.Combine(root, "settings"); Directory.CreateDirectory(settingsRoot);
        check(CodeLoopSettings.Read(settingsRoot) is { TimeLimit: null, ProveChanges: false } && CodeLoopSettings.Words(null) == "No time limit" && CodeLoopSettings.Words(TimeSpan.FromMinutes(20)) == "A request pauses after 20 min",
            "§8 and §2 there is no time limit and no test proof by default");
        CodeLoopSettings.TimeCommand("45", settingsRoot); CodeLoopSettings.ProveCommand("on", settingsRoot);
        check(CodeLoopSettings.Read(settingsRoot) is { TimeLimit.TotalMinutes: 45, ProveChanges: true } && CodeLoopSettings.TimeCommand("off", settingsRoot).StartsWith("Time limit: none", StringComparison.Ordinal) &&
            CodeLoopSettings.Read(settingsRoot).TimeLimit == null, "§8 /timelimit and /prove set the saved settings");
        check(new CodeEngine(store, plainModel, (_, _) => Task.FromResult(true), () => { }).TimeLimit == null, "§8 an engine has no time limit unless one is set");
        var waits = Fresh("waits", new() { ["a.txt"] = "a\n" });
        await new CodeEngine(store, new StepModel((_, step) => step == 0 ? Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "echo ok" } }) : Done("Ran it after the approval.")),
            async (_, _) => { await Task.Delay(3500); return true; }, () => { }) { TimeLimit = TimeSpan.FromSeconds(2) }.Run(waits, "Run echo.", default);
        check(waits.State == "Completed", "§8 time spent waiting for an approval does not count toward the limit: " + waits.State + " · " + waits.Detail);
        var slow = Fresh("slow", new() { ["a.txt"] = "a\n" }, "ask");
        await new CodeEngine(store, new StepModel(async (_, _, ct) => { await Task.Delay(4000, ct); return Done("late"); }), (_, _) => Task.FromResult(true), () => { }) { TimeLimit = TimeSpan.FromSeconds(1) }
            .Run(slow, "Say hi.", default);
        check(slow.State == "Stopped" && slow.Ending?.Code == CodeRunEnding.TimeLimit && slow.Detail.Contains("1-second time limit"), "§8 a set limit pauses the request with its real length: " + slow.Detail);

        // §9: what the model read carries across requests; a file changed outside its tools is forgotten.
        var reads = Fresh("reads", new() { ["a.txt"] = "one\n", ["b.txt"] = "two\n" });
        var readEngine = new CodeEngine(store, new StepModel((_, step) => step == 0 ? Tool("read_file", new { path = "a.txt" }) with { More = [Tool("read_file", new { path = "b.txt" })] } : Done("Read both.")), (_, _) => Task.FromResult(true), () => { });
        await readEngine.Run(reads, "Read a and b.", default);
        File.WriteAllText(Path.Combine(reads.Workspace, "b.txt"), "changed outside\n");
        var reloaded = store.Find(reads.Id)!;
        // As after a restart: only what the session saved on disk is left of what the model read.
        ((System.Collections.IDictionary)typeof(CodeSession).GetProperty("Seen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(reloaded)!).Clear();
        await new CodeEngine(store, new StepModel((_, step) => step switch
        {
            0 => Tool("write_file", new { path = "a.txt", content = "ONE\n" }),
            1 => Tool("write_file", new { path = "b.txt", content = "TWO\n" }),
            _ => Done("Wrote a; b changed, so I left it.")
        }), (_, _) => Task.FromResult(true), () => { }).Run(reloaded, "Uppercase both.", default);
        var writes = reloaded.Activities.Where(a => a.Tool == "write_file").ToArray();
        check(reloaded.SeenFiles?.ContainsKey("a.txt") == true && writes.Length == 2 && writes[^2].State == "Completed" && File.ReadAllText(Path.Combine(reads.Workspace, "a.txt")) == "ONE\n",
            "§9 a file read in an earlier request (and kept across a reload) may be written without reading it again");
        check(writes[^1].State != "Completed" && File.ReadAllText(Path.Combine(reads.Workspace, "b.txt")) == "changed outside\n" && writes[^1].Result.Contains("in this session"),
            "§9 a file that changed outside the model's tools is forgotten and is not overwritten unread");

        // §3: the system message stays the same for the session; per-request context leads the request's user message.
        var ctx = Fresh("context", new() { ["a.txt"] = "a\n" }, "ask");
        var ctxModel = new StepModel((_, _) => Done("Done."));
        var ctxEngine = new CodeEngine(store, ctxModel, (_, _) => Task.FromResult(true), () => { });
        await ctxEngine.Run(ctx, "First question.", default);
        await ctxEngine.Run(ctx, "Second question.", default);
        CodeAccess.Apply(ctx, CodePermission.WorkspaceEdits);
        await ctxEngine.Run(ctx, "Second request.", default);
        var requests = ctx.Messages.Where(m => m.Role == "user" && CodeProtocol.IsRequest(m.Content)).Skip(1).ToArray();
        string Fixed(string system) => CodeNativeProtocol.Project(new CodeMessage[] { new("system", system) })[0].Content;
        check(ctxModel.Systems.Count == 3 && ctxModel.Systems[0] == ctxModel.Systems[1] && Fixed(ctxModel.Systems[1]) == Fixed(ctxModel.Systems[2]),
            "§3 the system message is identical across requests; a new access level changes only the tools offered");
        check(requests.Length == 2 && requests.All(r => r.Content.StartsWith("{\"context\":", StringComparison.Ordinal)) && requests[0].Content.Contains("Access level: Plan") &&
            requests[1].Content.Contains("Access level: Edit") && requests[1].Content.Contains("a.txt") && !ctxModel.Systems[0].Contains("Workspace files (bounded)"),
            "§3 the access level and file listing travel at the start of each request's message");
        check(CodeAcceptance.SubstantiveRequest(ctx.Messages) == "Second request.", "§3 earlier requests are still found under the context");

        // §5 and §4: native mode describes tools once, results are plain, sampling is the model's own.
        var projected = CodeNativeProtocol.Project(new CodeMessage[] { new("system", ctxModel.Systems[0]), new("user", "{\"request\":\"x\"}") });
        check(!projected[0].Content.Contains("\n" + CodeEngine.ToolsHeading) && projected[0].Content.Contains(CodeEngine.InstructionsHeading), "§5 native mode leaves the text tool guide out of the system message");
        check(!ctxModel.Systems[0].Contains("LPAC") && !ctxModel.Systems[0].Contains("browser acceptance checks"), "§5 sandbox and browser-check text are not in the system message");
        check(CodeNativeProtocol.Receipt(CodeProtocol.ToolReceipt("run_command", Guid.NewGuid(), "Completed", "exit 0\nok")) == "exit 0\nok" &&
            CodeNativeProtocol.Receipt(CodeProtocol.ToolReceipt("read_file", Guid.NewGuid(), "Denied", "No.")) == "Denied: No.", "§5 a tool result is the plain result, with the exit code for commands");
        var native = CodeNativeProtocol.Options(new ChatServerInfo(true, true, 4096, 4096, false, "") { NativeTools = true }, "default");
        var json = CodeNativeProtocol.Options(new ChatServerInfo(true, true, 4096, 4096, false, ""), "default");
        check(native.ToolDefinitions.HasValue && native.Temperature == null && native.TopP == null && native.TopK == null && json.Temperature == null,
            "§4 Mason forces no temperature, top_p or top_k on either path");

        // §6: no length refusals.
        var longText = new string('x', 5000);
        check(CodeAsks.ReadQuestion(JsonSerializer.SerializeToElement(new { question = longText, options = new[] { new string('o', 200), "b" } })).Text.Length == 5000 &&
            CodeStepOut.Wanted(JsonSerializer.SerializeToElement(new { outside_sandbox = true, reason = new string('r', 600) }), CodePermission.Auto) &&
            !CodeSchema.Action().GetRawText().Contains("\"maxLength\":1600") && !CodeSchema.Action().GetRawText().Contains("\"maxLength\":300"),
            "§6 questions, options, reasons and answers are never refused for their length");

        // §2: the handback words and the test-command pattern match macOS and Linux.
        check(CodeEngine.HandBack(["a", "b"]) == "Mason checked your work and found this:\n\na\n\nb\n\nFix what is real, then answer again.", "§2 Mason's findings go back in one message with the shared words");
        check(CodeEngine.IsTestCommand("dotnet test --filter X") && CodeEngine.IsTestCommand("npm test") && CodeEngine.IsTestCommand("python -m pytest -q") && !CodeEngine.IsTestCommand("dir tests"),
            "§2 a test run is recognised as test runners are usually started");
        check(CodeLoopSettings.ProveTitle == "Prove changes with tests", "§2 the setting is named Prove changes with tests");

        // §10: the commit message comes from the answer and the file list; only the run's files, in Mason's versions.
        check(CodeChangeDecisions.CommitMessage("I've added a dark theme toggle to the header. It saves the choice.", ["src/app.css", "src/theme.js"], ["src/theme.js"]) ==
            "Added a dark theme toggle to the header\n\nChanged by Mason:\n- src/app.css\n- src/theme.js" &&
            CodeChangeDecisions.CommitMessage("Done.", ["src/app.css", "src/theme.js"], ["src/theme.js"]).StartsWith("Update app.css; add theme.js\n\n", StringComparison.Ordinal),
            "§10 the commit message is the answer's first sentence, or the files it changed");
        var repo = Fresh("commit", new() { ["a.txt"] = "a\n", ["b.txt"] = "b\n" });
        static string Git(string folder, params string[] args)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!; var output = process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd(); process.WaitForExit(); return output;
        }
        Git(repo.Workspace, "init", "-q"); Git(repo.Workspace, "config", "user.name", "Check"); Git(repo.Workspace, "config", "user.email", "check@localhost");
        Git(repo.Workspace, "config", "commit.gpgsign", "false"); Git(repo.Workspace, "config", "core.autocrlf", "false"); Git(repo.Workspace, "add", "-A"); Git(repo.Workspace, "commit", "-qm", "start");
        repo.CommitAfterRun = true;
        string Mutate() { File.WriteAllText(Path.Combine(repo.Workspace, "b.txt"), "user edit\n"); return "Uppercased a.txt and added c.txt."; }
        await new CodeEngine(store, new StepModel((_, step) => step switch
        {
            0 => Tool("read_file", new { path = "a.txt" }),
            1 => Tool("write_file", new { path = "c.txt", content = "c\n" }),
            2 => Tool("edit_file", new { path = "a.txt", old_text = "a", new_text = "A" }),
            _ => Done(Mutate())
        }), (_, _) => Task.FromResult(true), () => { }).Run(repo, "Uppercase a and add c.", default);
        var committed = Git(repo.Workspace, "show", "--name-only", "--format=%B", "HEAD").ReplaceLineEndings("\n");
        check(committed.StartsWith("Uppercased a.txt and added c.txt\n\nChanged by Mason:\n", StringComparison.Ordinal) && committed.Contains("- a.txt") && committed.Contains("- c.txt") && !committed.Contains("b.txt") &&
            Git(repo.Workspace, "status", "--porcelain").Trim() == "M b.txt", "§10 the commit holds only the run's files, with the message from its answer; the user's edit stays uncommitted: " + committed.ReplaceLineEndings(" | ") + " · " + repo.Activities.LastOrDefault()?.Result);

        // §10: a file a command changed is part of the commit; the user's edit made outside any command still is not.
        var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        await new CodeEngine(store, new StepModel((_, step) => step switch
        {
            0 => Tool("run_command", new { executable = cmdExe, arguments = new[] { "/d", "/c", "echo generated>made.txt" }, directory = "." }),
            _ => Done("Generated made.txt with a command.")
        }), (_, _) => Task.FromResult(true), () => { }).Run(repo, "Generate made.txt with a command.", default);
        var byCommand = Git(repo.Workspace, "show", "--name-only", "--format=%B", "HEAD").ReplaceLineEndings("\n");
        check(byCommand.StartsWith("Generated made.txt with a command\n", StringComparison.Ordinal) && byCommand.Contains("- made.txt") && !byCommand.Contains("b.txt") &&
            Git(repo.Workspace, "status", "--porcelain").Trim() == "M b.txt",
            "§10 a file a command made is committed with the run; the user's edit stays out: " + byCommand.ReplaceLineEndings(" | ") + " · " + repo.Activities.LastOrDefault()?.Result);

        // §9: in a Git repository a snapshot is git status plus HEAD's version of each listed file, not a walk of the tree.
        var big = Fresh("snapshots", Enumerable.Range(0, 300).ToDictionary(i => "src/file" + i + ".txt", i => "line " + i + "\n"));
        File.WriteAllText(Path.Combine(big.Workspace, ".gitignore"), "build/\n");
        Git(big.Workspace, "init", "-q"); Git(big.Workspace, "config", "user.name", "Check"); Git(big.Workspace, "config", "user.email", "check@localhost");
        Git(big.Workspace, "config", "commit.gpgsign", "false"); Git(big.Workspace, "config", "core.autocrlf", "false"); Git(big.Workspace, "add", "-A"); Git(big.Workspace, "commit", "-qm", "start");
        File.WriteAllText(Path.Combine(big.Workspace, "src", "file1.txt"), "user edit\n");
        Directory.CreateDirectory(Path.Combine(big.Workspace, "build")); File.WriteAllText(Path.Combine(big.Workspace, "build", "out.txt"), "ignored");
        var gitFirst = CodeSnapshots.Capture(store.SettingsRoot, big.Workspace);
        check(gitFirst.Git && gitFirst.Files.Select(f => f.Path).SequenceEqual(["src/file1.txt"]) && gitFirst.Files[0].Base != null,
            "§9 a Git snapshot lists only what git status lists, with HEAD's version beside it: " + string.Join(", ", gitFirst.Files.Select(f => f.Path)));
        File.WriteAllText(Path.Combine(big.Workspace, "src", "file2.txt"), "run edit\n");
        File.Delete(Path.Combine(big.Workspace, "src", "file3.txt"));
        File.WriteAllText(Path.Combine(big.Workspace, "src", "new.txt"), "new\n");
        var gitSecond = CodeSnapshots.Capture(store.SettingsRoot, big.Workspace);
        var gitPlan = CodeSnapshots.Plan(store.SettingsRoot, big.Workspace, gitSecond.Id, gitFirst.Id);
        check(gitPlan.Select(c => c.Path).SequenceEqual(["src/file2.txt", "src/file3.txt", "src/new.txt"]) && gitPlan.All(c => !c.Conflict),
            "§9 undo between two Git snapshots finds a changed, a deleted and a new file, and leaves the user's earlier edit alone: " + string.Join(", ", gitPlan.Select(c => c.Path)));
        var undone = CodeSnapshots.Restore(store.SettingsRoot, big.Workspace, gitSecond.Id, gitFirst.Id);
        check(undone.Restored == 1 && undone.Created == 1 && undone.Deleted == 1 &&
            File.ReadAllText(Path.Combine(big.Workspace, "src", "file2.txt")) == "line 2\n" && File.ReadAllText(Path.Combine(big.Workspace, "src", "file3.txt")) == "line 3\n" &&
            !File.Exists(Path.Combine(big.Workspace, "src", "new.txt")) && File.ReadAllText(Path.Combine(big.Workspace, "src", "file1.txt")) == "user edit\n",
            "§9 undo puts back HEAD's versions from the Git snapshot and removes the new file");
        var plainFolder = Fresh("snapshots-plain", new() { ["one.txt"] = "1", ["two.txt"] = "2" });
        var walked = CodeSnapshots.Capture(store.SettingsRoot, plainFolder.Workspace);
        check(!walked.Git && walked.Files.Length == 2, "§9 outside a repository the folder is still walked");

        // §4: a server that declares nothing about tool calls gets tools[]; when it rejects them, the JSON format is used.
        var rejecting = new RejectingTools();
        var adapter = new CodeLocalModel(new AiEndpointProfile { Model = "plain-server", Endpoint = "http://127.0.0.1:18141" }, "", "default", _ => { }, () => new LocalAiClient(rejecting));
        var said = await adapter.Next([new("system", CodeProtocol.Instructions), new("user", "{\"request\":\"Say hi.\"}")], _ => { }, default);
        check(rejecting.WithTools == 1 && rejecting.WithoutTools == 1 && said.Tool == null && said.Message == "Hi.",
            "§4 tools[] goes to every server; a rejection of tools falls back to the JSON format: " + rejecting.WithTools + " with tools, " + rejecting.WithoutTools + " without");
        _ = await adapter.Next([new("system", CodeProtocol.Instructions), new("user", "{\"request\":\"Say hi.\"}")], _ => { }, default);
        check(rejecting.WithTools == 1 && rejecting.WithoutTools == 2, "§4 the rejection is remembered for that server and model");
    }

    sealed class RejectingTools : System.Net.Http.HttpMessageHandler
    {
        public int WithTools, WithoutTools;
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            bool tools = false;
            if (request.Content != null) { using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)); tools = json.RootElement.TryGetProperty("tools", out _); }
            if (path == "/v1/chat/completions")
            {
                if (tools) { WithTools++; return new(System.Net.HttpStatusCode.BadRequest) { Content = new System.Net.Http.StringContent("{\"error\":\"tools are not supported by this template\"}", System.Text.Encoding.UTF8, "application/json") }; }
                WithoutTools++;
                var action = JsonSerializer.Serialize(new { version = 1, message = "Hi.", tool = (object?)null });
                var stream = "data: " + JsonSerializer.Serialize(new { model = "plain-server", choices = new[] { new { index = 0, delta = new { content = action }, finish_reason = (string?)null } } }) +
                    "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return new(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(stream, System.Text.Encoding.UTF8, "text/event-stream") };
            }
            var body = path switch
            {
                "/v1/models" => "{\"data\":[{\"id\":\"plain-server\"}]}",
                "/props" => "{\"build_info\":\"fixture\",\"chat_template\":\"plain\",\"default_generation_settings\":{\"n_ctx\":32768}}",
                "/apply-template" => "{\"prompt\":\"fixture prompt\"}",
                "/tokenize" => "{\"tokens\":[1,2,3,4]}",
                _ => throw new Exception("Unexpected path: " + path)
            };
            return new(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
