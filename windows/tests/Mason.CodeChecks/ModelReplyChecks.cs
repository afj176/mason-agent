using System.Net;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §7 and §25: what a run does when the model's reply is empty, is an error, or stops
/// coming. Nothing here ends as completed without an answer, and a server's own words are shown.</summary>
static class ModelReplyChecks
{
    /// <summary>A reply that arrives in pieces, with a pause before each.</summary>
    sealed class SlowStream(TimeSpan pause, params string[] pieces) : Stream
    {
        int next; byte[] left = [];
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (left.Length == 0)
            {
                if (next == pieces.Length) return 0;
                await Task.Delay(pause, ct); left = Encoding.UTF8.GetBytes(pieces[next++]);
            }
            int count = Math.Min(buffer.Length, left.Length); left.AsSpan(0, count).CopyTo(buffer.Span); left = left[count..]; return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    static HttpResponseMessage Slow(TimeSpan pause, params string[] pieces) => new(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(pause, pieces)) { Headers = { ContentType = new("text/event-stream") } } };
    static HttpResponseMessage Failure(HttpStatusCode status, string body, string type = "application/json") => new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "model-reply"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int runs = 0;
        CodeSession Fresh()
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "a.txt"), "alpha\n");
            var session = store.New(folder); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build"; return session;
        }
        CodeEngine Engine(ICodeModel model) => new(store, model, (_, _) => Task.FromResult(true), () => { });
        static string Json(object value) => JsonSerializer.Serialize(value);

        // ── empty replies ────────────────────────────────────────────────────────────────────
        foreach (var (how, native, empty) in new (string, bool, Func<HttpResponseMessage>)[]
        {
            ("nothing at all", true, () => Nothing()), ("only thinking", true, () => Thinking("I should answer now.")), ("only thinking, up to its length limit", true, () => Thinking("Let me think about this for a long", "length")),
            ("only thinking between tags", true, () => Words("<think>\nI should answer now.\n</think>\n\n")), ("only spaces", true, () => Words(" \n")), ("nothing, with tool_calls as the reason", true, () => Nothing("tool_calls")),
            ("nothing and no reason", true, () => Nothing(null)),
            ("nothing in Mason's JSON format", false, () => Nothing()), ("an empty envelope", false, () => Words(Json(new { version = 2, message = " ", tools = Array.Empty<object>() }))),
        })
        {
            var session = Fresh();
            var server = new ScriptedModelServer((_, turn) => turn < 2 ? empty() : Words(native ? "It says alpha." : Json(new { version = 2, message = "It says alpha.", tools = Array.Empty<object>() }))) { NativeTools = native };
            await Engine(server.Coder()).Run(session, "What does a.txt say?", default);
            check(session.State == "Completed" && server.Chats.Count == 3 && session.Turns.Last().Text == "It says alpha." && Said(server.Chats[1], "user").Split(CodeEngine.EmptyReply).Length == 2 && Said(server.Chats[2], "user").Split(CodeEngine.EmptyReply).Length == 3,
                "a reply with " + how + " is asked again, with the reason, up to two times");
            var silent = Fresh(); var never = new ScriptedModelServer((_, _) => empty()) { NativeTools = native };
            await Engine(never.Coder()).Run(silent, "What does a.txt say?", default);
            check(silent.State == "Stopped" && never.Chats.Count == 3 && silent.Ending?.Code == CodeRunEnding.EmptyReply && silent.Detail == "The model sent an empty reply three times." && CodeEngine.CanContinue(silent) && silent.Turns.Count(t => t.Role == "assistant") == 0,
                "three replies with " + how + " pause the run with Continue; it never ends as completed without an answer");
        }
        check(CodeEngine.EmptyReply == "Your reply was empty. Continue the request with a tool call, or answer in plain text.", "the model reads the same words on every platform");
        check(CodeRunEnding.Codes.Contains(CodeRunEnding.EmptyReply) && CodeRunEnding.Look(CodeRunEnding.EmptyReply) is { Tone: CodeEndingTone.Warning, Glyph: "⏸" } && CodeRunEnding.Explains(CodeRunEnding.EmptyReply) &&
            CodeRunEnding.Hint(CodeRunEnding.EmptyReply).Contains("/continue") && !CodeRunEnding.Hint(CodeRunEnding.EmptyReply, terminal: false).Contains('/') &&
            CodeHelpers.StoppedBecause(new(CodeRunEnding.EmptyReply, 0), "Stopped") == "empty replies" && ModelRecords.Outcome(CodeRunEnding.EmptyReply, "Stopped") == "stopped",
            "the pause has its own headline, hint and card, and counts as stopped");
        var resumed = Fresh(); var back = new ScriptedModelServer((_, turn) => turn < 3 ? Nothing() : Words("It says alpha."));
        await Engine(back.Coder()).Run(resumed, "What does a.txt say?", default); await Engine(back.Coder()).Continue(resumed, default);
        check(resumed is { State: "Completed" } && resumed.Turns.Last().Text == "It says alpha.", "Continue asks again");
        var between = Fresh(); var mixed = new ScriptedModelServer(Nothing(), Nothing(), Calls("tool_calls", Call("read_file", new { path = "a.txt" })), Nothing(), Nothing(), Words("It says alpha."));
        await Engine(mixed.Coder()).Run(between, "What does a.txt say?", default);
        check(between.State == "Completed" && mixed.Chats.Count == 6, "only empty replies in a row count");

        // ── the server's own words ───────────────────────────────────────────────────────────
        const string own = "Failed to parse tool call arguments as JSON";
        foreach (var (how, reply, shown) in new (string, Func<HttpResponseMessage>, string)[]
        {
            ("an error in the middle of a reply", () => Stream(Event(new { content = "Let me" }) + "data: " + Json(new { error = new { code = 500, message = own, type = "server_error" } }) + "\n\n"), "The model server reported: " + own),
            ("an error an older llama.cpp sends", () => Stream("error: " + Json(new { code = 500, message = own }) + "\n\n"), "The model server reported: " + own),
            ("an error in plain text", () => Stream("data: " + Json(new { error = own }) + "\n\n"), "The model server reported: " + own),
            ("an error alone, without a line break after it", () => Stream(Json(new { error = new { message = "CUDA out of memory" } })), "The model server reported: CUDA out of memory"),
            ("an error object in place of the reply", () => Failure(HttpStatusCode.OK, Json(new { error = new { message = "CUDA out of memory" } })), "The model server reported: CUDA out of memory"),
            ("a refused request", () => Failure(HttpStatusCode.BadRequest, Json(new { error = new { code = 400, message = "the request exceeds the available context size" } })), "The model server returned HTTP 400. the request exceeds the available context size"),
            ("a refused request in plain text", () => Failure(HttpStatusCode.NotFound, "model 'x' not found", "text/plain"), "The model server returned HTTP 404. model 'x' not found"),
        })
        {
            var session = Fresh(); await Engine(new ScriptedModelServer((_, _) => reply()).Coder()).Run(session, "What does a.txt say?", default);
            check(session.State == "Failed" && session.Detail == shown, how + " is shown with the server's own words: " + session.Detail);
        }
        var page = Fresh(); await Engine(new ScriptedModelServer((_, _) => Failure(HttpStatusCode.Forbidden, "<html><body>Forbidden</body></html>", "text/html")).Coder()).Run(page, "Hello.", default);
        check(page.Detail.Contains("HTTP 403") && !page.Detail.Contains('<'), "a web page in place of an error is not shown");
        var pinged = Fresh(); await Engine(new ScriptedModelServer((_, _) => Stream("data: {\"type\":\"ping\"}\n\n" + Event(new { content = "Hello." }) + Event(new { }, "stop") + "data: [DONE]\n\n")).Coder()).Run(pinged, "Hello.", default);
        check(pinged.State == "Completed", "an event that is not part of the reply is passed over");

        // ── silence, not length ──────────────────────────────────────────────────────────────
        using (var client = new LocalAiClient(new ScriptedModelServer((_, _) => Slow(TimeSpan.FromMilliseconds(120), [.. Enumerable.Range(0, 12).Select(i => Event(new { content = "word " + i + " " })), Event(new { }, "stop") + "data: [DONE]\n\n"]))))
        {
            var text = new StringBuilder();
            var result = await client.StreamChat(Profile, "", [new("user", "Count.")], 64, part => text.Append(part), default, options: new() { Silence = TimeSpan.FromMilliseconds(700) });
            check(result.FinishReason == "stop" && text.ToString().StartsWith("word 0 word 1", StringComparison.Ordinal) && text.ToString().TrimEnd().EndsWith("word 11", StringComparison.Ordinal), "a reply that keeps arriving is never given up, however long it takes");
        }
        using (var client = new LocalAiClient(new ScriptedModelServer((_, turn) => Slow(TimeSpan.FromSeconds(30), Event(new { content = "late" })))))
        {
            Exception? given = null;
            try { await client.StreamChat(Profile, "", [new("user", "Count.")], 64, _ => { }, default, options: new() { Silence = TimeSpan.FromMilliseconds(200) }); } catch (Exception e) { given = e; }
            check(given is TimeoutException && given.Message.StartsWith("The model server sent nothing for 15 minutes", StringComparison.Ordinal), "a server that goes silent is given up, and the words say so");
        }
        foreach (var (how, thrown) in new (string, Exception)[] { ("went silent", new TimeoutException("The model server sent nothing for 15 minutes, so Mason stopped waiting.")), ("did not answer a question in time", new HttpRequestException("The model server did not answer within 15 seconds.")) })
        {
            var session = Fresh(); await Engine(new Throwing(thrown)).Run(session, "Hello.", default);
            check(session.State == "Failed" && session.Ending?.Code == CodeRunEnding.ModelUnavailable && session.Detail == thrown.Message, "a server that " + how + " ends the run as model unavailable, never as stopped by the user");
        }
        var measuring = Fresh(); await Engine(new Throwing(new HttpRequestException("The model server did not answer within 30 seconds."), measuring: true)).Run(measuring, "Hello.", default);
        check(measuring.State == "Failed" && measuring.Ending?.Code == CodeRunEnding.ModelUnavailable, "the same while the prompt is measured");

        // ── a summary that comes back empty ──────────────────────────────────────────────────
        var system = new CodeMessage("system", CodeProtocol.Instructions);
        // A conversation in words that fills this share of an 8,000-token window: clearing old tool results frees nothing here.
        CodeSession Long(int percent)
        {
            var session = Fresh(); session.Messages.Add(new("user", "{\"request\":\"Read everything.\"}"));
            for (int i = 0; (system.Content.Length + session.Messages.Sum(m => m.Content.Length)) / 4 < 8000 * percent / 100; i++) session.Messages.AddRange([new("assistant", Json(new { version = 1, message = "Part " + i + " " + new string('x', 400), tool = (object?)null })), new("user", "{\"request\":\"Go on with part " + i + ".\"}")]);
            return session;
        }
        var once = Long(78); var recovers = new Summaries(8000, "", "## The request\nRead everything.");
        await CodeContext.Prepare(once, system, recovers, () => { }, _ => { }, default);
        check(recovers.Asked >= 2 && once.Checkpoints.Single().Summary is "## The request\nRead everything.", "an empty summary is asked for once more");
        var keeps = Long(78); var empties = new Summaries(8000, "");
        var whole = await CodeContext.Prepare(keeps, system, empties, () => { }, _ => { }, default);
        check(empties.Asked == 2 && keeps.Checkpoints.Count == 0 && whole.Length == keeps.Messages.Count + 1 && keeps.Activities.Last() is { Tool: "context_compaction", State: "Skipped" } skipped && CodeCompactionLine.For(skipped) == "No summary came from the model, so nothing was shortened", "a second empty one leaves the conversation as it is while it still fits");
        await CodeContext.Prepare(keeps, system, empties, () => { }, _ => { }, default);
        check(empties.Asked == 2, "it is not asked for again at the next step");
        foreach (var gone in new Exception[] { new HttpRequestException("The model server is not answering."), new TimeoutException("The model server sent nothing."), new IOException("The reply stopped.") })
        {
            var session = Long(78); var failing = new Summaries(8000) { Error = gone };
            var sent = await CodeContext.Prepare(session, system, failing, () => { }, _ => { }, default);
            check(session.Checkpoints.Count == 0 && sent.Length == session.Messages.Count + 1, "a summary that fails on the way (" + gone.GetType().Name + ") does not end the run either");
        }
        var full = Long(95); var fullEmpty = new Summaries(8000, "");
        await CodeContext.Prepare(full, system, fullEmpty, () => { }, _ => { }, default);
        check(full.Checkpoints.Single().Summary.StartsWith("[Mason]", StringComparison.Ordinal), "when the conversation no longer fits, Mason's own record takes the summary's place");
        var thinks = new ScriptedModelServer(Thinking("The user wants a summary."));
        check((await thinks.Coder().Summarize(CodeContext.DigestRequest("", "USER: hi"), default)).Text.Length == 0, "a summary that only thought counts as empty");
    }
    sealed class Throwing(Exception error, bool measuring = false) : ICodeContextModel
    {
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct) => measuring ? throw error : Task.FromResult(new CodeContextUsage(1000, 32768, 31768, "scripted"));
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) => throw error;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => throw error;
    }
    sealed class Summaries(int window, params string[] texts) : ICodeContextModel
    {
        public int Asked; public Exception? Error { get; init; }
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct)
        {
            int tokens = messages.Sum(m => m.Content.Length) / 4 / (digest ? 8 : 1);
            return Task.FromResult(new CodeContextUsage(tokens, window, Math.Max(0, window - tokens), "scripted"));
        }
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) => Error != null ? throw Error : Task.FromResult(new CodeDigest(texts[Math.Min(Asked++, texts.Length - 1)]));
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => throw new InvalidOperationException();
    }
}
