using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// Live runs (docs/design/live-runs.md) against an in-process streaming stand-in for llama.cpp at about 40 tokens a
/// second: thinking, a preamble before a tool call, a large create_file and a Markdown table. No model runs.
/// Proves: the first text reaches the live turn within one flush; the tool row exists before its arguments finish;
/// the preamble is kept; the engine does not refresh per streamed piece; saves during a run are debounced and land.
/// </summary>
internal static class LiveRunChecks
{
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static double Now => Clock.Elapsed.TotalMilliseconds;

    /// <summary>Streams each chat completion as server-sent events with a delay between pieces, like a real server.</summary>
    sealed class SlowStub(bool native, Func<int, List<string>> step) : HttpMessageHandler
    {
        public int Chats; public readonly List<string> Paths = [];
        public double FirstContentAt = -1, LastArgumentAt = -1, EndedAt = -1;
        public int Delay = 25;
        static string Event(object delta, string? finish = null) => "data: " + JsonSerializer.Serialize(new { model = "live-test", choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath; lock (Paths) Paths.Add(path);
            if (request.Content != null) await request.Content.ReadAsStringAsync(ct);
            string Json(object value) => JsonSerializer.Serialize(value);
            switch (path)
            {
                case "/v1/models": return Ok(Json(new { data = new[] { new { id = "live-test" } } }));
                case "/props": return Ok(Json(new { build_info = "test", chat_template = native ? "macro flint_text <arg_key> tool_calls {% if enable_thinking %}<think></think>{% endif %}" : "{% for m in messages %}{{ m.content }}{% endfor %}{% if enable_thinking %}<think></think>{% endif %}", chat_template_caps = new { supports_tool_calls = native }, default_generation_settings = new { n_ctx = 32768 } }));
                case "/apply-template": return Ok("{\"prompt\":\"Measured\"}");
                case "/tokenize": return Ok("{\"tokens\":[1,2,3,4]}");
                case "/v1/chat/completions":
                    var events = step(Interlocked.Increment(ref Chats));
                    var pipe = new Pipe();
                    _ = Task.Run(async () =>
                    {
                        foreach (var piece in events)
                        {
                            await Task.Delay(Delay);
                            if (piece.Contains("\"content\"", StringComparison.Ordinal) && FirstContentAt < 0) FirstContentAt = Now;
                            if (piece.Contains("\"arguments\"", StringComparison.Ordinal)) LastArgumentAt = Now;
                            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(piece));
                            await pipe.Writer.FlushAsync();
                        }
                        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n")); EndedAt = Now;
                        await pipe.Writer.CompleteAsync();
                    });
                    var content = new StreamContent(pipe.Reader.AsStream());
                    content.Headers.ContentType = new("text/event-stream");
                    return new(HttpStatusCode.OK) { Content = content };
                default: throw new Exception(path);
            }
        }
        static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        public static string Reasoning(string piece) => Event(new { reasoning_content = piece });
        public static string Text(string piece) => Event(new { content = piece });
        public static string ToolName(string name) => Event(new { tool_calls = new[] { new { index = 0, id = "call_a", type = "function", function = new { name, arguments = "" } } } });
        public static string ToolArguments(string piece) => Event(new { tool_calls = new[] { new { index = 0, function = new { arguments = piece } } } });
        public static string Finish(string reason) => Event(new { }, reason);
    }

    /// <summary>Records when each live event arrived, and passes it on to the live turn.</summary>
    sealed class Timeline(CodeLiveTurn live) : ICodeLiveSink
    {
        public double FirstText = -1, ToolStarted = -1, FirstPath = -1; public string? Path; public int Texts;
        public void ModelCallStarted(string purpose, string? label = null) => live.ModelCallStarted(purpose, label);
        public void ModelCallEnded(string purpose) => live.ModelCallEnded(purpose);
        public void Reasoning(string delta) => live.Reasoning(delta);
        public void Text(string delta) { if (FirstText < 0) FirstText = Now; Texts++; live.Text(delta); }
        public void ToolCallStarted(string name) { if (ToolStarted < 0) ToolStarted = Now; live.ToolCallStarted(name); }
        public void ToolArgs(string? path, int characters, int lines) { if (path != null && FirstPath < 0) { FirstPath = Now; Path = path; } live.ToolArgs(path, characters, lines); }
    }

