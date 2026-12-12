using Mason;
using Mason.Code;
using System.Net;
using System.Text.Json;

static class AuditChecks
{
    // Opt in to timing measurements. The regular suite only asserts correctness.
    public static void Benchmark()
    {
        var root = Directory.CreateTempSubdirectory("mason-journal-bench-");
        try
        {
            using var store = new CodeStore(Path.Combine(root.FullName, "profile"));
            var session = store.New(root.CreateSubdirectory("project").FullName);
            foreach (int size in new[] { 1, 32, 256, 512 })
            {
                session.Activities.Clear();
                for (int i = 0; i < size; i++)
                    session.Activities.Add(new() { Tool = "read_file", State = "Completed", Result = new string('x', 16384) });
                session.Messages.Clear();
                session.Messages.AddRange(session.Activities.Select(a => new CodeMessage("tool", a.Result)));
                session.Checkpoints.Clear();
                var checkpoint = new CodeCheckpoint { ThroughMessages = size, SourceHash = CodeContext.Hash(session.Messages),
                    Model = "benchmark", Summary = "summary", SummaryHash = CodeContext.Hash("summary"), ContextTokens = 16384, Batches = 1 };
                session.Checkpoints.Add(checkpoint);
                if (CodeContext.Active(session) != checkpoint) throw new Exception("Invalid benchmark checkpoint");
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) _ = CodeContext.Hash(session.Messages.Take(size).ToArray());
                double rehashMs = watch.Elapsed.TotalMilliseconds / 10;
                watch.Restart();
                for (int i = 0; i < 100; i++) _ = CodeContext.Active(session);
                double activeMs = watch.Elapsed.TotalMilliseconds / 100;
                session.Messages.Clear();
                session.Checkpoints.Clear();
                store.BeginRun();
                var samples = new double[21];
                long bytes;
                try
                {
                    store.Save(session);
                    long baseline = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < samples.Length; i++)
                    {
                        long started = System.Diagnostics.Stopwatch.GetTimestamp();
                        store.Save(session);
                        samples[i] = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    }
                    bytes = (GC.GetAllocatedBytesForCurrentThread() - baseline) / samples.Length;
                }
                finally { store.EndRun(session); }
                Array.Sort(samples);
                Console.WriteLine(JsonSerializer.Serialize(new { results = size, medianMs = samples[10], p95Ms = samples[19], bytesPerSave = bytes, rehashMs, activeMs }));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    sealed class Counter : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("""{"model":"fixture","prompt_tokens":17,"context_tokens":4096,"output_context_tokens":null}""")
            });
        }
    }

    sealed class Model(params CodeAction[] steps) : ICodeModel, ICodeChangeReviewer
    {
        int step;
        public ReviewSource[] Reviewed = [];
        public bool FailReview;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> update, CancellationToken ct)
        {
            Offered = messages.FirstOrDefault(m => m.AvailableTools != null)?.AvailableTools?.ToArray() ?? [];
            return Task.FromResult(steps[step++]);
        }
        public string[] Offered = [];
        public Task<ReviewFinding[]> ReviewChanges(string request, IReadOnlyList<ReviewSource> sources, CancellationToken ct)
        {
            Reviewed = sources.ToArray();
            if (FailReview) throw new IOException("review offline");
            return Task.FromResult(Array.Empty<ReviewFinding>());
        }
    }

    public static async Task Run(string root, Action<bool,string> check)
    {
        root = Directory.CreateDirectory(Path.Combine(root, "audit")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(root, "files")).FullName;
        var tree = Directory.CreateDirectory(Path.Combine(root, "inventory", "src"));
        foreach (var file in new[] { "z.txt", "a.txt", ".env", "m.txt" })
            File.WriteAllText(Path.Combine(tree.FullName, file), "");
        var inventory = new CodeWorkspace(tree.Parent!.FullName);
        var first = inventory.Files("src", 2);
        check(first.Truncated && first.Files.SequenceEqual(["src/a.txt", "src/m.txt"]) && !inventory.Files("src", 3).Truncated,
            "Nested inventories preserve order and count only visible files toward truncation");
        var profile = Path.Combine(root, "profile");
        var content = string.Concat(Enumerable.Repeat("test \t\n \U0001F43B \" < > ", 1000));
        Guid id;
        using (var journal = new CodeStore(profile))
        {
            var session = journal.New(workspace);
            id = session.Id;
            var file = Path.Combine(profile, "code-sessions", id.ToString("N") + ".json");
            var old = File.ReadAllText(file);
            using (File.Open(file + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var other = journal.New(workspace);
                journal.BeginRun();
                journal.BeginRun();
                session.Detail = "must survive retry";
                journal.Save(session);
                journal.Save(other);
                journal.EndRun(other);
                check(other.SaveWarning == null, "A different session can finish while a save is failing");
                bool failed = false;
                try { journal.EndRun(session); } catch (IOException) { failed = true; }
                check(failed && session.SaveWarning != null && File.ReadAllText(file) == old, "A locked file fails EndRun and preserves the previous journal");
            }
            session.Messages.Add(new("user", content));
            session.Activities.Add(new() { Tool = "read_file", Result = content });
            journal.BeginRun();
            journal.Save(session);
            session.Detail = "latest";
            journal.Save(session);
            journal.EndRun();
        }
        using var store = new CodeStore(profile);
        var restored = store.Find(id)!;
        check(restored.Detail == "latest" && restored.Messages.Single().Content == content && restored.Activities.Single().Result == content,
            "A newer revision supersedes the failed save and large escaped Unicode strings survive restart");
        bool scorerFailed = false;
        try { await ModelTestScorer.Passing(workspace, [], default, _ => throw new IOException("test browser offline")); }
        catch (InvalidOperationException ex) when (ex.InnerException?.Message == "test browser offline") { scorerFailed = true; }
        check(scorerFailed, "A browser launch failure cannot produce a zero model score");

        var map = new CodeRepositoryMap(new CodeWorkspace(workspace));
        var listing = new CodeFiles(["src/config.json", "src/anotherconfig.json"], false);
        var locations = map.PromptContext("Change config.json for the build_task", 16384, default, listing);
        check(locations.Contains("src/config.json") && !locations.Contains("anotherconfig"),
            "Mixed symbol and file requests keep the exact nested filename only");
        var history = new CodeSession { Workspace = workspace };
        history.Messages.Add(new CodeMessage("tool", "result"));
        var prefix = new CodeCheckpoint { ThroughMessages = 1, SourceHash = CodeContext.Hash(history.Messages),
            Model = "test", Summary = "summary", SummaryHash = CodeContext.Hash("summary"), ContextTokens = 16384, Batches = 1 };
        history.Checkpoints.Add(prefix);
        check(CodeContext.Active(history) == prefix, "An unchanged transcript validates");
        history.Messages.Add(new CodeMessage("tool", "more"));
        check(CodeContext.Active(history) == prefix, "New messages preserve a validated checkpoint");
        history.Messages[0] = history.Messages[0] with { Content = "different" };
        check(CodeContext.Active(history) == null, "Replacement of an archived message invalidates the cached hash");
        string[] images = ["before"];
        history.Messages[0] = history.Messages[0] with { Images = images };
        prefix.SourceHash = CodeContext.Hash(history.Messages.Take(1).ToArray());
        check(CodeContext.Active(history) == prefix, "An image-bearing transcript validates");
        images[0] = "after";
        check(CodeContext.Active(history) == null, "Mutation inside an image list invalidates the checkpoint");

        var counter = new Counter();
        using var client = new LocalAiClient(counter);
        var endpoint = new AiEndpointProfile { Endpoint = "http://127.0.0.1:12345", Model = "fixture" };
        var server = new ChatServerInfo(false, true, 4096, 4096, false, "", true, true);
        var options = new ChatGenerationOptions();
        AiMessage[] messages = [new("user", "go")];
        await client.MeasureChat(endpoint, "", messages, options, server, default);
        await client.PlanChat(endpoint, "", messages, 100, options, server, default);
        check(counter.Calls == 1, "Managed planning reuses the exact measured request");
        messages[0] = new("user", "correction");
        await client.MeasureChat(endpoint, "", messages, options, server, default);
        await client.MeasureChat(endpoint, "", messages, options, server with { }, default);
        check(counter.Calls == 3, "A late message and a new server identity both require new counts");

        static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
        static CodeAction Done() => new("All done.", null, default);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        void Workflow(string command) => File.WriteAllText(Path.Combine(workspace, "mason.workflows.json"),
            JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new {
                executable = cmd, arguments = new[] { "/d", "/c", command }, beforeVerify = true } } }));
        async Task<CodeSession> RunModel(Model model, bool review = false)
        {
            var run = store.New(workspace);
            run.Mode = "build"; run.Permission = CodePermission.Auto; run.CommitAfterRun = true;
            if (review) run.ReviewerModel = Guid.NewGuid();
            await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => {}).Run(run, "Make the requested change.", default);
            return run;
        }
        var malformed = await RunModel(new Model(Tool("create_file", new { path="broken.json", content="{" }), Done(), Done()));
        check(malformed.Verification == "Invalid JSON after editing: broken.json" &&
            !malformed.Activities.Any(a => a.Tool == "commit_run"), "Invalid JSON gets a repair opportunity and prevents automatic commits");
        Workflow("exit 1");
        var failedRun = await RunModel(new Model(Tool("create_file", new { path="unverified.txt", content="x" }), Done(), Done()));
        check(failedRun.State == "Completed" && failedRun.Verification?.Contains("failed") == true &&
            !failedRun.Activities.Any(a => a.Tool == "commit_run") && failedRun.Activities.Count(a => a.Tool == "workflow_before_verify") == 1,
            "A confident answer cannot auto-commit a failed workflow. " + failedRun.Detail + " " + failedRun.Verification);
        Workflow("if not exist fixed.txt exit 1");
        var repaired = await RunModel(new Model(Done(), Tool("create_file", new { path="fixed.txt", content="fixed" }), Done()));
        check(repaired.Verification == "Project verification passed" &&
            repaired.Activities.Count(a => a.Tool == "workflow_before_verify") == 2,
            "A repair gets fresh verification without another hand-back. " + repaired.Detail + " " + repaired.Verification);
        check(repaired.Turns.First().VerifiedSnapshot != null, "The verification result names the checked snapshot");
        Workflow("echo changed>during-check.txt");
        var stale = await RunModel(new Model(Tool("create_file", new { path="stale.txt", content="x" }), Done(), Done()));
        check(stale.Verification?.Contains("stale") == true && stale.Activities.All(a => a.Tool != "commit_run"),
            "A workflow that changes the checked revision leaves the automatic commit on hold");
        Workflow("exit 0");
        var git = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = workspace, CreateNoWindow = true };
        git.ArgumentList.Add("init"); git.ArgumentList.Add("-q");
        using (var process = System.Diagnostics.Process.Start(git)!) await process.WaitForExitAsync();
        var generator = new Model(Tool("run_command", new { executable=cmd, arguments=new[] { "/d","/c","echo hello>generated.py" } }), Done());
        var generated = await RunModel(generator, true);
        check(generator.Reviewed is [{ Path:"generated.py", Before:null }] && generated.ReviewStatus == "Reviewed 1 file",
            "The reviewer sees a command-only source change. " + generated.Detail + " " + generated.ReviewStatus);
        check(generated.Turns.First().CommandPaths is ["generated.py"], "The run summary includes the command-only file");
        var blocked = store.New(workspace);
        blocked.Mode = "build"; blocked.Permission = CodePermission.Auto;
        await new CodeEngine(store, new Model(Tool("run_command", new { executable=cmd, arguments=new[] { "/c","exit 0" } }), Done()),
            (_, _) => Task.FromResult(false), () => {}) { Unattended = true }.Run(blocked, "Run a command", default);
        check(blocked.Activities.Any(a => a.State == "Denied" && a.Result.Contains("unattended")),
            "An unanswered unattended approval is never attributed to the user");
        var edits = store.New(workspace);
        edits.Mode = "build"; edits.Permission = CodePermission.WorkspaceEdits;
        var fileModel = new Model(Done());
        await new CodeEngine(store, fileModel, (_, _) => Task.FromResult(false), () => {}) { Unattended = true }.Run(edits, "Check it", default);
        check(!fileModel.Offered.Contains("run_command") && fileModel.Offered.Contains("read_file"),
            "Edits-only unattended runs offer file tools and omit commands without an approval path");
        var offline = new Model(Tool("create_file", new { path="other.py", content="x = 1" }), Done()) { FailReview = true };
        var unavailable = await RunModel(offline, true);
        check(unavailable.ReviewStatus == "Independent review unavailable", "An unavailable reviewer is distinct from a clean review");
    }
}
