using System.Net;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/harness-parity.md §2 (model server drops), §3 (tool calls written as text), §9 (compaction) and
/// §10 (the plan tool) on Windows, matching the Linux and macOS names and wording.</summary>
static class HarnessParityModelChecks
{
    static CodeAction Tool(string name, object args, string message = "") => new(message, name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public int Calls => step;
        public readonly List<string> Systems = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Systems.Add(messages[0].Content);
            if (step > 40) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }
    /// <summary>Fails the first <paramref name="drops"/> calls with <paramref name="error"/>, then follows the script.</summary>
    sealed class DroppingModel(int drops, Func<Exception> error, params CodeAction[] script) : ICodeModel
    {
        public int Calls; int index;
        public readonly List<int> LivePlan = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Calls++;
            if (Calls <= drops) { CodeLive.Sink.Value?.Text("partial words that must not stay "); throw error(); }
            var answer = script[Math.Min(index, script.Length - 1)];
            if (answer.Message.Length > 0) CodeLive.Sink.Value?.Text(answer.Message);
            if (CodeLive.Sink.Value is CodeLiveTurn live) LivePlan.Add(live.Plan.Count);
            return Task.FromResult(script[Math.Min(index++, script.Length - 1)]);
        }
    }
    sealed class Fixture(int window) : ICodeContextModel
    {
        public readonly List<string> Asks = [];
        public CodeAction[] Actions = [];
        public int NextCalls;
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct)
        {
            int tokens = messages.Sum(m => m.Content.Length) / 4;
            return Task.FromResult(new CodeContextUsage(tokens, window, Math.Max(0, window - tokens), "fixture-coder"));
        }
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct)
        {
            Asks.Add(messages[^1].Content);
            return Task.FromResult(new CodeDigest("## The request\nPart " + Asks.Count + " summarised.\n## What's left\nFinish."));
        }
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(Actions[NextCalls++]);
    }
    /// <summary>A llama.cpp-like server: the template is configurable; chat replies come from a queue.</summary>
    sealed class Server(string template, params Func<HttpResponseMessage>[] replies) : HttpMessageHandler
    {
        public int Chats;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/chat/completions") return Task.FromResult(replies[Math.Min(Chats++, replies.Length - 1)]());
            string body = path switch
            {
                "/v1/models" => "{\"data\":[{\"id\":\"parity-test\"}]}",
                "/props" => JsonSerializer.Serialize(new { build_info = "test", chat_template = template, chat_template_caps = new { supports_tool_calls = true }, default_generation_settings = new { n_ctx = 32768 } }),
                "/apply-template" => "{\"prompt\":\"measured\"}",
                "/tokenize" => "{\"tokens\":[1,2,3,4]}",
                _ => throw new Exception("Unexpected path " + path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
    static string Event(object delta, string? finish = null) => "data: " + JsonSerializer.Serialize(new { model = "parity-test", choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";
    static HttpResponseMessage Stream(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
    static HttpResponseMessage TextReply(string text) => Stream(Event(new { content = text }) + Event(new { }, "stop") + "data: [DONE]\n\n");

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "harness-parity-model"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string>? files = null, string mode = "build")
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files ?? []) { var full = Path.Combine(workspace, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = mode; return session;
        }
        CodeEngine Engine(ICodeModel model) => new(store, model, (_, _) => Task.FromResult(true), () => { });
        var profile = new AiEndpointProfile { Model = "parity-test", Endpoint = "http://127.0.0.1:18177" };

        // ---- §2 model server drops ------------------------------------------------------------------------------------
        check(CodeModelDrops.IsDrop(new CodeModelHttpException("x", HttpStatusCode.ServiceUnavailable)) && CodeModelDrops.IsDrop(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)) &&
            CodeModelDrops.IsDrop(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests)) && CodeModelDrops.IsDrop(new CodeModelStreamCutException("cut")) &&
            CodeModelDrops.IsDrop(new HttpRequestException(HttpRequestError.ResponseEnded, "ended")),
            "a 5xx, a 429, a cut-off stream and a connection that ended mid-response count as drops");
        check(!CodeModelDrops.IsDrop(new HttpRequestException("x", null, HttpStatusCode.BadRequest)) && !CodeModelDrops.IsDrop(new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")) &&
            !CodeModelDrops.IsDrop(new InvalidOperationException("x")) && !CodeModelDrops.IsDrop(new CodeModelDroppedException("x", new Exception())),
            "a 400, a refused connection (no server at all) and other errors are not retried");
        check(string.Join(",", Enumerable.Range(0, 5).Select(i => CodeModelDrops.Delay(new CodeModelStreamCutException("cut"), i).TotalSeconds)) == "1,2,4,8,16" &&
            CodeModelDrops.Delay(new CodeModelHttpException("x", HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(7)), 0) == TimeSpan.FromSeconds(7),
            "the backoff is 1, 2, 4, 8 and 16 seconds and Retry-After wins");

        var waits = new List<double>();
        var realWait = CodeModelDrops.Wait;
        CodeModelDrops.Wait = (wait, _) => { waits.Add(wait.TotalSeconds); return Task.CompletedTask; };
        try
        {
            var flaky = Fresh("drop-recovers", mode: "ask");
            var recovering = new DroppingModel(2, () => new CodeModelStreamCutException("The chat stream disconnected before its completion marker."), Done("Recovered after the drops."));
            await Engine(recovering).Run(flaky, "Say hello.", default);
            var liveText = flaky.Live!.Snapshot().Where(v => v.Kind == CodeLiveKind.Text).Select(v => v.Text).ToArray();
            check(flaky.State == "Completed" && recovering.Calls == 3 && string.Join(",", waits) == "1,2" && flaky.Turns.Last().Text == "Recovered after the drops.",
                "a step whose stream was cut off is asked again with backoff and the run finishes");
            check(liveText.SequenceEqual(["Recovered after the drops."]), "the partial reply of a dropped step is thrown away");

            waits.Clear();
            var down = Fresh("drop-pauses", mode: "ask");
            await Engine(new DroppingModel(99, () => new CodeModelHttpException("Local chat returned HTTP 502", HttpStatusCode.BadGateway), Done("x"))).Run(down, "Say hello.", default);
            check(down.State == "Stopped" && down.Ending?.Code == CodeRunEnding.ModelDropped && string.Join(",", waits) == "1,2,4,8,16" && down.Detail.StartsWith("The model server kept dropping this step") && CodeEngine.CanContinue(down),
                "after five retries the run pauses with Continue as model_dropped, never as failed");
            check(CodeRunEnding.Look(CodeRunEnding.ModelDropped) is { Headline: "Paused: the model server dropped", Tone: CodeEndingTone.Warning } && CodeRunEnding.Explains(CodeRunEnding.ModelDropped) &&
                CodeRunEnding.Hint(CodeRunEnding.ModelDropped).Contains("/continue") && !CodeRunEnding.Hint(CodeRunEnding.ModelDropped, terminal: false).Contains('/'),
                "model_dropped has the Linux/macOS headline and hints, and a card in the app");
            await Engine(new StepModel((_, _) => Done("Back again."))).Continue(down, default);
            check(down.State == "Completed" && down.Ending?.Code == CodeRunEnding.Done, "Continue asks for the same step again once the server is back");

            waits.Clear();
            var limited = Fresh("drop-retry-after", mode: "ask");
            await Engine(new DroppingModel(1, () => new CodeModelHttpException("busy", HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(3)), Done("ok"))).Run(limited, "Say hello.", default);
            check(limited.State == "Completed" && string.Join(",", waits) == "3", "a 429's Retry-After sets the wait");
        }
        finally { CodeModelDrops.Wait = realWait; }

        // The transport says which failure it was: HTTP status with Retry-After, and a stream that stopped before it ended.
        using (var client = new LocalAiClient(new Server("plain", () => { var r = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") }; r.Headers.RetryAfter = new(TimeSpan.FromSeconds(9)); return r; })))
        {
            var saved = LocalAiClient.LoadingWait; LocalAiClient.LoadingWait = TimeSpan.Zero;
            Exception? failed = null;
            try { await client.StreamChat(profile, "", [new AiMessage("user", "hi")], 16, _ => { }, default); } catch (Exception e) { failed = e; }
            finally { LocalAiClient.LoadingWait = saved; }
            check(failed is CodeModelHttpException { StatusCode: HttpStatusCode.ServiceUnavailable, RetryAfter.TotalSeconds: 9 }, "an HTTP error from the server carries its status and Retry-After");
        }
        using (var client = new LocalAiClient(new Server("plain", () => Stream(Event(new { content = "half an ans" })))))
        {
            Exception? failed = null;
            try { await client.StreamChat(profile, "", [new AiMessage("user", "hi")], 16, _ => { }, default); } catch (Exception e) { failed = e; }
            check(failed is CodeModelStreamCutException && CodeModelDrops.IsDrop(failed), "a stream that stops before [DONE] is a cut-off reply the agent retries");
        }

        // ---- §3 tool calls written as text ----------------------------------------------------------------------------
        var qwen = ToolCallRecovery.Markers("{% if tool_calls %}<tool_call>\n{{ call | tojson }}\n</tool_call>{% endif %}");
        var lfm = ToolCallRecovery.Markers("<|tool_call_start|>{{ calls }}<|tool_call_end|>");
        var mistral = ToolCallRecovery.Markers("{{ '[TOOL_CALLS]' + calls|tojson }}");
        var llama = ToolCallRecovery.Markers("{{- '<|python_tag|>' + tool_call.name }}");
        var deepseek = ToolCallRecovery.Markers("<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>{{ name }}<｜tool▁call▁end｜><｜tool▁calls▁end｜>");
        check(qwen.SequenceEqual([new CallMarkers("<tool_call>", "</tool_call>")]) && lfm.SequenceEqual([new CallMarkers("<|tool_call_start|>", "<|tool_call_end|>")]) &&
            mistral.SequenceEqual([new CallMarkers("[TOOL_CALLS]", null)]) && llama.SequenceEqual([new CallMarkers("<|python_tag|>", null)]) &&
            deepseek.SequenceEqual([new CallMarkers("<｜tool▁call▁begin｜>", "<｜tool▁call▁end｜>")]) && ToolCallRecovery.Markers("{{ messages }}").Count == 0,
            "call markers are read from the chat template itself, with no per-model list");
        var tools = new HashSet<string> { "read_file", "write_file", "run_shell" };
        var lfmCall = ToolCallRecovery.RecoverAll("Reading it.<|tool_call_start|>[{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}]<|tool_call_end|>", tools, lfm);
        check(lfmCall.Calls is [{ Name: "read_file" } one] && JsonDocument.Parse(one.Arguments).RootElement.GetProperty("path").GetString() == "a.txt" && lfmCall.Problem == null, "a call inside the template's own markers is read");
        var parameters = ToolCallRecovery.RecoverAll("<tool_call>\n<function=write_file>\n<parameter=path>\nsrc/a.txt\n</parameter>\n<parameter=content>\nline one\nline two\n</parameter>\n</function>\n</tool_call>", tools, qwen);
        check(parameters.Calls is [{ Name: "write_file" } written] && JsonDocument.Parse(written.Arguments).RootElement.GetProperty("content").GetString() == "line one\nline two" &&
            JsonDocument.Parse(written.Arguments).RootElement.GetProperty("path").GetString() == "src/a.txt", "a body of <function=…> with <parameter=name> blocks is read");
        var several = ToolCallRecovery.RecoverAll("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a\"}}</tool_call>\n<tool_call>{\"name\":\"run_shell\",\"arguments\":{\"command\":\"dir\"}}</tool_call>", tools, qwen);
        check(several.Calls.Select(c => c.Name).SequenceEqual(["read_file", "run_shell"]), "several calls in one response are read in order");
        var almost = ToolCallRecovery.RecoverAll("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\",}</tool_call>", tools, qwen);
        check(almost.Calls is [{ Name: "read_file" }] && CodeWrittenJson.Arguments("```json\n{\"path\": \"b\", \"limit\": [1, 2,]\n```", false) is { Cut: false } repaired &&
            JsonSerializer.Serialize(JsonDocument.Parse(repaired.Json)) == "{\"path\":\"b\",\"limit\":[1,2]}", "almost-JSON arguments are repaired");
        var mistralCall = ToolCallRecovery.RecoverAll("[TOOL_CALLS][{\"name\":\"read_file\",\"arguments\":{\"path\":\"x\"}}]", tools, mistral);
        check(mistralCall.Calls is [{ Name: "read_file" }], "a marker that runs to the end of the reply is read");
        var unreadable = ToolCallRecovery.RecoverAll("<tool_call>{\"name\":\"read_file\",\"arguments\":[\"a.txt\"]}</tool_call>", tools, qwen);
        var unknown = ToolCallRecovery.RecoverAll("<tool_call>{\"name\":\"format_disk\",\"arguments\":{}}</tool_call>", tools, qwen);
        check(unreadable.Calls.Count == 0 && unreadable.Problem?.StartsWith(ToolCallRecovery.UnreadablePrefix) == true && unknown.Problem?.Contains("format_disk is not one of the offered tools") == true,
            "a marked call that cannot be read is reported with the reason");
        check(ToolCallRecovery.RecoverAll("I will read a.txt next and then explain it.", tools, qwen) is { Calls.Count: 0, Problem: null }, "prose stays prose");

        // Through the coding adapter: the template's markers come from /props; a recovered call runs; an unreadable one goes back.
        string callText = "Checking.<|tool_call_start|>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}<|tool_call_end|>";
        var server = new Server("<|tool_call_start|>{{ calls }}<|tool_call_end|>", () => TextReply(callText));
        var adapter = new CodeLocalModel(profile, "", "default", _ => { }, () => new LocalAiClient(server));
        var messages = new CodeMessage[] { new("system", CodeProtocol.Instructions + "\nAccess level: Ask before changes.") { AvailableTools = new HashSet<string> { "read_file", "list_files" } }, new("user", "Read a.txt.") };
        string shown = "";
        var action = await adapter.Next(messages, text => shown = text, default);
        check(action.Tool == "read_file" && action.RecoveredToolCall && action.Arguments.GetProperty("path").GetString() == "a.txt" && action.Message == "Checking." && shown == "Checking.",
            "the coding agent runs a call written in the template's markers and keeps only the words before it");
        var badServer = new Server("<tool_call>{{ x }}</tool_call>", () => TextReply("<tool_call>{read a.txt}</tool_call>"));
        CodeResponseException? sentBack = null;
        try { await new CodeLocalModel(profile, "", "default", _ => { }, () => new LocalAiClient(badServer)).Next(messages, _ => { }, default); } catch (CodeResponseException e) { sentBack = e; }
        check(sentBack?.Message.StartsWith(ToolCallRecovery.UnreadablePrefix) == true, "an unreadable call goes back to the model with the reason");
        var stubborn = Fresh("unreadable", mode: "ask"); int tries = 0;
        await Engine(new StepModel((all, _) => { tries++; throw new CodeResponseException(ToolCallRecovery.UnreadablePrefix + "x", "<tool_call>?"); })).Run(stubborn, "Read a.txt.", default);
        check(tries == 3 && stubborn.Messages.Count(m => m.Content.Contains(ToolCallRecovery.UnreadablePrefix)) == 2 && stubborn.Ending?.Code == CodeRunEnding.ModelStuck,
            "an unreadable response goes back to the model twice before the step fails");

        // ---- §9 compaction --------------------------------------------------------------------------------------------
        var ask = CodeContext.DigestRequest("", "USER: hi");
        int last = -1; bool ordered = true;
        foreach (var heading in CodeContext.Outline) { int at = ask[1].Content.IndexOf("## " + heading, StringComparison.Ordinal); ordered &= at > last; last = at; }
        check(ordered && CodeContext.Outline.SequenceEqual(["The request", "Decisions", "Files touched", "Commands and their results", "Errors", "What's left"]) &&
            ask[1].Content.Contains("about 2,000 words") && !ask[0].Content.Contains("300 words") && CodeContext.DigestOutput(64_000) == 3000,
            "the summary follows the fixed outline and may use up to about 3K tokens");
        check(CodeContext.DigestRequest("## The request\nEarlier.", "USER: more")[1].Content.Contains("The summary so far, of the earlier part:\n## The request\nEarlier."), "each chunk is folded into the summary so far");
        var history = new List<CodeMessage>();
        for (int i = 0; i < 120; i++) history.Add(new(i % 2 == 0 ? "user" : "assistant", (i % 2 == 0 ? "MARK" + i + " " : "{\"version\":1,\"message\":\"MARK" + i + "\",\"tool\":null}") + new string('x', i % 2 == 0 ? 1200 : 0)));
        var chunks = CodeContext.Chunks(history, 8000);
        check(chunks.Count > 1 && chunks.All(c => c.Length <= CodeContext.ChunkSize(8000)) && Enumerable.Range(0, 120).All(i => chunks.Any(c => c.Contains("MARK" + i + " ") || c.Contains("MARK" + i + "\n") || c.EndsWith("MARK" + i))),
            "the whole history is cut into chunks sized to the context, with nothing left out");

        var compacting = Fresh("compaction", new() { ["notes.txt"] = "alpha\n", ["src/app.js"] = "let a = 1;\n" });
        compacting.PlanSteps = [new("Read the notes", "completed"), new("Fix app.js", "in_progress")];
        compacting.Messages.Add(new("user", "{\"request\":\"Fix the app.\"}"));
        compacting.Messages.Add(new("assistant", JsonSerializer.Serialize(new { version = 1, message = "Listing.", tool = new { name = "list_files", arguments = new { path = "src" } } })));
        compacting.Messages.Add(new("user", JsonSerializer.Serialize(new { tool_result = "list_files", state = "Completed", result = "src/app.js" })));
        for (int i = 0; i < 30; i++)
        {
            bool read = i % 2 == 0;
            compacting.Messages.Add(new("assistant", JsonSerializer.Serialize(new { version = 1, message = "Step " + i, tool = read ? (object)new { name = "read_file", arguments = new { path = i % 4 == 0 ? "notes.txt" : "src/app.js" } } : new { name = "run_shell", arguments = new { command = "dir" } } })));
            compacting.Messages.Add(new("user", JsonSerializer.Serialize(new { tool_result = read ? "read_file" : "run_shell", state = "Completed", result = read ? "1\talpha" : new string('y', 1500) })));
        }
        var fixture = new Fixture(8000);
        var system = new CodeMessage("system", CodeProtocol.Instructions);
        var compacted = await CodeContext.Prepare(compacting, system, fixture, () => { }, _ => { }, default, force: true);
        var checkpoint = compacting.Checkpoints.Single();
        check(fixture.Asks.Count > 1 && fixture.Asks.Skip(1).All(a => a.Contains("The summary so far, of the earlier part:")) && checkpoint.Summary.Contains("## What's left"),
            "compaction summarises the whole history chunk by chunk, each folded into the next");
        check(checkpoint.FilesTouched.SequenceEqual(["notes.txt", "src/app.js"]) && compacted[1].Content.Contains("\"files_touched\":[\"notes.txt\",\"src/app.js\"]"),
            "the files touched are attached again after compaction, and a listed folder is not one of them");
        check(compacted[1].Content.Contains("[~] Fix app.js") && compacted[1].Content.Contains("update_plan"), "the current plan is attached again after compaction");

        // ---- §10 update_plan ------------------------------------------------------------------------------------------
        var definition = CodeSchema.NativeTools().EnumerateArray().Select(t => t.GetProperty("function")).Single(f => f.GetProperty("name").GetString() == "update_plan");
        var item = definition.GetProperty("parameters").GetProperty("properties").GetProperty("plan").GetProperty("items");
        check(definition.GetProperty("parameters").GetProperty("required").EnumerateArray().Select(r => r.GetString()).SequenceEqual(["plan"]) &&
            item.GetProperty("properties").GetProperty("status").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["pending", "in_progress", "completed"]) &&
            definition.GetProperty("description").GetString() == CodePlanStep.Description && CodeSchema.Available(Fresh("plan-ask", mode: "ask")).Contains("update_plan"),
            "update_plan has the Linux/macOS schema (step, status pending|in_progress|completed) and is offered in every mode");
        check(CodePlanStep.Parse(JsonSerializer.SerializeToElement(new { plan = new[] { new { step = "A", status = "done" }, new { step = "B", status = "in progress" } } })).Select(s => s.Status).SequenceEqual(["completed", "in_progress"]),
            "done and in progress are read as completed and in_progress");
        bool twoRunning = false; try { CodePlanStep.Parse(JsonSerializer.SerializeToElement(new { plan = new[] { new { step = "A", status = "in_progress" }, new { step = "B", status = "in_progress" } } })); } catch (ArgumentException) { twoRunning = true; }
        check(twoRunning, "at most one step is in progress");

        var planned = Fresh("plan", new() { ["a.txt"] = "a\n" }, "ask"); planned.ActionLimit = 2;
        var planModel = new StepModel((_, step) => step switch
        {
            0 => Tool("update_plan", new { plan = new[] { new { step = "Look at a.txt", status = "completed" }, new { step = "Explain it", status = "in_progress" } } }),
            1 => Tool("read_file", new { path = "a.txt" }),
            _ => Done("It says a.")
        });
        await Engine(planModel).Run(planned, "Explain a.txt.", default);
        var planActivity = planned.Activities.First(a => a.Tool == "update_plan");
        check(planActivity.State == "Completed" && planActivity.Result == "Plan updated.\n[x] Look at a.txt\n[~] Explain it" && planned.PlanSteps?.Count == 2,
            "update_plan keeps the steps on the session and answers with the plan");
        check(planned.Live!.Plan.Count == 2 && planned.Live.Phrase().EndsWith("· Explain it") && CodeLiveLabels.For("update_plan", null, null, 0) == "Updating the plan",
            "the step in progress is on the run line");
        check(planned.Ending?.Code == CodeRunEnding.StepLimit, "the plan run paused at its step limit");
        var copy = JsonSerializer.Deserialize<CodeSession>(JsonSerializer.Serialize(planned))!;
        check(copy.PlanSteps?.Select(s => s.Mark + " " + s.Step).SequenceEqual(["[x] Look at a.txt", "[~] Explain it"]) == true, "the plan is saved with the session");
        var resumed = new DroppingModel(0, () => new Exception(), Done("It says a."));
        var continueModel = new StepModel((_, _) => Done("It says a."));
        await Engine(continueModel).Continue(planned, default);
        // agent-loop.md §3: the plan travels with the request, at the start of its user message, not in the system message.
        var continued = planned.Messages.Last(m => m.Role == "user" && CodeProtocol.IsRequest(m.Content));
        using var continuedJson = JsonDocument.Parse(continued.Content);
        check(planned.State == "Completed" && continuedJson.RootElement.GetProperty("context").GetString()!.Contains("Your plan so far (update it with update_plan):\n[x] Look at a.txt\n[~] Explain it"),
            "Continue goes on with the plan at the start of the request");
        var again = Fresh("plan-continue-live", mode: "ask"); again.ActionLimit = 1;
        await Engine(new StepModel((_, _) => Tool("update_plan", new { plan = new[] { new { step = "Only step", status = "in_progress" } } }))).Run(again, "Plan it.", default);
        await Engine(resumed).Continue(again, default);
        check(resumed.LivePlan.FirstOrDefault() == 1, "the run line shows the plan again after Continue");
    }
}
