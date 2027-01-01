using System.Text;
using System.Diagnostics;
using System.Text.Json;
using Mason.Code;

namespace Mason;

/// <summary>First-party action protocol over the existing checked local chat transport. No external harness/SDK.</summary>
public sealed partial class CodeLocalModel(AiEndpointProfile profile, string key, string reasoning, Action<string> budget, Func<LocalAiClient>? clientFactory = null, Action<string>? progress = null) : ICodeContextModel, ICodeBrowserOperator, ICodeChangeReviewer
{
    public event Action<AiChatResult>? InferenceCompleted;
    /// <summary>Thinking for the coding steps, decided once per request (harness-speed §1): changing it from one step to the
    /// next changes the rendered prompt and costs the server its prompt cache. A server that does not report thinking is
    /// left alone, so switching models never breaks a request.</summary>
    internal static string StepReasoning(ChatServerInfo server, string reasoning) => server.Reasoning ? reasoning : "default";
    internal static bool AfterToolResult(IReadOnlyList<CodeMessage> messages) =>
        messages.Count > 0 && (messages[^1].Role == "tool" || messages[^1].Role == "user" && messages[^1].Content.StartsWith("{\"tool_result\"", StringComparison.Ordinal));
    internal static bool RequiresCompletionRecoveryAction(IReadOnlyList<CodeMessage> messages) =>
        CodeProtocol.LastSaved(messages) is { Role: "user" } last && last.Content.StartsWith("Build completion rejected:", StringComparison.Ordinal);
    /// <summary>The tools this step may use: the step's own set when the harness narrowed it, otherwise every offered tool.</summary>
    static bool StepAllows(IReadOnlyList<CodeMessage> messages, string tool) => (messages.FirstOrDefault()?.StepTools ?? CodeSchema.Available(messages))?.Contains(tool) == true;
    /// <summary>What keeps a model from writing the same text again when a reply went wrong.</summary>
    const double LoopPenalty = 1.18;
    static void ApplyResponseRecovery(ChatGenerationOptions options, ChatServerInfo server, IReadOnlyList<CodeMessage> messages)
    {
        if (server.Llama && CodeProtocol.LastSaved(messages) is { Role: "user" } last &&
            last.Content.StartsWith(CodeProtocol.ResponseRepairPrefix, StringComparison.Ordinal))
            options.RepeatPenalty = LoopPenalty;
    }
    static void Verify(ChatServerInfo server)
    {
        if (!server.IdentityVerified) throw new InvalidOperationException("The coding agent requires a verified exact model ID. Check this connection in Models & connections.");
        if (!server.ExactContext) throw new InvalidOperationException("Coding requires exact token counting from the loaded model. Use a current llama.cpp or managed Transformers connection.");
    }
    public async Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken cancellation)
    {
        using var client = clientFactory?.Invoke() ?? new LocalAiClient();
        var server = await Server(client, cancellation); Verify(server);
        var options = digest?new ChatGenerationOptions { Purpose="mason:digest", Reasoning=server.Reasoning?"off":"default",Temperature=0,TimeoutMinutes=15 }:CodeNativeProtocol.Options(server with{NativeTools=Native(server)},StepReasoning(server,reasoning),CodeSchema.Available(messages));if(!digest)profile.Sampling?.Apply(options);
        var request=digest?messages.Select(m=>new AiMessage(m.Role,m.Content)).ToArray():Native(server)?CodeNativeProtocol.Project(messages,server.KeepsThinking):CodeJsonProtocol.Project(messages,server.KeepsThinking);
        var count = Known(await client.MeasureChat(profile, key, request, options, server, cancellation) ?? throw new InvalidOperationException("Exact coding context measurement is unavailable."), request);
        return new(count.Prompt, count.Context, count.Available, profile.Model);
    }
    /// <summary>What a prompt the server turned down taught (docs/design/review-fixes.md §9): how much more it counts than Mason
    /// measured, or how much a picture takes, which stands in no text that is counted, and how large its context is when that is
    /// less than it said.</summary>
    sealed record Taught(double Scale, int Picture, int Window);
    Taught? learned;
    /// <summary>A count, put right with what the server taught.</summary>
    ChatTokenBudget Known(ChatTokenBudget count, IReadOnlyList<AiMessage> request) => learned is not { } taught ? count : count with
    {
        Prompt = (int)Math.Min(int.MaxValue / 2, count.Prompt * taught.Scale + request.Sum(m => (double)(m.Images?.Count ?? 0)) * taught.Picture),
        Context = Math.Min(count.Context, taught.Window)
    };
    async Task Learn(CodePromptRefusal refused, IReadOnlyList<CodeMessage> messages, CancellationToken cancellation)
    {
        learned = null;
        lock (serverGate) server = null; // it may have started again with another context
        CodeContextUsage counted;
        try { counted = await Measure(messages, false, cancellation); }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or InvalidDataException or JsonException) { return; }
        int window = Math.Min(counted.Context, refused.Window ?? counted.Context), pictures = messages.Sum(m => m.Images?.Count ?? 0);
        // It did not fit, whatever was counted.
        double missing = Math.Max(0, Math.Max(refused.Prompt ?? 0, window + 1d) - counted.Prompt);
        learned = pictures == 0 ? new(1 + missing / Math.Max(1, counted.Prompt), 0, window) : new(1, (int)Math.Ceiling(missing / pictures), window);
    }
    public async Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken cancellation)
    {
        using var client = clientFactory?.Invoke() ?? new LocalAiClient();
        var server = await Server(client, cancellation); Verify(server);
        var request = messages.Select(m => new AiMessage(m.Role, m.Content)).ToArray();
        var options = new ChatGenerationOptions { Purpose = "mason:digest", Reasoning = server.Reasoning ? "off" : "default", Temperature = 0, TimeoutMinutes = 15 };
        string rejectedHash = "";
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var measured = Known(await client.MeasureChat(profile, key, request, options, server, cancellation) ?? throw new InvalidOperationException("Exact coding digest measurement is unavailable."), request);
            int output = Math.Min(CodeContext.DigestOutput(measured.Context), measured.Available);
            if (output < 256) throw new InvalidOperationException("The digest retry cannot fit its measured context. No checkpoint was committed.");
            var plan = await client.PlanChat(profile, key, request, output, options, server, cancellation);
            var text = new StringBuilder();
            // A summary that repeats itself is one that was cut off (docs/design/repeating-replies.md §1).
            AiChatResult? result = null; bool repeated = false;
            try { result = await Reply(() => client.StreamChat(profile, key, request, output, part => { text.Append(part); if (text.Length > CodeContext.SummaryLimit) throw new InvalidDataException($"Coding digest exceeded {CodeContext.SummaryLimit:N0} characters."); }, cancellation, options: options, server: server)); }
            catch (CodeReplyRepeatsException) { repeated = true; if (server.Llama) options.RepeatPenalty = LoopPenalty; }
            // Nothing, or only thinking: the caller asks once more (docs/design/review-fixes.md §7).
            if (!repeated && (result == null || CodeThinkSplitter.Words(text.ToString()).Length == 0)) return new("", attempt, rejectedHash);
            if (result != null)
            {
                InferenceCompleted?.Invoke(result);
                if (ChatCompletionFeedback.From(result, plan).State == "Complete") return new(text.ToString(), attempt, rejectedHash);
            }
            var hash = CodeProtocol.Hash(Encoding.UTF8.GetBytes(text.ToString()));
            if (attempt == 2) throw new InvalidDataException("The model's summary of the work was still incomplete after two tries, so no checkpoint was saved.");
            rejectedHash = hash;
            // harness-parity §9: the retry keeps the outline and only asks for less.
            request = request.Concat(new[] { new AiMessage("user", "The previous summary was cut off and discarded. Write it again under the same headings (" + string.Join(", ", CodeContext.Outline) + "), shorter: stay under about 1,000 words. Use exact paths, names and values. Do not invent anything.") }).ToArray();
        }
        throw new InvalidOperationException("Coding digest retry bound exhausted.");
    }
    public async Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation)
    {
        try { return await Step(messages, onMessage, cancellation); }
        catch (Exception error) when (CodePromptRefusal.Of(error) != null)
        {
            // The run shortens the conversation and asks once more, with a count that agrees with the server's.
            await Learn(CodePromptRefusal.Of(error)!, messages, cancellation); throw;
        }
    }
    async Task<CodeAction> Step(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation)
    {
        using var client = clientFactory?.Invoke() ?? new LocalAiClient();
        var server = await Server(client, cancellation);
        Verify(server);
        // agent-loop.md §4: every OpenAI-compatible server gets tools[]; the JSON envelope is used only when the server
        // rejected tools (remembered for this server and model), or declares it has no tool calls.
        if(Native(server))
        {
            try{return await NativeNext(client,server,messages,onMessage,cancellation);}
            catch(CodeToolsRejectedException){ToolsRejected.TryAdd(RejectionKey,true);}
        }
        // Sampling is the model's and the server's own unless the user set it (agent-loop.md §4).
        var options = new ChatGenerationOptions { Purpose = "mason:step", Reasoning = StepReasoning(server, reasoning), JsonOutput = server.Llama, TimeoutMinutes = 15 };
        profile.Sampling?.Apply(options);
        ApplyResponseRecovery(options, server, messages);
        int lastRequest = -1;
        for (int i = 0; i < messages.Count; i++) if (messages[i].Role == "user" && CodeProtocol.IsRequest(messages[i].Content)) lastRequest = i;
        // The access level is per request (agent-loop.md §3): the system message carries it as a flag, older prompts in their text.
        bool build = messages.Any(m => m.Role == "system" && (m.AllowsChanges || CodeAccess.PromptAllowsChanges(m.Content)));
        bool firstBuildAction = lastRequest >= 0 && build && !messages.Skip(lastRequest + 1).Any(m => m.Role == "user" && m.Content.StartsWith("{\"tool_result\":", StringComparison.Ordinal));
        if (server.Llama)
        {
            bool repairing = CodeProtocol.LastSaved(messages) is { Role: "user" } last && last.Content.StartsWith(CodeProtocol.ResponseRepairPrefix, StringComparison.Ordinal);
            // The response schema is not part of the prompt, so it may follow the step's allowed tools.
            // harness-like-codex-claude.md §4: version 2, with the step's calls in tools.
            options.ResponseSchema = CodeSchema.Response(firstBuildAction || RequiresCompletionRecoveryAction(messages),
                messages.FirstOrDefault()?.StepTools ?? CodeSchema.Available(messages), compactNewFile: repairing);
        }
        var request = CodeJsonProtocol.Project(messages, server.KeepsThinking);
        var measured = Known(await client.MeasureChat(profile, key, request, options, server, cancellation) ?? throw new InvalidOperationException("Exact context measurement is unavailable."), request);
        // A per-action output cap bounds structured tool arguments; it is explicit rather than an automatic history truncation.
        int output = Math.Min(8192, measured.Available);
        if (output < 128) throw new InvalidOperationException("Less than 128 action tokens remain after context preparation. Compact manually or load a larger context; history is retained.");
        var plan = await client.PlanChat(profile, key, request, output, options, server, cancellation);
        budget($"{measured.Prompt:N0} / {measured.Context:N0} context · action output ≤ {output:N0}");
        var buffer = new StringBuilder(); string shown = "", toolLabel = ""; int lastDisplay = -1;
        bool headerRead = false;
        var generation = Stopwatch.StartNew();
        progress?.Invoke("Waiting for local model · first response data");
        // The live turn (live-runs.md): the message shows as it streams, the tool row as soon as its name is complete.
        var sink = CodeLive.Sink.Value; var live = sink == null ? null : new CodeActionStream(sink);
        var thinking = new StringBuilder(); string? Thought() => thinking.Length == 0 ? null : thinking.ToString();
        var result = await Reply(() => client.StreamChat(profile, key, request, output, chunk =>
        {
            buffer.Append(chunk);
            live?.Feed(chunk);
            // Throttle parsing/status updates; large file arguments can stream for minutes.
            int display = (int)(generation.ElapsedMilliseconds / 250);
            if (lastDisplay == display) return; lastDisplay = display;
            progress?.Invoke($"Generating{toolLabel} · {buffer.Length:N0} characters · {generation.Elapsed:mm\\:ss}");
            // JsonReader can expose the completed message token before the remaining action has finished streaming.
            if (headerRead) return;
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(buffer.ToString()), false, default);
                toolLabel = "";
                while (reader.Read())
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                    if (reader.CurrentDepth == 1 && reader.ValueTextEquals("message") && reader.Read() && reader.TokenType == JsonTokenType.String)
                    { var text = reader.GetString() ?? ""; if (shown != text) { shown = text; onMessage(text); } }
                    // Version 1's tool.name is at depth 2; version 2's tools[i].name at depth 3.
                    else if (reader.CurrentDepth is 2 or 3 && reader.ValueTextEquals("name") && reader.Read() && reader.TokenType == JsonTokenType.String)
                        toolLabel = " · " + (reader.GetString() ?? "action").Replace('_', ' ');
                    else if (reader.CurrentDepth is 3 or 4 && reader.ValueTextEquals("path") && reader.Read() && reader.TokenType == JsonTokenType.String)
                    { toolLabel += " " + reader.GetString(); headerRead = true; break; }
                }
            }
            catch (JsonException) { /* Incomplete JSON is expected while streaming; final parse remains strict. */ }
        }, cancellation, part => { thinking.Append(part); sink?.Reasoning(part); int display = (int)(generation.ElapsedMilliseconds / 250); if (lastDisplay == display) return; lastDisplay = display; progress?.Invoke($"Thinking · {generation.Elapsed:mm\\:ss}"); }, options: options, server: server));
        if (result == null) return CodeAction.Empty with { ReasoningContent = Thought() };
        InferenceCompleted?.Invoke(result);
        if (string.IsNullOrWhiteSpace(buffer.ToString())) return CodeAction.Empty with { ReasoningContent = Thought() };
        try
        {
            // docs/design/review-fixes.md §6: the calls that were complete run; the one the reply stopped inside of does not.
            if (CodeWrittenJson.Calls(buffer.ToString(), result.FinishReason == "length") is { } begun) return begun with { ReasoningContent = Thought(), PerformanceSummary = result.PerformanceSummary };
            var completion = ChatCompletionFeedback.From(result, plan);
            if (completion.State != "Complete") throw new CodeResponseException(result.FinishReason == "length"
                ? $"The model exhausted its {output:N0}-token action budget. Split the work into smaller complete tool calls."
                : completion.Detail, buffer.ToString());
            return CodeProtocol.Parse(buffer.ToString()) with { ReasoningContent = Thought(), PerformanceSummary = result.PerformanceSummary };
        }
        catch (InvalidDataException nothing) when (nothing.Message == CodeProtocol.NothingSaid) { return CodeAction.Empty with { ReasoningContent = Thought() }; }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        { throw new CodeResponseException("Invalid action JSON: " + error.Message, buffer.ToString()); }
    }
    /// <summary>One reply, or null when it held nothing or only thinking: the run asks again (docs/design/review-fixes.md §7).</summary>
    static async Task<AiChatResult?> Reply(Func<Task<AiChatResult>> ask)
    {
        try { return await ask(); }
        catch (Exception nothing) when (nothing is ChatEmptyReplyException or ChatNoFinalAnswerException) { return null; }
    }
    /// <summary>Servers and models that rejected tools[] (agent-loop.md §4), so later steps go straight to the JSON format.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,bool> ToolsRejected=new(StringComparer.Ordinal);
    string RejectionKey=>profile.Endpoint+"\n"+profile.Model;
    bool Native(ChatServerInfo server)=>server.NativeTools&&!ToolsRejected.ContainsKey(RejectionKey);
    async Task<CodeAction> NativeNext(LocalAiClient client,ChatServerInfo server,IReadOnlyList<CodeMessage> messages,Action<string> onMessage,CancellationToken ct)
    {
        var request=CodeNativeProtocol.Project(messages,server.KeepsThinking);var options=CodeNativeProtocol.Options(server,StepReasoning(server,reasoning),CodeSchema.Available(messages));profile.Sampling?.Apply(options);
        ApplyResponseRecovery(options, server, messages);
        var measured=Known(await client.MeasureChat(profile,key,request,options,server,ct)??throw new InvalidOperationException("Exact native tool context measurement is unavailable."),request);
        // Reasoning and the calls share the output budget, which is the room left in the context (harness-speed §2).
        int output=measured.Available;if(output<128)throw new InvalidOperationException("Native coding context is full. Compact or load a larger context; nothing was removed.");
        var plan=await client.PlanChat(profile,key,request,output,options,server,ct);
        budget($"{measured.Prompt:N0} / {measured.Context:N0} context · native tools · output ≤ {output:N0}");
        var text=new StringBuilder();var thinking=new StringBuilder();var clock=Stopwatch.StartNew();int last=-1;
        progress?.Invoke("Waiting for local model · native tool response");
        void Status(string phase)
        {
            int display=(int)(clock.ElapsedMilliseconds/250);if(display==last)return;last=display;
            progress?.Invoke($"{phase} · {clock.Elapsed:mm\\:ss}");
        }
        var sink=CodeLive.Sink.Value;CodeActionStream? streamedArguments=null;
        var result=await Reply(()=>client.StreamChat(profile,key,request,output,part=>
        {
            // A reply is never refused for its length (docs/design/harness-parity.md §5).
            text.Append(part);
            sink?.Text(part);
            Status("Generating response");
        },ct,part=>
        {
            thinking.Append(part);
            sink?.Reasoning(part);
            Status("Reasoning before the next action");
        },options,server,count=>Status($"Generating tool arguments · {count:N0} characters"),
        name=>{if(sink!=null)streamedArguments=new CodeActionStream(sink,argumentsOnly:true,tool:name);},part=>streamedArguments?.Feed(part)));
        var thought=thinking.Length==0?null:thinking.ToString();
        if(result==null)return CodeAction.Empty with { ReasoningContent=thought };
        InferenceCompleted?.Invoke(result);
        // Servers may give the model another name in their replies. Whether this model is still there is asked before the next step.
        if(result.ObservedModel is {Length:>0} named&&named!=profile.Model)lock(serverGate)this.server=null;
        // docs/design/review-fixes.md §6: the calls of a reply that stopped at its length limit are read like any other's.
        // The complete ones run; the one it stopped inside of is marked and goes back to the model.
        if(result.ToolCalls.Count==0&&result.UnreadableToolCall==null)
        {
            if(string.IsNullOrWhiteSpace(text.ToString()))return CodeAction.Empty with { ReasoningContent=thought,PerformanceSummary=result.PerformanceSummary };
            // agent-loop.md §17: a closing answer (words, no call started) that ran out of room is kept as far as it got,
            // and the run says it was cut short instead of failing.
            if(result.FinishReason=="length")
            {
                var partial=text.ToString().Trim();
                onMessage(partial);
                return new CodeAction(partial,null,default){ CutShort=true,ReasoningContent=thought,PerformanceSummary=result.PerformanceSummary };
            }
        }
        try
        {
            // harness-parity §3: a call written as text that could not be read goes back to the model with the reason.
            if(result.UnreadableToolCall is {} unreadable)throw new CodeResponseException(unreadable,text.ToString());
            // Normalize only the envelope. Arguments remain exact and pass the original duplicate-field, path and permission
            // checks. Several calls in one response run in order (harness-speed §2): the first carries the message.
            CodeAction Envelope(AiToolCall? call,string message)
            {
                JsonElement arguments=default;
                if(call!=null){using var parsed=JsonDocument.Parse(call.Arguments.Length==0?"{}":call.Arguments,new JsonDocumentOptions { MaxDepth=16 });arguments=parsed.RootElement.Clone();}
                return CodeProtocol.Parse(JsonSerializer.Serialize(new { version=1,message,tool=call==null?null:new { name=call.Name,arguments } })) with { Unfinished=call?.Cut==true };
            }
            // A call read from the text: the words before it are the message, the call itself is not shown again.
            var said=result.BeforeToolCall??text.ToString();
            // finish ends the request, so beside other calls it waits: the model answers once it has read their results.
            var calls=result.ToolCalls.Where(c=>c.Name!="finish").ToArray();
            if(calls.Length==0)calls=result.ToolCalls.OrderBy(c=>c.Cut).Take(1).ToArray();
            // One the reply stopped inside of has nothing to run; the model is asked for it again.
            if(calls is [{Cut:true,Name:"finish"}])throw new CodeResponseException(CodeCutCallException.Words,text.ToString());
            var action=Envelope(calls.FirstOrDefault(),said);
            var more=calls.Skip(1).Select(c=>Envelope(c,"") with { RecoveredToolCall=result.RecoveredToolCall }).ToArray();
            if(said.Length>0)onMessage(said);
            return action with { ReasoningContent=thought,PerformanceSummary=result.PerformanceSummary,RecoveredToolCall=result.RecoveredToolCall,More=more };
        }
        catch(Exception error)when(error is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        {throw new CodeResponseException("Invalid native coding action: "+error.Message,text+"\n"+string.Join("\n",result.ToolCalls.Select(t=>t.Arguments)));}
    }
}

