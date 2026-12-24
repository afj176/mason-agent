using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §20: how MCP servers are taken over from a project, started, spoken with and kept.</summary>
internal static class McpServerChecks
{
    /// <summary>A server for the checks: its tools fail, talk in between, answer late, hang, end or tell about themselves.</summary>
    internal const string StandIn = """
        const fs=require('node:fs');
        if(process.env.STAND_IN_LOG)fs.appendFileSync(process.env.STAND_IN_LOG,process.pid+'\n');
        const answers=[];let calls=0;
        const say=m=>process.stdout.write(JSON.stringify(m)+'\n');
        const text=(t,isError)=>({content:[{type:'text',text:t}],...(isError?{isError:true}:{})});
        require('node:readline').createInterface({input:process.stdin}).on('line',line=>{
          const m=JSON.parse(line);
          if(m.method===undefined){answers.push(m);return;}
          if(m.id===undefined)return;
          const ok=result=>say({jsonrpc:'2.0',id:m.id,result});
          if(m.method==='ping')return ok({});
          if(m.method==='initialize'){
            const only=process.env.STAND_IN_ONLY;
            if(only&&m.params.protocolVersion!==only)return say({jsonrpc:'2.0',id:m.id,error:{code:-32602,message:'Unsupported protocol version',data:{supported:[only],requested:m.params.protocolVersion}}});
            return setTimeout(()=>ok({protocolVersion:only||process.env.STAND_IN_VERSION||m.params.protocolVersion,capabilities:{tools:{}},serverInfo:{name:'stand-in',version:'1'}}),Number(process.env.STAND_IN_WAIT||0));
          }
          if(m.method==='tools/list')return ok({tools:['about','fail'].map(name=>({name,description:'A tool of the stand-in.',inputSchema:{type:'object'}}))});
          const a=m.params.arguments||{};calls++;
          switch(m.params.name){
            case 'about':return ok(text(JSON.stringify({pid:process.pid,args:process.argv.slice(2),value:process.env[a.name]??null,calls,answers})));
            case 'fail':return ok(text('There is no page named '+a.page,true));
            case 'refuse':return say({jsonrpc:'2.0',id:m.id,error:{code:-32602,message:'page must be a number'}});
            case 'big':return ok(text('x'.repeat(a.size)));
            case 'exact':return ok(text('x'.repeat(a.bytes-1-JSON.stringify({jsonrpc:'2.0',id:m.id,result:text('')}).length)));
            case 'noisy':
              process.stdout.write('This line is for people.\n');
              say({jsonrpc:'2.0',method:'notifications/message',params:{level:'info',data:'y'.repeat(a.size||0)}});
              say({jsonrpc:'2.0',id:m.id,method:'ping'});
              say({jsonrpc:'2.0',id:'own-1',method:'roots/list'});
              say({jsonrpc:'2.0',id:m.id-1,result:{content:[{type:'text',text:'an answer to something else'}]}});
              return ok(text('heard'));
            case 'slow':return setTimeout(()=>ok(text('late')),a.ms);
            case 'hang':for(;;){}
            case 'die':return process.exit(3);
            case 'last':ok(text('bye'));return setTimeout(()=>process.exit(0),30);
            case 'child':return ok(text(String(require('node:child_process').spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:'ignore',detached:!!a.detached}).pid)));
          }
        });
        """;
    static readonly string[] Tools = ["about", "fail", "refuse", "big", "exact", "noisy", "slow", "hang", "die", "last", "child"];

    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    static async Task<string> Said(Func<Task> work) { try { await work(); return ""; } catch (Exception e) when (e is not OutOfMemoryException) { return e.Message; } }
    static string Text(CodeToolResult result) => JsonDocument.Parse(result.Content).RootElement.GetProperty("content")[0].GetProperty("text").GetString()!;
    static Task<CodeToolResult> Call(McpRegistration server, string tool, object? arguments = null) => CodeMcpRegistry.Call(server, tool, Json(arguments ?? new { }), default);
    static async Task<JsonElement> About(McpRegistration server, string name = "") => JsonDocument.Parse(Text(await Call(server, "about", new { name }))).RootElement.Clone();
    static bool Runs(int pid) { try { using var found = Process.GetProcessById(pid); return !found.HasExited; } catch (ArgumentException) { return false; } }

