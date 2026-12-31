using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Mason;

/// <summary>What a server was checked for. Embeddings and Reranking are kept so connections saved by older versions still open;
/// Mason uses only chat models.</summary>
public enum AiCapability { Models, Chat, Embeddings, Reranking }
/// <summary>Stages of a model start. Loading covers "listed" and "/health is 200"; Checking is the warm-up reply.</summary>
public enum ModelStartupPhase { Inspecting, Loading, Checking, Ready }

/// <summary>A model start that failed, with the reason in plain words. The log and, for llama.cpp's "unknown model
/// architecture", the architecture travel with it so the UI can offer the right next step.</summary>
public sealed class ModelLoadException(string reason, string? log = null, string? architecture = null) : InvalidOperationException(reason)
{
    public string? Log => log;
    public string? Architecture => architecture;
}

/// <summary>A start failed with guessing ahead on, and nothing says that this wasn't the reason: it is tried again with less of it
/// (docs/design/faster-replies.md §4).</summary>
/// <param name="layers">The model's own prediction layers were in use.</param>
public sealed class ModelGuessException(bool layers, string reason) : InvalidOperationException(reason)
{
    public bool Layers => layers;
}

/// <summary>The picture reader beside a model didn't load; the model itself may. <see cref="TooNew"/> when this llama.cpp doesn't
/// know the reader, so a newer one may.</summary>
public sealed class ModelReaderException(bool tooNew, string reason) : InvalidOperationException(reason)
{
    public bool TooNew => tooNew;
}

/// <summary>Reads a loading server's log: its load percent when it prints one, and the plain reason when it stops.</summary>
public static partial class ModelLoadLog
{
    /// <summary>The newest "NN%" on a loading line, else null (most llama.cpp builds print no percent).</summary>
    public static int? Percent(string tail)
    {
        int? found = null;
        foreach (System.Text.RegularExpressions.Match m in PercentPattern().Matches(tail))
            if (int.TryParse(m.Groups[1].Value, out var n) && n is >= 0 and <= 100) found = n;
        return found;
    }
    [System.Text.RegularExpressions.GeneratedRegex(@"(?im)^[^\n]*(?:load|progress|tensor)[^\n%]*?\b(\d{1,3})(?:\.\d+)?\s?%")] private static partial System.Text.RegularExpressions.Regex PercentPattern();