/// <summary>harness-like-codex-claude.md §4: the fallback protocol's projection. The journal keeps one call per assistant
/// message; the model reads its own replies as version 2, the calls of one reply together in tools and their results
/// together in the next user message.</summary>
public static class CodeJsonProtocol
{
    const string Receipt = "{\"tool_result\":";
    /// <param name="thinking">The model's template keeps earlier thinking, so it goes back with each reply (agent-loop.md §16).</param>
    public static AiMessage[] Project(IReadOnlyList<CodeMessage> messages, bool thinking = false)
    {
        var result = new List<AiMessage>();
        int open = -1; bool results = false;
        foreach (var message in messages)
        {
            if (message.Role == "assistant")
            {
                CodeAction action;
                try { action = CodeProtocol.Parse(message.Content); }
                catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException) { result.Add(new(message.Role, message.Content)); open = -1; results = false; continue; }
                var call = action.Tool == null ? null : new System.Text.Json.Nodes.JsonObject { ["name"] = action.Tool, ["arguments"] = System.Text.Json.Nodes.JsonNode.Parse(action.Arguments.GetRawText()) };
                // A later call of the same reply joins that reply's tools.
                if (message.Continues && open >= 0 && call != null && System.Text.Json.Nodes.JsonNode.Parse(result[open].Content) is System.Text.Json.Nodes.JsonObject joined && joined["tools"] is System.Text.Json.Nodes.JsonArray calls)
                {
                    calls.Add(call);
                    result[open] = result[open] with { Content = joined.ToJsonString(CodeProtocol.ModelJson) };
                    continue;
                }
                var reply = new System.Text.Json.Nodes.JsonObject { ["version"] = 2, ["message"] = action.Message, ["tools"] = call == null ? new System.Text.Json.Nodes.JsonArray() : new System.Text.Json.Nodes.JsonArray(call) };
                result.Add(new("assistant", reply.ToJsonString(CodeProtocol.ModelJson)) { ReasoningContent = thinking ? message.ReasoningContent : null });
                open = call == null ? -1 : result.Count - 1; results = false;
                continue;
            }
            // The results of one reply's calls go back together, in order.
            if (message.Role == "user" && message.Content.StartsWith(Receipt, StringComparison.Ordinal) && message.Images == null && open >= 0)
            {
                if (results && result[^1].Role == "user") result[^1] = result[^1] with { Content = result[^1].Content + "\n" + message.Content };
                else { result.Add(new("user", message.Content)); results = true; }
                continue;
            }
            if (!(message.Role == "user" && message.Content.StartsWith(CodeProtocol.StepNotePrefix, StringComparison.Ordinal))) { open = -1; results = false; }
            result.Add(new(message.Role, message.Content) { Images = message.Images });
        }
        return result.ToArray();
    }
}

