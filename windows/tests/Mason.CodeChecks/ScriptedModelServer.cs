using System.Net;
using System.Text;
using System.Text.Json;
using Mason;

/// <summary>A llama.cpp-like model server in memory. Chat replies come from a script that sees each request; what Mason sent
/// is kept, so a check can read what reached the model. Four characters count as one token.</summary>
sealed class ScriptedModelServer(Func<JsonElement, int, HttpResponseMessage> reply) : HttpMessageHandler
{
    public const string Model = "scripted";
    public static readonly AiEndpointProfile Profile = new() { Model = Model, Endpoint = "http://127.0.0.1:18199" };
    public int Context { get; set; } = 32768;
    /// <summary>Tokens every prompt of a run holds beside its messages and tools, as with long rules.</summary>
    public int Others { get; init; }
    public bool NativeTools { get; init; } = true;
    /// <summary>The template writes earlier thinking into the prompt (chat_template_caps.supports_preserve_reasoning).</summary>
    public bool KeepsThinking { get; init; }
    public string Template { get; init; } = "plain";
    /// <summary>False: a server that is not llama.cpp, so it says nothing about its context and counts nothing.</summary>
    public bool Props { get; init; } = true;
    /// <summary>The context such a server names in its list of models, when it does.</summary>
    public int? Named { get; init; }
    /// <summary>The chat requests, in order, and what each said it was for (X-Mason-Purpose).</summary>
    public readonly List<JsonElement> Chats = [];
    public readonly List<string> Purposes = [];
    public ScriptedModelServer(params HttpResponseMessage[] replies) : this((_, turn) => replies[Math.Min(turn, replies.Length - 1)]) { }
    public CodeLocalModel Coder() => new(Profile, "", "default", _ => { }, () => new LocalAiClient(this));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // A server works on its own, never on the thread that asked it.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var sent = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(sent.Length == 0 ? "{}" : sent); var body = parsed.RootElement.Clone();
        object answer;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/v1/chat/completions":
                Chats.Add(body); Purposes.Add(request.Headers.TryGetValues("X-Mason-Purpose", out var purpose) ? purpose.First() : "");
                return reply(body, Chats.Count - 1);
            case "/v1/models": answer = new { data = new[] { new { id = Model, meta = new { n_ctx = Named } } } }; break;
            case "/props" when Props: answer = new { build_info = "scripted", chat_template = Template, chat_template_caps = new { supports_tool_calls = NativeTools, supports_preserve_reasoning = KeepsThinking }, default_generation_settings = new { n_ctx = Context } }; break;
            case "/apply-template": answer = new { prompt = Rendered(body) + (Others > 0 && body.TryGetProperty("tools", out _) ? new string(' ', Others * 4) : "") }; break;
            case "/tokenize": answer = new { tokens = new int[body.GetProperty("content").GetString()!.Length / 4] }; break;
            default: return new(HttpStatusCode.NotFound);
        }
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
    }

    static string Rendered(JsonElement chat) => string.Join("\n", chat.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText())) + (chat.TryGetProperty("tools", out var tools) ? tools.GetRawText() : "");
    /// <summary>The tokens this server counts for a request.</summary>
    public static int Prompt(JsonElement chat) => Rendered(chat).Length / 4;
    public static string Event(object delta, string? finish = null) => "data: " + JsonSerializer.Serialize(new { model = Model, choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";
    public static HttpResponseMessage Stream(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
    static HttpResponseMessage Ended(string body, string? finish) => Stream(body + (finish == null ? "" : Event(new { }, finish)) + "data: [DONE]\n\n");
    /// <summary>A reply in words. No finish reason: the stream only says that it is done, as some servers do.</summary>
    public static HttpResponseMessage Words(string text, string? finish = "stop") => Ended(Event(new { content = text }), finish);
    /// <summary>A reply that only thought.</summary>
    public static HttpResponseMessage Thinking(string text, string? finish = "stop") => Ended(Event(new { reasoning_content = text }), finish);
    public static HttpResponseMessage Nothing(string? finish = "stop") => Ended("", finish);
    /// <summary>A reply of tool calls, each with its arguments as the server sent them.</summary>
    public static HttpResponseMessage Calls(string? finish, params (string Name, string Arguments)[] calls) =>
        Ended(string.Concat(calls.Select((c, i) => Event(new { tool_calls = new[] { new { index = i, id = "call_" + i, type = "function", function = new { name = c.Name, arguments = c.Arguments } } } }))), finish);
    public static (string, string) Call(string name, object arguments) => (name, JsonSerializer.Serialize(arguments));

    /// <summary>The words of a request's messages with this role, joined.</summary>
    public static string Said(JsonElement chat, string role) => string.Join("\n", chat.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == role).Select(m => m.GetProperty("content").GetString()));
}
