using System.Net;
using System.Net.Sockets;
using System.Text;
using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §7: what Mason asks the model's server besides the reply is asked again after a drop,
/// like the reply. Then the run pauses with Continue; it doesn't fail.</summary>
static class ServerQuestionChecks
{
    /// <summary>A model whose server fails at these questions, in the order they are asked. Null: this one is answered.
    /// Without a prompt size, four characters count as one token.</summary>
    sealed class Troubled(Func<string, int, Exception?> trouble, int? prompt = 1000, int window = 32768) : ICodeContextModel
    {
        readonly Dictionary<string, int> asked = [];
        public int Count(string question) => asked.GetValueOrDefault(question);
        T Answer<T>(string question, T answer)
        {
            asked[question] = Count(question) + 1;
            return trouble(question, asked[question]) is { } error ? throw error : answer;
        }
        public async Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct) { await Task.Yield(); int tokens = prompt ?? messages.Sum(m => m.Content.Length) / 4 / (digest ? 8 : 1); return Answer(digest ? "measure a summary" : "measure", new CodeContextUsage(tokens, window, Math.Max(0, window - tokens), "scripted")); }
        public async Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) { await Task.Yield(); return Answer("summarize", new CodeDigest("## The request\nRead everything.")); }
        public async Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) { await Task.Yield(); return Answer("reply", new CodeAction("It says alpha.", null, default)); }
    }

    /// <summary>A model server whose answers to the questions besides the reply go wrong as told. Null: answered as usual.</summary>
    sealed class Wire(Func<string, int, HttpResponseMessage?> trouble) : HttpMessageHandler
    {
        readonly Dictionary<string, int> asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath; int time; lock (asked) time = asked[path] = asked.GetValueOrDefault(path) + 1;
            return Task.FromResult(trouble(path, time) ?? path switch
            {
                "/v1/models" => Json("{\"data\":[{\"id\":\"scripted\",\"meta\":{\"n_ctx\":32768}}]}"),
                "/props" => Json("{\"build_info\":\"b1\",\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template\":\"x\"}"),
                "/apply-template" => Json("{\"prompt\":\"hello\"}"),
                "/tokenize" => Json("{\"tokens\":[1,2,3]}"),
                _ => new(HttpStatusCode.OK) { Content = new StringContent("data: {\"model\":\"scripted\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"It says alpha.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }
            });
        }
    }
    static HttpResponseMessage Json(string body, int status = 200, TimeSpan? wait = null)
    {
        var answer = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (wait is { } after) answer.Headers.RetryAfter = new(after);
        return answer;
    }
    /// <summary>What .NET says when the connection it had is reset.</summary>
    static HttpRequestException Reset() => new("An error occurred while sending the request.", new IOException("Unable to read data from the transport connection.", new SocketException((int)SocketError.ConnectionReset)));
    static readonly AiEndpointProfile Profile = new() { Name = "Scripted", Endpoint = "http://127.0.0.1:18941", Model = "scripted" };
    static async Task<Exception?> Failure(Func<Task> work) { try { await work(); return null; } catch (Exception e) { return e; } }

    /// <summary>What the client says about a question that got no answer, or an error for one.</summary>
    static async Task Client(Action<bool, string> check)
    {
        async Task<Exception?> Asked(Func<string, int, HttpResponseMessage?> trouble) { using var client = new LocalAiClient(new Wire(trouble)); return await Failure(() => client.ChatServer(Profile, "", default)); }
        var wait = LocalAiClient.LoadingWait; LocalAiClient.LoadingWait = TimeSpan.Zero;
        try
        {
            var key = await Asked((path, _) => path == "/v1/models" ? Json("{\"error\":{\"code\":401,\"message\":\"Invalid API Key\",\"type\":\"authentication_error\"}}", 401) : null);
            check(key is HttpRequestException { Message: "The model server returned HTTP 401. Invalid API Key", StatusCode: HttpStatusCode.Unauthorized } && !CodeModelDrops.IsDrop(key), "an error is shown with the server's own words, and a wrong key isn't tried again: " + key?.Message);
            var busy = await Asked((path, _) => path == "/props" ? Json("<html>busy</html>", 502, TimeSpan.FromSeconds(7)) : null);
            check(busy is CodeModelHttpException { Message: "The model server returned HTTP 502.", RetryAfter.TotalSeconds: 7 } && CodeModelDrops.IsDrop(busy), "a busy server says how long to wait, for these questions too: " + busy?.Message);
            var half = await Asked((path, _) => path == "/props" ? new(HttpStatusCode.OK) { Content = new StreamContent(new Broken()) } : null);
            check(half is { Message: CodeModelNoAnswerException.Closed } && CodeModelDrops.IsDrop(half), "an answer that stops in the middle is asked for again: " + half?.Message);
        }
        finally { LocalAiClient.LoadingWait = wait; }

        // The failures as Windows really gives them: a server that resets the connection, then one that isn't there.
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var there = new AiEndpointProfile { Name = "Scripted", Endpoint = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port, Model = "scripted" };
        var resets = Task.Run(async () => { while (true) { using var caller = await listener.AcceptSocketAsync(); await caller.ReceiveAsync(new byte[4096]); caller.LingerState = new(true, 0); } });
        using (var client = new LocalAiClient())
        {
            var question = await Failure(() => client.ChatServer(there, "", default));
            var reply = await Failure(() => client.StreamChat(there, "", [new("user", "hi")], 16, _ => { }, default));
            check(question is { Message: CodeModelNoAnswerException.Closed } && CodeModelDrops.IsDrop(question) && reply is { Message: CodeModelNoAnswerException.Closed } && CodeModelDrops.IsDrop(reply),
                "a connection that was reset is tried again: " + question?.Message + " / " + reply?.Message);
            listener.Stop(); await Failure(() => resets);
            var gone = await Failure(() => client.ChatServer(there, "", default));
            check(gone is HttpRequestException && !CodeModelDrops.IsDrop(gone), "a server that isn't there is not: " + gone?.GetType().Name);
        }
    }
    /// <summary>A body whose connection goes away.</summary>
    sealed class Broken : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new IOException("Unable to read data from the transport connection.", new SocketException((int)SocketError.ConnectionReset));
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        await Client(check);
        root = Path.Combine(root, "server-questions"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int runs = 0;
        CodeSession Fresh()
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "a.txt"), "alpha\n");
            var session = store.New(folder); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build"; return session;
        }
        var said = new List<string>(); CodeSession? watched = null;
        CodeEngine Engine(ICodeModel model) => new(store, model, (_, _) => Task.FromResult(true), () => { if (watched != null) said.Add(watched.Detail ?? ""); });

        var waits = new List<double>(); var wait = CodeModelDrops.Wait;
        CodeModelDrops.Wait = (time, _) => { waits.Add(time.TotalSeconds); return Task.CompletedTask; };
        try
        {
            static Exception Busy() => new CodeModelHttpException("The model server returned HTTP 503.", HttpStatusCode.ServiceUnavailable);

            var busy = watched = Fresh(); var twice = new Troubled((question, time) => question == "measure" && time <= 2 ? Busy() : null);
            await Engine(twice).Run(busy, "What does a.txt say?", default);
            check(busy is { State: "Completed" } && busy.Turns.Last().Text == "It says alpha." && string.Join(",", waits) == "1,2", "a prompt that can't be measured is measured again with backoff, and the run goes on: " + busy.State + " " + string.Join(",", waits));
            check(said.Contains("The model server dropped the request · asking again in 2s (2/5)"), "the run says what it waits for");

            waits.Clear(); var down = watched = Fresh();
            await Engine(new Troubled((question, _) => question == "measure" ? Busy() : null)).Run(down, "What does a.txt say?", default);
            check(down.State == "Stopped" && down.Ending?.Code == CodeRunEnding.ModelDropped && CodeEngine.CanContinue(down) && string.Join(",", waits) == "1,2,4,8,16" && down.Detail.Contains("HTTP 503"),
                "after the last try the run pauses with Continue; it doesn't fail: " + down.State + " " + down.Ending?.Code);
            await Engine(new Troubled((_, _) => null)).Continue(down, default);
            check(down.State == "Completed" && down.Ending?.Code == CodeRunEnding.Done, "Continue goes on once the server is back");

            // Near the end of the context the first step is measured a second time, with room for one action.
            waits.Clear(); var tight = watched = Fresh(); var second = new Troubled((question, time) => question == "measure" && time == 2 ? Busy() : null, 24500);
            await Engine(second).Run(tight, "What does a.txt say?", default);
            check(tight.State == "Completed" && second.Count("measure") == 3 && string.Join(",", waits) == "1", "so is the room for a first action: " + tight.State + " " + second.Count("measure"));

            waits.Clear(); var refused = watched = Fresh();
            await Engine(new Troubled((_, _) => new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made."))).Run(refused, "What does a.txt say?", default);
            check(refused.State == "Failed" && refused.Ending?.Code == CodeRunEnding.ModelUnavailable && waits.Count == 0, "a server that isn't there ends the run at once, as before");

            // The whole way: the coding model's own questions over a connection that is reset.
            waits.Clear(); var tried = watched = Fresh(); var wire = new Wire((path, time) => path == "/props" && time == 1 || path == "/tokenize" && time == 1 ? throw Reset() : null);
            await Engine(new CodeLocalModel(Profile, "", "default", _ => { }, () => new LocalAiClient(wire))).Run(tried, "What does a.txt say?", default);
            check(tried.State == "Completed" && tried.Turns.Last().Text == "It says alpha." && string.Join(",", waits) == "1,2", "a run goes on after the server reset the connection twice before the first reply: " + tried.State + " · " + tried.Detail);

            // A summary is a reply too. When none comes in the end, the run goes on without one.
            var system = new CodeMessage("system", CodeProtocol.Instructions);
            CodeSession Long()
            {
                // 78% of an 8,000-token window.
                var session = Fresh(); session.Messages.Add(new("user", "{\"request\":\"Read everything.\"}"));
                for (int i = 0; (system.Content.Length + session.Messages.Sum(m => m.Content.Length)) / 4 < 6240; i++)
                    session.Messages.AddRange([new("assistant", "{\"version\":1,\"message\":\"Part " + i + " " + new string('x', 400) + "\",\"tool\":null}"), new("user", "{\"request\":\"Go on.\"}")]);
                return session;
            }
            waits.Clear(); var once = Long(); var dropped = new Troubled((question, time) => question == "summarize" && time == 1 ? new CodeModelStreamCutException("The reply stopped.") : null, null, 8000);
            await CodeContext.Prepare(once, system, dropped, () => { }, _ => { }, default);
            check(once.Checkpoints.Single().Summary == "## The request\nRead everything." && string.Join(",", waits) == "1", "a summary that was cut off is asked for again: " + string.Join(",", waits));
            waits.Clear(); var never = Long(); var whole = await CodeContext.Prepare(never, system, new Troubled((question, _) => question == "summarize" ? Busy() : null, null, 8000), () => { }, _ => { }, default);
            check(never.Checkpoints.Count == 0 && whole.Length == never.Messages.Count + 1 && string.Join(",", waits) == "1,2,4,8,16", "when no summary comes the conversation is sent whole");

            // /compact is asked for by hand. There is nothing to continue then, so its words don't say so.
            waits.Clear(); var byHand = Long(); byHand.State = "Completed";
            await Engine(new Troubled((question, _) => question == "measure" ? Busy() : null)).Compact(byHand, default);
            check(byHand is { State: "Completed", Detail: "The model server returned HTTP 503." } && waits.Count == 5, "/compact says what the server answered: " + byHand.Detail);
        }
        finally { CodeModelDrops.Wait = wait; }
    }
}
