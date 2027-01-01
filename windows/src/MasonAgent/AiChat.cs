using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Mason;

public sealed record AiToolCall(string Id, string Name, string Arguments)
{
    /// <summary>The reply stopped inside this call (docs/design/review-fixes.md §6): <see cref="Arguments"/> holds what was
    /// complete, and it is not run.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Cut { get; init; }
}
public sealed record AiMessage(string Role, string Content)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Jpeg {get;init;}
    /// <summary>Pictures as data URLs (data:image/png;base64,…), sent as image_url parts after the text.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<string>? Images {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AiToolCall>? ToolCalls { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolCallId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningContent { get; init; }
}
public sealed record AiChatResult(string FinishReason, int Characters, string? ObservedModel, int ReasoningCharacters = 0, int? PromptTokens = null, int? CompletionTokens = null, double? GenerationTokensPerSecond = null, double? TimeToFirstTokenSeconds = null, double? RequestSeconds = null)
{
    /// <summary>The tool call was recovered from text the model wrote instead of its native tool format.</summary>
    public bool RecoveredToolCall { get; init; }
    /// <summary>The model wrote what looked like a tool call as text and it could not be read: the reason, which goes back
    /// to the model (harness-parity §3).</summary>
    public string? UnreadableToolCall { get; init; }
    /// <summary>The words before a call that was recovered from the text; the call itself is not shown again.</summary>
    public string? BeforeToolCall { get; init; }
    public IReadOnlyList<AiToolCall> ToolCalls { get; init; } = [];
    public string PerformanceSummary => (GenerationTokensPerSecond is double speed ? $"{speed:0.0} tok/s generation" : CompletionTokens is int tokens && RequestSeconds is > 0 ? $"{tokens / RequestSeconds.Value:0.0} tok/s request average" : "Speed unavailable") +
        (TimeToFirstTokenSeconds is double first ? $" · first token {first:0.00}s" : "") +
        (CompletionTokens is int output ? $" · {output:N0} output tokens" : "");
    /// <summary>
    /// The one quiet line under a chat reply: speed, the time from Send to the first streamed text when it was measured,
    /// and output tokens ("30.4 tok/s · first text 2.1s · 103 tokens"). The budget lives in its tooltip.
    /// </summary>
    public string ChatFigures(double? firstTextSeconds) => string.Join(" · ", new[]
    {
        GenerationTokensPerSecond is double speed ? $"{speed:0.0} tok/s" : CompletionTokens is int tokens && RequestSeconds is > 0 ? $"{tokens / RequestSeconds.Value:0.0} tok/s" : null,
        firstTextSeconds is double first && first > 0 ? $"first text {first:0.0}s" : null,
        CompletionTokens is int output ? $"{output:N0} tokens" : null,
    }.Where(part => part != null));
}
public sealed class ChatNoFinalAnswerException() : IOException(ChatCompletionFeedback.NoFinalAnswerDetail);
/// <summary>The reply held neither words nor thinking nor a call.</summary>
public sealed class ChatEmptyReplyException() : IOException("The model returned an empty response.");