/// <summary>Provider projection only. Persisted intent/receipt journal and execution policy stay provider-independent.</summary>
public static class CodeNativeProtocol
{
    public static ChatGenerationOptions Options(ChatServerInfo server,string reasoning,IReadOnlySet<string>? available=null)=>server.NativeTools
        ?new() { Purpose="mason:step",Reasoning=reasoning,ToolDefinitions=CodeSchema.NativeTools(available),ParallelToolCalls=true,OnlyWords=true,TimeoutMinutes=15 }
        :new() { Purpose="mason:step",Reasoning=reasoning,JsonOutput=server.Llama,TimeoutMinutes=15 };
    /// <summary>The result of a call whose real result was never saved.</summary>
    public const string NoResult="No result was saved for this call. Do not assume it ran.";
    /// <param name="thinking">The model's template keeps earlier thinking, so it goes back with each reply (agent-loop.md §16).
    /// For every other model it stays in the session, for display.</param>
    public static AiMessage[] Project(IReadOnlyList<CodeMessage> messages,bool thinking=false)
    {
        var result=new List<AiMessage>();string? pending=null;int sequence=0;
        for(int i=0;i<messages.Count;i++)
        {
            var message=messages[i];
            if(message.Role=="system"&&message.Content.StartsWith(CodeProtocol.Instructions,StringComparison.Ordinal))
            {
                // Native calls need no JSON envelope: the same general rules follow the native opening lines.
                result.Add(new("system",CodeProtocol.NativeHeader+CodeProtocol.Rules+WithoutToolGuide(message.Content[CodeProtocol.Instructions.Length..])));continue;
            }
            if(message.Role=="assistant")
            {
                var action=CodeProtocol.Parse(message.Content);var thought=thinking?message.ReasoningContent:null;
                if(action.Tool==null){result.Add(new("assistant",action.Message){ReasoningContent=thought});continue;}
                var id="call_"+(++sequence).ToString("D6");
                var call=new AiToolCall(id,action.Tool,action.Arguments.GetRawText());
                // A later call from the same response joins its assistant message, as the model sent it; its result
                // follows the earlier calls' results (harness-speed §2).
                int open=result.FindLastIndex(m=>m.Role=="assistant");
                if(message.Continues&&open>=0&&result[open].ToolCalls is {Count:>0} calls&&result.Skip(open+1).All(m=>m.Role=="tool"))
                {
                    var tools=result.Skip(open+1).ToArray();
                    result.RemoveRange(open+1,tools.Length);
                    result[open]=result[open] with { ToolCalls=calls.Append(call).ToArray() };
                    result.AddRange(tools);
                }
                else result.Add(new("assistant",action.Message) { ToolCalls=new AiToolCall[] { call },ReasoningContent=thought });
                var next=i+1<messages.Count&&messages[i+1].Role=="user"?messages[i+1].Content:null;
                if(next!=null&&next.StartsWith("{\"tool_result\":",StringComparison.Ordinal))pending=id;
                // A question saved by an earlier version: the note after it is its result.
                else if(next!=null&&CodeAsks.IsEarlierNote(action.Tool,next)){result.Add(new("tool",next) { ToolCallId=id });i++;}
                // A call whose result was never saved (Mason closed mid-step) still goes back as the call, with a result
                // that says so, as Codex and Claude send an interrupted call. It is never put in the model's own words:
                // a small model repeats what it reads as its last reply.
                else result.Add(new("tool",NoResult) { ToolCallId=id });
                continue;
            }
            if(pending!=null&&message.Role=="user"&&message.Content.StartsWith("{\"tool_result\":",StringComparison.Ordinal))
            {
                result.Add(new("tool",Receipt(message.Content)) { ToolCallId=pending });pending=null;continue;
            }
            result.Add(new(message.Role,message.Content){Images=message.Images});
        }
        return result.ToArray();
    }
    /// <summary>agent-loop.md §5: in native mode the tools are described once, in tools[], so the text guide is left out.</summary>
    static string WithoutToolGuide(string rest)
    {
        int start=rest.IndexOf("\n"+Mason.Code.CodeEngine.ToolsHeading,StringComparison.Ordinal);
        int end=start<0?-1:rest.IndexOf("\n"+Mason.Code.CodeEngine.InstructionsHeading,start+1,StringComparison.Ordinal);
        return start<0||end<0?rest:rest[..start]+rest[end..];
    }
    /// <summary>agent-loop.md §5: a tool result is the plain result (a command's starts with its exit code). A step that did
    /// not complete says how it ended first; Mason's note for the step follows the result.</summary>
    public static string Receipt(string content)
    {
        using var envelope=JsonDocument.Parse(content);var root=envelope.RootElement;
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("result",out var result))return Fields(content);
        var text=result.ValueKind==JsonValueKind.String?result.GetString()!:result.GetRawText();
        var state=root.TryGetProperty("state",out var s)&&s.ValueKind==JsonValueKind.String?s.GetString():null;
        // Some results begin with how it ended themselves.
        if(state is not (null or "Completed")&&!text.StartsWith(state+":",StringComparison.OrdinalIgnoreCase))text=state+": "+text;
        if(root.TryGetProperty("mason_note",out var note)&&note.ValueKind==JsonValueKind.String&&note.GetString() is {Length:>0} said)text+="\n"+said;
        return text;
    }
    static string Fields(string content)
    {
        using var envelope=JsonDocument.Parse(content);var fields=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var property in envelope.RootElement.EnumerateObject())
        {
            var value=property.Value.Clone();
            if(property.Name=="result"&&value.ValueKind==JsonValueKind.String)
            {
                try{using var decoded=JsonDocument.Parse(value.GetString()!);value=decoded.RootElement.Clone();}catch(JsonException){ /* Plain-text receipts remain plain text. */ }
            }
            if(!fields.TryAdd(property.Name,value))throw new InvalidDataException("Duplicate tool receipt field.");
        }
        return JsonSerializer.Serialize(fields,new JsonSerializerOptions { Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}