    static IEnumerable<string> Pieces(string text, int size) { for (int at = 0; at < text.Length; at += size) yield return text[at..Math.Min(text.Length, at + size)]; }
    static string Page() => "<!doctype html>\n<html>\n" + string.Concat(Enumerable.Range(1, 400).Select(i => $"<p>Line {i} of the page</p>\n")) + "</html>\n";
    const string Answer = "Done. The page has a table:\n\n| Item | Count |\n| --- | --- |\n| Chores | 4 |\n| Errands | 2 |\n\nThat's all.\n";

    public static async Task Run(string area, Action<bool, string> check)
    {
        Units(check);
        await Native(area, check);
        await JsonPath(area, check);
        await Engine(area, check);
        Saves(area, check);
    }

    static void Units(Action<bool, string> check)
    {
        // The JSON scanner reads the message across chunk boundaries, escapes included.
        var pieces = new List<(string Path, string Piece, bool Done)>();
        var scanner = new CodeJsonStringScanner((p, s, d) => pieces.Add((p, s, d)));
        foreach (var chunk in Pieces("{\"version\":1,\"message\":\"Line one\\nline \\\"two\\\" \\u00e9\",\"tool\":{\"name\":\"create_file\",\"arguments\":{\"path\":\"a.txt\",\"content\":\"x\"}}}", 3)) scanner.Feed(chunk);
        string message = string.Concat(pieces.Where(p => p.Path == "message").Select(p => p.Piece));
        check(message == "Line one\nline \"two\" é" && pieces.Count(p => p.Path == "message") > 3, "the message is read as it streams, in pieces, with escapes decoded");
        check(string.Concat(pieces.Where(p => p.Path == "tool.name").Select(p => p.Piece)) == "create_file" && pieces.Any(p => p.Path == "tool.arguments.path" && p.Done), "tool name and path are read before the arguments end");

        // Append-only Markdown: closed blocks freeze; an open fence or table is held.
        check(CodeStreamText.BlockBoundary("# Title\nSome text\n\nMore") == "# Title\nSome text\n\n".Length, "closed blocks freeze at a blank line; the open paragraph is the tail");
        check(CodeStreamText.BlockBoundary("Intro\n\n```cs\nvar a = 1;\n\nvar b = 2;\n") == "Intro\n\n".Length, "a blank line inside an open code fence does not close a block");
        check(CodeStreamText.LineBoundary("one\ntwo\n| a | b |\n| --- | --- |\n") == "one\ntwo\n".Length, "in the terminal, complete lines print, an open table is held back");
        check(CodeStreamText.LineBoundary("one\n```\ncode\n```\nafter") == "one\n```\ncode\n```\n".Length, "a closed code fence prints at once");
        check(CodeStreamText.OpenTable("| a | b |\n| --- | --- |\n| 1 |") && !CodeStreamText.OpenTable("Some words"), "an open table is recognised so it lays out only when it closes");

        // Lists: bullets and numbers become one list block with nesting, never "- " paragraphs.
        const string lists = "Steps:\n- one with `code`\n- **two**\n  - nested\n    - deeper\n- three\n\n1. first\n2. second\n   1. sub\n\nAfter the list.";
        var blocks = ChatContent.Blocks(lists);
        check(string.Join(",", blocks.Select(b => b.Kind)) == "text,list,text" && blocks[0].Text == "Steps:" && blocks[2].Text == "After the list.",
            $"a list right after a paragraph is its own block, and the paragraph after it is text ({string.Join(",", blocks.Select(b => b.Kind))})");
        var listItems = MarkdownList.Items(blocks[1].Text);
        string shape = string.Join(" | ", listItems.Select(i => $"{i.Depth}{i.Marker}{i.Text}"));
        check(shape == "0•one with `code` | 0•**two** | 1◦nested | 2▪deeper | 0•three | 01.first | 02.second | 11.sub",
            $"bullets and numbers nest by indent; inline code and bold stay in the item for the inline renderer ({shape})");
        check(MarkdownList.Items("- an item\n  that continues").Single().Text == "an item that continues", "an indented line continues the item above it");
        check(MarkdownList.Items("1) one\n2) two").Select(i => i.Marker).SequenceEqual(["1.", "2."]), "numbers written as 1) show as 1.");
        check(ChatContent.Blocks("**Bold** opens a paragraph\n\n---\n\n1.5 million rows\n\n* * *").All(b => b.Kind == "text"),
            "bold at the start of a line, a rule, a decimal and * * * are not lists");
        bool streamed = true;
        for (int n = 1; n <= lists.Length; n++)
        {
            var prefix = lists[..n]; var tail = prefix[CodeStreamText.BlockBoundary(prefix)..];
            var parsed = ChatContent.Blocks(tail);
            if (prefix.EndsWith("- thr") && !(parsed.Last().Kind == "list" && MarkdownList.Items(parsed.Last().Text).Last().Text == "thr")) streamed = false;
            if (prefix.EndsWith("2. sec") && !(parsed.Last().Kind == "list" && MarkdownList.Items(parsed.Last().Text).Select(i => i.Marker).SequenceEqual(["1.", "2."]))) streamed = false;
        }
        check(streamed, "streaming: every open tail of a list parses as a list, and a list cut at a blank line keeps its numbers");

        // Chat figures: one line, a first-text time only when it was measured, no budget in the default view.
        var measured = new AiChatResult("stop", 414, "stub", PromptTokens: 156, CompletionTokens: 103, RequestSeconds: 3.39, TimeToFirstTokenSeconds: 0.001);
        check(measured.ChatFigures(2.14) == $"{103 / 3.39:0.0} tok/s · first text 2.1s · 103 tokens" && measured.ChatFigures(null) == $"{103 / 3.39:0.0} tok/s · 103 tokens"
              && !measured.ChatFigures(null).Contains("first") && !measured.ChatFigures(2.14).Contains("prompt") && !measured.ChatFigures(2.14).Contains("context"),
            $"chat figures: speed, the measured time from Send to the first text (left out when not measured) and tokens; the budget is not in the line ({measured.ChatFigures(2.14)})");

        // The activity line names the phase only: Getting ready, Thinking, Writing, Working, Checking (as on Linux and macOS).
        var phases = new CodeLiveTurn(); var said = new List<string> { phases.Phrase() };
        phases.ModelCallStarted("step"); phases.Reasoning("hm"); said.Add(phases.Phrase());
        phases.Text("Hello"); said.Add(phases.Phrase());
        phases.ToolCallStarted("read_file"); phases.ToolArgs("README.md", 10, 1); said.Add(phases.Phrase());
        phases.ModelCallEnded("step"); phases.ModelCallStarted("review", "Checking the request"); said.Add(phases.Phrase());
        check(string.Join(", ", said) == "Getting ready, Thinking, Writing, Working, Checking",
            $"the activity line says Getting ready, Thinking, Writing, Working, Checking, never a row's label ({string.Join(", ", said)})");

        // The chat reference panel opens only when the user opens something in it.
        check(!new ChatLibraryState().PreviewOpen && !ChatReference.Visible(false, 1600, false) && ChatReference.Visible(true, 1600, false)
              && !ChatReference.Visible(true, 900, false) && ChatReference.Visible(true, 900, true),
            "the reference panel starts closed and opens only when the user opens it; a reply with code does not open it");

        // <think> tags move into thinking, across chunk edges.
        var live = new CodeLiveTurn();
        foreach (var chunk in new[] { "<thi", "nk>weigh", "ing</th", "ink>Answer" }) live.Text(chunk);
        var items = live.Snapshot();
        check(items.Any(i => i.Kind == CodeLiveKind.Thinking && i.Text == "weighing") && items.Any(i => i.Kind == CodeLiveKind.Text && i.Text == "Answer"), "<think>…</think> becomes the thinking row, split across chunks");
        live.Finish();
        check(live.Snapshot().First(i => i.Kind == CodeLiveKind.Thinking).Caption.StartsWith("Thought for 1s", StringComparison.Ordinal), "a short thought says \"Thought for 1s\", never 0s");
        foreach (var (tool, failed) in new[] { ("ask_user", false), ("request_access", false), ("read_file", true) })
        {
            var asked = new CodeLiveTurn(); asked.ToolCallStarted(tool); asked.Finish(); var row = asked.Snapshot().Single(i => i.Kind == CodeLiveKind.Tool);
            check(row.Done && row.Failed == failed, failed ? "a step the run ended inside of did not finish" : "a run that ends with a question did what it was asked: " + row.Label);
        }
        check(CodeLiveLabels.For("create_file", "index.html", null, 412) == "Writing index.html · 412 lines" && CodeLiveLabels.For("read_file", "app.js", null, 0) == "Reading app.js" && CodeLiveLabels.For("run_command", null, "npm test", 0) == "Running npm test", "tool rows say what they do: Writing index.html · 412 lines, Reading app.js, Running npm test");
    }

