using System.Net;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §7: an odd reply doesn't end a run when it can be read. A call without a name is left
/// out, one without an id gets one, the first 32 calls run, a finish word Mason doesn't know means the reply is complete,
/// and a broken character becomes �.</summary>
static class OddReplyChecks
{
    static readonly AiEndpointProfile Profile = new() { Name = "Scripted", Endpoint = "http://127.0.0.1:18942", Model = "scripted" };
    const string Done = "data: [DONE]\n\n", Read = "{\"path\":\"a.txt\"}";
    static string Event(object delta, string? finish = null, string model = "scripted") => "data: " + JsonSerializer.Serialize(new { model, choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";
    /// <summary>One event as it stands on the wire.</summary>
    static string Wire(string choice) => "data: {\"model\":\"scripted\",\"choices\":[" + choice + "]}\n\n";
    static string Calls(string calls, string? finish = null) => Wire("{\"index\":0,\"delta\":{\"tool_calls\":[" + calls + "]},\"finish_reason\":" + (finish == null ? "null" : "\"" + finish + "\"") + "}");
    static string Call(string? place, string? id, string? name, string arguments) => "{" + (place == null ? "" : "\"index\":" + place + ",") + (id == null ? "" : "\"id\":\"" + id + "\",") +
        "\"type\":\"function\",\"function\":{" + (name == null ? "" : "\"name\":\"" + name + "\",") + "\"arguments\":" + JsonSerializer.Serialize(arguments) + "}}";

    static Task<(AiChatResult Result, string Text, string Thinking)> Of(string stream) => Of(Encoding.UTF8.GetBytes(stream));
    static async Task<(AiChatResult Result, string Text, string Thinking)> Of(byte[] stream)
    {
        var text = new StringBuilder(); var thinking = new StringBuilder(); using var bytes = new MemoryStream(stream);
        var result = await LocalAiClient.ReadChatStream(bytes, part => text.Append(part), default, part => thinking.Append(part), allowToolCalls: true);
        return (result, text.ToString(), thinking.ToString());
    }
    static async Task<string> Seen(string stream)
    {
        try { var reply = await Of(stream); return string.Join(" ", reply.Result.ToolCalls.Select(c => c.Id + ":" + c.Name + c.Arguments + (c.Cut ? "!" : ""))) + "|" + reply.Text + "|" + reply.Result.FinishReason; }
        catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        async Task Same(string stream, string expected, string what) { var seen = await Seen(stream); check(seen == expected, what + (seen == expected ? "" : ": " + (seen.Length > 300 ? seen[..300] : seen))); }
        const string end = "data: {\"model\":\"scripted\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n" + Done;

        // Names, ids and numbers.
        await Same(Calls(Call("0", "a", "read_file", Read) + "," + Call("1", "b", "", "{}") + "," + Call("2", "c", " ", "{}")) + end, "a:read_file" + Read + "||tool_calls", "a call without a name is left out, and the others run");
        await Same(Calls(Call("0", "a", null, "{}")) + end, "ChatEmptyReplyException: The model returned an empty response.", "a reply with nothing but such calls is an empty one, which is asked for again");
        await Same(Calls(Call("0", null, "read_file", Read) + "," + Call("1", "", "list_files", "{}")) + end, "call_1:read_file" + Read + " call_2:list_files{}||tool_calls", "a call without an id gets one");
        await Same(Calls(Call("0", new string('x', 200), "read_file", Read)) + end, "call_1:read_file" + Read + "||tool_calls", "so does one with an id no server takes back");
        await Same(Calls(Call("0", "a", "read_file", Read)) + Calls(Call("0", "b", "list_files", "{}")) + end, "a:read_file" + Read + " b:list_files{}||tool_calls", "two calls with the same number are two calls");
        await Same(Calls(Call(null, null, "read_file", Read) + "," + Call(null, null, "read_file", "{\"path\":\"b.txt\"}")) + end, "call_1:read_file" + Read + " call_2:read_file{\"path\":\"b.txt\"}||tool_calls", "calls without a number are read one by one");
        await Same(Calls(Call("0", "a", "read_file", "{\"path\":")) + Calls(Call("0", "b", null, "\"a.txt\"}")) + end, "a:read_file" + Read + "||tool_calls", "a new id with every piece doesn't split a call");
        await Same(Calls(Call("0", "a", "read_file", "{\"path\":")) + Calls(Call("0", null, "read_file", "\"a.txt\"}")) + end, "a:read_file" + Read + "||tool_calls", "nor does its name said again");
        await Same(Calls(Call("3", "a", "read_file", Read) + "," + Call("null", "b", "list_files", "{}")) + end, "a:read_file" + Read + " b:list_files{}||tool_calls", "numbers with gaps are read");
        await Same(Calls("{\"index\":0,\"id\":\"a\",\"type\":\"\",\"function\":{\"name\":\"read_file\",\"arguments\":" + Read + "}}") + end, "a:read_file" + Read + "||tool_calls", "arguments sent as an object are read");
        var many = await Of(Calls(string.Join(",", Enumerable.Range(0, 40).Select(i => Call(i.ToString(), "c" + i, "read_file", Read)))) + end);
        check(many.Result.ToolCalls.Count == 32 && many.Result.ToolCalls[^1].Id == "c31", "of forty calls the first 32 run");
        var named = await Of(Calls(Call("0", "a", new string('n', 300), "{}")) + end);
        check(named.Result.ToolCalls.Single().Name.Length == 64, "a name longer than any tool's is cut, so the conversation can still be sent");

        // How a reply ends.
        foreach (var word in new[] { "eos", "content_filter", "end_turn", "" })
            await Same(Event(new { content = "Hello." }, word) + Done, "|Hello.|stop", $"the finish word “{word}” means the reply is complete");
        await Same(Calls(Call("0", "a", "read_file", Read), "function_call") + Done, "a:read_file" + Read + "||tool_calls", "so does one for a call");
        await Same(Wire("{\"index\":0,\"delta\":{\"content\":\"Hel\"},\"finish_reason\":\"\"}") + Wire("{\"index\":0,\"delta\":{\"content\":\"lo.\"},\"finish_reason\":\"stop\"}") + Wire("{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":null}") + Done, "|Hello.|stop", "an empty finish word says nothing, and more may follow the last one");
        await Same(Event(new { content = "Hello." }, "stop"), "|Hello.|stop", "a reply that said why it finished is whole without the closing marker");
        await Same(Event(new { content = "Hel" }), "CodeModelStreamCutException: The chat stream disconnected before its completion marker. Partial output is incomplete.", "one that didn't was cut off");
        await Same(Calls(Call("0", "a", "read_file", Read) + "," + Call("1", "b", "write_file", "{\"path\":\"b.txt\""), "length") + Done, "a:read_file" + Read + " b:write_file{\"path\":\"b.txt\"}!||length", "the length limit still cuts the call it falls into");

        // The shape of the pieces.
        await Same(Wire("{\"delta\":null}") + Wire("null") + "data: ping\n\n" + "data: \"\"\n\n" + Wire("{\"delta\":{\"content\":\"Hello.\",\"tool_calls\":{}},\"finish_reason\":\"stop\"}") + Done, "|Hello.|stop", "empty pieces and signs of life are passed over");
        await Same(Event(new { content = "Hel" }) + Event(new { content = "lo." }, "stop", "scripted-7b-q4") + Done, "|Hello.|stop", "a model that is named in two ways is one model");
        await Same(Event(new { content = "Hel" }) + "data: {\"model\":\"scripted\",\"choices\":[{\"index\":0,\"del\n\n" + Event(new { content = "lo." }, "stop") + Done, "CodeModelStreamCutException: A part of the model server's reply could not be read.", "a piece that can't be read is never skipped: the reply is asked for again");

        // Broken characters.
        await Same(Wire("{\"index\":0,\"delta\":{\"content\":\"hi \\ud83d\"}}") + Wire("{\"index\":0,\"delta\":{\"content\":\"\\ude00 \\ud83d\\ude00 \\\\ud83d\"},\"finish_reason\":\"stop\"}") + Done, "|hi �� 😀 \\ud83d|stop", "half a character becomes �; a whole one and a written escape stay");
        var bytes = await Of([.. Encoding.UTF8.GetBytes("data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"hm \\ud83d\",\"content\":\"hi "), 0xff, 0xfe, .. Encoding.UTF8.GetBytes(" é\"},\"finish_reason\":\"stop\"}]}\n\n" + Done)]);
        check(bytes is { Text: "hi �� é", Thinking: "hm �" }, "bytes that are no text become � too: " + bytes.Text + " / " + bytes.Thinking);
        check(CodeWrittenJson.Mended("{\"a\":\"\\uD83D\\uDE00\\ud83d\\\\ud83d\\u00e9\\ude00\\ud8\"}") == "{\"a\":\"\\uD83D\\uDE00\\ufffd\\\\ud83d\\u00e9\\ufffd\\ud8\"}", "only a half that stands alone is replaced");
        check(CodeProtocol.Parse("{\"version\":2,\"message\":\"hi \\ud83d\",\"tools\":[{\"name\":\"read_file\",\"arguments\":{\"path\":\"a\\ud83d.txt\"}}]}") is { Message: "hi �", Tool: "read_file" } fallback && fallback.Arguments.GetProperty("path").GetString() == "a�.txt", "the same in the JSON format");

        // A whole run through such replies.
        root = Path.Combine(root, "odd-replies"); Directory.CreateDirectory(Path.Combine(root, "work")); File.WriteAllText(Path.Combine(root, "work", "a.txt"), "alpha\n");
        using var store = new CodeStore(Path.Combine(root, "profile")); var session = store.New(Path.Combine(root, "work")); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
        var server = new Server(
            Calls(Call(null, null, "read_file", Read) + "," + Call(null, null, "", "{}") + "," + Call(null, null, "list_files", "{}"), "function_call") + Done,
            Calls(Call("0", null, "write_file", "{\"path\":\"b.txt\",\"content\":\"x \\ud83d y\\n\"}"), "eos").Replace("\"scripted\"", "\"some-other-name\""),
            Event(new { content = "Written." }, "end_turn") + Done);
        await new CodeEngine(store, new CodeLocalModel(Profile, "", "default", _ => { }, () => new LocalAiClient(server)), (_, _) => Task.FromResult(true), () => { }).Run(session, "Write b.txt.", default);
        check(session.State == "Completed" && session.Turns.Last().Text == "Written." && string.Join(",", session.Activities.Select(a => a.Tool + ":" + a.State)) == "read_file:Completed,list_files:Completed,write_file:Completed" && File.ReadAllText(Path.Combine(root, "work", "b.txt")) == "x � y\n",
            "a run goes on through all of it: " + session.State + " · " + session.Detail + " · " + string.Join(",", session.Activities.Select(a => a.Tool + ":" + a.State)));
        check(server.Asked("/v1/models") == 2, "a reply under another name has Mason look whether the model is still there: " + server.Asked("/v1/models"));
    }

    /// <summary>A llama.cpp server that streams these replies in order.</summary>
    sealed class Server(params string[] replies) : HttpMessageHandler
    {
        readonly Dictionary<string, int> asked = []; int reply;
        public int Asked(string path) { lock (asked) return asked.GetValueOrDefault(path); }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; lock (asked) asked[path] = asked.GetValueOrDefault(path) + 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = path switch
            {
                "/v1/models" => new StringContent("{\"data\":[{\"id\":\"scripted\"}]}"),
                "/props" => new StringContent("{\"build_info\":\"b1\",\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template\":\"x\"}"),
                "/apply-template" => new StringContent("{\"prompt\":\"hello\"}"),
                "/tokenize" => new StringContent("{\"tokens\":[1,2,3]}"),
                _ => new StringContent(replies[Math.Min(reply++, replies.Length - 1)], Encoding.UTF8, "text/event-stream")
            } });
        }
    }
}
