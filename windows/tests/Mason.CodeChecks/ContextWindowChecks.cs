using System.Diagnostics;
using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §9: the size of the model's context decides when a session is shortened, at 75%. No
/// count of messages or characters does it earlier, and none refuses what the context can hold.</summary>
static class ContextWindowChecks
{
    static string Json(object value) => JsonSerializer.Serialize(value);

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "context-window"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int runs = 0;
        // A session that has read `steps` files of `size` characters each.
        CodeSession Grown(int steps, int size)
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder);
            var session = store.New(folder); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
            session.Messages.Add(new("user", Json(new { request = "Read the modules.", references = Array.Empty<object>() })));
            for (int i = 0; i < steps; i++)
            {
                session.Messages.Add(new("assistant", Json(new { version = 1, message = "", tool = new { name = "read_file", arguments = new { path = "module" + i + ".py" } } })));
                session.Messages.Add(new("user", CodeProtocol.ToolReceipt("read_file", Guid.NewGuid(), "Completed", Text(size, i))));
            }
            session.Turns.Add(new() { Role = "user", Text = "Read the modules." }); session.Turns.Add(new() { Role = "assistant", Text = "Read." }); session.Messages.Add(new("assistant", Json(new { version = 1, message = "Read.", tool = (object?)null })));
            return session;
        }
        static string Text(int size, int seed) => string.Concat(Enumerable.Range(0, size / 25 + 1).Select(i => $"value_{seed}_{i} = {i * 7 % 1000}\n".PadLeft(25)))[..size];
        static int Tokens(JsonElement chat) => chat.GetProperty("messages").GetRawText().Length / 4;
        async Task<ScriptedModelServer> Step(CodeSession session, int context)
        {
            var server = new ScriptedModelServer((chat, _) => Said(chat, "system").Contains("condense a coding session") ? Words("## The request\nRead the modules.\n## What's left\nNothing.") : Words("Done.")) { Context = context };
            await new CodeEngine(store, server.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(session, "Go on.", default); return server;
        }
        static bool Shortened(CodeSession session) => session.Checkpoints.Count > 0 || session.ClearedResultsBefore > 0;

        // ── a large context ──────────────────────────────────────────────────────────────────
        var many = Grown(300, 600); var whole = await Step(many, 262_144);
        check(many.State == "Completed" && whole.Chats.Count == 1 && !Shortened(many) && whole.Chats[0].GetProperty("messages").GetArrayLength() > 600,
            $"600 messages that fill {Tokens(whole.Chats[0]) * 100 / 262_144}% of the context are sent as they are: {many.State}, {many.Detail}");
        var wide = Grown(20, 20_000); whole = await Step(wide, 262_144);
        check(wide.State == "Completed" && whole.Chats.Count == 1 && !Shortened(wide), $"400,000 characters that fill {Tokens(whole.Chats[0]) * 100 / 262_144}% of the context are sent as they are");
        var sized = Grown(60, 4_000); await Step(sized, 1_048_576); int prompt = sized.PromptTokens!.Value;
        foreach (var (share, shortened) in new[] { (74, false), (76, true) })
        {
            var session = Grown(60, 4_000); await Step(session, prompt * 100 / share);
            check(session.State == "Completed" && Shortened(session) == shortened, $"a prompt that fills {share}% of the context is {(shortened ? "shortened" : "sent whole")}");
        }

        // ── attached files ───────────────────────────────────────────────────────────────────
        var attached = Grown(0, 0);
        for (int i = 0; i < 6; i++) { File.WriteAllText(Path.Combine(attached.Workspace, $"big{i}.py"), Text(40_000, i)); attached.References.Add($"big{i}.py"); }
        whole = await Step(attached, 262_144);
        check(attached.State == "Completed" && Enumerable.Range(0, 6).All(i => Said(whole.Chats[0], "user").Contains($"value_{i}_1599")), "six attached files of 40 KB go to the model whole: " + attached.Detail);

        // ── one very long call ───────────────────────────────────────────────────────────────
        var page = Text(150_000, 9); var file = Grown(0, 0);
        var writer = new ScriptedModelServer(Calls("tool_calls", Call("write_file", new { path = "native.txt", content = page })), Words("<tool_call>\n" + Json(new { name = "write_file", arguments = new { path = "text.txt", content = page } }) + "\n</tool_call>"), Words("Done.")) { Context = 262_144, Template = "{% if tools %}<tool_call>\n{{ call | tojson }}\n</tool_call>{% endif %}" };
        await new CodeEngine(store, writer.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(file, "Write the long files.", default);
        check(file.State == "Completed" && File.ReadAllText(Path.Combine(file.Workspace, "native.txt")) == page && File.ReadAllText(Path.Combine(file.Workspace, "text.txt")) == page, "a file of 150,000 characters is written in one call, and the run goes on after it: " + file.Detail);

        // ── a small context after a large one ────────────────────────────────────────────────
        var moved = Grown(1000, 900); var small = await Step(moved, 8_192);
        check(moved.State == "Completed" && moved.Checkpoints.Count == 1 && small.Chats.Count is > 1 and <= 66 && Tokens(small.Chats[^1]) < 8_192 * 3 / 4,
            $"a session of 2,000 messages goes on in a context of 8,192 tokens after {small.Chats.Count - 1} summary calls: {moved.State}, {moved.Detail}");

        // ── an unknown context ───────────────────────────────────────────────────────────────
        var system = new CodeMessage("system", "Rules."); string? said = null;
        try { await CodeContext.Prepare(Grown(100, 100), system, new NoCounter(), () => { }, _ => { }, default); } catch (InvalidOperationException e) { said = e.Message; }
        check((await CodeContext.Prepare(Grown(80, 100), system, new NoCounter(), () => { }, _ => { }, default)).Length == 163 && said?.Contains("Mason keeps to 180 messages and 160,000 characters") == true, "where the context's size is unknown a small limit holds, and Mason says which: " + said);

        // ── speed ────────────────────────────────────────────────────────────────────────────
        var large = Grown(1000, 900); await Step(large, 1_048_576); // the first step also starts the store and the serializer
        // The app runs a session on its window's thread, so what matters is how long one step holds that thread.
        var clock = Stopwatch.StartNew(); var (held, server2) = Window.Run(() => Step(large, 1_048_576)); clock.Stop();
        check(large.State == "Completed" && server2.Chats[^1].GetProperty("messages").GetArrayLength() > 2000 && clock.Elapsed < TimeSpan.FromSeconds(8),
            $"a step in a session of 2,000 messages takes {clock.ElapsedMilliseconds:N0} ms of Mason's own time and holds the window for {held.TotalMilliseconds:N0} ms at most");
    }
    /// <summary>One thread with a queue, as the app's window has, that knows how long its longest turn took.</summary>
    sealed class Window : SynchronizationContext
    {
        readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Work, object? State)> queue = [];
        public override void Post(SendOrPostCallback work, object? state) => queue.Add((work, state));
        public static (TimeSpan Longest, T Result) Run<T>(Func<Task<T>> work)
        {
            var longest = TimeSpan.Zero; T result = default!; Exception? failed = null;
            var thread = new Thread(() =>
            {
                var window = new Window(); SetSynchronizationContext(window); Task<T>? running = null;
                window.Post(_ => { running = work(); running.ContinueWith(_ => window.queue.CompleteAdding(), TaskScheduler.Default); }, null);
                foreach (var (turn, state) in window.queue.GetConsumingEnumerable()) { var clock = Stopwatch.StartNew(); turn(state); if (clock.Elapsed > longest) longest = clock.Elapsed; }
                try { result = running!.GetAwaiter().GetResult(); } catch (Exception e) { failed = e; }
            });
            thread.Start(); thread.Join();
            return failed == null ? (longest, result) : throw failed;
        }
    }
    /// <summary>A model that cannot say how large its context is.</summary>
    sealed class NoCounter : ICodeModel
    {
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(new CodeAction("Done.", null, default));
    }
}