    static CodeLocalModel Model(SlowStub stub) =>
        new(new AiEndpointProfile { Model = "live-test", Endpoint = "http://127.0.0.1:18141", ManagedCapability = AiCapability.Chat }, "", "default", _ => { }, () => new LocalAiClient(stub));
    static CodeMessage[] Messages => [new("system", CodeProtocol.Instructions + "\nAccess level: Ask before changes."), new("user", "Make the page.")];

    static async Task Native(string area, Action<bool, string> check)
    {
        var page = Page(); string arguments = JsonSerializer.Serialize(new { path = "index.html", content = page });
        var stub = new SlowStub(true, n => n == 1
            ? [.. Pieces("Weighing the layout first.", 4).Select(SlowStub.Reasoning), .. Pieces("I'll write the page now.", 4).Select(SlowStub.Text),
               SlowStub.ToolName("create_file"), .. Pieces(arguments, 160).Select(SlowStub.ToolArguments), SlowStub.Finish("tool_calls")]
            : [.. Pieces(Answer, 4).Select(SlowStub.Text), SlowStub.Finish("stop")]) { Delay = 8 };
        var live = new CodeLiveTurn(); var timeline = new Timeline(live);
        var prior = CodeLive.Sink.Value; CodeLive.Sink.Value = timeline;
        try
        {
            var model = Model(stub);
            var action = await model.Next(Messages, _ => { }, default);
            check(action.Tool == "create_file", "native step: the stub's create_file arrives as the action");
            check(timeline.FirstText > 0 && timeline.FirstText - stub.FirstContentAt < 100 && timeline.FirstText < stub.EndedAt - 500, $"native step: the first text reaches the live turn within one flush ({timeline.FirstText - stub.FirstContentAt:0} ms after it was sent), long before the stream ends");
            check(timeline.ToolStarted > 0 && timeline.ToolStarted < stub.LastArgumentAt - 200, $"native step: the tool row exists {stub.LastArgumentAt - timeline.ToolStarted:0} ms before its arguments finish");
            check(timeline.Path == "index.html" && timeline.FirstPath < stub.LastArgumentAt, "native step: the row knows the file while its content still streams");
            var row = live.Snapshot().First(i => i.Kind == CodeLiveKind.Tool);
            check(row.Label == "Writing index.html · " + page.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length + " lines" || row.Label.StartsWith("Writing index.html · 4", StringComparison.Ordinal), "native step: the row reads \"Writing index.html · N lines\" (" + row.Label + ")");
            var receipt = CodeProtocol.ToolReceipt("create_file", Guid.NewGuid(), "Completed", "created");
            await model.Next([.. Messages, new("assistant", JsonSerializer.Serialize(new { version = 1, message = "I'll write the page now.", tool = new { name = "create_file", arguments = new { path = "index.html", content = "x" } } })), new("user", receipt)], _ => { }, default);
            live.Finish();
            var items = live.Snapshot();
            var texts = items.Where(i => i.Kind == CodeLiveKind.Text).ToList();
            check(texts.Count >= 2 && texts[0].Text.Contains("I'll write the page now.", StringComparison.Ordinal) && texts[^1].Text.Contains("| Chores | 4 |", StringComparison.Ordinal), "the preamble stays: text before the tool call is kept, the answer follows below it");
            check(items.Select(i => i.Kind).SkipWhile(k => k == CodeLiveKind.Ready).SequenceEqual([CodeLiveKind.Thinking, CodeLiveKind.Text, CodeLiveKind.Tool, CodeLiveKind.Text]), "rows read in the order they happened: thinking, preamble, tool, answer");
            check(items.Any(i => i.Kind == CodeLiveKind.Thinking && i.Done && i.Caption.StartsWith("Thought for", StringComparison.Ordinal)), "thinking ends as \"Thought for Ns\"");
            int before = stub.Paths.Count(p => p is "/v1/models" or "/props");
            check(before <= 2, $"server identity is asked once per run, not before every step ({before} identity calls for two steps)");
        }
        finally { CodeLive.Sink.Value = prior; }
    }

