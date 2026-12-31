using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §9: a run goes on when its context is small, gets smaller, or holds less than Mason
/// counted. What the model has not answered yet stays with it as long as it fits.</summary>
static class SmallContextChecks
{
    const string Summary = "## The request\nRead the modules.\n## What's left\nNothing.";
    static string Json(object value) => JsonSerializer.Serialize(value);
    static string Lines(int count, int file = 0) => string.Concat(Enumerable.Range(0, count).Select(i => $"value_{file}_{i} = {i * 7 % 1000}\n"));
    static bool Digest(JsonElement chat) => Said(chat, "system").Contains("condense a coding session");
    static JsonElement[] Steps(ScriptedModelServer server) => server.Chats.Where(c => !Digest(c)).ToArray();
    static int Summaries(ScriptedModelServer server) => server.Chats.Count(Digest);
    /// <summary>The tool results that went with this step, how many tokens it took, and what the user's messages in the last request said.</summary>
    static string[] Results(ScriptedModelServer server, int step) => Steps(server) is var steps && step >= steps.Length ? [] : steps[step].GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == "tool").Select(m => m.GetProperty("content").GetString()!).ToArray();
    static int Tokens(ScriptedModelServer server, int step) => Steps(server) is var steps && step >= steps.Length ? int.MaxValue : Prompt(steps[step]);
    static string Asked(ScriptedModelServer server) => server.Chats.Count == 0 ? "" : Said(server.Chats[^1], "user");
    static bool LeftOut(string result) => result.Contains("[Cleared to save room: ");
    static HttpResponseMessage Refused(string answer, int status = 400) => new((HttpStatusCode)status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
    static HttpResponseMessage Refused(int prompt, int context) => Refused(Json(new { error = new { code = 400, message = "the request exceeds the available context size, try increasing it", type = "exceed_context_size_error", n_prompt_tokens = prompt, n_ctx = context } }));

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "small-context"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int runs = 0;
        CodeSession New()
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "long.txt"), Lines(3000));
            var session = store.New(folder); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build"; return session;
        }
        // A session that has read this many files of this size, or said as much without reading.
        CodeSession Grown(int steps, int size, bool results = true)
        {
            var session = New();
            session.Messages.Add(new("user", Json(new { request = "Read the modules.", references = Array.Empty<object>() })));
            for (int i = 0; i < steps; i++)
            {
                var text = $"module {i}\n" + new string('m', size);
                if (results) session.Messages.Add(new("assistant", Json(new { version = 1, message = "", tool = new { name = "read_file", arguments = new { path = "module" + i + ".py" } } })));
                session.Messages.Add(results ? new("user", CodeProtocol.ToolReceipt("read_file", Guid.NewGuid(), "Completed", text)) : new("assistant", Json(new { version = 1, message = text, tool = (object?)null })));
            }
            session.Messages.Add(new("assistant", Json(new { version = 1, message = "Read.", tool = (object?)null })));
            session.Turns.Add(new() { Role = "user", Text = "Read the modules." }); session.Turns.Add(new() { Role = "assistant", Text = "Read." });
            return session;
        }
        async Task<ScriptedModelServer> Go(CodeSession session, string request, ScriptedModelServer server)
        {
            await new CodeEngine(store, server.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(session, request, default); return server;
        }
        // Answers in words, after these calls: one reply of calls a step.
        static ScriptedModelServer Server(int context, string summary = Summary, int others = 0, params (string, string)[][] calls)
        {
            int step = 0;
            return new((chat, _) => Digest(chat) ? Words(summary) : step < calls.Length ? Calls("tool_calls", calls[step++]) : Words("Done.")) { Context = context, Others = others };
        }
        static (string, string) Read(int from, int lines, string path = "long.txt") => Call("read_file", new { path, offset = from, limit = lines });
        static int Room(int context) => context - Math.Clamp(context / 4, 512, 8192) / 2;
        // What a prompt holds beside what is said: rules and tools.
        var empty = New(); await Go(empty, "Hello.", Server(262_144)); int beside = empty.PromptTokens!.Value;

        // ── what the model has not answered yet ──────────────────────────────────────────────
        var one = New(); for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(one.Workspace, $"f{i}.txt"), Lines(250, i));
        var server = await Go(one, "Read every file.", Server(beside + 4_000, calls: Enumerable.Range(0, 12).Select(i => new[] { Read(1, 250, $"f{i}.txt") }).ToArray()));
        int missed = Enumerable.Range(0, 12).Count(i => Results(server, i + 1) is not [.., var last] || !last.Contains($"value_{i}_0 ") || !last.Contains($"value_{i}_249 "));
        check(one.State == "Completed" && Steps(server).Length == 13 && missed == 0 && Summaries(server) is > 0 and < 12, $"each of 12 files is there when the model answers with it, in a context of {server.Context:N0} tokens ({beside:N0} are rules and tools) with {Summaries(server)} summaries: {missed} missed, {one.State}, {one.Detail}");

        async Task<(CodeSession Session, ScriptedModelServer Server)> Many(int files, int lines, int context)
        {
            var session = New(); return (session, await Go(session, "Read it.", Server(context, calls: Enumerable.Range(0, files).Select(i => Read(i * lines + 1, lines)).ToArray())));
        }
        var (whole, _) = await Many(12, 100, 262_144); var (many, server12) = await Many(12, 100, whole.PromptTokens!.Value * 100 / 83);
        check(many.State == "Completed" && Results(server12, 1) is { Length: 12 } twelve && !twelve.Any(LeftOut), "twelve files read in one reply that fill 83% of the context are all there: " + many.Detail);
        (whole, var measured) = await Many(10, 200, 262_144); var (over, server10) = await Many(10, 200, whole.PromptTokens!.Value * 100 / 110);
        string[] read = Results(server10, 1), all = Results(measured, 1); int each = all[0].Length / 4, took = Tokens(server10, 1);
        check(over.State == "Completed" && read.Length == 10 && LeftOut(read[0]) && read.SkipWhile(LeftOut).All(r => !LeftOut(r)) && read[^1] == all[^1] && took <= Room(server10.Context) && took + each > Room(server10.Context),
            $"of ten files that fill 110% of the context as many of the newest stay as fit: {read.Count(r => !LeftOut(r))} stay, {took:N0} of {server10.Context:N0} tokens, one takes {each:N0}: {over.State}, {over.Detail}");

        // A run that stopped at its step limit after it read a long file, in a context large enough for anything.
        async Task<(CodeSession Session, string Result)> Paused(int files)
        {
            var session = Grown(files, 2_000); session.ActionLimit = 1; await Go(session, "Read the file.", Server(262_144, calls: [Call("read_file", new { path = "long.txt" })])); session.ActionLimit = null;
            return (session, session.Messages[^1].Content);
        }
        var (alone, long1) = await Paused(0); server = await Go(alone, CodeEngine.ContinueRequest, Server(beside + 5_000));
        read = Results(server, 0);
        check(alone.State == "Completed" && long1.Length > 25_000 && Summaries(server) == 0 && read is [var cut] && cut.Length is > 2_000 and < 6_000 && cut.Contains("value_0_1 ") && cut.Contains(" characters left out of the middle to fit the model's context. Read a smaller range"),
            $"a result that is too long by itself in a smaller context gives up its middle ({long1.Length:N0} characters, then {read.LastOrDefault()?.Length:N0}): {alone.State}, {alone.Detail}");
        check(alone.Messages.Any(m => m.Content == long1) && Tokens(server, 0) <= Room(server.Context), "the session keeps the whole result");
        var (older, long2) = await Paused(8); server = await Go(older, CodeEngine.ContinueRequest, Server((beside + long2.Length / 4) * 100 / 72));
        read = Results(server, 0);
        check(older.State == "Completed" && Summaries(server) == 1 && read is [.., var kept] && kept.Contains("value_0_1 ") && !kept.Contains("left out of the middle to fit the model's context. Read a smaller range") == !long2.Contains("left out of the middle") && kept.Length > 25_000,
            $"the steps before give way to a long result that still fits: {read.LastOrDefault()?.Length:N0} characters, {Summaries(server)} summaries, {older.State}, {older.Detail}");

        // ── a request that fits no context ───────────────────────────────────────────────────
        foreach (var (words, summary) in new[] { ("a summary", Summary), ("no summary", "") })
        {
            var first = New(); first.References.Add("long.txt"); server = await Go(first, "Read this.", Server(beside + 4_000, summary));
            check(first.State == "Failed" && server.Chats.Count == 0 && first.Detail.Contains("Shorten references or load a larger context."), "a request that fits no context is not sent: " + first.Detail);
            first.References.Clear();
            foreach (var next in new[] { "Never mind. What is in long.txt?", "And now?" })
            {
                server = await Go(first, next, Server(beside + 4_000, summary));
                check(first.State == "Completed" && Asked(server) is var sent && sent.Contains(next) && sent.Contains("Read this.") && first.Messages[0].Content.Contains("value_0_2999 "), $"the next one is answered, with {words}: {first.State}, {first.Detail}");
            }
        }
        // Later in a session the files attached to it give way. Its own words never do.
        async Task Attached(CodeSession session, string what)
        {
            session.References.Add("long.txt"); server = await Go(session, "Read this.", Server(beside + 5_000)); session.References.Clear(); var sent = Asked(server);
            check(session.State == "Completed" && sent.Contains("\"request\":\"Read this.\",\"attached_files\":[\"long.txt\"]") && !sent.Contains("value_0_1500 ") && session.Messages.Any(m => m.Content.Contains("\"Read this.\"") && m.Content.Contains("value_0_2999 ")),
                $"files attached to a later request that fit no context are named{what}: {session.State}, {session.Detail}");
        }
        var later = New(); await Go(later, "Hello.", Server(beside + 5_000)); await Attached(later, "");
        var (unread, _) = await Paused(0); await Attached(unread, ", also while the last result was still unread");
        server = await Go(later, "Rename them.\n" + new string('w', 15_000) + "\nThat is all.", Server(beside + 4_000));
        check(later.State == "Failed" && server.Chats.Count == 0 && later.Detail.Contains("Shorten references or load a larger context."), "a later request whose own words fit no context is not sent: " + later.Detail);
        server = await Go(later, "Never mind.", Server(beside + 4_000));
        check(later.State == "Completed" && Asked(server) is var short1 && short1.Contains("Never mind.") && short1.Contains("Rename them.") && short1.Contains("That is all.") && short1.Contains(" characters left out of the middle; the session keeps the whole request."), $"and the next one is answered: {later.State}, {later.Detail}");

        // ── little room beside rules and tools ───────────────────────────────────────────────
        var ruled = New(); server = await Go(ruled, "Read it line by line.", Server(40_000, others: 31_000 - beside, calls: Enumerable.Range(1, 14).Select(i => new[] { Read(i, 1) }).ToArray()));
        check(ruled.State == "Completed" && Steps(server).Length == 15 && Summaries(server) <= 2, $"where rules and tools fill three quarters of the context there is not a summary at every step: {Summaries(server)} in {Steps(server).Length} steps, {ruled.State}, {ruled.Detail}");
        var quiet = Grown(10, 4_000); server = await Go(quiet, "Go on.", Server((beside + 10_500) * 100 / 80, ""));
        check(quiet.State == "Completed" && Results(server, 0) is { Length: 10 } ten && !ten.Any(LeftOut) && quiet.Checkpoints.Count == 0 && quiet.Activities.LastOrDefault(a => a.Tool == "context_compaction")?.State == "Skipped", $"no summary came and there is still room: every result is there: {quiet.State}, {quiet.Detail}");

        // ── a session that grew in a large context ───────────────────────────────────────────
        var talk = New();
        for (int i = 0; i < 400; i++)
        {
            talk.Messages.Add(new("user", Json(new { request = $"Question {i} " + new string('q', i % 10 == 0 ? 40 : 3_900), references = Array.Empty<object>() })));
            talk.Messages.Add(new("assistant", Json(new { version = 1, message = $"Answer {i} " + new string('a', 3_900), tool = (object?)null })));
        }
        for (int i = 0; i < 200; i++) talk.Changes.Add(new() { Path = $"src/module{i}/file{i}.cs", After = "", AfterHash = CodeProtocol.Hash(Encoding.UTF8.GetBytes("" + i)) });
        for (int i = 0; i < 6; i++) talk.Activities.Add(new() { Tool = "run_command", State = "Completed", Arguments = Json(new { command = "build " + new string('c', 3_000) }), Result = new string('r', 9_000) });
        string mine = "Now this: " + new string('w', 3_000) + " and nothing else.";
        server = await Go(talk, mine, Server(beside + 6_000)); var asked = Asked(server);
        check(talk.State == "Completed" && Summaries(server) is > 1 and <= 64 && Tokens(server, 0) <= Room(server.Context), $"800 messages of a large context go on in one of {server.Context:N0} tokens after {Summaries(server)} requests for a summary: {talk.State}, {talk.Detail}");
        check(asked.Contains(mine) && asked.Contains("Question 390 " + new string('q', 40)) && asked.Contains(" characters left out of the middle; the session keeps the whole request.]") && asked.Contains("src/module199/file199.cs") && asked.Contains(" older requests and "),
            "the request being worked on is there whole, and the older ones and the changed files as far as they fit");
        server = await Go(talk, "And that?", Server(1_048_576)); asked = Asked(server);
        check(talk.State == "Completed" && asked.Contains("Question 399 " + new string('q', 3_900)) && asked.Contains("Question 1 " + new string('q', 3_900)) && asked.Contains("src/module0/file0.cs"), $"in a larger context all of them are there again: {asked.Length:N0} characters, {talk.State}, {talk.Detail}");

        var wordy = Grown(20, 4_000); server = Server(65_536, "## The request\n" + string.Concat(Enumerable.Range(10_000, 2_500).Select(i => i + " ")));
        await new CodeEngine(store, server.Coder(), (_, _) => Task.FromResult(true), () => { }).Compact(wordy, default);
        check(wordy.Checkpoints is [{ Summary.Length: > 15_000 }], "a long summary of a large context: " + wordy.Detail);
        server = await Go(wordy, "Go on.", Server(beside + 4_200));
        check(wordy.State == "Completed" && Asked(server).Contains("Read the modules.") && !Asked(server).Contains("11000 11001 11002"), $"it is shortened again where it is too long for a smaller one: {wordy.State}, {wordy.Detail}");

        var worn = Grown(60, 4_000); await Go(worn, "Go on.", Server(beside + 20_000)); var made = worn.Checkpoints.Single();
        while (worn.Checkpoints.Count < 256) worn.Checkpoints.Insert(0, JsonSerializer.Deserialize<CodeCheckpoint>(Json(made).Replace(made.Id.ToString(), Guid.NewGuid().ToString()))!);
        for (int i = 0; i < 40; i++) worn.Messages.Add(new("assistant", Json(new { version = 1, message = $"More {i} " + new string('m', 3_000), tool = (object?)null })));
        await Go(worn, "Go on.", Server(beside + 20_000));
        check(worn.State == "Completed" && worn.Checkpoints.Count == 256 && worn.Checkpoints[^1].Id != made.Id && worn.Checkpoints[^2].Id == made.Id, $"a session with 256 summaries gives up the oldest for a new one: {worn.State}, {worn.Detail}");

        // ── a prompt the server turns down ───────────────────────────────────────────────────
        // Mason counts it at less than half of this context.
        const int Large = 131_072;
        var answers = new (string Name, Func<HttpResponseMessage> Says)[]
        {
            ("numbers", () => Refused(90_000, 65_536)),
            ("words with both sizes", () => Refused(Json(new { @object = "error", message = "This model's maximum context length is 65,536 tokens. However, your request has 90,000 input tokens." }))),
            ("words alone", () => Refused(Json(new { error = "Prompt is too long for the context" }), 413)),
            ("an error in a reply that had begun", () => Stream("data: " + Json(new { error = new { message = "Trying to keep the first 90000 tokens when context the overflows. However, the model is loaded with context length of only 65536 tokens, which is not enough." } }) + "\n\n")),
        };
        ScriptedModelServer Refusing(Func<HttpResponseMessage> says, int times = 1, int context = Large) => new((chat, _) => Digest(chat) ? Words(Summary) : times-- > 0 ? says() : Words("Done.")) { Context = context };
        foreach (var (name, says) in answers)
            foreach (bool results in new[] { true, false })
            {
                // Old results are enough here; a talk without any needs a summary.
                var session = Grown(60, 4_000, results); session.ActionLimit = 1; server = await Go(session, "Go on.", Refusing(says));
                check(session.State == "Completed" && session.Turns[^1].Text == "Done." && Steps(server).Length == 2 && (results ? Results(server, 1).Count(LeftOut) == 52 && Summaries(server) == 0 : session.Checkpoints.Count == 1),
                    $"{name}: a prompt the server finds too long is shortened and asked once more, {(results ? "without its old results" : "with a summary")}: {session.State}, {session.Detail}");
            }
        foreach (var (what, session, asks) in new[] { ("turned down again", Grown(60, 4_000), 2), ("with nothing to shorten", New(), 1) })
        {
            server = await Go(session, "Go on.", Refusing(answers[0].Says, 9));
            check(session.State == "Failed" && session.Detail!.Contains("the request exceeds the available context size, try increasing it") && Steps(server).Length == asks, $"{what}, the run ends with the server's words after {asks} request{(asks == 1 ? "" : "s")}: {session.Detail}");
        }
        var off = Grown(60, 4_000); off.AutomaticCompaction = false; server = await Go(off, "Go on.", Refusing(answers[0].Says));
        check(off.State == "Failed" && off.Detail!.Contains("automatic compaction is off") && server.Chats.Count == 1 && off.ClearedResultsBefore == 0, "with automatic compaction off nothing is shortened: " + off.Detail);
        var other = Grown(60, 4_000); server = await Go(other, "Go on.", Refusing(() => Refused(Json(new { error = new { message = "messages must alternate in this context" } }))));
        check(other.State == "Failed" && other.Detail!.Contains("messages must alternate") && server.Chats.Count == 1 && other.ClearedResultsBefore == 0, "any other answer is shown at once: " + other.Detail);

        // The server counts what a picture takes; the text Mason measures has none of it.
        var seen = Grown(8, 40); for (int i = 0; i < 8; i++) seen.Messages.Insert(3 + i * 3, new("user", "The picture " + i) { Images = ["data:image/png;base64,iVBORw0KGgo="] });
        static int Pictures(JsonElement chat) => Regex.Matches(chat.GetProperty("messages").GetRawText(), "\"image_url\":").Count;
        static int[] Sent(ScriptedModelServer server) => Steps(server).Select(Pictures).ToArray();
        server = await Go(seen, "Go on.", new((chat, _) => Digest(chat) ? Words(Summary) : Prompt(chat) + Pictures(chat) * 4_000 is var takes && takes > 32_768 ? Refused(takes, 32_768) : Words("Done.")) { Context = 32_768 });
        check(seen.State == "Completed" && Sent(server) is [8, > 0 and < 7], $"pictures the server counts and Mason can't: {string.Join(", then ", Sent(server))} of 8 are sent, {seen.State}, {seen.Detail}");
        // The server was started again with a smaller context while Mason still knew the old one.
        var restarted = Grown(60, 2_000); ScriptedModelServer smaller = null!; bool down = false; const int Now = 24_576;
        smaller = new((chat, _) => { if (Digest(chat)) return Words(Summary); if (!down && restarted.State == "Running") { down = true; smaller.Context = Now; } return Prompt(chat) + 1_000 > smaller.Context ? Refused(Prompt(chat), Now) : Words("Done."); }) { Context = Large };
        await Go(restarted, "Go on.", smaller);
        check(restarted.State == "Completed" && Steps(smaller).Length == 2 && restarted.ContextTokens == Now, $"a server that came back with a smaller context: {restarted.State}, {restarted.Detail}");

        // ── what counts as turned down, and what as unanswered ───────────────────────────────
        static CodePromptRefusal? Of(int status, string answer) => CodePromptRefusal.Of(new CodeModelHttpException("The model server returned HTTP " + status + ".", (HttpStatusCode)status) { Answer = answer });
        foreach (var (answer, prompt, context) in new (string, int?, int?)[]
        {
            ("""{"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error","n_prompt_tokens":90000,"n_ctx":65536}}""", 90_000, 65_536),
            ("""{"error":{"message":"request (90000 tokens) exceeds the available context size (65536 tokens), try increasing it"}}""", 90_000, 65_536),
            ("""{"object":"error","message":"This model's maximum context length is 32,768 tokens. However, you requested 40,000 tokens (39,000 in the messages, 1,000 in the completion)."}""", 40_000, 32_768),
            ("The input (90000 tokens) is longer than the model's context length (65536 tokens).", 90_000, 65_536),
            ("Input length (90000 tokens) exceeds the maximum allowed length (65536 tokens). Use a shorter input.", 90_000, 65_536),
            ("The prompt is longer than the maximum model length of 8192 tokens. Please shorten the messages.", null, 8_192),
            ("'max_tokens' is too large: 8192. This model's maximum context length is 65536 tokens and your request has 60000 input tokens.", null, 65_536),
            ("""{"error":{"message":"exceeds the context","n_prompt_tokens":"many","n_ctx":-5}}""", null, null),
            ("""{"error":{"message":"exceeds the context","n_prompt_tokens":-3,"n_ctx":8192}}""", null, 8_192),
            ("The context length 99999999999999999999 is exceeded.", null, null),
        })
            check(Of(400, answer) == new CodePromptRefusal(prompt, context), $"too long, {prompt?.ToString() ?? "?"} of {context?.ToString() ?? "?"} tokens: {answer}");
        check(CodePromptRefusal.Of(new InvalidDataException(CodePromptRefusal.Reported + "the request exceeds the available context size (8192 tokens), try increasing it")) == new CodePromptRefusal(null, 8_192), "the same inside a reply that had begun");
        foreach (var (status, answer) in new[] { (400, """{"error":{"message":"messages must alternate in this context"}}"""), (400, "out of memory"), (400, "Failed to parse tool call arguments as JSON"), (400, ""), (404, "model not found"), (429, "Your context quota is exceeded.") })
            check(Of(status, answer) == null, $"another answer: {status} {answer}");
        check(CodePromptRefusal.Of(new InvalidDataException(CodePromptRefusal.Reported + "out of memory")) == null && CodePromptRefusal.Of(new InvalidOperationException("The context is too long.")) == null, "only what the model's server says about its context counts");

        CodeMessage ask = new("user", """{"request":"Go on."}"""), answered = new("assistant", """{"version":1,"message":"Done.","tool":null}"""), call = new("assistant", """{"version":1,"message":"","tool":{"name":"read_file","arguments":{}}}"""),
            next2 = call with { Continues = true }, result = new("user", CodeProtocol.ToolReceipt("read_file", Guid.NewGuid(), "Completed", "1")), note = new("user", "Your reply was empty.");
        foreach (var (messages, from) in new (CodeMessage[], int)[]
        {
            ([ask], 0), ([ask, answered, ask], 2), ([ask, ask], 1), ([ask, call, result, next2, result], 1), ([ask, call, result, next2, result, ask], 1), ([ask, call, result, note], 1),
            ([ask, note], 0), ([ask, answered, ask, note], 2), ([ask, call, result, answered, ask], 4), ([ask, call, result, answered], 4), ([ask, answered, note], 2)
        })
            check(CodeContext.Unanswered(messages) == from, $"what waits for an answer: from {CodeContext.Unanswered(messages)} of {messages.Length}, expected {from}");
        var fitted = CodeResultBudget.FitIn("read_file", "Completed", new string('x', 3_000), 900);
        check(fitted.Length < 1_100 && fitted.Contains("[2,100 characters left out of the middle to fit the model's context. Read a smaller range with offset and limit to see the rest.]") && CodeResultBudget.FitIn("read_file", "Completed", "short", 900) == "short" && CodeResultBudget.Fit("read_file", "Completed", new string('x', 20_000), 8_192) == CodeResultBudget.FitIn("read_file", "Completed", new string('x', 20_000), 4_000), "a result cut to so many characters says how to get the rest");
    }
}
