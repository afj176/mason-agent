using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>A reply that repeats itself is stopped, and a model that is squeezed too far says so (docs/design/repeating-replies.md).
/// shared/tests/repeating-replies.json holds the cases every platform runs.</summary>
static class RepeatingReplyChecks
{
    const string Line = "- The site will be a simple, single-page, and will have no external links.\n";
    static string Many(string text, int times) => string.Concat(Enumerable.Range(1, times).Select(n => text.Replace("{n}", n.ToString())));
    /// <summary>A reply that arrives in small pieces, the way a model writes. It goes on after what is needed to notice it.</summary>
    static string Pieces(string text, Func<string, object> delta, int size = 7) =>
        string.Concat(Enumerable.Range(0, (text.Length + size - 1) / size).Select(i => Event(delta(text.Substring(i * size, Math.Min(size, text.Length - i * size))))));
    static object Content(string piece) => new { content = piece };
    static object Thought(string piece) => new { reasoning_content = piece };

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "repeating-replies"); Directory.CreateDirectory(root);
        string? folder = AppContext.BaseDirectory;
        while (folder != null && !File.Exists(Path.Combine(folder, "shared", "tests", "repeating-replies.json"))) folder = Path.GetDirectoryName(folder);
        using var shared = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder ?? throw new FileNotFoundException("shared/tests/repeating-replies.json"), "shared", "tests", "repeating-replies.json")));

        // ── the cases every platform runs ────────────────────────────────────────────────────
        foreach (var one in shared.RootElement.GetProperty("texts").EnumerateArray())
        {
            var text = string.Concat(one.GetProperty("parts").EnumerateArray().Select(p => Many(p[0].GetString()!, p[1].GetInt32())));
            int? wanted = one.GetProperty("keeps") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null;
            var kept = new List<int?>();
            foreach (int size in new[] { 1, 3, 399, 400, 401, 5000, text.Length })
            {
                var watch = new CodeReplyRepeats(one.GetProperty("kind").GetString() == "written"); int fed = 0;
                while (fed < text.Length && !watch.Found) { int take = Math.Min(size, text.Length - fed); watch.Add(text.AsSpan(fed, take)); fed += take; }
                kept.Add(watch.Found ? fed - watch.Excess : null);
            }
            check(kept.All(k => k == wanted), "repeating text: " + one.GetProperty("name").GetString() + (kept.All(k => k == wanted) ? "" : $" (wanted {wanted}, got {string.Join(", ", kept)})"));
        }
        foreach (var one in shared.RootElement.GetProperty("calls").EnumerateArray())
        {
            var streamed = new CodeStreamedCalls(); int index = 0;
            foreach (var call in one.GetProperty("calls").EnumerateArray())
                for (int n = 1; n <= call[2].GetInt32(); n++, index++)
                    streamed.Add(JsonSerializer.SerializeToElement(new { index, id = "call_" + index, function = new { name = call[0].GetString(), arguments = call[1].GetString()!.Replace("{n}", n.ToString()) } }));
            streamed.Finished();
            check(streamed.Repeats == one.GetProperty("stops").GetBoolean(), "calls in one reply: " + one.GetProperty("name").GetString());
        }

        foreach (var one in shared.RootElement.GetProperty("squeezed").EnumerateArray())
        {
            var profile = new ModelMemoryProfile(1, 1, 1, 65536, "") { Numbers = one.GetProperty("numbers").GetDouble(), LayerBits = one.GetProperty("layerBits").GetDouble() };
            bool far = one.GetProperty("tooFar").GetBoolean();
            check(profile.SqueezedTooFar == far && ModelsCard.CodingLine(65536, null, profile) == (far ? (ModelsCard.SqueezedTooFar, SizeTone.Warn) : ("Enough for coding sessions", SizeTone.Good)), "squeezed too far: " + one.GetProperty("name").GetString());
        }
        foreach (var one in shared.RootElement.GetProperty("lists").EnumerateArray())
        {
            var tensors = one.GetProperty("tensors").EnumerateArray().Select(t => new GgufTensor(t[0].GetString()!, t[1].GetDouble(), t[2].GetUInt32(), t[3].GetUInt64())).ToArray();
            double numbers = one.GetProperty("numbers").GetDouble(), bits = one.GetProperty("layerBits").GetDouble();
            var known = GgufTensors.From(tensors, 0, one.GetProperty("file").GetInt64()); var both = GgufTensors.Sum([known, known]);
            check(known != null && known.Numbers == numbers && Math.Abs(known.LayerBits - bits) < .001 && both!.Numbers == 2 * numbers && Math.Abs(both.LayerBits - bits) < .001, "bits in the layers: " + one.GetProperty("name").GetString());
        }
        check(ModelsCard.SqueezedTooFar == "Squeezed too far to follow instructions. Try a 4-bit size." && ModelsCard.CodingLine(2048, null, null).Tone == SizeTone.Warn, "the words are the same on every platform, and without a profile the context decides");

        // ── a coding session ─────────────────────────────────────────────────────────────────
        using var store = new CodeStore(Path.Combine(root, "profile")); int runs = 0;
        CodeSession Fresh()
        {
            var project = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(project); File.WriteAllText(Path.Combine(project, "a.txt"), "alpha\n");
            var session = store.New(project); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build"; return session;
        }
        CodeEngine Engine(ICodeModel model, bool assists = true) => new(store, model, (_, _) => Task.FromResult(true), () => { }) { Assists = assists };
        var loops = new (string How, bool Native, Func<string> Body)[]
        {
            ("its words", true, () => Pieces("I will build it.\n\n" + Many(Line, 400), Content)),
            ("its thinking", true, () => Pieces(Many("So 17 + 26 is 43. The answer is 43. ", 900), Thought)),
            ("a file it writes", true, () => Event(new { tool_calls = new[] { new { index = 0, id = "c", type = "function", function = new { name = "write_file", arguments = "{\"path\":\"index.html\",\"content\":\"<html>\\n" } } } })
                + Pieces(Many("</body>\\n</html>\\n", 900), piece => new { tool_calls = new[] { new { index = 0, function = new { arguments = piece } } } }, 11)),
            ("the same call", true, () => string.Concat(Enumerable.Range(0, 60).Select(i => Event(new { tool_calls = new[] { new { index = i, id = "c" + i, type = "function", function = new { name = "read_file", arguments = "{\"path\":\"a.txt\"}" } } } })))),
            ("its words in Mason's JSON format", false, () => Pieces("{\"version\":2,\"message\":\"" + Many("The site will be a simple page. ", 900), Content)),
        };
        foreach (var (how, native, body) in loops)
        {
            // The stream has no end: only a reply that is stopped gets past it.
            var session = Fresh(); session.Live = new CodeLiveTurn();
            string answer = native ? "It is built." : JsonSerializer.Serialize(new { version = 2, message = "It is built.", tools = Array.Empty<object>() });
            var server = new ScriptedModelServer((_, turn) => turn < 2 ? Stream(body()) : Words(answer)) { NativeTools = native };
            await Engine(server.Coder()).Run(session, "Build me a site.", default);
            var asked = Said(server.Chats[^1], "user");
            check(session.State == "Completed" && server.Chats.Count == 3 && session.Turns.Last().Text == "It is built." && session.Activities.Count == 0 && asked.Split(CodeReplyRepeats.AskAgain).Length == 3
                && !server.Chats[^1].GetRawText().Contains("single-page, and will") && server.Chats[1].GetProperty("repeat_penalty").GetDouble() == 1.18 && !server.Chats[0].TryGetProperty("repeat_penalty", out _),
                "a reply that repeats " + how + " is stopped and asked again, and the model never reads it");
            check(session.Caught.Count(c => c.Kind == CodeCaught.Loop) == 2 && session.Live.Snapshot().Where(i => i.Kind == CodeLiveKind.Text).All(i => i.Text.Trim() == "It is built."), "what repeats " + how + " leaves the thread, and the ledger says so");

            var stuck = Fresh(); var never = new ScriptedModelServer((_, _) => Stream(body())) { NativeTools = native };
            await Engine(never.Coder()).Run(stuck, "Build me a site.", default);
            check(stuck.State == "Stopped" && never.Chats.Count == 3 && stuck.Ending?.Code == CodeRunEnding.ModelLoop && stuck.RepeatStop is { Tool: "", Times: 3 } && stuck.Detail.Contains(" kept repeating itself, so Mason stopped it. Nothing was changed.")
                && stuck.RepeatStop.Explanation(false).Contains(" wrote the same text over and over, 3 replies in a row. Mason stopped here instead of looping."), "the third reply in a row that repeats " + how + " ends the run as a model loop");
        }
        var plain = Fresh(); var bare = new ScriptedModelServer((_, _) => Stream(loops[0].Body()));
        await Engine(bare.Coder(), assists: false).Run(plain, "Build me a site.", default);
        check(bare.Chats.Count == 1 && plain.Ending?.Code == CodeRunEnding.ModelLoop && plain.RepeatStop!.Explanation(false).Contains(" wrote the same text over and over. Mason stopped here"), "with the assists off the first one ends the run");
        var between = Fresh(); var mixed = new ScriptedModelServer((_, turn) => turn is 2 ? Calls("tool_calls", Call("write_file", new { path = "b.txt", content = "beta\n" })) : turn < 6 ? Stream(loops[0].Body()) : Words("Done."));
        await Engine(mixed.Coder()).Run(between, "Build me a site.", default);
        check(mixed.Chats.Count == 6 && between.Ending is { Code: CodeRunEnding.ModelLoop, Kept: 1 } && between.Detail.EndsWith("Your work so far is kept."), "only replies in a row count, and the work so far is kept");
        var listed = Fresh(); string list = "<ul>\n" + Many("  <li>Lorem ipsum dolor sit amet</li>\n", 60) + "</ul>\n";
        await Engine(new ScriptedModelServer(Calls("tool_calls", Call("write_file", new { path = "list.html", content = list })), Words("Done.")).Coder()).Run(listed, "Write a long list.", default);
        check(listed.State == "Completed" && File.ReadAllText(Path.Combine(listed.Workspace, "list.html")).ReplaceLineEndings("\n") == list, "a file with the same line many times is written");

        // ── a summary, a review and Chat ─────────────────────────────────────────────────────
        var sums = new ScriptedModelServer((_, turn) => turn == 0 ? Stream(Pieces(Many(Line, 400), Content)) : Words("## The request\nBuild a site."));
        var digest = await sums.Coder().Summarize(CodeContext.DigestRequest("", "USER: hi"), default);
        check(digest.Text == "## The request\nBuild a site." && sums.Chats.Count == 2 && Said(sums.Chats[1], "user").Contains("The previous summary was cut off"), "a summary that repeats itself counts as one that was cut off");
        Exception? refused = null;
        try { await new ScriptedModelServer((_, _) => Stream(Pieces(Many(Line, 400), Content))).Coder().Summarize(CodeContext.DigestRequest("", "USER: hi"), default); } catch (Exception e) { refused = e; }
        check(refused is InvalidDataException && refused.Message.StartsWith("The model's summary of the work was still incomplete", StringComparison.Ordinal), "two such summaries save no checkpoint");

        async Task<(CodeReplyRepeatsException? Loop, string Text, string Thinking)> Chat(string body)
        {
            var text = new StringBuilder(); var thinking = new StringBuilder(); CodeReplyRepeatsException? loop = null;
            using var client = new LocalAiClient(new ScriptedModelServer((_, _) => Stream(body)));
            try { await client.StreamChat(Profile, "", [new("user", "Tell me.")], 4096, part => text.Append(part), default, part => thinking.Append(part)); }
            catch (CodeReplyRepeatsException e) { loop = e; e.Trim(text, thinking); }
            return (loop, text.ToString(), thinking.ToString());
        }
        var told = await Chat(Pieces("Here is the plan.\n\n" + Many(Line, 400), Content));
        check(told.Loop?.Message == CodeReplyRepeatsException.Words && told.Text == "Here is the plan.\n\n" + Line, "an answer in Chat that repeats itself keeps its first copy");
        var mused = await Chat(Pieces("Let me see.\n" + Many(Line, 400), Thought));
        check(mused.Loop != null && mused.Thinking == "Let me see.\n" + Line && mused.Text.Length == 0, "so does its thinking");
        var poem = await Chat(Pieces(Many(Line, 40), Content) + Event(new { }, "stop") + "data: [DONE]\n\n");
        check(poem.Loop == null && poem.Text == Many(Line, 40), "an answer in Chat may say the same line forty times");
    }
}