    static async Task JsonPath(string area, Action<bool, string> check)
    {
        var page = Page();
        string action = JsonSerializer.Serialize(new { version = 1, message = "Writing the page with a heading and a list.", tool = new { name = "create_file", arguments = new { path = "index.html", content = page } } });
        var stub = new SlowStub(false, _ => [.. Pieces(action, 12).Select(SlowStub.Text), SlowStub.Finish("stop")]) { Delay = 4 };
        var live = new CodeLiveTurn(); var timeline = new Timeline(live);
        var prior = CodeLive.Sink.Value; CodeLive.Sink.Value = timeline;
        try
        {
            var result = await Model(stub).Next(Messages, _ => { }, default);
            check(result.Tool == "create_file" && result.Message.StartsWith("Writing the page", StringComparison.Ordinal), "JSON step: the action parses as before");
            check(timeline.FirstText > 0 && timeline.Texts > 3 && timeline.FirstText < stub.EndedAt - 500, $"JSON step: the \"message\" streams in pieces ({timeline.Texts}) while the action is still arriving");
            check(timeline.ToolStarted > 0 && timeline.ToolStarted < stub.EndedAt - 500 && timeline.Path == "index.html", "JSON step: the tool row and its file appear while the content still streams");
            var text = live.Snapshot().FirstOrDefault(i => i.Kind == CodeLiveKind.Text);
            check(text?.Text == "Writing the page with a heading and a list.", "JSON step: the live text is the message only, never raw JSON");
        }
        finally { CodeLive.Sink.Value = prior; }
    }

