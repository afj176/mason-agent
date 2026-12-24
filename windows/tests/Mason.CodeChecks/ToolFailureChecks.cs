using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using Microsoft.Win32.SafeHandles;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §7 and §25: whatever a tool runs into is that tool's result, with the output so
/// far, and the run goes on. Only Stop, a limit or a problem in Mason itself ends a run.</summary>
static class ToolFailureChecks
{
    static string Json(object value) => JsonSerializer.Serialize(value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetCompressedFileSize(string path, out uint high);

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "tool-failure"); Directory.CreateDirectory(root);
        var profile = Path.Combine(root, "profile");
        using var store = new CodeStore(profile);
        int runs = 0;
        CodeSession Fresh(CodePermission level = CodePermission.Auto)
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder);
            var session = store.New(folder); session.Permission = level; session.Mode = "build"; session.Shell = CodeShellKind.CommandPrompt; session.ShellExecutable = CodeShells.Find(CodeShellKind.CommandPrompt); return session;
        }
        CodeEngine Engine(ICodeModel model) => new(store, model, (_, _) => Task.FromResult(true), () => { });
        // The calls, one reply each, then an answer. What came of each call is in the session's activities.
        async Task<CodeSession> Work(CodeSession session, params (string, string)[] calls)
        {
            var server = new ScriptedModelServer((_, turn) => turn < calls.Length ? Calls("tool_calls", calls[turn]) : Words("Done."));
            await Engine(server.Coder()).Run(session, "Do it.", default); return session;
        }
        static CodeActivity Last(CodeSession session, string tool) => session.Activities.Last(a => a.Tool == tool);
        void WentOn(CodeSession session, string what) => check(session.State == "Completed" && session.Turns.Last().Text == "Done.", what + ": the run goes on to its answer (" + session.State + ", " + session.Detail + ")");

        // ── commands ─────────────────────────────────────────────────────────────────────────
        var slow = await Work(Fresh(), Call("run_command", new { command = "echo started& ping -n 30 127.0.0.1 >nul", timeout_seconds = 1 }));
        var stopped = Last(slow, "run_command");
        check(stopped.State == "Failed" && stopped.Result.Contains("started") && slow.Messages.Any(m => m.Content.Contains("[Stopped: the command exceeded 1 seconds.]") && m.Content.Contains("started")), "a command over its time limit is a failed step with what it printed until then");
        check(CodeScenes.Command(stopped).ExitCode == null && stopped.ExitCode == null && !slow.Messages.Any(m => m.Content.Contains("exit -1")), "it shows no exit code, and the model reads none: Mason stopped it");
        WentOn(slow, "a command over its limit");

        var flow = Fresh(); File.WriteAllText(Path.Combine(flow.Workspace, "mason.workflows.json"), Json(new { version = 1, workflows = new { wait = new { executable = "cmd", arguments = new[] { "/c", "echo building& ping -n 30 127.0.0.1 >nul" } } } }));
        var limit = CodeRunServices.WorkflowLimit; CodeRunServices.WorkflowLimit = TimeSpan.FromSeconds(1);
        try { await Work(flow, Call("enable_tools", new { group = "workflows" }), Call("run_workflow", new { name = "wait" })); } finally { CodeRunServices.WorkflowLimit = limit; }
        check(Last(flow, "run_workflow") is { State: "Failed" } late && late.Result.Contains("building") && late.Result.Contains("[Stopped: the command exceeded 1 seconds.]"), "a workflow over its time limit is a failed step with its output");
        WentOn(flow, "a workflow over its limit");

        var many = await Work(Fresh(), Call("run_command", new { command = "echo first line& (for /L %i in (1,1,9000) do @echo line %i of a very long output that goes on and on)& echo last line& exit 3" }));
        var printed = Last(many, "run_command"); var text = CodeScenes.Command(printed).Output;
        check(printed is { State: "Completed", ExitCode: 3 } && text.StartsWith("first line", StringComparison.Ordinal) && text.TrimEnd().EndsWith("last line", StringComparison.Ordinal) && text.Contains(" KiB omitted …]") && text.Length < 70_000,
            "a command that prints a lot runs to its own end; the first and last 32 KiB are kept with a line that says how much is left out");
        WentOn(many, "a command with a lot of output");

        var command = CodeCommand.ResolveExecutable("cmd.exe", root);
        File.WriteAllText(Path.Combine(root, "utf8.txt"), "déjà vu → ß\r\n", new UTF8Encoding(false));
        var letters = await CodeCommand.Run(command, ["/d", "/c", "echo é ü ß ä ö& type utf8.txt& echo ñ"], root, default);
        check(letters.Output.ReplaceLineEndings("\n") == "é ü ß ä ö\ndéjà vu → ß\nñ\n", "Command Prompt's letters arrive as they are, next to a program that writes UTF-8: " + letters.Output.ReplaceLineEndings(" "));
        check(CodeCommandOutput.Text("\u00a9 déjà"u8[1..], CodeCommandOutput.Cut.Start) == " déjà" && CodeCommandOutput.Text("déjà"u8[..^1], CodeCommandOutput.Cut.End) == "déj", "a letter cut in half where the output was split is left out");
        check((await CodeCommand.Run(command, ["/d", "/c", "exit 0"], root, default)) is { ExitCode: 0, Output: "", TimedOut: false }, "a silent command is as before");
        check(await CodeHooks.Runner("echo waiting& ping -n 30 127.0.0.1 >nul", "{}", root, 1, default) == null, "a hook over its time limit still says so");

        var log = Path.Combine(root, "long.log");
        using (var file = File.OpenHandle(log, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var block = Encoding.ASCII.GetBytes(new string('m', (1 << 20) - 1) + "\n"); long freed = 0;
            RandomAccess.Write(file, "the start\n"u8, 0);
            bool goesOn = true;
            for (int i = 0; i < 64; i++) { RandomAccess.Write(file, block, 10 + (long)i * block.Length); goesOn &= CodeCommandOutput.Free(file, ref freed); }
            RandomAccess.Write(file, "the end\n"u8, RandomAccess.GetLength(file));
            long size = GetCompressedFileSize(log, out uint high) + ((long)high << 32);
            using var read = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var (ends, clipped) = await CodeCommand.ReadHeadAndTail(read, default);
            check(goesOn && size < 24L << 20 && clipped && ends.StartsWith("the start\n", StringComparison.Ordinal) && ends.EndsWith("the end\n", StringComparison.Ordinal), $"a program that never stops printing does not fill the disk: {size >> 20} MiB for 64 MiB");
        }

        // ── tools that wait in their group, and jobs ─────────────────────────────────────────
        var early = await Work(Fresh(), Call("poll_job", new { id = "x", wait_ms = 1 }), Call("start_terminal", new { executable = "cmd", arguments = new[] { "/c", "exit" }, directory = "." }), Call("run_workflow", new { name = "wait" }), Call("mcp_call", new { server = "x", tool = "y", arguments_json = "{}" }), Call("web_search", new { query = "x" }));
        foreach (var (tool, group) in new[] { ("poll_job", "jobs"), ("start_terminal", "jobs"), ("run_workflow", "workflows"), ("mcp_call", "mcp"), ("web_search", "web") })
            check(Last(early, tool) is { State: "Failed" } wait && wait.Result == $"Load the {group} tools first with enable_tools group {group}.", $"{tool} before its group is loaded says which group: " + Last(early, tool).Result);
        WentOn(early, "tools that wait in their group");
        var low = await Work(Fresh(CodePermission.WorkspaceEdits), Call("poll_job", new { id = "x", wait_ms = 1 }));
        check(Last(low, "poll_job") is { State: "Denied" } denied && denied.Result.Contains("needs the Auto access level"), "with a lower level it is still the level that is missing");

        var job = Fresh(); var asking = new ScriptedModelServer((body, turn) =>
        {
            var id = turn < 2 ? "" : body.GetProperty("messages").EnumerateArray().Select(m => System.Text.RegularExpressions.Regex.Match(m.GetProperty("content").ToString(), "\"id\":\"([0-9a-f]{32})\"")).Last(m => m.Success).Groups[1].Value;
            return turn switch
            {
                0 => Calls("tool_calls", Call("enable_tools", new { group = "jobs" })), 1 => Calls("tool_calls", Call("start_job", new { executable = "ping", arguments = new[] { "-n", "30", "127.0.0.1" }, directory = "." })),
                2 => Calls("tool_calls", Call("stop_job", new { id })), 3 => Calls("tool_calls", Call("poll_job", new { id, wait_ms = 100 })), _ => Words("Done.")
            };
        });
        await Engine(asking.Coder()).Run(job, "Do it.", default);
        check(Last(job, "stop_job") is { State: "Completed" } ended && ended.Result.Contains("\"state\":\"Stopped\"") && Last(job, "poll_job") is { State: "Completed" } polled && polled.Result.Contains("\"state\":\"Stopped\""),
            "a job the model stopped is a stopped job when it is read again: " + Last(job, "poll_job").Result);

        // ── servers ──────────────────────────────────────────────────────────────────────────
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var mock = new HttpListener(); mock.Prefixes.Add($"http://127.0.0.1:{port}/"); mock.Start();
        var serving = Serve(mock);
        CodeMcpRegistry.Save(profile, [new("down", "http://127.0.0.1:9/mcp", ["ask"]), new("broken", $"http://127.0.0.1:{port}/", ["ask", "hang"]) { TimeoutSeconds = 2 }]);
        CodeMcpNative.Forget();
        foreach (var (name, tool, said) in new[] { ("down", "ask", "down could not be reached"), ("broken", "ask", "the database is locked"), ("broken", "hang", "did not answer") })
        {
            var session = await Work(Fresh(), Call("enable_tools", new { group = "mcp" }), Call("mcp_call", new { server = name, tool, arguments_json = "{}" }));
            check(Last(session, "mcp_call") is { State: "Failed" } call && call.Result.Contains(said), $"an MCP server that is {name} ({tool}) is that call's result: " + Last(session, "mcp_call").Result);
            WentOn(session, $"MCP {name} {tool}");
        }
        CodeMcpRegistry.Save(profile, []); CodeMcpNative.Forget(); mock.Stop(); await serving;

        // ── pages ────────────────────────────────────────────────────────────────────────────
        var site = Fresh(CodePermission.WorkspaceEdits);
        File.WriteAllText(Path.Combine(site.Workspace, "index.html"), "<title>Home</title><h1>Home</h1><a href='about.html'>About</a><a href='far.html'>Far</a><a href='https://elsewhere.example/'>Away</a>");
        File.WriteAllText(Path.Combine(site.Workspace, "about.html"), "<title>About us</title><h1>About us</h1><p>Since 1998</p>");
        File.WriteAllText(Path.Combine(site.Workspace, "far.html"), "<title>Far</title><p>On the way</p><script>setTimeout(()=>location.href='about.html',400)</script>");
        File.WriteAllText(Path.Combine(site.Workspace, "strays.html"), "<title>Strays</title><p>Going</p><script>setTimeout(()=>location.href='https://elsewhere.example/',400)</script>");
        File.WriteAllText(Path.Combine(site.Workspace, "loop.html"), "<title>Loop</title><p>round</p><script>setTimeout(()=>location.reload(),5)</script>");
        var scope = new CodeWorkspace(site.Workspace);
        async Task<string> Visit(string page, params object[] steps) => CodePageCheck.Report(await CodePageCheck.Run(scope, page, CodePageCheck.ParseSteps(Json(steps)), default), page);
        var followed = await Visit("index.html", new { action = "click", text = "About" }, new { action = "expect_text", text = "Since 1998" });
        check(followed.StartsWith("PASSED") && followed.Contains("the page is now about.html") && followed.Contains("title: About us"), "a click that opens another page worked, and the next step reads the new page: " + followed.ReplaceLineEndings(" "));
        var moved = await Visit("far.html", new { action = "wait", ms = 900 }, new { action = "expect_heading", text = "About us" });
        check(moved.StartsWith("PASSED"), "a page that moves on by itself while a step waits is read where it went: " + moved.ReplaceLineEndings(" "));
        var away = await Visit("index.html", new { action = "expect_text", text = "Home" }, new { action = "click", text = "Away" });
        check(away.StartsWith("FAILED") && away.Contains("1. expect_text: ok") && away.Contains("2. click: FAILED (The page navigated away from the project.)"), "a page that leaves the project says so, after the steps that worked: " + away.ReplaceLineEndings(" "));
        check(!away.Contains("chrome-error") && !away.Contains("reach this page") && away.Split("navigated away").Length == 2, "what the browser shows in place of the other site is not read as a page of the project");
        var strays = await Visit("strays.html", new { action = "expect_text", text = "Going" }, new { action = "wait", ms = 900 }, new { action = "expect_text", text = "Going" });
        check(strays.Contains("2. wait: FAILED (The page navigated away from the project.)") && !strays.Contains("3. ") && !strays.Contains("chrome-error"), "a page that leaves the project by itself is the result of the step that waited: " + strays.ReplaceLineEndings(" "));
        var hovered = await Visit("index.html", new { action = "expect_text", text = "Home" }, new { action = "hover", text = "Nowhere" });
        check(hovered.Contains("1. expect_text: ok") && hovered.Contains("2. hover: FAILED (nothing on the page matches)"), "a step that finds nothing is that step's result");
        var restless = await Work(site, Call("browse_page", new { url = "loop.html", steps = new object[] { new { action = "expect_text", text = "round" }, new { action = "wait", ms = 200 } } }));
        check(Last(restless, "browse_page").State is "Failed" or "Completed" && !Last(restless, "browse_page").Result.Contains("Execution context"), "a page that never settles is that step's result, in plain words: " + Last(restless, "browse_page").Result.ReplaceLineEndings(" "));
        WentOn(restless, "a page that never settles");
        File.WriteAllText(Path.Combine(site.Workspace, "stuck.html"), "<title>Stuck</title><h1>Here</h1><button id='once' onclick='while(true){}'>Once</button><button id='always' onclick='setInterval(()=>{while(true){}},1)'>Always</button>");
        File.WriteAllText(Path.Combine(site.Workspace, "start.html"), "<title>Start</title><h1>Here</h1><script>while(true){}</script>");
        CodePageWatch.Patience = TimeSpan.FromSeconds(2); var clock = Stopwatch.StartNew();
        var once = await Visit("stuck.html", new { action = "expect_text", text = "Here" }, new { action = "click", selector = "#once" });
        check(once.StartsWith("FAILED") && once.Contains("1. expect_text: ok") && once.Contains(CodePageWatch.Stopped) && once.Contains("title: Stuck") && clock.Elapsed.TotalSeconds < 30, $"a script without an end is stopped, and the page can still be read ({clock.Elapsed.TotalSeconds:0} s): " + once.ReplaceLineEndings(" "));
        clock.Restart(); var always = await Visit("stuck.html", new { action = "click", selector = "#always" }, new { action = "wait", ms = 300 }, new { action = "look" });
        check(always.StartsWith("FAILED") && always.Contains("1. click: ok") && always.Contains("2. wait: FAILED (" + CodeToolFailure.PageClosed + ")") && always.Contains(CodePageWatch.Closed) && clock.Elapsed.TotalSeconds < 40, $"a page that does it each time is closed ({clock.Elapsed.TotalSeconds:0} s): " + always.ReplaceLineEndings(" "));
        clock.Restart(); var start = await Visit("start.html", new { action = "look" });
        check(start.Contains(CodePageWatch.Stopped) && start.Contains("1. look: ok (shows: Here)") && clock.Elapsed.TotalSeconds < 15, $"so is one that does it while it loads ({clock.Elapsed.TotalSeconds:0} s): " + start.ReplaceLineEndings(" "));
        CodePageWatch.Patience = TimeSpan.FromSeconds(10);

        // An installed browser that doesn't start, as where a policy blocks it.
        CodeIsolatedBrowser.Program = Path.Combine(Environment.SystemDirectory, "where.exe");
        try { await Work(site, Call("browse_page", new { url = "index.html", steps = Array.Empty<object>() })); } finally { CodeIsolatedBrowser.Program = null; }
        check(Last(site, "browse_page") is { State: "Failed", Result: "Microsoft Edge could not be started, so the page was not opened." }, "Edge that doesn't start is said as that: " + Last(site, "browse_page").Result.ReplaceLineEndings(" "));
        WentOn(site, "Edge that doesn't start");

        // ── the web ──────────────────────────────────────────────────────────────────────────
        async Task<bool> Later(string host, CancellationToken ct) { await Task.Delay(700, ct); return true; }
        int hops = 0;
        var web = new CodeWeb(Later, (request, _) => Task.FromResult(++hops == 1 ? Redirect("https://other.example.org/b") : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Read it.", Encoding.UTF8, "text/plain") }),
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), TimeSpan.FromMilliseconds(400));
        check((await web.Fetch("https://docs.example.org/a", 0, default)).Contains("Read it."), "a page allowed after longer than a page may take is read, at every host on the way");
        var hangs = new CodeWeb((_, _) => Task.FromResult(true), async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; }, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), TimeSpan.FromMilliseconds(300));
        Exception? gaveUp = null; try { await hangs.Fetch("https://docs.example.org/a", 0, default); } catch (Exception e) { gaveUp = e; }
        check(gaveUp is TimeoutException && gaveUp.Message.Contains("did not answer within"), "a page that never answers is still given up");

        // ── folders ──────────────────────────────────────────────────────────────────────────
        var folders = await Work(Fresh(), Call("list_files", new { path = "src/one" }), Call("list_files", new { path = "src/two" }), Call("list_files", new { path = "lib" }));
        check(folders.Activities.Count(a => a.State == "Failed" && a.Result.Contains("was not found inside the selected workspace")) == 3 && !folders.Caught.Any(c => c.Kind == CodeCaught.PathFix), "folders that are not there are ordinary failures");
        WentOn(folders, "three missing folders in a row");
        var outside = await Work(Fresh(), Call("read_file", new { path = "../one" }), Call("read_file", new { path = "../two" }));
        check(outside.State == "Blocked", "two paths outside the project in a row still stop the run");

        // ── arguments of the wrong kind ──────────────────────────────────────────────────────
        foreach (var (tool, given, words) in new (string, object, string)[]
        {
            ("read_file", new { path = -1 }, "path must be text."), ("write_file", new { path = "n.txt", content = new[] { 1 } }, "content must be text."),
            ("run_command", new { command = "echo hi", timeout_seconds = "30" }, "timeout_seconds must be a whole number."), ("run_command", new { command = new { line = "echo" } }, "command must be text."),
            ("edit_file", new { path = "a.txt", edits = new object[] { new { old_text = "alpha", new_text = "beta" }, new { old_text = 1, new_text = "x" } } }, "edits[1].old_text must be text.")
        })
        {
            var session = Fresh(); File.WriteAllText(Path.Combine(session.Workspace, "a.txt"), "alpha\n");
            await Work(session, Call(tool, given)); var call = session.Activities.Last(a => a.Tool == tool);
            check(call is { State: "Failed" } && call.Result.Contains(words) && session.State == "Completed", $"{tool} {Json(given)} says which argument is wrong: {call.Result}");
        }

        // ── whatever else a tool throws ──────────────────────────────────────────────────────
        foreach (var (error, words) in new (Exception, string)[]
        {
            (new OperationCanceledException(), CodeToolFailure.TookTooLong), (new TaskCanceledException("A task was canceled."), CodeToolFailure.TookTooLong), (new TimeoutException("git did not answer within a minute."), "git did not answer within a minute."),
            (new HttpRequestException("The model server did not answer within 15 seconds."), "The model server did not answer within 15 seconds."), (new Microsoft.Playwright.PlaywrightException("Execution context was destroyed, most likely because of a navigation"), CodeToolFailure.PageMoved),
            (new Microsoft.Playwright.PlaywrightException("Target closed\nCall log:\n  - waiting"), CodeToolFailure.PageClosed), (new NullReferenceException(), CodeToolFailure.Internal), (new OverflowException(), CodeToolFailure.Internal), (new AggregateException(new IOException("The disk is full.")), CodeToolFailure.Internal),
        })
        {
            var session = Fresh(); File.WriteAllText(Path.Combine(session.Workspace, "a.txt"), "alpha\n"); Exception? logged = null;
            await new CodeEngine(store, new Throws(error), (_, _) => Task.FromResult(true), () => { }, diagnostic: e => logged = e).Run(session, "Look into it.", default);
            var call = Last(session, "delegate_readonly");
            check(session.State == "Completed" && call.State == "Failed" && call.Result == (error is AggregateException ? "The disk is full." : words) && (logged != null) == !CodeToolFailure.Known(error), $"{error.GetType().Name} from a tool is its result: {call.Result}");
        }
        bool foreign = false; try { await CodeOwnedHelper.Run(command, ["/d", "/c", "ping -n 30 127.0.0.1"], "", root, default, 1); } catch (OperationCanceledException) { foreign = true; }
        check(foreign, "Git that is slower than its limit ends in the same way");
        using (var stop = new CancellationTokenSource())
        {
            var session = Fresh(); var running = Engine(new ScriptedModelServer((_, _) => Calls("tool_calls", Call("run_command", new { command = "ping -n 30 127.0.0.1" }))).Coder()).Run(session, "Do it.", stop.Token);
            for (int i = 0; i < 100 && session.Activities.LastOrDefault()?.State != "Running"; i++) await Task.Delay(50);
            stop.Cancel(); await running;
            check(session.State == "Stopped" && session.Ending?.Code == CodeRunEnding.Stopped && session.Activities.Last().State == "Interrupted", "Stop still ends the run at once");
        }
    }
    static HttpResponseMessage Redirect(string to) { var answer = new HttpResponseMessage(HttpStatusCode.Found); answer.Headers.Location = new(to); return answer; }

    /// <summary>An MCP server whose tool "ask" always reports an error and whose tool "hang" never answers.</summary>
    static async Task Serve(HttpListener mock)
    {
        while (mock.IsListening)
        {
            HttpListenerContext exchange;
            try { exchange = await mock.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            var response = exchange.Response;
            if (exchange.Request.HttpMethod == "DELETE") { response.StatusCode = 204; response.Close(); continue; }
            var request = JsonSerializer.Deserialize<JsonElement>(await new StreamReader(exchange.Request.InputStream).ReadToEndAsync());
            var method = request.GetProperty("method").GetString();
            if (method!.StartsWith("notifications/", StringComparison.Ordinal)) { response.StatusCode = 202; response.Close(); continue; }
            if (method == "tools/call" && request.GetProperty("params").GetProperty("name").GetString() == "hang") continue;
            object body = method switch
            {
                "initialize" => new { jsonrpc = "2.0", id = request.GetProperty("id").GetInt32(), result = new { protocolVersion = "2025-06-18", capabilities = new { tools = new { } }, serverInfo = new { name = "broken", version = "1" } } },
                "tools/list" => new { jsonrpc = "2.0", id = request.GetProperty("id").GetInt32(), result = new { tools = new[] { new { name = "ask" }, new { name = "hang" } } } },
                _ => new { jsonrpc = "2.0", id = request.GetProperty("id").GetInt32(), error = new { code = -32000, message = "the database is locked" } }
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body); response.ContentType = "application/json"; response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes); response.Close();
        }
    }
    sealed class Throws(Exception error) : ICodeModel, ICodeInvestigator
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(step++ switch
        {
            0 => new CodeAction("", "enable_tools", JsonSerializer.SerializeToElement(new { group = "code" })),
            1 => new CodeAction("", "delegate_readonly", JsonSerializer.SerializeToElement(new { question = "What is it?", paths = new[] { "a.txt" } })),
            _ => new CodeAction("Done.", null, default)
        });
        public Task<WorkerFinding[]> Investigate(string question, CodeFile[] files, CancellationToken ct) => throw error;
    }
}