    public static async Task Run(string area, Action<bool, string> check)
    {
        Directory.CreateDirectory(area);
        var path = Environment.GetEnvironmentVariable("PATH"); var lookup = CodeMcpEnvironment.Lookup;
        var bin = Directory.CreateDirectory(Path.Combine(area, "bin & more")).FullName;
        var script = Path.Combine(bin, "stand-in.cjs"); File.WriteAllText(script, StandIn);
        var node = CodeCommand.ResolveExecutable("node", area);
        // Written as npm writes npx.cmd: the arguments go on as %*.
        File.WriteAllText(Path.Combine(bin, "stand-in.cmd"), "@ECHO OFF\r\nSETLOCAL\r\nSET \"NODE_EXE=" + node + "\"\r\n\"%NODE_EXE%\" \"%~dp0\\stand-in.cjs\" %*\r\n");
        try
        {
            Environment.SetEnvironmentVariable("PATH", bin + ";" + path);
            Environment.SetEnvironmentVariable("MASON_CHECK_WORD", "from the environment");
            await Programs(area, bin, check);
            await Conversation(area, node, script, check);
            await Http(check);
            Import(area, node, check);
            await Chat(area, node, script, check);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path); Environment.SetEnvironmentVariable("MASON_CHECK_WORD", null);
            CodeMcpEnvironment.Lookup = lookup; CodeMcpRegistry.StopAll();
        }
    }

    static async Task Programs(string area, string bin, Action<bool, string> check)
    {
        var program = CodeMcpPrograms.Find("stand-in");
        check(program == Path.Combine(bin, "stand-in.cmd") && CodeMcpPrograms.Find("stand-in.cmd") == program && CodeMcpPrograms.Find(Path.Combine(bin, "stand-in")) == program && CodeMcpPrograms.Find("no-such-program-here") == null,
            "mcp programs: a bare name such as npx leads to its .cmd through PATH and PATHEXT");
        check(CodeMcpPrograms.Find("stand-in", bin) == null, "mcp programs: a program inside the project is passed over");
        string[] odd = ["two words", "say \"hi\" & go", "100%", "%PATH%", "!PATH!", "a^b", "C:\\folder\\", "C:\\my folder\\", "", "a|b>c<d", "(x)", "é ü", "\\\"", "x=1;y,z", "%%"];
        var server = new McpRegistration("odd", "", Tools, program, odd, Env: new() { ["WORD"] = "as it is: %PATH% & \"more\"", ["READ"] = "${MASON_CHECK_WORD}", ["ELSE"] = "${MASON_CHECK_MISSING:-instead}!" });
        CodeMcpRegistry.Validate(server);
        var about = await About(server, "WORD");
        var got = about.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();
        if (!got.SequenceEqual(odd)) Console.WriteLine("  arguments arrived as " + JsonSerializer.Serialize(got));
        check(got.SequenceEqual(odd), "mcp programs: a .cmd gets every argument as it is, with spaces, quotes, &, %, ! and line ends of paths");
        check(about.GetProperty("value").GetString() == server.Env!["WORD"], "mcp environment: a value reaches the program as it is");
        check((await About(server, "READ")).GetProperty("value").GetString() == "from the environment" && (await About(server, "ELSE")).GetProperty("value").GetString() == "instead!",
            "mcp environment: ${NAME} is read from Mason's environment and ${NAME:-default} falls back");
        var missing = await Said(() => Call(server with { Env = new() { ["KEY"] = "${MASON_CHECK_MISSING}" } }, "about"));
        check(missing == "odd needs the environment variable MASON_CHECK_MISSING, which isn't set.", "mcp environment: a variable that isn't set is named: " + missing);
        check((await Said(() => Call(server with { Arguments = ["one\ntwo"] }, "about"))).Contains("line break"), "mcp programs: a line break in a script's argument is refused, not cut");
        check(!server.Transport.Contains("as it is") && !server.Transport.Contains("WORD"), "mcp environment: the line that shows how a server is reached holds no values");

        int child = int.Parse(Text(await Call(server, "child"))), detached = int.Parse(Text(await Call(server, "child", new { detached = true }))), self = about.GetProperty("pid").GetInt32();
        bool before = Runs(child) && Runs(detached) && Runs(self);
        CodeMcpRegistry.StopAll();
        for (int i = 0; i < 50 && (Runs(child) || Runs(detached) || Runs(self)); i++) await Task.Delay(100);
        check(before && !Runs(child) && !Runs(detached) && !Runs(self), "mcp programs: stopping a .cmd server ends node and everything it started");
        await Task.CompletedTask;
    }

    static async Task Conversation(string area, string node, string script, Action<bool, string> check)
    {
        var log = Path.Combine(area, "starts.log");
        int Starts() => File.Exists(log) ? File.ReadAllLines(log).Length : 0;
        McpRegistration Server(string name, params (string, string)[] more) => new(name, "", Tools, node, [script], TimeoutSeconds: 120, Env: more.Append(("STAND_IN_LOG", log)).ToDictionary(v => v.Item1, v => v.Item2));

        foreach (var version in new[] { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" })
            check((await CodeMcpRegistry.Discover(Server("known", ("STAND_IN_VERSION", version)), default)).Length == 2, "mcp versions: Mason goes on with a server that answers " + version);
        var unknown = await Said(() => CodeMcpRegistry.Discover(Server("new", ("STAND_IN_VERSION", "2099-01-01")), default));
        check(unknown == "This server speaks a version of MCP that Mason doesn't know (2099-01-01).", "mcp versions: an unknown version is named: " + unknown);
        check((await CodeMcpRegistry.Discover(Server("older", ("STAND_IN_ONLY", "2025-03-26")), default)).Length == 2, "mcp versions: a server that refuses and names a version Mason knows gets that one");
        unknown = await Said(() => CodeMcpRegistry.Discover(Server("newer", ("STAND_IN_ONLY", "2026-07-28")), default));
        check(unknown == "This server speaks a version of MCP that Mason doesn't know (2026-07-28).", "mcp versions: a server that only takes a version Mason doesn't know is told apart: " + unknown);

        var server = Server("talk"); int first = Starts();
        int pid = (await About(server)).GetProperty("pid").GetInt32();
        var failed = await Call(server, "fail", new { page = "north" });
        check(failed.Failed && Text(failed) == "There is no page named north", "mcp results: an error the tool reports is its result, marked as failed");
        var refused = await Said(() => Call(server, "refuse"));
        check(refused == "talk answered with an error: page must be a number", "mcp results: an error for one call says what the server said: " + refused);
        for (int i = 0; i < 4; i++) await Call(server, "big", new { size = 400_000 });
        check((await About(server)).GetProperty("pid").GetInt32() == pid && Starts() == first + 1, "mcp results: after both errors and 1.6 MB of answers the same program goes on");
        var large = await Said(() => Call(server, "big", new { size = 1_100_000 }));
        check(large == "The reply from talk is larger than 1 MiB." && (await About(server)).GetProperty("pid").GetInt32() == pid, "mcp results: one answer over 1 MiB is refused and the program goes on: " + large);
        var full = await Said(async () => { foreach (int bytes in new[] { 1024, 4096, 8192, 12288 }) await Call(server, "exact", new { bytes }); });
        check(full == "", "mcp messages: an answer that just fills what is read at once is not waited on: " + full);
        check(Text(await Call(server, "noisy", new { size = 10 })) == "heard" && Text(await Call(server, "noisy", new { size = 1_200_000 })) == "heard",
            "mcp messages: lines for people, notifications of any size, the server's own requests and other answers don't stand in for the answer");
        var answers = (await About(server)).GetProperty("answers").EnumerateArray().ToArray();
        check(answers.Count(a => a.TryGetProperty("result", out _)) == 2 && answers.Count(a => a.TryGetProperty("error", out var e) && e.GetProperty("code").GetInt32() == -32601) == 2, "mcp messages: a ping is answered, and what Mason doesn't offer is refused");

        // Only a call that is to run out of time has the short limit: on a busy computer any answer can take long.
        var hurried = server with { TimeoutSeconds = 1 };
        pid = (await About(server)).GetProperty("pid").GetInt32();
        var late = await Said(() => Call(hurried, "slow", new { ms = 1400 }));
        await Task.Delay(700);
        check(late == "talk did not answer tools/call within 1 seconds." && (await About(server)).GetProperty("pid").GetInt32() == pid, "mcp time limit: a request that takes too long ends, the program goes on, and its late answer is not taken for another: " + late);
        using (var stop = new CancellationTokenSource(300))
            check(await Said(() => CodeMcpRegistry.Call(server, "slow", Json(new { ms = 1000 }), stop.Token)) is { Length: > 0 } && stop.IsCancellationRequested, "mcp time limit: Stop ends the wait");
        await Task.Delay(300);
        late = await Said(() => Call(hurried, "hang"));
        int now = (await About(server)).GetProperty("pid").GetInt32();
        check(late.Contains("within 1 seconds") && now != pid && !Runs(pid), "mcp time limit: a program that says nothing any more is started again on the next call");

        first = Starts();
        var ended = await Said(() => Call(server, "die"));
        check(ended == "talk stopped before answering tools/call." && Starts() == first, "mcp end: a call during which the program ends is not sent again: " + ended);
        check((await About(server)).GetProperty("calls").GetInt32() == 1 && Starts() == first + 1, "mcp end: the next call starts the program again");
        await Call(server, "last"); await Task.Delay(400);
        check((await About(server)).GetProperty("calls").GetInt32() == 1 && Starts() == first + 2, "mcp end: a program that ended between two calls is started again, once");

        // A read that waits keeps its thread, so none of these reads may be on the threads all of Mason works with.
        ThreadPool.GetAvailableThreads(out int free, out _);
        for (int i = 0; i < 6; i++) await About(Server("quiet" + i));
        await Task.Delay(200);
        ThreadPool.GetAvailableThreads(out int left, out _);
        check(free - left < 6, $"mcp programs: six that are quiet leave the rest of Mason its threads ({free - left})");

        var slow = Server("slow", ("STAND_IN_WAIT", "1500")) with { TimeoutSeconds = 1 }; first = Starts();
        var starting = await Said(() => About(slow)); await Task.Delay(900);
        check(starting == "slow is still starting. Try again in a moment." && (await About(slow with { TimeoutSeconds = 120 })).GetProperty("calls").GetInt32() == 1 && Starts() == first + 1, "mcp start: a program that takes long to start, as npx does the first time, goes on starting: " + starting);
        var none = await Said(() => About(Server("none") with { Arguments = [Path.Combine(area, "no-such-script.cjs")] }));
        check(none == "none stopped before answering initialize.", "mcp start: a program that ends at once is named: " + none);
        CodeMcpRegistry.StopAll();
    }

    static async Task Http(Action<bool, string> check)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var url = $"http://127.0.0.1:{port}/mcp/"; using var mock = new HttpListener(); mock.Prefixes.Add(url); mock.Start();
        var seen = new ConcurrentQueue<(string Verb, string Method, string? Version, string? Session, string? Last, string? Key, JsonElement Body)>();
        string version = "2025-06-18"; string? refusal = null; int asked = 0; HttpListenerResponse? open = null;
        async Task Answer(HttpListenerContext exchange)
        {
            var (request, response) = (exchange.Request, exchange.Response);
            var body = request.HttpMethod == "POST" ? JsonSerializer.Deserialize<JsonElement>(await new StreamReader(request.InputStream).ReadToEndAsync()) : default;
            var method = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("method", out var m) ? m.GetString()! : "";
            seen.Enqueue((request.HttpMethod, method, request.Headers["MCP-Protocol-Version"], request.Headers["Mcp-Session-Id"], request.Headers["Last-Event-ID"], request.Headers["X-Key"], body));
            async Task Send(string type, string text, int status = 200) { response.StatusCode = status; response.ContentType = type; var bytes = Encoding.UTF8.GetBytes(text); await response.OutputStream.WriteAsync(bytes); response.Close(); }
            string Result(int id, object result) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
            int id = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var given) && given.ValueKind == JsonValueKind.Number ? given.GetInt32() : 0;
            if (request.HttpMethod == "DELETE" || body.ValueKind == JsonValueKind.Object && (id == 0 || method.Length == 0)) { response.StatusCode = 202; response.Close(); return; }
            if (method == "initialize")
            {
                if (refusal != null) { await Send("application/json", refusal, 400); return; }
                response.AddHeader("Mcp-Session-Id", "s1"); await Send("application/json", Result(id, new { protocolVersion = version, capabilities = new { } })); return;
            }
            if (request.HttpMethod == "GET")
            {
                // Asked again from the last event: one more empty turn, then the answer with the server's own request before it.
                asked++;
                if (asked == 1) { await Send("text/event-stream", "id: e2\nretry: 100\ndata:\n\n"); return; }
                await Send("text/event-stream", "id: e3\ndata: " + JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "own", method = "ping" }) + "\n\nid: e4\ndata: " + Result(call, new { content = new[] { new { type = "text", text = "in the end" } } }) + "\n\n"); return;
            }
            if (method == "tools/call")
            {
                call = id; var tool = body.GetProperty("params").GetProperty("name").GetString();
                if (tool == "fail") { await Send("application/json", Result(id, new { content = new[] { new { type = "text", text = "no such page" } }, isError = true })); return; }
                if (tool == "refuse") { await Send("application/json", JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (int?)null, error = new { code = -32602, message = "page must be a number" } }), 400); return; }
                if (tool == "big") { await Send("text/event-stream", "data: " + JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/message", @params = new { data = new string('y', 1_200_000) } }) + "\n\ndata: " + Result(id, new { content = new[] { new { type = "text", text = "small" } } }) + "\n\n"); return; }
                if (tool == "die") { response.ContentType = "text/event-stream"; response.SendChunked = true; await response.OutputStream.FlushAsync(); response.Abort(); return; }
                if (tool == "exact")
                {
                    // The last 1024 bytes, as many as a StreamReader reads at once, come by themselves, and the stream stays open.
                    var answer = Encoding.UTF8.GetBytes("data: " + Result(id, new { content = new[] { new { type = "text", text = new string('x', 3000) } } }) + "\n\n");
                    response.ContentType = "text/event-stream"; response.SendChunked = true; open = response;
                    await response.OutputStream.WriteAsync(answer.AsMemory(0, answer.Length - 1024)); await response.OutputStream.FlushAsync(); await Task.Delay(300);
                    await response.OutputStream.WriteAsync(answer.AsMemory(answer.Length - 1024)); await response.OutputStream.FlushAsync(); return;
                }
                await Send("text/event-stream", "id: e1\nretry: 100\ndata:\n\n"); return;
            }
            await Send("application/json", Result(id, new { tools = new[] { new { name = "about" } } }));
        }
        var done = new CancellationTokenSource();
        var serving = Task.Run(async () => { while (true) { HttpListenerContext exchange; try { exchange = await mock.GetContextAsync().WaitAsync(done.Token); } catch (Exception e) when (e is OperationCanceledException or HttpListenerException or ObjectDisposedException) { return; } _ = Answer(exchange); } });
        try
        {
            var server = new McpRegistration("web", url, [.. Tools], Headers: new() { ["X-Key"] = "${MASON_CHECK_WORD}" });
            check(Text(await Call(server, "about")) == "in the end", "mcp http: an answer that comes after the stream closed twice is fetched");
            var gets = seen.Where(s => s.Verb == "GET").ToArray();
            check(gets.Length == 2 && gets[0].Last == "e1" && gets[1].Last == "e2" && gets.All(g => g.Session == "s1"), "mcp http: it goes on from the last event, in the same session");
            check(seen.First(s => s.Method == "initialize").Version == null && seen.Where(s => s.Method != "initialize").All(s => s.Version == "2025-06-18"), "mcp http: every request after the first carries the version agreed on");
            check(seen.All(s => s.Key == "from the environment"), "mcp http: a header reads its value from the environment");
            for (int i = 0; i < 30 && !seen.Any(s => s.Method.Length == 0 && s.Verb == "POST"); i++) await Task.Delay(50);
            check(seen.Any(s => s.Verb == "POST" && s.Method.Length == 0 && s.Body.GetProperty("id").GetString() == "own" && s.Body.TryGetProperty("result", out _)), "mcp http: the server's ping is answered");
            var failed = await Call(server, "fail");
            check(failed.Failed && Text(failed) == "no such page", "mcp http: an error the tool reports is its result");
            check(await Said(() => Call(server, "refuse")) == "web answered with an error: page must be a number", "mcp http: an error for one call says what the server said");
            check(Text(await Call(server, "big")) == "small", "mcp http: only the answer has a size limit, not what comes before it");
            var full = await Said(() => Call(server, "exact")); open?.Abort();
            check(full == "", "mcp http: an answer that just fills what is read at once is not waited on: " + full);
            var broken = await Said(() => Call(server, "die"));
            check(broken is "web stopped before answering tools/call." or "web could not be reached.", "mcp http: a broken connection is said in plain words: " + broken);
            version = "2099-01-01";
            check(await Said(() => Call(server, "fail")) == "This server speaks a version of MCP that Mason doesn't know (2099-01-01).", "mcp http: an unknown version is named");
            refusal = """{"jsonrpc":"2.0","id":1,"error":{"code":-32022,"message":"Unsupported protocol version","data":{"supported":["2026-07-28"],"requested":"2025-11-25"}}}""";
            check(await Said(() => Call(server, "fail")) == "This server speaks a version of MCP that Mason doesn't know (2026-07-28).", "mcp http: a refusal that names only newer versions is said the same way");
        }
        finally { done.Cancel(); await serving; mock.Close(); }
        check(await Said(() => Call(new McpRegistration("gone", url, [.. Tools]), "about")) == "gone could not be reached.", "mcp http: a server that isn't there is said in plain words");
    }
    static int call;

    static void Import(string area, string node, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "home")).FullName; var project = Directory.CreateDirectory(Path.Combine(area, "project")).FullName;
        // A repository of its own: these checks run inside Mason's, and what lies in the repository around a project counts as the project's.
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        check(CodeMcpNative.ImportProject(project, home) == "This project has no .mcp.json.", "mcp import: a project without the file is said so");
        File.WriteAllText(Path.Combine(project, ".mcp.json"), "{ \"mcpServers\": ");
        check(CodeMcpNative.ImportProject(project, home) == "This project's .mcp.json can't be read.", "mcp import: a broken file is said so, not that all is registered");
        Directory.CreateDirectory(Path.Combine(project, "tools")); File.WriteAllText(Path.Combine(project, "tools", "own.cmd"), ""); File.WriteAllText(Path.Combine(project, "server.js"), "");
        File.WriteAllText(Path.Combine(project, ".mcp.json"), """
            {"mcpServers":{
              "github":{"command":"stand-in","args":["-y","@example/github",8],"env":{"GITHUB_TOKEN":"ghp_secret","PORT":3000,"LEVEL":"${MASON_CHECK_LEVEL:-info}"},"cwd":"."},
              "bad":{"command":"no-such-program-here"},
              "own":{"command":"./tools/own.cmd"},
              "old":{"type":"sse","url":"https://example.com/sse"},
              "empty":{},
              "list":{"command":"node","args":[["x"]]},
              "docs":{"type":"http","url":"https://docs.example.com/mcp","headers":{"Authorization":"Bearer ${DOCS_KEY}"}},
              "local":{"command":"node","args":["server.js"]}
            }}
            """);
        check(CodeMcpNative.Importable(project, home).SequenceEqual(["github", "docs", "local"]), "mcp import: only servers that can be taken over are offered");
        var said = CodeMcpNative.ImportProject(project, home); var servers = CodeMcpRegistry.ReadAll(home);
        Console.WriteLine("  " + said.Replace("\n", "\n  "));
        check(said.StartsWith("Registered github, docs, local from .mcp.json."), "mcp import: one entry that can't be taken over stops no other");
        check(said.Contains("\nAlso took over GITHUB_TOKEN and PORT. They are kept in Mason's data folder on this computer.\n") && said.Contains("\nMASON_CHECK_LEVEL and DOCS_KEY are read from your environment when the server starts.\n") && !said.Contains("ghp_secret"), "mcp import: it names what came along, never the values");
        check(said.Contains("bad (no-such-program-here was not found on this computer)") && said.Contains("own (./tools/own.cmd is a program of this project, so add the server yourself with the program's full path)") && said.Contains("old (Mason doesn't know its connection type, sse)") && said.Contains("empty (it names no program and no address)") && said.Contains("list (one of its arguments is not text)"), "mcp import: each server left out is named with the reason");
        check(said.Contains("Mason doesn't use these settings of github: cwd.") && said.Contains("The argument server.js of local is a file in this project. Give its full path, or the server won't find it."), "mcp import: settings Mason has no use for are named");
        var github = servers.Single(s => s.Name == "github");
        check(github.Executable!.EndsWith("stand-in.cmd") && github.Arguments!.SequenceEqual(["-y", "@example/github", "8"]) && github.Env!["GITHUB_TOKEN"] == "ghp_secret" && github.Env["PORT"] == "3000" && github.Env["LEVEL"] == "${MASON_CHECK_LEVEL:-info}", "mcp import: program, arguments and variables come along, and a reference stays one");
        check(CodeMcpNative.ImportProject(project, home).StartsWith("Not registered: "), "mcp import: a second import adds nothing");
        File.WriteAllText(Path.Combine(project, ".mcp.json"), "{\"mcpServers\":{" + string.Join(",", Enumerable.Range(0, 15).Select(i => "\"n" + i + "\":{\"command\":\"node\"}")) + "}}");
        said = CodeMcpNative.ImportProject(project, home);
        check(CodeMcpRegistry.ReadAll(home).Count == 16 && said.Contains("n13 (Mason keeps at most 16 servers)"), "mcp import: past 16 servers the rest are named and the others still come along");

        // What 2.38.2 saved still counts, and what this version saves without variables reads the same there.
        var plain = new McpRegistration("plain", "", [], node, ["-v"]);
        CodeMcpRegistry.Save(home, [plain]);
        check(!File.ReadAllText(Path.Combine(home, "mcp-servers.json")).Contains("Env"), "mcp settings: a server without variables is saved as before");
        ulong hash = 1469598103934665603UL; foreach (var b in Encoding.UTF8.GetBytes(node + "\x1f-v")) { hash ^= b; hash *= 1099511628211UL; }
        File.WriteAllText(Path.Combine(home, "mcp-started.json"), "{\"plain\":\"" + hash.ToString("x16") + "\"}");
        check(CodeMcpNative.StartApproved(plain, home) && !CodeMcpNative.StartApproved(plain with { Env = new() { ["A"] = "b" } }, home), "mcp settings: an approved start from before still holds, and new variables ask again");
        // A program that is gone stops its own server only.
        var gone = plain with { Name = "gone", Executable = Path.Combine(area, "gone.exe") }; File.WriteAllText(gone.Executable, "");
        CodeMcpRegistry.Save(home, [plain, gone]); File.Delete(gone.Executable);
        check(CodeMcpRegistry.Active(home).Length == 2, "mcp settings: a program that is gone does not switch off the other servers");
        CodeMcpRegistry.Save(home, [plain with { Tools = ["about"] }, gone]);
        bool refusedGone = false; try { CodeMcpRegistry.Save(home, [plain, gone with { Tools = ["about"] }]); } catch (InvalidDataException) { refusedGone = true; }
        check(CodeMcpRegistry.ReadAll(home)[0].Tools.Length == 1 && refusedGone, "mcp settings: nor does it stop a change to another server; a change to itself is still checked");
        var spaced = plain with { Env = new() { ["PAD"] = " x " } };
        check(CodeMcpEnvironment.Parse(CodeMcpEnvironment.Format(spaced), spaced)!["PAD"] == " x ", "mcp settings: a form that leaves the variables alone keeps them to the letter");
        var typed = CodeMcpEnvironment.Parse("A=1\n\n B = two words \nURL=https://x/?a=b\nKEY=one␤two");
        check(typed!["A"] == "1" && typed["B"] == "two words" && typed["URL"] == "https://x/?a=b" && typed["KEY"] == "one\ntwo" && CodeMcpEnvironment.Format(plain with { Env = typed }) == "A=1\nB=two words\nURL=https://x/?a=b\nKEY=one␤two", "mcp settings: variables are typed one a line, and shown the same way");
        var entered = CodeMcpRegistry.Typed(CodeMcpPrograms.Words("gh --env TOKEN=${GH_TOKEN} -e \"NOTE=two words\" stand-in -y \"a b\" --env X=1"));
        check(entered.Name == "gh" && entered.Executable!.EndsWith("stand-in.cmd") && entered.Arguments!.SequenceEqual(["-y", "a b", "--env", "X=1"]) && entered.Env!["TOKEN"] == "${GH_TOKEN}" && entered.Env["NOTE"] == "two words" && entered.Env.Count == 2, "mcp settings: /mcp add takes variables before the program, and what follows the program is the program's");
        check(CodeMcpRegistry.Typed(["web", "https://example.com/mcp"]) is { Endpoint: "https://example.com/mcp", Executable: null, Env: null }, "mcp settings: /mcp add takes an address");
        string typedWrong = ""; try { CodeMcpRegistry.Typed(["gh", "no-such-program-here"]); } catch (ArgumentException e) { typedWrong = e.Message; }
        check(typedWrong == "no-such-program-here was not found on this computer.", "mcp settings: /mcp add says when the program isn't there");
        bool refused = false; try { CodeMcpEnvironment.Parse("no value"); } catch (InvalidDataException e) { refused = e.Message == "Write each variable as NAME=value."; }
        check(refused, "mcp settings: a line that is no variable is refused");
    }

    static async Task Chat(string area, string node, string script, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "chat")).FullName;
        CodeMcpRegistry.Save(home, [new("pages", "", ["fail", "about"], node, [script])]);
        var step = new Mason.ChatToolStep(); var session = new Mason.ChatTools.Session(home, (_, _) => Task.FromResult(Mason.ChatApprovalAnswer.Once));
        var said = await Mason.ChatTools.Execute("mcp_call", JsonSerializer.Serialize(new { server = "pages", tool = "fail", arguments_json = "{\"page\":\"north\"}" }), session, new() { Mcp = true }, step, default);
        check(step.Failed && said.Contains("There is no page named north") && step.Outcome == "the tool reported an error", "mcp in Chat: the tool's error goes to the model as its result: " + step.Outcome);
        CodeMcpRegistry.StopAll();
    }
}