    /// <summary>
    /// The reason a load stopped, in plain words: an architecture this build can't run, not enough GPU memory (with the
    /// sizes when the log names them), or the last line llama.cpp wrote.
    /// </summary>
    public static string Plain(string tail, double? freeGiB = null)
    {
        if (ModelCompatibility.UnknownArchitecture(tail) is { } architecture) return ModelCompatibility.CantRun(architecture);
        var lines = tail.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (lines.Any(l => OutOfMemory().IsMatch(l)))
        {
            double? need = null;
            foreach (var l in lines) if (Allocation().Match(l) is { Success: true } a && double.TryParse(a.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mib)) need = Math.Max(need ?? 0, mib / 1024);
            return need is { } n && freeGiB is { } f ? $"Not enough GPU memory: needs {Math.Ceiling(n):0} GB, {Math.Floor(f):0} GB free"
                : need is { } only ? $"Not enough GPU memory: needs {Math.Ceiling(only):0} GB" : "Not enough GPU memory to load this model";
        }
        var last = lines.LastOrDefault(l => Problem().IsMatch(l)) ?? lines.LastOrDefault();
        if (last == null) return "llama.cpp stopped while loading before it wrote anything";
        if (last.Length > 240) last = last[..240] + "…";
        return "llama.cpp stopped while loading: " + last;
    }
    /// <summary>llama.cpp doesn't know the kind of reader (mmproj) beside the model. It says so at once, then reads all the weights before it stops.</summary>
    public static bool UnknownReader(string tail) => tail.Contains("unknown projector type", StringComparison.OrdinalIgnoreCase);
    /// <summary>The model stopped over its reader and nothing else: memory has its own answer, a smaller size.</summary>
    public static bool ReaderFailed(string tail) => UnknownReader(tail) || tail.Contains("failed to load multimodal model", StringComparison.OrdinalIgnoreCase) && !OutOfMemory().IsMatch(tail);
    /// <summary>What a model that started without its reader says. <paramref name="sees"/> is false for a reader of sound only.</summary>
    public static string ReaderOff(bool tooNew, bool sees) => (sees ? "Images are off: " : "Sound is off: ")
        + (tooNew ? $"this llama.cpp can’t read {(sees ? "them" : "it")} for this model yet." : $"the {(sees ? "image" : "sound")} reader beside this model didn’t load.");
    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)out of memory|failed to allocate .*buffer|cudaMalloc failed|ErrorOutOfDeviceMemory")] private static partial System.Text.RegularExpressions.Regex OutOfMemory();
    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)allocat\w*\s+([0-9]+(?:\.[0-9]+)?)\s*MiB")] private static partial System.Text.RegularExpressions.Regex Allocation();
    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)error|failed|invalid|fatal|exception|unable|cannot|can't")] private static partial System.Text.RegularExpressions.Regex Problem();
}
public sealed record AiCheck(AiCapability Capability, string State, string Detail, DateTimeOffset At, string[]? Models = null)
{
    /// <summary>The words for a check's state. A passed check only proves one tiny request worked, so it reads "Server answered".</summary>
    public static string Label(string state) => state == "Passed" ? "Server answered" : state;
    public string StateLabel => Label(State);
}
/// <summary>Generation settings a connection applies to the coding agent's actions. Null values keep the model's defaults.
/// Helper calls that need deterministic output (reviews, validators) keep their own settings.</summary>
public sealed record CodeSampling(double? Temperature = null, double? TopP = null, int? TopK = null, double? MinP = null, double? RepeatPenalty = null, int? Seed = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Empty => Temperature == null && TopP == null && TopK == null && MinP == null && RepeatPenalty == null && Seed == null;
    public void Apply(ChatGenerationOptions options)
    {
        if (Temperature is { } t) options.Temperature = t; if (TopP is { } p) options.TopP = p; if (TopK is { } k) options.TopK = k;
        if (MinP is { } m) options.MinP = m; if (RepeatPenalty is { } r) options.RepeatPenalty = r; if (Seed is { } s) options.Seed = s;
    }

    /// <summary>What an empty setting means (docs/design/model-fit.md, section 8): the value the model's author recommends,
    /// the one the running engine uses, or null when neither is known. The engine applies both by itself.</summary>
    /// <param name="server">What the running engine says it uses (/props).</param>
    /// <param name="author">What the model's file recommends.</param>
    public static string? InForce(string key, CodeSampling? server, CodeSampling? author)
    {
        double? used = key == "seed" ? null : server?.Get(key), said = key == "seed" ? null : author?.Get(key);
        return said is { } wanted && (used is not { } now || Math.Abs(now - wanted) < 1e-4) ? Shown(wanted) + " · set by the model"
            : used is { } value ? Shown(value) + " · server default" : null;
    }
    /// <summary>A value worth showing. Zero is one: it turns a setting off.</summary>
    internal static bool Plausible(double value) => value is >= 0 and <= int.MaxValue;
    /// <summary>The sampling llama.cpp's /props says a request starts from; null when it doesn't say.</summary>
    public static CodeSampling? FromProps(System.Text.Json.JsonElement props)
    {
        if (props.ValueKind != System.Text.Json.JsonValueKind.Object || !props.TryGetProperty("default_generation_settings", out var settings) || settings.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        if (settings.TryGetProperty("params", out var inner) && inner.ValueKind == System.Text.Json.JsonValueKind.Object) settings = inner;
        double? N(string name) => settings.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetDouble(out var d) && Plausible(d) ? d : null;
        var read = new CodeSampling(N("temperature"), N("top_p"), N("top_k") is { } k ? (int)k : null, N("min_p"), N("repeat_penalty"));
        return read.Empty ? null : read;
    }

    public const string Help =
        "/generation                  The generation settings kept for the model in use\n" +
        "/generation NAME VALUE       Set one: temperature (0–2), top_p (0–1), top_k (0–1000), min_p (0–1), repeat_penalty (0–2), seed\n" +
        "/generation NAME off         Leave one to the server's default\n" +
        "/generation clear            Leave them all to the server's defaults\n" +
        "They apply to this connection whenever it works as the coding agent. Chats have their own options.";

    static readonly (string Key, string Label, double Low, double High, bool Whole)[] Fields =
        [("temperature", "Temperature", 0, 2, false), ("top_p", "Top P", 0, 1, false), ("top_k", "Top K", 0, 1000, true),
         ("min_p", "Min P", 0, 1, false), ("repeat_penalty", "Repeat penalty", 0, 2, false), ("seed", "Seed", 0, int.MaxValue, true)];

    double? Get(string key) => key switch { "temperature" => Temperature, "top_p" => TopP, "top_k" => TopK, "min_p" => MinP, "repeat_penalty" => RepeatPenalty, _ => Seed };
    CodeSampling With(string key, double? v) => key switch
    {
        "temperature" => this with { Temperature = v }, "top_p" => this with { TopP = v }, "top_k" => this with { TopK = v is { } k ? (int)k : null },
        "min_p" => this with { MinP = v }, "repeat_penalty" => this with { RepeatPenalty = v }, _ => this with { Seed = v is { } s ? (int)s : null }
    };
    static string Shown(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The CLI's /generation for one connection: show, set or clear the sampling the app's
    /// "Coding generation" fields keep. <paramref name="save"/> receives the new settings (null for the defaults).</summary>
    public static string Command(string rest, AiEndpointProfile profile, Action<CodeSampling?> save, CodeSampling? server = null, CodeSampling? author = null)
    {
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0 && words[0].Equals("help", StringComparison.OrdinalIgnoreCase)) return Help;
        var kept = profile.Sampling ?? new CodeSampling();
        if (words.Length == 0)
            return string.Join("\n", new[] { "Generation settings for " + profile.Model + " at " + profile.Endpoint + ":" }
                .Concat(Fields.Select(f => f.Key + "  ·  " + (kept.Get(f.Key) is { } v ? Shown(v) : InForce(f.Key, server, author) ?? "Model default"))));
        if (words.Length == 1 && words[0].Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            save(null);
            return "Generation settings for " + profile.Model + " are left to the server's defaults.";
        }
        var key = words.Length == 2 ? words[0].ToLowerInvariant().Replace('-', '_') : "";
        if (Array.FindIndex(Fields, f => f.Key == key) is var index && index < 0)
            throw new ArgumentException("Use /generation NAME VALUE, with one of: " + string.Join(", ", Fields.Select(f => f.Key)) + ".");
        var field = Fields[index];
        if (words[1].ToLowerInvariant() is "off" or "default" or "none")
        {
            var cleared = kept.With(key, null);
            save(cleared.Empty ? null : cleared);
            return field.Label + " is left to the server's default for " + profile.Model + ".";
        }
        if (!double.TryParse(words[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) ||
            value < field.Low || value > field.High || field.Whole && value != Math.Round(value))
            throw new ArgumentException(field.Label + " is a " + (field.Whole ? "whole number" : "number") + " from " + Shown(field.Low) + " to " + Shown(field.High) + ", or off.");
        save(kept.With(key, value));
        return field.Label + " is " + Shown(value) + " for " + profile.Model + ".";
    }
}
public sealed record AiEndpointProfile
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CodeSampling? Sampling { get; init; }
    public Guid Id { get; init; } = Guid.NewGuid();
    // A saved one may hold null where a text belongs.
    public string Name { get; init => field = value ?? "Local AI connection"; } = "Local AI connection";
    public string Endpoint { get; init => field = value ?? ""; } = "";
    public string Model { get; init => field = value ?? ""; } = "";
    public AiCapability? ManagedCapability { get; init; }
    public string Secret { get; init => field = value ?? ""; } = "";
    public List<AiCheck> Checks { get; init => field = value ?? []; } = [];
    /// <summary>Chat-capable for agent roles: not a managed or verified embeddings/reranking-only server.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool ForChat => ManagedCapability is null or AiCapability.Chat &&
        !(ManagedCapability == null && Checks.Any(c => c.State == "Passed" && c.Capability is AiCapability.Embeddings or AiCapability.Reranking) && !Checks.Any(c => c.State == "Passed" && c.Capability == AiCapability.Chat));
    /// <summary>Latest non-listing check, phrased for the connection list.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Health
    {
        get
        {
            var last = Checks.Where(c => c.Capability != AiCapability.Models).OrderByDescending(c => c.At).FirstOrDefault();
            if (last == null) return "○ Not checked yet";
            var age = DateTimeOffset.UtcNow - last.At;
            var when = age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{age.TotalMinutes:0} min ago" : age.TotalDays < 1 ? $"{age.TotalHours:0} h ago" : last.At.LocalDateTime.ToString("d");
            return (last.State == "Passed" ? "● " : "○ ") + last.Capability + " · " + (last.State == "Passed" ? "server answered" : last.State.ToLowerInvariant()) + " · " + when;
        }
    }
    [System.Text.Json.Serialization.JsonIgnore] public string DisplayName => Name.Replace(" · managed chat", "", StringComparison.Ordinal);
    /// <summary>docs/design/harness-parity.md §15: a server on another computer is marked as remote wherever it is listed.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Remote => Mason.Code.RemoteModelServers.IsRemote(Endpoint);
    [System.Text.Json.Serialization.JsonIgnore] public string EndpointLabel => Endpoint + (Remote ? "  · remote" : "");
    public override string ToString() => DisplayName;
}

/// <summary>Explicit, synthetic capability probes. Never sends user content.</summary>
public sealed partial class LocalAiClient : IDisposable
{
    const int MaxBytes = 1_048_576;
    readonly HttpClient http;

    /// <summary>One connection pool for every client: a new handler per call paid a fresh TCP connect each time.</summary>
    static readonly SocketsHttpHandler Shared = new() { AllowAutoRedirect = false, UseProxy = false, PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30) };
    /// <summary>For a question to a model server beside the chat. These connections use no proxy and follow no redirect, so
    /// neither the question nor the server's key reaches another one (docs/design/review-fixes.md §21).</summary>
    internal static HttpClient ToServer() => new(Shared, disposeHandler: false);
    public LocalAiClient() { http = new(Shared, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }; transport = "network"; }
    public LocalAiClient(HttpMessageHandler handler) { http = new(handler) { Timeout = Timeout.InfiniteTimeSpan }; transport = "handler:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(handler); }
    /// <summary>Whether anything listens on the endpoint's loopback port. Windows takes about 2 s to refuse a connect to a
    /// closed loopback port, so probes read the listener table first (well under a millisecond). True when it can't be read,
    /// and for a server on another computer: this PC's table says nothing about that one.</summary>
    public static bool Listening(Uri endpoint)
    {
        if (!endpoint.IsLoopback) return true;
        try
        {
            int port = endpoint.Port;
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(e => e.Port == port && (IPAddress.IsLoopback(e.Address) || e.Address.Equals(IPAddress.Any) || e.Address.Equals(IPAddress.IPv6Any)));
        }
        catch (Exception e) when (e is System.Net.NetworkInformation.NetworkInformationException or PlatformNotSupportedException) { return true; }
    }
    /// <summary>Which transport answers: measurements are only reused for the same one.</summary>
    readonly string transport;

    public static Uri ValidateEndpoint(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Use an HTTP loopback URL without credentials, query or fragment.");
        // Literal addresses avoid DNS rebinding; localhost is pinned to 127.0.0.1.
        var host = uri.Host.Trim('[', ']');
        // docs/design/harness-parity.md §15: a server on another computer of the local network only once the user added it.
        if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !(IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)) &&
            !Mason.Code.RemoteModelServers.Added(uri.GetLeftPart(UriPartial.Authority) + "/"))
            throw new ArgumentException("Local AI connections require localhost or a loopback address. A server on another computer of your network can be used once you add it: /remote add " + uri.GetLeftPart(UriPartial.Authority) + "/");
        if (uri.AbsolutePath is not ("/" or "/v1" or "/v1/"))
            throw new ArgumentException("Use the server root URL or its /v1 base URL.");
        return new UriBuilder(uri) { Host = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : host, Path = "/" }.Uri;
    }

    public async Task<AiCheck> Check(AiEndpointProfile profile, AiCapability capability, string key, CancellationToken cancellation)
    {

        var endpoint = ValidateEndpoint(profile.Endpoint);
        if (capability != AiCapability.Models && string.IsNullOrWhiteSpace(profile.Model))
            throw new ArgumentException("Choose or enter the exact model ID before testing inference.");
        // Nothing listening: answer at once instead of waiting out a refused connect.
        if (transport == "network" && !Listening(endpoint)) return Unreachable(capability);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var path=capability switch{AiCapability.Models=>"v1/models",_=>"v1/chat/completions"};
            object body=new { model=profile.Model,messages=new[]{new{role="user",content="Reply with OK."}},max_tokens=32,stream=false,temperature=0,chat_template_kwargs=new{enable_thinking=false},reasoning_effort="none" };
            using var request = new HttpRequestMessage(capability == AiCapability.Models ? HttpMethod.Get : HttpMethod.Post, new Uri(endpoint, path));
            key = Mason.Code.RemoteModelServers.KeyFor(endpoint, key); // §15: a key goes only to the host it was entered for
            if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (capability != AiCapability.Models) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var state = (int)response.StatusCode is 404 or 405 or 501 ? "Unavailable" : "Failed";
                var failureDetail = state == "Unavailable"
                    ? $"HTTP {(int)response.StatusCode}: this endpoint does not expose this capability in its current configuration. Check the server route and configuration."
                    : (int)response.StatusCode is 401 or 403 ? $"HTTP {(int)response.StatusCode}: check this connection's API key and server access settings."
                    : $"HTTP {(int)response.StatusCode}: the server could not complete this check. Retry or inspect its local logs.";
                return new(capability, state, failureDetail, DateTimeOffset.UtcNow);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + count > MaxBytes) throw new InvalidDataException("Capability response exceeded 1 MiB.");
                buffer.Write(chunk, 0, count);
            }
            using var json = JsonDocument.Parse(buffer.ToArray());
            var detail = ValidateResponse(capability, json.RootElement);
            var models = capability == AiCapability.Models ? json.RootElement.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("id").GetString()!).Distinct(StringComparer.Ordinal).ToArray() : null;
            return new(capability, "Passed", detail, DateTimeOffset.UtcNow, models);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { return new(capability, "Timed out", "No completed response within 60 seconds; model load time may contribute.", DateTimeOffset.UtcNow); }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return Unreachable(capability); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException or FormatException or OverflowException or IndexOutOfRangeException)
        { return new(capability, "Invalid response", "The response did not match the expected capability format, or exceeded the response limit.", DateTimeOffset.UtcNow); }
    }

    static AiCheck Unreachable(AiCapability capability) => new(capability, "Unreachable", "Could not complete a connection to the local endpoint. Check its address, TLS and server state.", DateTimeOffset.UtcNow);

    /// <summary>
    /// "Loaded means ready": waits until the server lists <c>profile.Model</c>, then until GET /health answers 200 (503 is
    /// still loading; 404, 405 or 501 is an older server without it), then sends one warm-up request ("Reply with OK.",
    /// 8 tokens) and retries it on 503, timeouts and dropped connections until <paramref name="ct"/> ends. Only a real
    /// answer returns. <paramref name="stopped"/> is asked between tries and gives the reason when the server has died.
    /// </summary>
    public async Task<(AiCheck Listing, AiCheck Reply)> WaitUntilReady(AiEndpointProfile profile, AiCapability capability, Func<string?> stopped, Action<ModelStartupPhase>? phase, CancellationToken ct, TimeSpan? poll = null)
    {
        // Short polls: each phase ends within 100 ms of the server being ready, and a closed port is not dialled (Check).
        var wait = poll ?? TimeSpan.FromMilliseconds(100);
        var endpoint = ValidateEndpoint(profile.Endpoint);
        void Alive() { ct.ThrowIfCancellationRequested(); if (stopped() is { } reason) throw new ModelLoadException(reason); }
        AiCheck listing;
        while (true)
        {
            Alive();
            listing = await Check(profile, AiCapability.Models, "", ct);
            if (listing.State == "Passed" && listing.Models?.Contains(profile.Model, StringComparer.Ordinal) == true) break;
            await Task.Delay(wait, ct);
        }
        while (true)
        {
            Alive();
            var health = await Health(endpoint, ct);
            if (health is 200 or 404 or 405 or 501) break;
            await Task.Delay(wait, ct);
        }
        phase?.Invoke(ModelStartupPhase.Checking);
        while (true)
        {
            Alive();
            var (passed, detail, retry) = await WarmUp(profile, capability, endpoint, ct);
            if (passed) return (listing, new AiCheck(capability, "Passed", detail, DateTimeOffset.UtcNow));
            if (!retry) throw new ModelLoadException(detail);
            await Task.Delay(wait, ct);
        }
    }

    /// <summary>GET /health: the status code, or null when the server can't be reached yet.</summary>
    async Task<int?> Health(Uri endpoint, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await http.GetAsync(new Uri(endpoint, "health"), HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return (int)response.StatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
    }

    /// <summary>One warm-up request. A 503, a timeout or a dropped connection may be retried; any other failure may not.</summary>
    async Task<(bool Passed, string Detail, bool Retry)> WarmUp(AiEndpointProfile profile, AiCapability capability, Uri endpoint, CancellationToken ct)
    {
        var body = new { model = profile.Model, messages = new[] { new { role = "user", content = "Reply with OK." } }, max_tokens = 8, stream = false, temperature = 0, chat_template_kwargs = new { enable_thinking = false }, reasoning_effort = "none" };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "v1/chat/completions")) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if ((int)response.StatusCode == 503) return (false, "The server is still loading the model.", true);
            if (!response.IsSuccessStatusCode) return (false, $"The server answered HTTP {(int)response.StatusCode} to its first test reply.", false);
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (bytes.Length > MaxBytes) return (false, "The server's first reply was larger than a test reply can be.", false);
            using var json = JsonDocument.Parse(bytes);
            // A chat reply counts once it has a choice; a thinking model may spend all 8 tokens before any text.
            return json.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                ? (true, "Answered a short test reply. No user content was included.", false)
                : (false, "The server's first reply had no answer in it.", false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (false, "The first test reply took longer than a minute.", true); }
        catch (HttpRequestException) { return (false, "The server dropped the connection during its first test reply.", true); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException or FormatException or IndexOutOfRangeException)
        { return (false, "The server's first reply wasn't in the expected format.", false); }
    }

    static string ValidateResponse(AiCapability capability, JsonElement root)
    {
        if (capability == AiCapability.Models)
        {
            var models = root.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
            if (models.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException();
            return models.Length == 0 ? "Server returned no model IDs; inference remains untested." : "Model IDs: " + string.Join(", ", models).Substring(0, Math.Min(2000, string.Join(", ", models).Length));
        }
        if (capability == AiCapability.Chat)
        {
            var text = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException();
            return "Server answered one small test request. No user content was included.";
        }
        throw new ArgumentException("Unsupported capability.");
    }
    /// <summary>Well-known local inference servers. Mason's own managed ports (18310–18329) are excluded.</summary>
    public static readonly (int Port, string Name)[] KnownServers = [(11434, "Ollama"), (1234, "LM Studio"), (8080, "llama.cpp server"), (8081, "llama.cpp server"), (8000, "vLLM"), (1337, "Jan"), (5001, "KoboldCpp"), (5000, "text-generation-webui"), (4891, "GPT4All"), (39281, "Cortex")];
    public sealed record FoundServer(string Name, string Endpoint, string[] Models);
    /// <summary>Probes loopback ports for OpenAI-compatible servers. Reads only the model list.</summary>
    public async Task<FoundServer[]> Detect(CancellationToken ct)
    {
        async Task<FoundServer?> Probe(int port, string name)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using var response = await http.GetAsync($"http://127.0.0.1:{port}/v1/models", timeout.Token);
                if (!response.IsSuccessStatusCode) return null;
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (bytes.Length > MaxBytes) return null;
                using var doc = JsonDocument.Parse(bytes);
                var models = doc.RootElement.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("id").GetString() ?? "").Where(x => x.Length > 0).Distinct().Take(200).ToArray();
                return new(name, $"http://127.0.0.1:{port}/", models);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { if (ct.IsCancellationRequested) throw; return null; }
        }
        var found = await Task.WhenAll(KnownServers.Select(s => Probe(s.Port, s.Name)));
        return found.OfType<FoundServer>().ToArray();
    }
    public void Dispose() => http.Dispose();
}