/// <summary>One request contract shared by native Chat and the other chat callers. Null sampling values use server defaults.</summary>
public sealed class ChatGenerationOptions
{
    /// <summary>What the request is for ("mason:step", "mason:digest", "mason:plan"), sent as the X-Mason-Purpose header
    /// so server logs and the prompt cache can be read per purpose (harness-speed §9). Not part of the prompt.</summary>
    public string? Purpose { get; set; }
    public string Reasoning { get; set; } = "default";
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? TopK { get; set; }
    public double? MinP { get; set; }
    public double? TypicalP { get; set; }
    public double? RepeatPenalty { get; set; }
    public double? PresencePenalty { get; set; }
    public double? FrequencyPenalty { get; set; }
    public int? Seed { get; set; }
    public string[] Stop { get; set; } = [];
    public bool JsonOutput { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public JsonElement? ToolDefinitions { get; set; }
    /// <summary>"none" makes a model answer without calling a tool; null leaves the choice to the model.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ToolChoice { get; set; }
    /// <summary>Lets the model return several tool calls in one response (the coding agent runs them in order).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ParallelToolCalls { get; set; }
    /// <summary>The answer's text is the words between tool calls, not something written for the user that may hold the same
    /// line many times on purpose (docs/design/repeating-replies.md §1).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OnlyWords { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public JsonElement? ResponseSchema { get; set; }
    public bool ParseReasoning { get; set; } = true;
    /// <summary>How long the server may send nothing before the reply is given up. A long reply that keeps arriving has no
    /// limit (docs/design/review-fixes.md §25).</summary>
    public int TimeoutMinutes { get; set; } = 15;
    /// <summary>The same in finer steps, for checks.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan? Silence { get; set; }
    public int AnswerReservePercent { get; set; } = 25;
    // Resolved for one request, never saved as a user preference.
    [System.Text.Json.Serialization.JsonIgnore]
    public int? EffectiveReasoningBudget { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ReasoningBudget => Reasoning switch { "off" => 0, "low" => 512, "medium" => 2048, "high" => 8192, _ => null };
    public void Validate()
    {
        // "on" asks for thinking with no budget of its own (a planning request under "On for planning only").
        if (Reasoning is not ("default" or "off" or "on" or "low" or "medium" or "high" or "max")) throw new ArgumentException("Choose a supported reasoning level.");
        static void Range(double? n, double low, double high, string name) { if (n.HasValue && (!double.IsFinite(n.Value) || n < low || n > high)) throw new ArgumentException($"{name} must be between {low} and {high}."); }
        Range(Temperature, 0, 2, "Temperature"); Range(TopP, 0, 1, "Top P"); Range(MinP, 0, 1, "Min P"); Range(TypicalP, 0, 1, "Typical P");
        Range(RepeatPenalty, 0, 2, "Repeat penalty"); Range(PresencePenalty, -2, 2, "Presence penalty"); Range(FrequencyPenalty, -2, 2, "Frequency penalty");
        if (TopK < 0 || Seed < -1 || TimeoutMinutes is < 1 or > 120) throw new ArgumentException("Check top K, seed and timeout settings.");
        if (AnswerReservePercent is < 1 or > 100 || EffectiveReasoningBudget < 0) throw new ArgumentException("Reserve between 1% and 100% of output for the answer.");
        if (Stop is null || Stop.Length > 8 || Stop.Any(s => string.IsNullOrEmpty(s) || s.Length > 256)) throw new ArgumentException("Use up to eight nonempty stop sequences, at most 256 characters each.");
        if (ResponseSchema is { } schema && (schema.ValueKind != JsonValueKind.Object || schema.GetRawText().Length > 32000)) throw new ArgumentException("Use an object response schema up to 32,000 characters.");
        if(ToolDefinitions is { } tools && (tools.ValueKind!=JsonValueKind.Array||tools.GetArrayLength() is <1 or >64||tools.GetRawText().Length>32000||JsonOutput||ResponseSchema.HasValue))throw new ArgumentException("Use 1–64 native tool definitions up to 32,000 characters, without a response format.");
    }
    public Dictionary<string, object> Body(AiEndpointProfile profile, IReadOnlyList<AiMessage> messages, int? maxTokens, bool llama, bool restrictedTextAdapter = false)
    {
        Validate();
        if (ResponseSchema.HasValue && !llama) throw new ArgumentException("Schema-constrained output requires a verified llama.cpp connection.");
        if(ToolDefinitions.HasValue&&restrictedTextAdapter)throw new ArgumentException("Native coding tools are not available through the Transformers text adapter.");
        if(!ToolDefinitions.HasValue&&messages.Any(m=>m.Role=="tool"||m.ToolCalls is { Count:>0 }))throw new ArgumentException("Native tool history requires explicit tool definitions; ordinary Chat cannot enable tool calling through its history.");
        if (maxTokens < 1) throw new ArgumentException("Maximum output tokens must be a positive whole number.");
        if(restrictedTextAdapter&&(TopP.HasValue||TopK.HasValue||MinP.HasValue||TypicalP.HasValue||RepeatPenalty.HasValue||PresencePenalty.HasValue||FrequencyPenalty.HasValue||Seed.HasValue||Stop.Length>0||JsonOutput))
            throw new ArgumentException("This Transformers text adapter supports temperature and output tokens. Reset unsupported generation options to defaults or select llama.cpp for advanced controls.");
        if (!llama && (Reasoning != "default" || TopK.HasValue || MinP.HasValue || TypicalP.HasValue || RepeatPenalty.HasValue || !ParseReasoning))
            throw new ArgumentException("This connection has not reported llama.cpp controls. Reset llama.cpp-specific options to model defaults or select a llama.cpp connection.");
        var body = new Dictionary<string, object> { ["model"] = profile.Model, ["messages"] = messages, ["stream"] = true };
        if (maxTokens.HasValue) body["max_tokens"] = maxTokens.Value;
        // AiMessage is also used in persisted/domain data; the wire uses OpenAI's lowercase fields.
        body["messages"] = messages.Select(m =>
        {
            var message=new Dictionary<string,object?> { ["role"]=m.Role,["content"]=m.Content };
            if(m.Jpeg!=null)message["content"]=new object[]{new{type="text",text=m.Content},new{type="image_url",image_url=new{url=(m.Jpeg.StartsWith("iVBOR",StringComparison.Ordinal)?"data:image/png;base64,":"data:image/jpeg;base64,")+m.Jpeg}}};
            // Pictures the coding run attached (read_file of an image, harness-parity §13), as data URLs.
            else if(m.Images is {Count:>0} images)message["content"]=new object[]{new{type="text",text=m.Content}}.Concat(images.Select(url=>(object)new{type="image_url",image_url=new{url}})).ToArray();
            if(m.ReasoningContent!=null)message["reasoning_content"]=m.ReasoningContent;
            if(m.ToolCallId!=null)message["tool_call_id"]=m.ToolCallId;
            if(m.ToolCalls is { Count:>0 })message["tool_calls"]=m.ToolCalls.Select(t=>new { id=t.Id,type="function",function=new { name=t.Name,arguments=t.Arguments } }).ToArray();
            return message;
        }).ToArray();
        if(ToolDefinitions.HasValue){body["tools"]=ToolDefinitions.Value;body["tool_choice"]=ToolChoice??"auto";body["parallel_tool_calls"]=ParallelToolCalls;}
        void Put(string key, object? value) { if (value != null) body[key] = value; }
        Put("temperature", Temperature); Put("top_p", TopP); Put("top_k", TopK); Put("min_p", MinP); Put("typical_p", TypicalP);
        Put("repeat_penalty", RepeatPenalty); Put("presence_penalty", PresencePenalty); Put("frequency_penalty", FrequencyPenalty); Put("seed", Seed);
        if (Stop.Length > 0) body["stop"] = Stop;
        if (ResponseSchema.HasValue) body["response_format"] = new { type = "json_object", schema = ResponseSchema.Value };
        else if (JsonOutput) body["response_format"] = new { type = "json_object" };
        if (llama)
        {
            body["stream_options"] = new { include_usage = true };
            body["reasoning_format"] = ParseReasoning ? "auto" : "none";
            if (Reasoning != "default") body["chat_template_kwargs"] = new { enable_thinking = Reasoning != "off" };
            if (Reasoning == "off") body["reasoning_effort"] = "none";
            if ((EffectiveReasoningBudget ?? ReasoningBudget) is int budget) body["thinking_budget_tokens"] = budget;
        }
        return body;
    }
}

/// <summary>Output is shared, not partitioned: unused thinking tokens remain available to the answer.</summary>
public sealed record ChatBudgetPlan(int? Output, int? Reasoning, int? AnswerReserve, int? Prompt, int? Context, bool Automatic, bool ReasoningAdjusted, int? DecoderContext = null)
{
    public string Summary => Prompt is int prompt && Context is int context
        ? $"{prompt:N0} prompt · up to {Output:N0} output ({(Automatic ? "automatic" : "custom")})" +
          (Reasoning is int thinking ? $" · reasoning ≤ {thinking:N0} · answer headroom {AnswerReserve:N0}" : "") +
          $" · {context:N0} loaded context" + (DecoderContext is int decoder ? $" · separate {decoder:N0}-token output window" : "") + (ReasoningAdjusted ? " · reasoning reduced to leave answer space" : "")
        : $"Output: {(Output is int output ? $"{output:N0} tokens" : "Automatic · server managed")}. Exact prompt usage and automatic reasoning coordination are unavailable on this connection.";

    public static ChatBudgetPlan Resolve(int? requested, ChatGenerationOptions options, bool reasoning, int? prompt = null, int? context = null, int? decoderContext = null)
    {
        options.Validate();
        if (requested < 1) throw new ArgumentException("Use Automatic or a positive whole output-token limit.");
        int? output = requested;
        if (prompt.HasValue && context.HasValue)
        {
            int available = decoderContext ?? Math.Max(0, context.Value - prompt.Value);
            if (available == 0) throw new ArgumentException($"The prompt uses {prompt:N0} of {context:N0} loaded tokens, leaving no room for an answer. Shorten the conversation or load a larger context. Nothing was removed.");
            output ??= available;
            new ChatTokenBudget(prompt.Value, context.Value, output.Value, decoderContext).Validate();
        }
        int? thinking = null, reserve = null; bool adjusted = false;
        if (reasoning && output is int total)
        {
            reserve = (int)Math.Max(1, ((long)total * options.AnswerReservePercent + 99) / 100);
            int maximum = total - reserve.Value;
            thinking = Math.Min(options.ReasoningBudget ?? maximum, maximum);
            adjusted = options.ReasoningBudget is int selected && selected > maximum;
        }
        return new(output, thinking, reserve, prompt, context, requested == null, adjusted, decoderContext);
    }
}

public sealed record ChatCompletionFeedback(string State, string Detail)
{
    public const string NoFinalAnswerDetail = "The model stopped after reasoning without returning an answer. Reduce reasoning or choose Off, then Retry. This was not a connection failure.";
    public static ChatCompletionFeedback From(AiChatResult result, ChatBudgetPlan plan)
    {
        var limit = result.CompletionTokens is int actual ? $" after {actual:N0} generated tokens" : "";
        var recovery = plan.Automatic ? (plan.DecoderContext.HasValue ? "The separate decoder output window was exhausted. Load a larger output window or Retry with a shorter requested answer; summarizing input does not enlarge decoder capacity." : "Shorten the conversation or load a larger context, or reduce reasoning and Retry.") : "Choose Automatic output or increase your custom output limit, then Retry.";
        if (result.FinishReason == "length")
            return new(result.Characters == 0 && result.ReasoningCharacters > 0 ? "Reasoning exhausted output budget" : "Output limit reached",
                (result.Characters == 0 ? "The server reached its generation limit before returning a final answer" : "The server reached its generation limit; the answer is incomplete") + limit + ". " + recovery +
                (result.Characters == 0 && plan.Reasoning.HasValue ? " The requested answer headroom was not realized by this model/runtime." : ""));
        if (result.Characters == 0 && result.ToolCalls.Count == 0)
            return new("No final answer", NoFinalAnswerDetail);
        return new("Complete", "");
    }
}

public sealed record ChatServerInfo(bool Llama, bool IdentityVerified, int? Context, int? ModelCapacity, bool Reasoning, string Detail, bool RestrictedTextAdapter = false, bool ManagedTokenCount = false, int? DecoderContext = null)
{
    /// <summary>The server declares native tool calls (/props chat_template_caps.supports_tool_calls), so the coding agent
    /// sends OpenAI tools and reads tool_calls. Decided from the declaration only, never from a model or template name.</summary>
    public bool NativeTools { get; init; }
    public bool Vision {get;init;}
    /// <summary>The model's chat template writes the thinking of earlier replies into the prompt (/props
    /// chat_template_caps.supports_preserve_reasoning), so a coding session sends it back (agent-loop.md §16).</summary>
    public bool KeepsThinking { get; init; }
    /// <summary>The sampling a request starts from when it sends none (/props); null when the server doesn't say.</summary>
    public CodeSampling? Sampling { get; init; }
    /// <summary>The markers the model's chat template writes around a tool call, read from the template itself (harness-parity §3).</summary>
    public IReadOnlyList<CallMarkers> CallMarkers { get; init; } = [];
    public bool ExactContext => Llama || ManagedTokenCount;
}
public sealed record ChatTokenBudget(int Prompt, int Context, int Output, int? DecoderContext = null)
{
    public int Available => DecoderContext ?? Math.Max(0, Context - Prompt);
    public bool Fits(int output) => Prompt <= Context && output > 0 && output <= Available;
    public void Validate()
    {
        if (Fits(Output)) return;
        if (DecoderContext is int decoder) throw new ArgumentException($"Prompt uses {Prompt:N0} of {Context:N0} input tokens; the separate decoder allows {decoder:N0} output tokens. The prompt must fit the input window and the requested {Output:N0} output must fit the decoder window. Shorten the conversation or choose Automatic output. Nothing was removed.");
        throw new ArgumentException($"Prompt uses {Prompt:N0} of {Context:N0} loaded context tokens, leaving {Available:N0} for reasoning and the answer. Lower maximum output tokens from {Output:N0}, shorten the conversation, or restart the model with a larger context window. Nothing was removed.");
    }
}

public sealed partial class LocalAiClient
{
    /// <summary>The longest reply that is kept: thinking, answer and tool calls together.</summary>
    public const int ChatTextLimit = 4 * 1024 * 1024;
    /// <summary>What one event of a reply may hold. A server can send a call's whole arguments in one, and written as JSON a
    /// text is longer than itself. Like the limit above it only keeps a broken server from filling the memory.</summary>
    const int EventLimit = 8 * ChatTextLimit;
    /// <summary>A guard for this computer's memory, far above what any model reads. How much a request may hold is the model's
    /// context alone, which is measured on its own (docs/design/review-fixes.md §9).</summary>
    public const int RequestTextLimit = 64 * 1024 * 1024;
    public static void ValidateChatMessages(IReadOnlyList<AiMessage> messages)
    {
        if (messages.Count < 1 || messages.Any(x => x.Role is not ("system" or "user" or "assistant" or "tool") ||
            string.IsNullOrWhiteSpace(x.Content)&&!(x.Role=="assistant"&&x.ToolCalls is { Count:>0 }) ||
            x.ToolCalls is { Count:>32 } || x.ToolCalls!=null&&x.Role!="assistant" ||
            x.ToolCalls?.Any(t=>string.IsNullOrWhiteSpace(t.Id)||t.Id.Length>128||string.IsNullOrWhiteSpace(t.Name)||t.Name.Length>64)==true ||
            x.Role=="tool"&&string.IsNullOrWhiteSpace(x.ToolCallId) || x.Role!="tool"&&x.ToolCallId!=null ||
            x.ReasoningContent!=null&&x.Role!="assistant"))
            throw new ArgumentException("This conversation holds a message that cannot be sent. Nothing was sent and nothing was removed.");
        if (messages.Sum(x => (long)x.Content.Length+(x.ReasoningContent?.Length??0)+(x.ToolCalls?.Sum(t=>(long)t.Id.Length+t.Name.Length+t.Arguments.Length)??0)) > RequestTextLimit)
            throw new ArgumentException("This conversation holds more than 64 million characters, more than Mason sends. Nothing was sent and nothing was removed.");
    }

    /// <summary>How long chat and agent requests wait for a server that answers 503 "Loading model".</summary>
    public static TimeSpan LoadingWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Sends a request, and while the server answers 503 (llama.cpp's "Loading model") sends it again every two seconds
    /// for up to <see cref="LoadingWait"/>, so a message sent while a model loads waits instead of failing.
    /// </summary>
    async Task<HttpResponseMessage> SendWhileLoading(Func<HttpRequestMessage> build, CancellationToken ct, Action? loading = null)
    {
        var until = DateTime.UtcNow + LoadingWait;
        while (true)
        {
            using var request = build(); HttpResponseMessage response;
            try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
            catch (HttpRequestException e) when (Mason.Code.CodeModelNoAnswerException.Lost(e)) { throw new Mason.Code.CodeModelNoAnswerException(Mason.Code.CodeModelNoAnswerException.Closed, e); }
            if (response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable || DateTime.UtcNow >= until) return response;
            response.Dispose(); loading?.Invoke();
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
    }

    /// <summary>How long a server may take to say what it runs, and to count a request's tokens.</summary>
    internal static TimeSpan ServerLimit { get; set; } = TimeSpan.FromSeconds(15);
    internal static TimeSpan MeasureLimit { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>A question to the server with a time limit. Past it the server didn't answer, which is not the user's Stop
    /// (docs/design/review-fixes.md §21). While the server says it is still loading its model, the time starts again.</summary>
    static async Task<T> Within<T>(TimeSpan limit, CancellationToken ct, Func<CancellationToken, Action, Task<T>> ask)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(limit);
        try { return await ask(deadline.Token, () => deadline.CancelAfter(limit)).ConfigureAwait(false); }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new Mason.Code.CodeModelNoAnswerException(Mason.Code.CodeModelNoAnswerException.TooLong, e); }
    }

    async Task<JsonDocument?> ChatJson(AiEndpointProfile profile, string key, string path, object? body, CancellationToken ct, Action? loading = null)
    {
        HttpRequestMessage Request()
        {
            var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(ValidateEndpoint(profile.Endpoint), path));
            var sent = Mason.Code.RemoteModelServers.KeyFor(request.RequestUri!, key); // §15: a key goes only to the host it was entered for
            if (sent.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sent);
            if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            if (path is "tokenize" or "apply-template") request.Headers.TryAddWithoutValidation("X-Mason-Purpose", "mason:measure");
            return request;
        }
        using var response = await SendWhileLoading(Request, ct, loading).ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed or System.Net.HttpStatusCode.NotImplemented) return null;
        using var buffer = new MemoryStream(); var chunk = new byte[8192];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            int read; while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0) { if (buffer.Length + read > 32 * 1024 * 1024) throw new InvalidDataException("Server metadata or tokenization exceeded 32 MiB."); buffer.Write(chunk, 0, read); }
        }
        catch (IOException e) when (response.IsSuccessStatusCode) { throw new Mason.Code.CodeModelNoAnswerException(Mason.Code.CodeModelNoAnswerException.Closed, e); }
        catch (IOException) { /* The status says what went wrong; the words with it are extra. */ }
        if (response.IsSuccessStatusCode) return JsonDocument.Parse(buffer.ToArray());
        // docs/design/review-fixes.md §7: with the server's own words, like an error in place of a reply.
        throw new Mason.Code.CodeModelHttpException($"The model server returned HTTP {(int)response.StatusCode}. {ServerWords(Encoding.UTF8.GetString(buffer.ToArray()))}".TrimEnd(), response.StatusCode,
            response.Headers.RetryAfter is { } after ? after.Delta ?? (after.Date is { } when ? when - DateTimeOffset.UtcNow : null) : null);
    }
    public Task<ChatServerInfo> ChatServer(AiEndpointProfile profile, string key, CancellationToken ct) =>
        Within(ServerLimit, ct, (deadline, loading) => ReadServer(profile, key, loading, deadline));
    async Task<ChatServerInfo> ReadServer(AiEndpointProfile profile, string key, Action loading, CancellationToken deadline)
    {
        using var models = await ChatJson(profile, key, "v1/models", null, deadline, loading).ConfigureAwait(false);
        JsonElement model = default;
        bool verified = models != null && models.RootElement.TryGetProperty("data", out var list) && (model = list.EnumerateArray().FirstOrDefault(m => m.TryGetProperty("id", out var id) && id.GetString() == profile.Model)).ValueKind == JsonValueKind.Object;
        if (models != null && !verified) throw new InvalidOperationException("This server no longer lists the saved model ID. Start this model in Models or choose its current connection; a different model will not be substituted.");
        static int? Positive(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var number) && number > 0 ? number : null;
        var meta = model.ValueKind == JsonValueKind.Object && model.TryGetProperty("meta", out var metadata) ? metadata : default;
        bool textAdapter=model.ValueKind==JsonValueKind.Object&&model.TryGetProperty("owned_by",out var owner)&&owner.GetString()=="mason-transformers";
        using var props = await ChatJson(profile, key, "props", null, deadline, loading).ConfigureAwait(false);
        if (props == null)
        {
            var markers = await OllamaCallMarkers(profile, key, deadline).ConfigureAwait(false);
            bool counter = textAdapter && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("chat_token_count", out var protocol) && protocol.ValueKind == JsonValueKind.String && protocol.GetString() == "v1";
            var decoder = Positive(meta, "n_ctx_output");
            if (counter && (Positive(meta, "n_ctx") == null || !meta.TryGetProperty("n_ctx_output", out var window) || window.ValueKind != JsonValueKind.Null && decoder == null))
                throw new InvalidDataException("The Transformers server reported invalid context windows. Restart the model before sending.");
            return new(false, verified, Positive(meta, "n_ctx"), Positive(meta, "n_ctx_train"), false,
                textAdapter ? "Transformers text adapter · temperature and output tokens; " + (counter ? "exact context counting and automatic compaction available." : "restart this managed model to enable exact context counting and automatic compaction.")
                : "Server context/control discovery unavailable; standard chat options remain available.", textAdapter, counter, counter ? decoder : null) { CallMarkers = markers, NativeTools = !textAdapter };
        }
        var root = props.RootElement;
        bool llama = root.TryGetProperty("build_info", out _) && root.TryGetProperty("chat_template", out var template);
        var text = llama ? root.GetProperty("chat_template").GetString() ?? "" : "";
        bool reasoning = text.Contains("enable_thinking", StringComparison.Ordinal) || text.Contains("reasoning_effort", StringComparison.Ordinal) || text.Contains("thinking_budget", StringComparison.Ordinal) || (text.Contains("<think>") && text.Contains("</think>")) || text.Contains("<|channel>thought") || text.Contains("<|think|>") || text.Contains("<seed:think|>");
        var context = root.TryGetProperty("default_generation_settings", out var settings) ? Positive(settings, "n_ctx") : null;
        return new(llama, verified, context ?? Positive(meta, "n_ctx"), Positive(meta, "n_ctx_train"), reasoning, llama ? "llama.cpp · model identity checked; reasoning support detected from the chat template." : "Standard chat connection; llama.cpp controls unavailable.")
        { Vision=root.TryGetProperty("modalities",out var modalities) && modalities.ValueKind==JsonValueKind.Object && modalities.TryGetProperty("vision",out var vision) && vision.ValueKind==JsonValueKind.True,
          // agent-loop.md §4: tools[] for every OpenAI-compatible server, unless it declares it has no tool calls.
          NativeTools=!(root.TryGetProperty("chat_template_caps",out var caps)&&caps.ValueKind==JsonValueKind.Object&&caps.TryGetProperty("supports_tool_calls",out var toolCalls)&&toolCalls.ValueKind==JsonValueKind.False),
          KeepsThinking=caps.ValueKind==JsonValueKind.Object&&caps.TryGetProperty("supports_preserve_reasoning",out var keeps)&&keeps.ValueKind==JsonValueKind.True,
          CallMarkers=ToolCallRecovery.Markers(TemplateOf(root)), Sampling=CodeSampling.FromProps(root) };
    }
    /// <summary>The chat template from llama.cpp's /props, else the GGUF's tokenizer.chat_template at its model_path.</summary>
    static string TemplateOf(JsonElement props)
    {
        if (props.TryGetProperty("chat_template", out var written) && written.ValueKind == JsonValueKind.String && written.GetString() is { Length: > 0 } template) return template;
        return props.TryGetProperty("model_path", out var path) && path.ValueKind == JsonValueKind.String && path.GetString() is { Length: > 0 } file && File.Exists(file)
            ? GgufHeader.TryRead(file)?.ChatTemplate ?? "" : "";
    }
    /// <summary>Ollama's chat template (/api/show) gives the call markers when the server has no /props (harness-parity §3).</summary>
    async Task<IReadOnlyList<CallMarkers>> OllamaCallMarkers(AiEndpointProfile profile, string key, CancellationToken ct)
    {
        try
        {
            using var shown = await ChatJson(profile, key, "api/show", new { model = profile.Model, name = profile.Model }, ct).ConfigureAwait(false);
            return shown?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("template", out var template) && template.ValueKind == JsonValueKind.String
                ? ToolCallRecovery.Markers(template.GetString() ?? "") : [];
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidDataException) { return []; }
    }
    public async Task<ChatTokenBudget?> TokenBudget(AiEndpointProfile profile, string key, IReadOnlyList<AiMessage> messages, int output, ChatGenerationOptions options, ChatServerInfo server, CancellationToken ct)
    {
        var measured = await MeasureChat(profile, key, messages, options, server, ct).ConfigureAwait(false);
        if (measured == null) return null;
        var budget = measured with { Output = output }; budget.Validate(); return budget;
    }
    public async Task<ChatTokenBudget?> MeasureChat(AiEndpointProfile profile, string key, IReadOnlyList<AiMessage> messages, ChatGenerationOptions options, ChatServerInfo server, CancellationToken ct, bool allowEmptyDraft = false)
    {
        if (!server.ExactContext) return null;
        ValidateChatMessages(allowEmptyDraft && messages.Count > 0 && messages[^1] is { Role: "user", Content.Length: 0 }
            ? messages.Select((m, i) => i == messages.Count - 1 ? m with { Content = "(empty draft)" } : m).ToArray() : messages);
        return await Within(MeasureLimit, ct, (deadline, loading) => Count(profile, key, messages, options, server, loading, deadline)).ConfigureAwait(false);
    }
    async Task<ChatTokenBudget?> Count(AiEndpointProfile profile, string key, IReadOnlyList<AiMessage> messages, ChatGenerationOptions options, ChatServerInfo server, Action loading, CancellationToken deadline)
    {
        var body = options.Body(profile, messages, 1, server.Llama, server.RestrictedTextAdapter);
        if (server.ManagedTokenCount)
        {
            // Share the exact count only within this verified server instance. Re-routing or
            // refreshing the server creates a new identity, even at the same endpoint.
            var slot = managedCounts.GetOrCreateValue(server);
            string inputKey = MeasureKey(profile, server, body);
            deadline.ThrowIfCancellationRequested();
            lock (slot)
                if (slot.Key == inputKey && slot.Count != null) return slot.Count;
            using var counted = await ChatJson(profile, key, "v1/chat/token-count", new { model = profile.Model, messages = body["messages"] }, deadline, loading).ConfigureAwait(false);
            if (counted == null) throw new InvalidOperationException("The Transformers token counter is unavailable. Restart this managed model; no approximate count is substituted.");
            var value = counted.RootElement;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("model", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != profile.Model ||
                !value.TryGetProperty("prompt_tokens", out var promptCount) || promptCount.ValueKind != JsonValueKind.Number || !promptCount.TryGetInt32(out int count) || count < 0 ||
                !value.TryGetProperty("context_tokens", out var inputWindow) || inputWindow.ValueKind != JsonValueKind.Number || !inputWindow.TryGetInt32(out int inputContext) || inputContext != server.Context ||
                !value.TryGetProperty("output_context_tokens", out var outputWindow) ||
                (server.DecoderContext.HasValue ? outputWindow.ValueKind != JsonValueKind.Number || !outputWindow.TryGetInt32(out int decoder) || decoder != server.DecoderContext : outputWindow.ValueKind != JsonValueKind.Null))
                throw new InvalidDataException("The token counter no longer matches the selected model or its context windows. Refresh the connection before sending.");
            var result = new ChatTokenBudget(count, inputContext, 1, server.DecoderContext);
            lock (slot) { slot.Key = inputKey; slot.Count = result; }
            return result;
        }
        // The same template input is measured once (live-runs.md): context preparation, the step and its plan reuse it.
        var cacheKey = MeasureKey(profile, server, body);
        lock (Measured) if (Measured.TryGetValue(cacheKey, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(2)) return new(known.Tokens, server.Context ?? throw new InvalidOperationException("The server did not report its loaded context window."), 1);
        using var applied = await ChatJson(profile, key, "apply-template", body, deadline, loading).ConfigureAwait(false);
        if (applied == null) throw new InvalidOperationException("This llama.cpp server cannot apply its chat template for token budgeting. Update the runtime before sending; no approximate token count is substituted.");
        var prompt = applied.RootElement.GetProperty("prompt").GetString()!;
        using var tokens = await ChatJson(profile, key, "tokenize", new { content = prompt, add_special = false, parse_special = true }, deadline, loading).ConfigureAwait(false);
        if (tokens == null) throw new InvalidOperationException("This server cannot tokenize its prompt. Update the llama.cpp runtime.");
        var context = server.Context ?? throw new InvalidOperationException("The server did not report its loaded context window.");
        int tokenCount = tokens.RootElement.GetProperty("tokens").GetArrayLength();
        lock (Measured) { if (Measured.Count >= 32) Measured.Remove(Measured.Keys.First()); Measured[cacheKey] = (tokenCount, DateTime.UtcNow); }
        return new(tokenCount, context, 1);
    }
    /// <summary>Token counts by template input, so one step is measured once. Only what the chat template reads is part of the key.</summary>
    static readonly Dictionary<string, (int Tokens, DateTime At)> Measured = [];
    sealed class ManagedCount
    {
        public string? Key;
        public ChatTokenBudget? Count;
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChatServerInfo, ManagedCount> managedCounts = new();
    static readonly string[] TemplateFields = ["messages", "tools", "tool_choice", "parallel_tool_calls", "chat_template_kwargs", "reasoning_format", "reasoning_effort"];
    string MeasureKey(AiEndpointProfile profile, ChatServerInfo server, Dictionary<string, object> body)
    {
        var input = TemplateFields.Where(body.ContainsKey).ToDictionary(f => f, f => body[f]);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));
        return transport + "|" + profile.Endpoint + "|" + profile.Model + "|" + server.Context + "|" + digest;
    }
    public async Task<ChatBudgetPlan> PlanChat(AiEndpointProfile profile, string key, IReadOnlyList<AiMessage> messages, int? output, ChatGenerationOptions options, ChatServerInfo server, CancellationToken ct)
    {
        ValidateChatMessages(messages); options.Validate();
        if (options.Reasoning != "default" && !server.Reasoning) throw new ArgumentException("This model has not reported reasoning controls. Choose Default or a model with reasoning support.");
        // Thinking budgets are sampling controls, not template inputs. Count with the same template kwargs as generation.
        var counted = await TokenBudget(profile, key, messages, 1, options, server, ct).ConfigureAwait(false);
        var plan = ChatBudgetPlan.Resolve(output, options, server.Llama && server.Reasoning, counted?.Prompt, counted?.Context, counted?.DecoderContext);
        options.EffectiveReasoningBudget = plan.Reasoning;
        _ = options.Body(profile, messages, plan.Output, server.Llama, server.RestrictedTextAdapter);
        return plan;
    }
    public async Task<AiChatResult> StreamChat(AiEndpointProfile profile, string key, IReadOnlyList<AiMessage> messages,
        int? maxTokens, Action<string> onText, CancellationToken cancellation, Action<string>? onReasoning = null, ChatGenerationOptions? options = null, ChatServerInfo? server = null,Action<int>? onToolArguments=null,Action<string>? onToolName=null,Action<string>? onToolArgumentsDelta=null)
    {
        var endpoint = ValidateEndpoint(profile.Endpoint);
        if (string.IsNullOrWhiteSpace(profile.Model)) throw new ArgumentException("Select and save an exact model ID.");
        options ??= new(); options.Validate(); ValidateChatMessages(messages);
        // The limit counts silence: everything the server sends starts it again.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var silence = options.Silence ?? TimeSpan.FromMinutes(options.TimeoutMinutes);
        timeout.CancelAfter(silence);
        var body = JsonSerializer.Serialize(options.Body(profile, messages, maxTokens, server?.Llama == true, server?.RestrictedTextAdapter == true));
        HttpRequestMessage Request()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "v1/chat/completions"));
            var sent = Mason.Code.RemoteModelServers.KeyFor(endpoint, key); // §15: a key goes only to the host it was entered for
            if (sent.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sent);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (options.Purpose is { Length: > 0 } purpose) request.Headers.TryAddWithoutValidation("X-Mason-Purpose", purpose);
            return request;
        }
        var requestClock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var response = await SendWhileLoading(Request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                string said; try { said = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false); } catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { said = ""; }
                // agent-loop.md §4: a server that rejects tools[] says so in its error; the coding agent then uses its JSON format.
                var failure = new Mason.Code.CodeModelHttpException(ServerWords(said) is { Length: > 0 } words ? $"The model server returned HTTP {status}. {words}" : $"Local chat returned HTTP {status}; " + (status is 400 or 422 ? "the server rejected this request. Reduce the output-token limit or shorten the conversation/attachments to fit the model context, and check the server log." : "check the saved model, key and server configuration."),
                    response.StatusCode, response.Headers.RetryAfter is { } after ? after.Delta ?? (after.Date is { } when ? when - DateTimeOffset.UtcNow : null) : null) { Answer = said };
                if (options.ToolDefinitions.HasValue && status is 400 or 422 or 500 or 501 && said.Contains("tool", StringComparison.OrdinalIgnoreCase) && Mason.Code.CodePromptRefusal.Of(failure) == null)
                    throw new Mason.Code.CodeToolsRejectedException($"The server rejected native tools (HTTP {status}).");
                throw failure;
            }
            if (response.Content.Headers.ContentType?.MediaType is var kind && kind != "text/event-stream")
            {
                // Some servers answer with an error object alone, under a status that says all is well.
                var said = kind?.EndsWith("json", StringComparison.Ordinal) == true ? ServerWords(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false)) : "";
                throw new InvalidDataException(said.Length > 0 ? Mason.Code.CodePromptRefusal.Reported + said : "The endpoint did not return an event stream.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            double headersSeconds = requestClock.Elapsed.TotalSeconds;
            var answer = options.ToolDefinitions.HasValue ? new StringBuilder() : null;
            var result = await ReadChatStream(stream, part=>{
                if(answer!=null && answer.Length<200_000)answer.Append(part);
                onText(part);
            }, timeout.Token, onReasoning,options.ToolDefinitions.HasValue,onToolArguments,onToolName,onToolArgumentsDelta,()=>timeout.CancelAfter(silence),options.OnlyWords).ConfigureAwait(false);
            // A model that wrote its call as text (wrong tags, a fenced block) still gets its action executed.
            if(answer!=null && result.ToolCalls.Count==0)
            {
                var (recovered,problem,before)=ToolCallRecovery.RecoverAll(answer.ToString(),ToolCallRecovery.Names(options.ToolDefinitions!.Value),server?.CallMarkers ?? [],result.FinishReason=="length",options.ToolDefinitions.Value);
                if(recovered.Count>0)result=result with{ToolCalls=recovered.Take(options.ParallelToolCalls?Mason.Code.CodeStreamedCalls.Most:1).ToArray(),RecoveredToolCall=true,BeforeToolCall=before};
                else if(problem!=null)result=result with{UnreadableToolCall=problem};
            }
            return result with { TimeToFirstTokenSeconds = result.TimeToFirstTokenSeconds + headersSeconds, RequestSeconds = requestClock.Elapsed.TotalSeconds };
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException($"The model server sent nothing for {options.TimeoutMinutes} {(options.TimeoutMinutes == 1 ? "minute" : "minutes")}, so Mason stopped waiting. Partial output is incomplete."); }
        catch (IOException e) when (e is not ChatNoFinalAnswerException and not ChatEmptyReplyException and not Mason.Code.CodeModelStreamCutException and not Mason.Code.CodeReplyRepeatsException && !cancellation.IsCancellationRequested)
        { throw new Mason.Code.CodeModelStreamCutException("The model server's reply stopped before it ended: " + e.Message, e); }
    }

    /// <summary>What a model server says about its own error, in its words: the message of an error object, or the plain text
    /// it answered with. A web page says nothing.</summary>
    static string ServerWords(string answer)
    {
        var said = answer.Trim();
        try { using var json = JsonDocument.Parse(said); said = ServerWords(json.RootElement); }
        catch (JsonException) { if (said.StartsWith('<')) return ""; }
        return said.Length <= 600 ? said : said[..600] + "…";
    }
    static string ServerWords(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String) return error.GetString()!.Trim();
        if (error.ValueKind == JsonValueKind.Object)
            foreach (var field in new[] { "error", "message", "detail" })
                if (error.TryGetProperty(field, out var inner) && ServerWords(inner) is { Length: > 0 } words) return words;
        return error.ValueKind == JsonValueKind.Array ? error.GetRawText() : "";
    }

    // Incremental UTF-8 and SSE parsing. No ReadLineAsync allocation on an unbounded peer line.
    /// <param name="received">Told about everything the server sends, so the caller can count its silence.</param>
    /// <param name="onlyWords"><see cref="ChatGenerationOptions.OnlyWords"/></param>
    /// <exception cref="Mason.Code.CodeReplyRepeatsException">The reply goes round in circles. Closing the stream ends it.</exception>
    public static async Task<AiChatResult> ReadChatStream(Stream stream, Action<string> onText, CancellationToken cancellation, Action<string>? onReasoning = null,bool allowToolCalls=false,Action<int>? onToolArguments=null,Action<string>? onToolName=null,Action<string>? onToolArgumentsDelta=null,Action? received=null,bool onlyWords=false)
    {
        // docs/design/review-fixes.md §7: what can be read is read. Bytes that are no text arrive as �.
        var decoder = new UTF8Encoding(false).GetDecoder();
        var bytes = new byte[4096]; var chars = new char[8192];
        var pending = new StringBuilder(); var data = new StringBuilder();
        int retained = 0, output = 0, thinking = 0; int? promptTokens = null, completionTokens = null; string? finish = null, observedModel = null;
        bool ended = false;
        // Several calls in one response run in order (harness-speed §2).
        var streamed = new Mason.Code.CodeStreamedCalls(); IReadOnlyList<(string Id, string Name, string Arguments, bool Last)> calls = [];
        // docs/design/repeating-replies.md §1: a reply that repeats itself would go on until the context is full.
        var answerRepeats = new Mason.Code.CodeReplyRepeats(written: !onlyWords); var thoughtRepeats = new Mason.Code.CodeReplyRepeats(written: false);
        void Repeats() => throw new Mason.Code.CodeReplyRepeatsException(answerRepeats.Excess, thoughtRepeats.Excess);
        var streamClock = System.Diagnostics.Stopwatch.StartNew(); double? firstSeconds = null, generationRate = null;
        void Event()
        {
            if (data.Length == 0) return;
            var payload = data.ToString(); data.Clear();
            if (payload == "[DONE]") { End(); return; }
            // A sign of life, not a part of the reply.
            if (!payload.StartsWith('{')) return;
            using var json = Read(payload);
            var root = json.RootElement; Problem(root);
            if (root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object &&
                timings.TryGetProperty("predicted_per_second", out var rate) && rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out double perSecond) && double.IsFinite(perSecond) && perSecond > 0)
                generationRate = perSecond;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pn) && pn >= 0) promptTokens = pn;
                if (usage.TryGetProperty("completion_tokens", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var cn) && cn >= 0) completionTokens = cn;
            }
            if (observedModel == null && root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String) observedModel = model.GetString();
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array) return;
            if (choices.GetArrayLength() == 0 || choices[0] is not { ValueKind: JsonValueKind.Object } choice) return; // Optional usage-only event.
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                if (delta.TryGetProperty("reasoning_content", out var reasoning) || delta.TryGetProperty("reasoning", out reasoning))
                {
                    if (reasoning.ValueKind == JsonValueKind.String) { var text = reasoning.GetString() ?? ""; if (text.Length > 0) firstSeconds ??= streamClock.Elapsed.TotalSeconds; thinking += text.Length; retained += text.Length; if (retained > ChatTextLimit) throw new InvalidDataException("Reasoning and answer exceeded the 4 Mi-character resource bound."); onReasoning?.Invoke(text); if (thoughtRepeats.Add(text)) Repeats(); }
                }
                if (delta.TryGetProperty("tool_calls", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0)
                {
                    if(!allowToolCalls)throw new InvalidDataException("This chat does not execute model tool calls.");
                    firstSeconds??=streamClock.Elapsed.TotalSeconds;
                    foreach(var tool in tools.EnumerateArray())
                    {
                        var (name,part)=streamed.Add(tool);retained+=part.Length;
                        if(name!=null)onToolName?.Invoke(name);
                        if(part.Length>0)onToolArgumentsDelta?.Invoke(part);
                    }
                    if(retained>ChatTextLimit)throw new InvalidDataException("Native tool arguments exceeded the resource bound.");
                    onToolArguments?.Invoke(streamed.Arguments);
                    if(streamed.Repeats)Repeats();
                }
                if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString() ?? "";
                    output += text.Length;
                    retained += text.Length;
                    if (retained > ChatTextLimit) throw new InvalidDataException("Reasoning and answer exceeded the 4 Mi-character resource bound.");
                    if (text.Length > 0) { firstSeconds ??= streamClock.Elapsed.TotalSeconds; onText(text); if (answerRepeats.Add(text)) Repeats(); }
                }
            }
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() is { Length: > 0 } why) finish = why;
        }
        // What the server says about an error of its own: some send an object with an error, some only a message.
        static void Problem(JsonElement root)
        {
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) throw new InvalidDataException(Mason.Code.CodePromptRefusal.Reported + (ServerWords(error) is { Length: > 0 } said ? said : "an error"));
            if ((!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array) && ServerWords(root) is { Length: > 0 } words) throw new InvalidDataException(Mason.Code.CodePromptRefusal.Reported + words);
        }
        void Line()
        {
            var line = pending.ToString().TrimEnd('\r'); pending.Clear();
            if (line.Length == 0) Event();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                var value = line[5..]; if (value.StartsWith(' ')) value = value[1..];
                data.Append(value);
            }
            // Older llama.cpp servers send an error as a field of its own, and some servers answer with an error object alone.
            else if (line.StartsWith("error:", StringComparison.Ordinal)) throw new InvalidDataException(Mason.Code.CodePromptRefusal.Reported + ServerWords(line[6..]));
            else if (line.StartsWith('{'))
                try { using var json = JsonDocument.Parse(line); Problem(json.RootElement); }
                catch (JsonException) { /* Neither an error nor a part of the reply. */ }
        }
        // Half a call must not pass for a whole one, so a part that can't be read counts as a reply that was cut off.
        static JsonDocument Read(string part)
        {
            try { return JsonDocument.Parse(Mason.Code.CodeWrittenJson.Mended(part)); }
            catch (JsonException e) { throw new Mason.Code.CodeModelStreamCutException("A part of the model server's reply could not be read.", e); }
        }
        void End()
        {
            streamed.Finished(); if (streamed.Repeats) Repeats();
            calls = streamed.Read(); ended = true;
            // Some servers end a reply without saying why, or in words of their own: the reply is complete. Only the length limit cuts it.
            if (finish != "length") finish = calls.Count > 0 ? "tool_calls" : "stop";
            if (finish == "stop" && output == 0 && thinking == 0) throw new ChatEmptyReplyException();
            // Other consumers also require an actual answer before accepting a natural stop as success.
            if (finish == "stop" && output == 0) throw new ChatNoFinalAnswerException();
        }
        while (!ended)
        {
            int read; IOException? broken = null;
            try { read = await stream.ReadAsync(bytes, cancellation).ConfigureAwait(false); }
            // What arrived before the connection broke counts as it does at the end of the stream.
            catch (IOException e) when (!cancellation.IsCancellationRequested) { read = 0; broken = e; }
            if (read == 0)
            {
                // The last line may come without its line break. When the reply was cut off in the middle of it, it says nothing.
                try { if (pending.Length > 0) Line(); Event(); }
                catch (Mason.Code.CodeModelStreamCutException) { }
                if (ended) break;
                // The reason it finished is as good as the closing marker.
                if (finish != null) { End(); break; }
                throw broken ?? new Mason.Code.CodeModelStreamCutException("The chat stream disconnected before its completion marker. Partial output is incomplete.");
            }
            received?.Invoke();
            var decoded = decoder.GetChars(bytes.AsSpan(0, read), chars.AsSpan(), false);
            for (int i = 0; i < decoded; i++)
            {
                if (chars[i] != '\n') { if (pending.Length + data.Length >= EventLimit) throw new InvalidDataException("A single event of the reply is larger than Mason can read."); pending.Append(chars[i]); continue; }
                Line();
                if (ended) break;
            }
        }
        return new(finish!, output, observedModel, thinking, promptTokens, completionTokens, generationRate, firstSeconds, streamClock.Elapsed.TotalSeconds)
        { ToolCalls=calls.Select(c=>Call(c.Id,c.Name,c.Arguments,c.Last)).ToArray() };
        // docs/design/review-fixes.md §6: a call the reply stopped inside of is marked, and holds only what was complete.
        // Arguments that are not JSON stay as they came; the caller sends them back to the model.
        AiToolCall Call(string id,string name,string written,bool last)=>string.IsNullOrWhiteSpace(written)?new(id,name,"{}"){Cut=last&&finish=="length"}:
            Mason.Code.CodeWrittenJson.Arguments(written,finish=="length") is {} read?new(id,name,read.Json){Cut=read.Cut}:new(id,name,written);
    }
}
