using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/agent-loop.md §16: what a model thought goes back with its earlier replies when its template keeps it, and
/// gives way before anything else when the context fills up.</summary>
static class KeptThinkingChecks
{
    /// <summary>Counts the thinking it is sent too, at four characters a token.</summary>
    sealed class Window(int window) : ICodeContextModel
    {
        public int Summaries;
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct)
        {
            int tokens = messages.Sum(m => m.Content.Length + (m.ReasoningContent?.Length ?? 0)) / 4;
            return Task.FromResult(new CodeContextUsage(tokens, window, Math.Max(0, window - tokens), "fixture"));
        }
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) { Summaries++; return Task.FromResult(new CodeDigest("Goals: count. Decisions: none. Completed work: counting. Open work: none. Caveats: none.")); }
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(new CodeAction("ok", null, default));
    }
    static string?[] Thoughts(JsonElement chat) => chat.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == "assistant")
        .Select(m => m.TryGetProperty("reasoning_content", out var thought) ? thought.GetString() : null).ToArray();

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "kept-thinking"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name)
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace); File.WriteAllText(Path.Combine(workspace, "a.txt"), "alpha\n");
            var session = store.New(workspace); session.Permission = CodePermission.ReadOnly; return session;
        }

        // ── what is sent ─────────────────────────────────────────────────────────────────────
        foreach (bool native in new[] { true, false })
            foreach (bool keeps in new[] { true, false })
            {
                var step = Event(new { reasoning_content = "I should read a.txt." }) + (native
                    ? Event(new { tool_calls = new[] { new { index = 0, id = "c", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"a.txt\"}" } } } }, "tool_calls")
                    : Event(new { content = "{\"version\":2,\"message\":\"\",\"tools\":[{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}]}" }, "stop"));
                var last = Event(new { reasoning_content = "It says alpha." }) + Event(new { content = native ? "alpha" : "{\"version\":2,\"message\":\"alpha\",\"tools\":[]}" }, "stop");
                var server = new ScriptedModelServer(Stream(step + "data: [DONE]\n\n"), Stream(last + "data: [DONE]\n\n")) { NativeTools = native, KeepsThinking = keeps };
                var session = Fresh($"sent-{native}-{keeps}");
                await new CodeEngine(store, server.Coder(), (_, _) => Task.FromResult(false), () => { }).Run(session, "What does a.txt say?", default);
                var sent = Thoughts(server.Chats[^1]);
                check(session.State == "Completed" && server.Chats.Count == 2 && sent.Length == 1 && sent[0] == (keeps ? "I should read a.txt." : null) && session.Messages.Count(m => m.ReasoningContent != null) == 2,
                    $"§16 {(native ? "with tool calls" : "with calls as text")} the thinking {(keeps ? "goes back when the template keeps it" : "stays in the session when it does not")}: {session.State}, {string.Join("|", sent)}");
            }

        // ── what gives way ───────────────────────────────────────────────────────────────────
        var system = new CodeMessage("system", "You are Mason.");
        string Reply(string tool, object args) => JsonSerializer.Serialize(new { version = 1, message = "", tool = new { name = tool, arguments = args } }, CodeProtocol.ModelJson);
        CodeSession Long(string name, int steps, int thinking, int result)
        {
            var s = Fresh(name); s.Messages.Add(new("user", "Count the lines."));
            for (int i = 0; i < steps; i++)
            {
                s.Messages.Add(new("assistant", Reply("read_file", new { path = "a.txt" })) { ReasoningContent = $"thought {i:00} " + new string('t', thinking) });
                s.Messages.Add(new("user", JsonSerializer.Serialize(new { tool_result = "read_file", activity_id = Guid.NewGuid().ToString(), state = "Completed", result = new string('r', result) })));
            }
            return s;
        }
        static int Left(IEnumerable<CodeMessage> sent) => sent.Count(m => m.ReasoningContent != null);
        static int Tokens(IEnumerable<CodeMessage> sent) => sent.Sum(m => m.Content.Length + (m.ReasoningContent?.Length ?? 0)) / 4;

        var light = Long("light", 20, 4000, 200); var room = new Window(25000);
        var sent1 = await CodeContext.Prepare(light, system, room, () => store.Save(light), _ => { }, default);
        int left = Left(sent1), tokens = Tokens(sent1);
        check(left is > 1 and < 20 && tokens < 15000 && tokens + 1002 >= 15000 && sent1.Where(m => m.Role == "assistant").TakeLast(left).All(m => m.ReasoningContent != null) && sent1.Count(m => m.Content.Contains("rrrr")) == 20 && room.Summaries == 0,
            $"§16 at three quarters the oldest thinking gives way, as little as brings the prompt under 60%, and no result is cleared: {left} left, {tokens} tokens");
        check(light.Activities.Single() is { Tool: CodeCompactionLine.ThinkingTool, State: "Completed" } said && CodeCompactionLine.For(said) == "Cleared old thinking to make room" && !CodeLiveLabels.IsTool(said.Tool) &&
              light.Messages.Count(m => m.ReasoningContent != null) == 20 && ModelRecords.FromRun(light, 0).Cleared == 0,
            "§16 the thread says so in one line, and the session keeps every thought");
        light.PromptTokens = null; var again = await CodeContext.Prepare(light, system, room, () => store.Save(light), _ => { }, default);
        check(Left(again) == left && light.Activities.Count == 1, "§16 what gave way stays out of later prompts, so the start of the prompt does not change again");
        var saved = JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(Path.Combine(store.Root, "code-sessions", light.Id.ToString("N") + ".json")))!;
        check(saved.DroppedThinkingBefore == light.DroppedThinkingBefore && light.DroppedThinkingBefore > 0, "§16 and it is saved with the session");

        var heavy = Long("heavy", 20, 400, 4000); var heavyRoom = new Window(28000);
        var sent2 = await CodeContext.Prepare(heavy, system, heavyRoom, () => store.Save(heavy), _ => { }, default);
        check(Left(sent2) == 1 && sent2.Count(m => m.Content.Contains("[Cleared to save room")) == 12 && heavyRoom.Summaries == 0 && heavy.Activities.Single().Tool == CodeCompactionLine.ClearedTool,
            $"§16 when thinking alone is not enough old results are cleared too; the newest thought stays: {Left(sent2)} left");

        var silent = Long("silent", 20, 0, 4000); foreach (int i in Enumerable.Range(0, silent.Messages.Count)) silent.Messages[i] = silent.Messages[i] with { ReasoningContent = null };
        await CodeContext.Prepare(silent, system, new Window(26000), () => store.Save(silent), _ => { }, default);
        check(silent.DroppedThinkingBefore == 0 && silent.Activities.Single().Tool == CodeCompactionLine.ClearedTool, "§16 a session without thinking is shortened as before");

        // One thought can be longer than a small context: then it goes as well.
        var tiny = Long("tiny", 1, 20000, 200);
        var sent3 = await CodeContext.Prepare(tiny, system, new Window(4096), () => store.Save(tiny), _ => { }, default);
        check(Left(sent3) == 0 && sent3.Any(m => m.Content.Contains("rrrr")), "§16 a thought longer than the context does not stop the run");

        // Going back before the place where thinking gave way lets the earlier thinking go along again.
        int dropped = light.DroppedThinkingBefore; var copy = CodeSanitizedCopy.Of(light);
        check(copy.DroppedThinkingBefore == dropped, "§16 a copy of the session leaves out the same thinking");
    }
}
