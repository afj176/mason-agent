using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §6: a reply can stop in the middle of a tool call. The complete calls before it run;
/// the one it stopped inside of never does, and the model reads why.</summary>
static class CutOffReplyChecks
{
    const string Half = "from http.server import HTTPServer\n\ndef main():\n    print(\"star", Full = "print('small')\n";
    static string Json(object value) => JsonSerializer.Serialize(value, CodeProtocol.ModelJson);
    static readonly string HalfArguments = "{\"path\":\"server.py\",\"content\":" + Json(Half)[..^1];

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "cut-off-reply"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int runs = 0;
        async Task<(CodeSession Session, string Folder)> Work(ScriptedModelServer server)
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder);
            var session = store.New(folder); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
            await new CodeEngine(store, server.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(session, "Write server.py.", default);
            return (session, folder);
        }

        // ── the text of a call ───────────────────────────────────────────────────────────────
        CodeWrittenJson Of(string text) => CodeWrittenJson.Read(text);
        foreach (var whole in new[] { "{\"a\":1}", "{ \"re\" : \"x{2,} [^,] ,} ,]\" }", "[{\"a\":[1,2]}]" })
            check(Of(whole) is { State: CodeWritten.Whole } same && same.Json == whole && same.Runs(true), "a complete call stays exactly as it was written: " + whole);
        check(Of("{\"re\":\"a{2,}\",\"n\":[1,2,],}") is { State: CodeWritten.Whole, Json: "{\"re\":\"a{2,}\",\"n\":[1,2]}" }, "a comma before a closing bracket is dropped between values, never inside text");
        check(Of("{\"path\":\"a\",\"edits\":[{\"old\":\"x\"}") is { State: CodeWritten.Closed, Json: "{\"path\":\"a\",\"edits\":[{\"old\":\"x\"}]}" } closed && closed.Runs(false) && !closed.Runs(true),
            "missing closing brackets are added, and such a call runs unless the reply reached its length limit");
        foreach (var (text, kept) in new[] { ("{\"path\":\"a\",\"content\":\"half", "{\"path\":\"a\"}"), ("{\"path\":\"a\",\"content\":\"half\\", "{\"path\":\"a\"}"), ("{\"path\":\"a\",\"limit\":", "{\"path\":\"a\"}"),
            ("{\"path\":\"a\",\"lim", "{\"path\":\"a\"}"), ("{\"path\":\"a", "{}"), ("{\"path\":\"a\",\"edits\":[{\"old\":\"x\",\"new\":\"y", "{\"path\":\"a\",\"edits\":[{\"old\":\"x\"}]}"), ("{\"on\":tru", "{}") })
            check(Of(text) is { State: CodeWritten.Cut } cut && cut.Json == kept && !cut.Runs(false), "unfinished text is never closed; only what was complete is kept: " + text);
        foreach (var other in new[] { "{read it}", "{\"a\" 1}", "", "words", "{\"a\":\"b\"(", "{'a':1}" })
            check(Of(other).State == CodeWritten.Unreadable, "text that is not JSON is not read as a call: " + other);

        // ── a run: half a file is never saved, however the call arrived and whatever the server says ──
        string named = "{\"name\":\"write_file\",\"arguments\":" + HalfArguments, marked = "Writing it.\n<tool_call>\n" + named;
        string blocks = "<function=write_file>\n<parameter=path>\nserver.py\n</parameter>\n<parameter=content>\n" + Half;
        string reply = "{\"version\":2,\"message\":\"Writing it.\",\"tools\":[" + named;
        foreach (var (how, native, first) in new (string, bool, Func<string?, HttpResponseMessage>)[]
        {
            ("a native call", true, finish => Calls(finish, ("write_file", HalfArguments))),
            ("a call between markers", true, finish => Words(marked, finish)),
            ("a call in a code block", true, finish => Words("```json\n" + named, finish)),
            ("a function block between markers", true, finish => Words("<tool_call>\n" + blocks, finish)),
            ("a function block", true, finish => Words(blocks, finish)),
            ("a reply in Mason's JSON format", false, finish => Words(reply, finish)),
        })
            foreach (var finish in new[] { "length", "stop", null })
            {
                var server = new ScriptedModelServer((_, turn) => turn switch
                {
                    0 => first(finish),
                    1 => native ? Calls("tool_calls", Call("write_file", new { path = "server.py", content = Full })) : Words(Json(new { version = 2, message = "", tools = new[] { new { name = "write_file", arguments = new { path = "server.py", content = Full } } } })),
                    _ => Words(native ? "Wrote a smaller server.py." : Json(new { version = 2, message = "Wrote a smaller server.py.", tools = Array.Empty<object>() }))
                }) { NativeTools = native };
                var (session, folder) = await Work(server);
                var told = server.Chats.Count > 1 ? Said(server.Chats[1], native ? "tool" : "user") : "";
                check(session.State == "Completed" && server.Chats.Count == 3 && File.ReadAllText(Path.Combine(folder, "server.py")) == Full &&
                    session.Activities is [{ Tool: "write_file", State: "Failed", Result: CodeCutCallException.Words }, { Tool: "write_file", State: "Completed" }] &&
                    told.Contains(CodeCutCallException.Words) && !session.Messages.Any(m => m.Content.Contains("print(\\\"star")),
                    $"{how} that stops in the middle of a file (finish reason {finish ?? "missing"}) is not run, the model reads why, and the run goes on");
            }

        // ── only brackets missing ────────────────────────────────────────────────────────────
        string bracket = Json(new { path = "server.py", content = Full })[..^1];
        foreach (var (finish, runsIt) in new[] { ("tool_calls", true), ("length", false) })
        {
            var (session, folder) = await Work(new(Calls(finish, ("write_file", bracket)), Words("Done.")));
            check(session.State == "Completed" && File.Exists(Path.Combine(folder, "server.py")) == runsIt && session.Activities[0].State == (runsIt ? "Completed" : "Failed"),
                runsIt ? "a call that lacks only its closing bracket is closed and run" : "the same call is not run when the reply reached its length limit");
        }

        // ── complete calls before it are run, and nothing after it ───────────────────────────
        string small = Json(new { path = "a.txt", content = "one\n" });
        foreach (var (how, native, first) in new (string, bool, HttpResponseMessage)[]
        {
            ("native calls", true, Calls("length", ("write_file", small), ("write_file", HalfArguments))),
            ("calls between markers", true, Words("<tool_call>\n{\"name\":\"write_file\",\"arguments\":" + small + "}\n</tool_call>\n<tool_call>\n" + named, "length")),
            ("calls in Mason's JSON format", false, Words("{\"version\":2,\"message\":\"Two files.\",\"tools\":[{\"name\":\"write_file\",\"arguments\":" + small + "}," + named, "length")),
        })
        {
            var (session, folder) = await Work(new(first, Words(native ? "Stopped there." : Json(new { version = 2, message = "Stopped there.", tools = Array.Empty<object>() }))) { NativeTools = native });
            check(session.State == "Completed" && File.ReadAllText(Path.Combine(folder, "a.txt")) == "one\n" && !File.Exists(Path.Combine(folder, "server.py")) &&
                session.Activities.Select(a => a.State).SequenceEqual(["Completed", "Failed"]), how + ": the complete one runs, the one the reply stopped inside of does not");
        }
        var bare = await Work(new(Calls("length", ("list_files", ""), ("list_files", "")), Words("Stopped there.")));
        check(bare.Session.Activities.Select(a => a.State).SequenceEqual(["Completed", "Failed"]), "a call without arguments counts as complete once another one follows it");
        var broken = await Work(new(Calls("tool_calls", ("write_file", HalfArguments), ("write_file", small)), Words("Stopped there.")));
        check(broken.Session.State == "Completed" && broken.Session.Activities.Count == 1 && !File.Exists(Path.Combine(broken.Folder, "a.txt")) && broken.Session.Messages.Any(m => m.Content.Contains("Not run")),
            "calls after an unfinished one wait: they get a result that says they were not run");

        // ── a file that holds call markers itself is not cut at them ─────────────────────────
        string about = "Write <tool_call>{\"name\":…}</tool_call> or\n```json\n{\"a\":[1,2,]}\n```\n</parameter></function>\nEnd.\n";
        string raw = "Write <tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call> or\n```json\n{\"name\":\"read_file\"}\n```\n</function>\nEnd.";
        foreach (var (how, text, saved) in new[] { ("JSON between markers", "<tool_call>\n{\"name\":\"write_file\",\"arguments\":" + Json(new { path = "calls.md", content = about }) + "}\n</tool_call>", about),
            ("JSON in a code block", "```json\n{\"name\":\"write_file\",\"arguments\":" + Json(new { path = "calls.md", content = about }) + "}\n```", about),
            ("JSON alone", "{\"name\":\"write_file\",\"arguments\":" + Json(new { path = "calls.md", content = about }) + "}", about),
            ("a function block between markers", "<tool_call>\n<function=write_file>\n<parameter=path>\ncalls.md\n</parameter>\n<parameter=content>\n" + raw + "\n</parameter>\n</function>\n</tool_call>", raw),
            ("a function block", "<function=write_file>\n<parameter=path>\ncalls.md\n</parameter>\n<parameter=content>\n" + raw + "\n</parameter>\n</function>", raw) })
        {
            var (_, folder) = await Work(new(Words(text), Words("Done.")));
            check(File.Exists(Path.Combine(folder, "calls.md")) && File.ReadAllText(Path.Combine(folder, "calls.md")) == saved, "a file about tool calls, written as " + how + ", is saved whole");
        }

        // ── finish, the tool that ends a request ─────────────────────────────────────────────
        var early = await Work(new(Calls("tool_calls", Call("write_file", new { path = "a.txt", content = "one\n" }), Call("finish", new { summary = "Wrote it." }), Call("finish", new { summary = "Again." })), Words("Wrote a.txt.")));
        check(early.Session is { State: "Completed", Activities.Count: 1 } && early.Session.Turns.Last().Text == "Wrote a.txt." && File.Exists(Path.Combine(early.Folder, "a.txt")),
            "finish beside other calls waits until the model has read their results");
        var twice = await Work(new(Calls("tool_calls", Call("finish", new { summary = "Nothing to do." }), Call("finish", new { summary = "Again." }))));
        check(twice.Session.State == "Completed" && twice.Session.Turns.Last().Text == "Nothing to do.", "a second finish in one reply is left out");

        // ── Chat ─────────────────────────────────────────────────────────────────────────────
        var chat = new ScriptedModelServer(Calls("length", ("web_search", "{\"query\":\"mason ag")), Words("I could not search."));
        int asked = 0; var steps = new List<ChatToolStep>(); var home = Path.Combine(root, "chat"); Directory.CreateDirectory(home);
        using (var client = new LocalAiClient(chat))
        {
            var information = await client.ChatServer(Profile, "", default);
            var tools = new ChatTools.Session(home, (_, _) => { asked++; return Task.FromResult(ChatApprovalAnswer.No); });
            var answer = await ChatTools.Run(client, Profile, "", [new("system", "Answer."), new("user", "Look it up.")], 256, 256, new(), information, new(), tools, steps.Add, _ => { }, null, () => { }, default);
            check(answer.Characters > 0 && asked == 0 && steps is [{ Failed: true, Tool: "web_search" }] && Said(chat.Chats[1], "tool") is { } heard && heard == CodeCutCallException.InChat && !heard.Contains("write_file"),
                "in Chat too, a call the reply stopped inside of is not run and the model reads why");
        }
    }
}