    /// <summary>Streams 300 message pieces through the engine: the window must not be refreshed per piece.</summary>
    sealed class Chatty : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation)
        {
            var text = new StringBuilder(); bool first = step++ == 0;
            var pieces = first ? Enumerable.Range(0, 300).Select(i => "word" + i + " ") : Enumerable.Range(0, 300).Select(i => i % 100 == 99 ? "All done."[(i / 100 * 3)..Math.Min(9, i / 100 * 3 + 3 + (i == 299 ? 9 : 0))] : "");
            foreach (var piece in pieces) { text.Append(piece); CodeLive.Sink.Value?.Text(piece); onMessage(text.ToString()); }
            return Task.FromResult(first
                ? new CodeAction(text.ToString(), "create_file", JsonSerializer.SerializeToElement(new { path = "notes.txt", content = "one\ntwo\n" }))
                : new CodeAction("All done.", null, default));
        }
    }

    static async Task Engine(string area, Action<bool, string> check)
    {
        var workspace = Path.Combine(area, "live-workspace"); Directory.CreateDirectory(workspace);
        using var store = new CodeStore(Path.Combine(area, "live-state"));
        var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits;
        int refreshes = 0;
        await new CodeEngine(store, new Chatty(), (_, _) => Task.FromResult(true), () => refreshes++).Run(session, "Write notes.", default);
        check(session.State == "Completed" && File.Exists(Path.Combine(workspace, "notes.txt")), "engine run with 600 streamed pieces completes");
        check(refreshes < 60, $"the engine refreshes the window on changes of shape, not per streamed piece ({refreshes} refreshes for 600 pieces)");
        var items = session.Live!.Snapshot();
        var tool = items.FirstOrDefault(i => i.Kind == CodeLiveKind.Tool);
        check(tool is { Done: true, Failed: false } && tool.Activity != null && tool.Label.Contains("notes.txt", StringComparison.Ordinal), "the tool row is linked to its activity and turns ✓ when the engine records the result (" + tool?.Label + ")");
        await Task.Delay(300);
        check(session.Live.Snapshot().First(i => i.Kind == CodeLiveKind.Tool).Seconds == tool!.Seconds, "a finished tool row's clock stops; it does not keep counting with the run");
        check(items.Count(i => i.Kind == CodeLiveKind.Text) == 2 && items.Last(i => i.Kind == CodeLiveKind.Text).TurnIndex is int at && session.Turns[at].Text == "All done.", "streamed replies are linked to their turns, so the finished thread reuses them in place");
    }

    static void Saves(string area, Action<bool, string> check)
    {
        var workspace = Path.Combine(area, "save-workspace"); Directory.CreateDirectory(workspace);
        string root = Path.Combine(area, "save-state");
        Guid id;
        using (var store = new CodeStore(root))
        {
            var session = store.New(workspace); id = session.Id;
            store.BeginRun();
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++) { session.Title = "Title " + i; session.Draft = new string('x', 20_000); store.Save(session); }
            double ms = clock.Elapsed.TotalMilliseconds;
            check(ms < 1500, $"200 saves during a run return without waiting on the disk ({ms:0} ms)");
            store.EndRun();
        }
        var file = Path.Combine(root, "code-sessions", id.ToString("N") + ".json");
        check(File.ReadAllText(file).Contains("\"Title 199\"", StringComparison.Ordinal), "the newest save lands on disk when the run ends (flushed)");
    }
}
