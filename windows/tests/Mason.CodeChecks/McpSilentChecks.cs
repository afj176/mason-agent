using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §20: MCP servers that don't answer hold a run up for the time of one of them, once, and
/// Stop ends the wait.</summary>
static class McpSilentChecks
{
    public static async Task Run(string area, Action<bool, string> check)
    {
        area = Path.Combine(area, "mcp-silent"); var home = Path.Combine(area, "home"); var project = Path.Combine(area, "project"); Directory.CreateDirectory(home); Directory.CreateDirectory(project);
        string script = Path.Combine(area, "stand-in.cjs"), log = Path.Combine(area, "starts.log"), node = CodeCommand.ResolveExecutable("node", project); File.WriteAllText(script, McpServerChecks.StandIn);
        // Answers for the first time after this many milliseconds.
        McpRegistration Server(string name, int wait, double limit) => new(name, "", ["about", "fail"], node, [script], TimeoutSeconds: limit, Env: new() { ["STAND_IN_WAIT"] = wait.ToString(), ["STAND_IN_LOG"] = log });
        void Register(params McpRegistration[] servers) { CodeMcpRegistry.Save(home, servers); foreach (var server in servers) CodeMcpNative.RememberStart(server, home); }
        using var store = new CodeStore(home); var session = store.New(project); session.Mode = "build"; session.Permission = CodePermission.Auto;
        async Task<(string Tools, double Seconds)> Ask(CancellationToken stop = default)
        {
            var clock = Stopwatch.StartNew();
            try { return (string.Join(" ", await CodeMcpNative.Offered(home, session, stop)), clock.Elapsed.TotalSeconds); } catch (OperationCanceledException) { return ("stopped", clock.Elapsed.TotalSeconds); }
        }
        var before = CodeMcpNative.AskedAgain; CodeMcpNative.Forget();
        // A port that takes a connection and says nothing.
        var mute = new TcpListener(IPAddress.Loopback, 0); mute.Start();
        try
        {
            Register(Server("one", 60000, 4), Server("slower", 700, 20), Server("two", 60000, 4), new("web", $"http://127.0.0.1:{((IPEndPoint)mute.LocalEndpoint).Port}/mcp", ["about"], TimeoutSeconds: 4), Server("quick", 0, 20));
            const string found = "mcp__slower__about mcp__slower__fail mcp__quick__about mcp__quick__fail";
            var first = await Ask(); check(first.Tools == found, "the servers that answer are offered, in the order they are registered in: " + first.Tools);
            check(first.Seconds < 9, $"three silent servers take the time of one ({first.Seconds:0.0} s, their limit is 4 s)");
            var second = await Ask(); check(second.Tools == found && second.Seconds < 1.9, $"the next step doesn't wait for them again ({second.Seconds:0.0} s)");
            CodeMcpNative.AskedAgain = TimeSpan.Zero;
            var third = await Ask(); check(third.Tools == found && third.Seconds < 3.5, $"later 2 seconds are enough for those that were silent ({third.Seconds:0.0} s)");

            int starts = File.ReadAllLines(log).Length;
            Register(Server("late", 3000, 1)); var early = await Ask(); await Task.Delay(3000); var late = await Ask();
            check(early.Tools == "" && early.Seconds < 2.9 && late.Tools == "mcp__late__about mcp__late__fail" && File.ReadAllLines(log).Length == starts + 1, $"a program that needs longer to start goes on starting, and is found later: {early.Tools}, {late.Tools}, {File.ReadAllLines(log).Length - starts} starts");

            Register(Server("waits", 3000, 20));
            using (var stop = new CancellationTokenSource(300)) { var stopped = await Ask(stop.Token); check(stopped.Tools == "stopped" && stopped.Seconds < 2.9, $"Stop ends the wait ({stopped.Seconds:0.0} s)"); }
            var next = await Ask(); check(next.Tools == "mcp__waits__about mcp__waits__fail", "it had no time to answer, so the next request gives it its own: " + next.Tools);

            Register(Server("silent", 60000, 60)); var model = new ScriptedModelServer(Words("Hello."));
            using (var stop = new CancellationTokenSource(2000))
            {
                var clock = Stopwatch.StartNew(); await new CodeEngine(store, model.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(session, "Say hello.", stop.Token);
                check(session.State == "Stopped" && model.Chats.Count == 0 && clock.Elapsed.TotalSeconds < 20, $"a whole run that waits for a silent server stops at once: {session.State}, {model.Chats.Count} requests, {clock.Elapsed.TotalSeconds:0.0} s");
            }
        }
        finally { CodeMcpNative.AskedAgain = before; CodeMcpNative.Forget(); CodeMcpRegistry.StopAll(); mute.Stop(); }
    }
}
