using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>What a model or its server says it accepts: image, audio and video input, tool calls, reasoning levels,
/// trained context and parameter count. A declaration says what a model takes, never how well it does it; that comes
/// only from <see cref="ModelRecords"/>. Null means "not declared", never "no".</summary>
public sealed record ModelDeclaration
{
    /// <summary>server (llama.cpp /props and /v1/models), ollama, lmstudio, file (GGUF header and folder), card (Hugging Face card saved at download) or name.</summary>
    public string Source { get; init; } = "";
    public bool? Vision { get; init; }
    public bool? Audio { get; init; }
    public bool? Video { get; init; }
    public bool? ToolCalls { get; init; }
    public string[] Reasoning { get; init; } = [];
    /// <summary>Reasoning (thinking) is declared, from the chat template or the server; levels are listed only when llama.cpp reports them.</summary>
    public bool? Thinks { get; init; }
    public long? TrainContext { get; init; }
    public long? Parameters { get; init; }
    /// <summary>A vision companion file (mmproj) sits beside the weights.</summary>
    public bool CompanionVision { get; init; }
    public string Architecture { get; init; } = "";
    public string PipelineTag { get; init; } = "";
    public string[] CardTags { get; init; } = [];
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>The file is there but its header can't be read, so silence about an ability means nothing.</summary>
    public bool Unreadable { get; init; }
    /// <summary>Which version of the file reader made this; answers of an older one are read again (<see cref="ModelFileDeclarations"/>).</summary>
    public int Reader { get; init; }
    /// <summary>Raised when the reader finds more than it did: 2 reads headers over 16 MiB and every chat template.</summary>
    public const int FileReader = 3;

    [JsonIgnore] public bool ReadsImages => Vision ?? (CompanionVision || PipelineTag is "image-text-to-text" or "video-text-to-text" or "any-to-any");
    /// <summary>Whether image input is declared at all (true or false), so "not declared" can be told apart from "text only".</summary>
    [JsonIgnore] public bool ImagesDeclared => Vision != null || CompanionVision || PipelineTag.Length > 0;
    [JsonIgnore] public bool Empty => Vision == null && Audio == null && Video == null && ToolCalls == null && Reasoning.Length == 0 && Thinks == null && TrainContext == null && Parameters == null && !CompanionVision && PipelineTag.Length == 0 && CardTags.Length == 0;

    public static string SourceLabel(string source) => source switch
    {
        "server" => "Declared by the model file and llama.cpp",
        "ollama" => "Declared by Ollama",
        "lmstudio" => "Declared by LM Studio",
        "file" => "Declared by the model file",
        "card" => "Declared by its model card",
        "hub" => "Declared by its Hugging Face entry",
        "name" => "Guessed from the file name",
        _ => "Not declared"
    };
    public const string NotDeclared = "Not declared";

    /// <summary>The chips for this declaration, in the order the app and the CLI show them.</summary>
    public string[] Chips()
    {
        var chips = new List<string>();
        if (Vision == true) chips.Add("Reads images");
        else if (CompanionVision) chips.Add("Reads images · with companion file");
        else if (Source == "card" && PipelineTag is "image-text-to-text" or "video-text-to-text" or "any-to-any") chips.Add("Reads images");
        if (Video == true) chips.Add("Reads video");
        if (Audio == true || Source == "card" && PipelineTag == "audio-text-to-text") chips.Add("Reads audio");
        if (ToolCalls == true) chips.Add("Calls tools");
        var levels = Reasoning.Where(l => !l.Equals("none", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (levels.Length > 0) chips.Add("Reasoning: " + string.Join(", ", levels));
        else if (Thinks == true) chips.Add("Reasoning");
        if (TrainContext is > 0 and var context) chips.Add("Up to " + ContextSizes.Label(context) + " context");
        if (Parameters is > 0 and var parameters) chips.Add(Count(parameters) + " parameters");
        if (CardLine(CardTags) is { } card) chips.Add(card);
        return chips.ToArray();
    }

    /// <summary>A count of tokens: 262144 → "262K", 32768 → "32K". A context size is labelled by <see cref="ContextSizes.Label"/> instead (262,144 is "256K").</summary>
    public static string Tokens(long tokens) => tokens >= 1_000_000 ? $"{tokens / 1048576d:0.#}M" : tokens >= 1000 ? $"{tokens / 1000}K" : tokens.ToString();
    /// <summary>7615616512 → "7.6B", 27_300_000_000 → "27.3B", 600_000_000 → "600M".</summary>
    public static string Count(long parameters) => parameters >= 1_000_000_000 ? $"{parameters / 1e9:0.#}B" : $"{parameters / 1e6:0}M";

    /// <summary>One view of several declarations: each field from the first source that declares it, in the order given
    /// (pass the running server's first, then the file's, then the card's).</summary>
    public static ModelDeclaration? Merge(params ModelDeclaration?[] sources)
    {
        var all = sources.OfType<ModelDeclaration>().ToArray();
        if (all.Length == 0) return null;
        T? First<T>(Func<ModelDeclaration, T?> pick) where T : struct => all.Select(pick).FirstOrDefault(v => v.HasValue);
        return new()
        {
            Source = all[0].Source, Vision = First(d => d.Vision), Audio = First(d => d.Audio), Video = First(d => d.Video), ToolCalls = First(d => d.ToolCalls),
            Reasoning = all.Select(d => d.Reasoning).FirstOrDefault(r => r.Length > 0) ?? [], Thinks = First(d => d.Thinks), TrainContext = First(d => d.TrainContext), Parameters = First(d => d.Parameters),
            CompanionVision = all.Any(d => d.CompanionVision), Architecture = all.Select(d => d.Architecture).FirstOrDefault(a => a.Length > 0) ?? "",
            PipelineTag = all.Select(d => d.PipelineTag).FirstOrDefault(a => a.Length > 0) ?? "", CardTags = all.Select(d => d.CardTags).FirstOrDefault(t => t.Length > 0) ?? [],
            Unreadable = all.Any(d => d.Unreadable) && all.All(d => d.ToolCalls == null && d.Thinks == null && d.Reasoning.Length == 0)
        };
    }

    // ---- parsing what servers declare ----------------------------------------------------------------------------

    /// <summary>llama.cpp: GET /props (modalities, chat_template_caps) and GET /v1/models (data[0].meta).</summary>
    public static ModelDeclaration FromLlamaCpp(string? propsJson, string? modelsJson)
    {
        bool? vision = null, audio = null, video = null, tools = null; string[] reasoning = []; long? context = null, parameters = null;
        if (!string.IsNullOrWhiteSpace(propsJson))
        {
            using var props = JsonDocument.Parse(propsJson);
            var root = props.RootElement;
            if (root.TryGetProperty("modalities", out var modalities) && modalities.ValueKind == JsonValueKind.Object)
            { vision = Flag(modalities, "vision"); audio = Flag(modalities, "audio"); video = Flag(modalities, "video"); }
            if (root.TryGetProperty("chat_template_caps", out var caps) && caps.ValueKind == JsonValueKind.Object)
            {
                tools = Flag(caps, "supports_tool_calls") ?? Flag(caps, "supports_tools");
                if (caps.TryGetProperty("reasoning_effort_levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                    reasoning = levels.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!).Where(l => l.Length is > 0 and < 40).Take(12).ToArray();
            }
        }
        if (!string.IsNullOrWhiteSpace(modelsJson))
        {
            using var models = JsonDocument.Parse(modelsJson);
            if (models.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
            { context = Number(meta, "n_ctx_train"); parameters = Number(meta, "n_params"); }
        }
        // llama.cpp confirms the template reading: what it reports replaces it; what it leaves out stays as the file declared.
        // An empty list of levels is not "doesn't think": Gemma 4 thinks and has no levels to choose from.
        bool? thinks = Levels(reasoning) ? true : null;
        return new() { Source = "server", Vision = vision, Audio = audio, Video = video, ToolCalls = tools, Reasoning = reasoning, Thinks = thinks, TrainContext = context, Parameters = parameters };
    }

    static bool Levels(string[] reasoning) => reasoning.Any(l => !l.Equals("none", StringComparison.OrdinalIgnoreCase));
    /// <summary>An answer saved by an earlier version, which took an empty list of levels as "doesn't think".</summary>
    internal ModelDeclaration Reread() => Source == "server" && Thinks == false && !Levels(Reasoning) ? this with { Thinks = null } : this;

    /// <summary>Ollama: POST /api/show → capabilities ["completion","vision","tools","thinking"] and model_info.</summary>
    public static ModelDeclaration FromOllama(string showJson)
    {
        using var doc = JsonDocument.Parse(showJson);
        var root = doc.RootElement;
        var caps = root.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        long? context = null, parameters = null; string architecture = "";
        if (root.TryGetProperty("model_info", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            architecture = info.TryGetProperty("general.architecture", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : "";
            parameters = Number(info, "general.parameter_count");
            if (architecture.Length > 0) context = Number(info, architecture + ".context_length");
        }
        return new() { Source = "ollama", Vision = caps == null ? null : caps.Contains("vision"), ToolCalls = caps == null ? null : caps.Contains("tools"),
            Thinks = caps == null ? null : caps.Contains("thinking"), TrainContext = context, Parameters = parameters, Architecture = architecture };
    }

    /// <summary>LM Studio: GET /api/v0/models → data[] with id, type (llm, vlm, embeddings), capabilities, max_context_length.</summary>
    public static ModelDeclaration? FromLmStudio(string modelsJson, string modelId)
    {
        using var doc = JsonDocument.Parse(modelsJson);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in data.EnumerateArray())
        {
            if (!(item.TryGetProperty("id", out var id) && id.GetString() == modelId)) continue;
            var type = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            var caps = item.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : null;
            return new() { Source = "lmstudio", Vision = type.Length == 0 ? null : type == "vlm", ToolCalls = caps == null ? null : caps.Contains("tool_use"),
                TrainContext = Number(item, "max_context_length"), Architecture = item.TryGetProperty("arch", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : "" };
        }
        return null;
    }

    /// <summary>Asks a running server what it declares. llama.cpp first, then Ollama, then LM Studio; null when none answer.
    /// Each question carries the server's key (docs/design/review-fixes.md §21).</summary>
    public static async Task<ModelDeclaration?> Fetch(HttpClient http, string endpoint, string modelId, CancellationToken ct, string key = "")
    {
        var root = new Uri(endpoint.TrimEnd('/') + "/");
        // A connection's endpoint may already end in /v1; /props lives at the server root.
        var server = root.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? new Uri(root, "../") : root;
        async Task<string?> Ask(string path, object? body = null)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(server, path));
                if (RemoteModelServers.KeyFor(request.RequestUri!, key) is { Length: > 0 } sent) request.Headers.Authorization = new("Bearer", sent); // §15: only to the host it was entered for
                if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return text.Length > 4_000_000 ? null : text;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { return null; }
        }
        try
        {
            var props = await Ask("props").ConfigureAwait(false);
            if (props != null && props.TrimStart().StartsWith('{') && (props.Contains("\"modalities\"") || props.Contains("\"chat_template_caps\"")))
                return FromLlamaCpp(props, await Ask("v1/models").ConfigureAwait(false));
            if (await Ask("api/show", new { model = modelId }).ConfigureAwait(false) is { } shown && shown.Contains("\"capabilities\"")) return FromOllama(shown);
            if (await Ask("api/v0/models").ConfigureAwait(false) is { } lm && FromLmStudio(lm, modelId) is { } studio) return studio;
        }
        catch (JsonException) { }
        return null;
    }

    // ---- what the files and the saved card declare ---------------------------------------------------------------

    /// <summary>Before a model is started: the GGUF header facts, a companion vision file in the folder, and the card saved at download.</summary>
    public static ModelDeclaration FromFiles(string architecture, long? contextLength, long? parameters, bool companionVision, string? chatTemplate = null)
    {
        var (tools, thinks) = FromTemplate(chatTemplate);
        return new() { Source = "file", Architecture = architecture, TrainContext = contextLength, Parameters = parameters, CompanionVision = companionVision, ToolCalls = tools, Thinks = thinks, Reader = FileReader };
    }
    /// <summary>A Transformers folder: config.json for the architecture and context, and its chat templates from
    /// chat_template.jinja, chat_template.json or tokenizer_config.json (one text, or a list of named ones).</summary>
    public static ModelDeclaration? FromFolder(string folder)
    {
        string? Read(string name, long limit) { var info = new FileInfo(Path.Combine(folder, name)); return info.Exists && info.Length <= limit ? File.ReadAllText(info.FullName) : null; }
        static string Templates(JsonElement root) => root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("chat_template", out var t) ? "" : t.ValueKind switch
        {
            JsonValueKind.String => t.GetString()!,
            JsonValueKind.Array => string.Join("\n", t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("template", out var one) && one.ValueKind == JsonValueKind.String).Select(x => x.GetProperty("template").GetString())),
            _ => ""
        };
        try
        {
            string architecture = ""; long? context = null;
            if (Read("config.json", 1 << 20) is { } config)
            {
                using var doc = JsonDocument.Parse(config); var root = doc.RootElement; if (root.ValueKind != JsonValueKind.Object) return null;
                if (root.TryGetProperty("model_type", out var type) && type.ValueKind == JsonValueKind.String) architecture = type.GetString()!;
                context = Number(root, "max_position_embeddings") ?? Number(root, "n_positions") ?? (root.TryGetProperty("text_config", out var text) && text.ValueKind == JsonValueKind.Object ? Number(text, "max_position_embeddings") : null);
            }
            var templates = Read("chat_template.jinja", 1 << 20) ?? "";
            foreach (var name in new[] { "chat_template.json", "tokenizer_config.json" })
                if (Read(name, 64 << 20) is { } json) { using var doc = JsonDocument.Parse(json); templates += "\n" + Templates(doc.RootElement); }
            return FromFiles(architecture, context, null, false, templates);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>The template rule (B1b): a Jinja chat template declares tool calls when it writes out the tools or a message's
    /// tool_calls (<see cref="WritesTools"/>), and reasoning when it references enable_thinking, reasoning_effort, thinking or
    /// &lt;think&gt;, reasoning_content or [THINK]. A template that does not mention them declares nothing either way (null).</summary>
    public static (bool? Tools, bool? Thinks) FromTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return (null, null);
        bool tools = WritesTools(template);
        bool thinks = System.Text.RegularExpressions.Regex.IsMatch(template, @"enable_thinking|reasoning_effort|thinking|<think>|reasoning_content|\[THINK\]");
        return (tools ? true : null, thinks ? true : null);
    }

    /// <summary>Whether a template writes out the tools it is given or the tool calls of a message, as llama.cpp tests by running it
    /// (docs/design/model-fit.md, section 6). The word alone proves nothing: a template may name tools only to refuse them.</summary>
    public static bool WritesTools(string template)
    {
        foreach (var code in TemplateCode(template))
        {
            var tag = code.TrimStart('-', '+', ' ', '\t', '\r', '\n');
            if (System.Text.RegularExpressions.Regex.IsMatch(tag, @"^(if|elif|macro)\b|\braise_exception\s*\(")) continue;
            foreach (System.Text.RegularExpressions.Match use in System.Text.RegularExpressions.Regex.Matches(tag, @"\b(tools|tool_calls)\b"))
            {
                if (!AskedOrSet(tag, use.Index, use.Index + use.Length) && !Tested(tag, PathStart(tag, use.Index))) return true;
            }
        }
        return false;
    }
    /// <summary>The longest expression in front of a name that is looked at: a template comes from strangers.</summary>
    const int PathLimit = 500;
    /// <summary>The name is asked about ("is defined") or given a value ("= "), not written out.</summary>
    static bool AskedOrSet(string code, int start, int at)
    {
        void Blank() { while (at < code.Length && char.IsWhiteSpace(code[at])) at++; }
        Blank();
        // .get('tool_calls', []): what follows is the default, not the next argument of a call.
        if (at < code.Length && code[at] == ',' && code.AsSpan(0, start).TrimEnd().EndsWith(".get("))
        {
            int close = code.AsSpan(at, Math.Min(PathLimit, code.Length - at)).IndexOf(')'); if (close >= 0) at += close;
        }
        while (at < code.Length && code[at] is ']' or ')') at++;
        Blank(); if (at >= code.Length) return false;
        return code[at] == '=' ? at + 1 >= code.Length || code[at + 1] != '=' : code.AsSpan(at).StartsWith("is") && (at + 2 >= code.Length || !(char.IsLetterOrDigit(code[at + 2]) || code[at + 2] == '_'));
    }
    /// <summary>The expression follows if, not, and or or: it is only tested.</summary>
    static bool Tested(string code, int at)
    {
        while (at > 0 && (char.IsWhiteSpace(code[at - 1]) || code[at - 1] == '(')) at--;
        int start = at; while (start > 0 && at - start < 4 && (char.IsLetterOrDigit(code[start - 1]) || code[start - 1] == '_')) start--;
        return code[start..at] is "if" or "not" or "and" or "or";
    }
    /// <summary>Where "messages[i - 1].tool_calls", "m[tool_calls" or "m.get(tool_calls" begins.</summary>
    static int PathStart(string code, int at)
    {
        int floor = Math.Max(0, at - PathLimit);
        while (at > floor)
        {
            char c = code[at - 1];
            if (char.IsLetterOrDigit(c) || c is '_' or '.' or '[' || c == '(' && code.AsSpan(0, at - 1).EndsWith(".get")) { at--; continue; }
            if (c is not (']' or ')')) break;
            int depth = 0, open = at - 1;
            for (; open >= floor; open--) { if (code[open] is ']' or ')') depth++; else if (code[open] is '[' or '(' && --depth == 0) break; }
            if (open < floor) break;
            at = open;
        }
        return at;
    }
    /// <summary>The code of a template's {{ }} and {% %} tags, without the inside of quotes, except a name used to look
    /// something up: ['tool_calls'] or .get('tool_calls').</summary>
    static IEnumerable<string> TemplateCode(string template)
    {
        for (int at = 0; at < template.Length && (at = template.IndexOf('{', at)) >= 0 && at + 1 < template.Length;)
        {
            char kind = template[at + 1];
            if (kind == '#') { int end = template.IndexOf("#}", at + 2, StringComparison.Ordinal); if (end < 0) yield break; at = end + 2; continue; }
            if (kind is not ('{' or '%')) { at++; continue; }
            var code = new System.Text.StringBuilder(); string close = kind == '{' ? "}}" : "%}"; at += 2; int braces = 0, solid = 0;
            while (at < template.Length)
            {
                char c = template[at];
                if (c is '\'' or '"')
                {
                    int end = at + 1; while (end < template.Length && template[end] != c) end += template[end] == '\\' ? 2 : 1;
                    var text = template[(at + 1)..Math.Min(end, template.Length)];
                    bool lookup = solid > 0 && code[solid - 1] == '[' || solid > 4 && code.ToString(solid - 5, 5) == ".get(";
                    code.Append(lookup ? text : " "); if (lookup) solid = code.Length;
                    at = end + 1; continue;
                }
                if (braces == 0 && string.CompareOrdinal(template, at, close, 0, 2) == 0) { at += 2; break; }
                if (c == '{') braces++; else if (c == '}' && braces > 0) braces--;
                code.Append(c); at++; if (!char.IsWhiteSpace(c)) solid = code.Length;
            }
            yield return code.ToString();
        }
    }

    /// <summary>A Hugging Face entry (GET /api/models/ID?expand[]=gguf&amp;expand[]=pipeline_tag&amp;expand[]=tags, or a list
    /// item with those fields): gguf.total, gguf.context_length, gguf.chat_template (template rule), the pipeline tag and card tags.</summary>
    public static ModelDeclaration FromHub(JsonElement entry)
    {
        string Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var gguf = entry.TryGetProperty("gguf", out var g) && g.ValueKind == JsonValueKind.Object ? g : default;
        var tags = entry.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
        var pipeline = Text(entry, "pipeline_tag");
        long? parameters = gguf.ValueKind == JsonValueKind.Object ? Number(gguf, "total") : null;
        if (parameters == null && entry.TryGetProperty("safetensors", out var st) && st.ValueKind == JsonValueKind.Object) parameters = Number(st, "total");
        var (tools, thinks) = FromTemplate(Text(gguf, "chat_template"));
        bool images = pipeline is "image-text-to-text" or "video-text-to-text" or "any-to-any";
        bool audio = pipeline == "audio-text-to-text" || pipeline == "any-to-any" && tags.Any(x => x.Contains("audio", StringComparison.OrdinalIgnoreCase));
        return new()
        {
            Source = "hub", PipelineTag = pipeline, CardTags = MeaningfulTags(pipeline, tags, Text(entry, "id")).ToArray(), Architecture = Text(gguf, "architecture"),
            Parameters = parameters, TrainContext = gguf.ValueKind == JsonValueKind.Object ? Number(gguf, "context_length") : null,
            ToolCalls = tools, Thinks = thinks, Vision = images ? true : null, Audio = audio ? true : null
        };
    }
    public static ModelDeclaration FromHub(string json) { using var doc = JsonDocument.Parse(json); return FromHub(doc.RootElement); }

    public static ModelDeclaration FromCard(string pipelineTag, IEnumerable<string> tags, string? repo = null) =>
        new() { Source = "card", PipelineTag = pipelineTag ?? "", CardTags = MeaningfulTags(pipelineTag ?? "", tags ?? [], repo).ToArray() };

    static readonly HashSet<string> FormatTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "gguf", "transformers", "conversational", "endpoints_compatible", "imatrix", "quantized", "safetensors", "pytorch", "onnx", "mlx",
        "llama-cpp", "llama.cpp", "text-generation-inference", "autotrain_compatible", "custom_code", "unsloth", "chat", "instruct", "lora", "peft",
        "4-bit", "8-bit", "bitsandbytes", "gptq", "awq", "exl2", "fp8", "bf16", "f16", "q4_k_m", "ggml", "model-index", "deploy:azure", "has_space", "eval-results"
    };
    static readonly HashSet<string> PipelineNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "text-generation", "text2text-generation", "image-text-to-text", "audio-text-to-text", "video-text-to-text", "any-to-any", "feature-extraction",
        "sentence-similarity", "text-ranking", "image-to-text", "automatic-speech-recognition", "text-to-speech", "translation", "summarization"
    };

    /// <summary>Up to three card tags that say something about the model: format, licence, region, base model, dataset,
    /// paper and language tags are skipped.</summary>
    public static IEnumerable<string> MeaningfulTags(string pipelineTag, IEnumerable<string> tags, string? repo = null)
    {
        var all = (tags ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
        // Vendor and model-family names are not abilities: the org and the name of the repository and of its base models.
        var ids = all.Where(t => t.StartsWith("base_model:", StringComparison.OrdinalIgnoreCase)).Select(t => t[(t.LastIndexOf(':') + 1)..]).Append(repo ?? "").Where(id => id.Length > 0).ToArray();
        string Flat(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var orgs = ids.Where(id => id.Contains('/')).Select(id => Flat(id[..id.IndexOf('/')])).ToHashSet();
        // Name words: "gemma-4-26B-A4B-it" gives gemma, 4, 26, b, a, 4, b, it; "Qwen3.6" gives qwen, 3, 6. "ocr" is not a word of "OCRia-1".
        var words = ids.SelectMany(id => System.Text.RegularExpressions.Regex.Matches(id[(id.IndexOf('/') + 1)..].ToLowerInvariant(), "[a-z]+|[0-9]+").Select(m => m.Value)).ToHashSet();
        bool Vendor(string t) { var flat = Flat(t); return flat.Length > 0 && (orgs.Contains(flat) || words.Contains(flat)); }
        return Filtered(pipelineTag, all).Where(t => !Vendor(t)).Take(3);
    }
    static IEnumerable<string> Filtered(string pipelineTag, IEnumerable<string> tags) => tags
        .Where(t => !t.Contains(':') && !FormatTags.Contains(t) && !PipelineNames.Contains(t) && !t.Equals(pipelineTag, StringComparison.OrdinalIgnoreCase))
        .Where(t => !(t.Length == 2 && t.All(char.IsLower)))   // en, de, zh: language codes
        .Where(t => !t.Any(char.IsDigit))                       // model family and version tags: qwen3_5, llama-3, 4-bit
        .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>"Card: OCR, documents", or null when the card has no meaningful tags.</summary>
    public static string? CardLine(IEnumerable<string> tags)
    {
        var shown = tags.Select(t => t.Length <= 3 ? t.ToUpperInvariant() : t.Replace('-', ' ').Replace('_', ' ')).ToArray();
        return shown.Length == 0 ? null : "Card: " + string.Join(", ", shown);
    }

    public static string? Specialty(string pipelineTag, IEnumerable<string> tags)
    {
        foreach (var tag in tags)
            switch (tag.ToLowerInvariant())
            {
                case "ocr": return "OCR";
                case "asr" or "speech-recognition": return "Speech recognition";
                case "tts" or "text-to-speech": return "Speech synthesis";
                case "translation": return "Translation";
            }
        return pipelineTag switch
        {
            "" or "text-generation" or "text2text-generation" or "image-text-to-text" or "audio-text-to-text" or "video-text-to-text" or "any-to-any" or "conversational" => null,
            "image-to-text" => "Image to text",
            _ => char.ToUpperInvariant(pipelineTag[0]) + pipelineTag[1..].Replace('-', ' ')
        };
    }

    static bool? Flag(JsonElement value, string key) => value.TryGetProperty(key, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
    static long? Number(JsonElement value, string key) => value.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var l) && l > 0 ? l : null;
}

/// <summary>Declarations cached per model key in the data home (model-declarations.json), so a model shows what its
/// server declared after it stops.</summary>
public static class ModelDeclarations
{
    public const string FileName = "model-declarations.json";
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    static readonly object Gate = new();

    public static Dictionary<string, ModelDeclaration> Load(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, ModelDeclaration>>(File.ReadAllText(path), Options) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
    public static ModelDeclaration? Find(string dataRoot, string key) => Load(dataRoot).GetValueOrDefault(key)?.Reread();
    public static void Save(string dataRoot, string key, ModelDeclaration declaration)
    {
        lock (Gate)
            ModelRecords.WithFileLock(dataRoot, FileName, () =>
            {
                var all = Load(dataRoot); all[key] = declaration;
                ModelRecords.WriteAtomic(Path.Combine(dataRoot, FileName), JsonSerializer.Serialize(all, Options));
            });
    }
}

/// <summary>A finished download read straight from model-downloads.json, with the card's pipeline tag and tags.</summary>
public sealed record DownloadedFolder(string Repository, string Folder, string Format, string PipelineTag, string[] Tags);

public static class ModelDownloadFolders
{
    /// <summary>Every "Ready in library" download in the data home, read from disk. The library scan always includes
    /// these folders, whether or not the Downloads page (which owns the queue) was opened in this window.</summary>
    public static DownloadedFolder[] Completed(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, "model-downloads.json");
            if (!File.Exists(path)) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var found = new List<DownloadedFolder>();
            foreach (var job in doc.RootElement.EnumerateArray())
            {
                string Text(string key) => job.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                if (Text("State") != "Ready in library" || !Guid.TryParse(Text("Id"), out var id)) continue;
                var root = Text("StorageRoot"); if (root.Length == 0 || !Path.IsPathFullyQualified(root)) continue;
                var tags = job.TryGetProperty("Tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
                // A newer version has the folder of the one it took the place of.
                if (Guid.TryParse(Text("Home"), out var home)) id = home;
                found.Add(new(Text("Repository"), FolderFor(root, id), Text("Format"), Text("PipelineTag"), tags));
            }
            return found.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
    /// <summary>Same rule as the download queue: an existing legacy "db-cowboy-" folder is kept, new ones are "mason-".</summary>
    public static string FolderFor(string storageRoot, Guid id)
    {
        var legacy = Path.Combine(storageRoot, "db-cowboy-" + id.ToString("N"));
        return Directory.Exists(legacy) ? legacy : Path.Combine(storageRoot, "mason-" + id.ToString("N"));
    }
    /// <summary>The download a model file belongs to, by folder.</summary>
    public static DownloadedFolder? Owner(IEnumerable<DownloadedFolder> downloads, string modelPath) =>
        downloads.FirstOrDefault(d => modelPath.Equals(d.Folder, StringComparison.OrdinalIgnoreCase) || modelPath.StartsWith(d.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A Hugging Face card's pipeline tag and tags, fetched once per repository and kept in model-cards.json.
/// <see cref="Found"/> is false when the Hub had no such repository, so it is not asked again.</summary>
public sealed record ModelCard(string PipelineTag, string[] Tags, DateTimeOffset At, bool Found = true);

/// <summary>Cards for models that were not downloaded through Mason (the Hugging Face cache, or a Mason download made
/// before cards were saved). The cache folder name models--ORG--NAME gives the exact repository id.</summary>
public static class ModelCards
{
    public const string FileName = "model-cards.json";
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    static readonly object Gate = new();

    /// <summary>"ORG/NAME" from a path inside the Hugging Face cache (…\models--ORG--NAME\snapshots\…), or null.</summary>
    public static string? RepoFromPath(string path)
    {
        var match = System.Text.RegularExpressions.Regex.Match(path, @"models--(?<org>[A-Za-z0-9_.\-]+?)--(?<name>[A-Za-z0-9_.\-]+?)(?:[\\/]|$)");
        return match.Success ? match.Groups["org"].Value + "/" + match.Groups["name"].Value : null;
    }
    public static Dictionary<string, ModelCard> Load(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, ModelCard>>(File.ReadAllText(path), Options) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
    public static ModelCard? Find(string dataRoot, string repo) => Load(dataRoot).GetValueOrDefault(repo) is { Found: true } card ? card : null;
    public static void Save(string dataRoot, string repo, ModelCard card)
    {
        lock (Gate)
            ModelRecords.WithFileLock(dataRoot, FileName, () =>
            {
                var all = Load(dataRoot); all[repo] = card;
                ModelRecords.WriteAtomic(Path.Combine(dataRoot, FileName), JsonSerializer.Serialize(all, Options));
            });
    }
    /// <summary>Fetches the card of each repository not asked before (GET /api/models/ID?expand[]=pipeline_tag&amp;expand[]=tags).
    /// Returns how many were fetched. Network failures are left for a later try; a missing repository is remembered.</summary>
    public static async Task<int> FetchMissing(HttpClient http, string dataRoot, IEnumerable<string> repos, CancellationToken ct, string host = "https://huggingface.co/")
    {
        var known = Load(dataRoot); int fetched = 0;
        foreach (var repo in repos.Where(r => System.Text.RegularExpressions.Regex.IsMatch(r, @"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$")).Distinct(StringComparer.OrdinalIgnoreCase).Where(r => !known.ContainsKey(r)).Take(50))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = await http.GetAsync(new Uri(new Uri(host), "api/models/" + repo + "?expand[]=pipeline_tag&expand[]=tags"), timeout.Token).ConfigureAwait(false);
                if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                { Save(dataRoot, repo, new("", [], DateTimeOffset.UtcNow, false)); fetched++; continue; }
                if (!response.IsSuccessStatusCode) continue;
                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (text.Length > 4_000_000) continue;
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var pipeline = root.TryGetProperty("pipeline_tag", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
                var tags = root.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Length < 100).Take(80).ToArray() : [];
                Save(dataRoot, repo, new(pipeline, tags, DateTimeOffset.UtcNow)); fetched++;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException) { if (ct.IsCancellationRequested) break; }
        }
        return fetched;
    }
}

/// <summary>Model names for the library.</summary>
public static class ModelNames
{
    /// <summary>One clean name from a GGUF file name: the model, then its quantization. "gemma-4-26B-A4B-it-UD-Q4_K_M"
    /// → "gemma-4-26B-A4B-it · UD-Q4_K_M"; a split file's "-00001-of-00003" is dropped.</summary>
    public static string FromFile(string fileName)
    {
        var stem = fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? fileName[..^5] : fileName;
        stem = System.Text.RegularExpressions.Regex.Replace(stem, @"-\d{5}-of-\d{5}$", "");
        var match = System.Text.RegularExpressions.Regex.Match(stem, @"^(?<model>.+?)[-.](?<quant>(?:UD-)?(?:I?Q\d[A-Za-z0-9_]*|BF16|F16|F32|MXFP4[A-Za-z0-9_]*))$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["model"].Value + " · " + match.Groups["quant"].Value : stem;
    }
}

/// <summary>What a model file declares (GGUF header, chat template, companion file), read once per file version: the
/// key is path, size and last write time, kept in memory and in model-file-declarations.json, so a launch never
/// re-reads every header. A changed file is read again.</summary>
public static class ModelFileDeclarations
{
    public const string FileName = "model-file-declarations.json";
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ModelDeclaration?> Memory = new(StringComparer.OrdinalIgnoreCase);
    static readonly object Gate = new();
    static Dictionary<string, ModelDeclaration>? disk; static string? diskRoot;
    /// <summary>How many times a file was actually read (for checks).</summary>
    public static int Reads;

    public static string? Version(string path)
    {
        try { var info = new FileInfo(path); return info.Exists ? $"{info.FullName.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The cached declaration for this version of the file, or <paramref name="read"/>'s answer, stored.</summary>
    public static ModelDeclaration? Get(string dataRoot, string path, Func<string, ModelDeclaration?> read)
    {
        if (Version(path) is not { } key) return null;
        if (Memory.TryGetValue(key, out var known)) return known;
        lock (Gate)
        {
            if (diskRoot != dataRoot) { disk = null; diskRoot = dataRoot; }
            if (disk == null)
                try { var file = Path.Combine(dataRoot, FileName); disk = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, ModelDeclaration>>(File.ReadAllText(file), Options) ?? [] : []; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { disk = []; }
            if (disk.TryGetValue(key, out var saved) && saved.Reader >= ModelDeclaration.FileReader) { Memory[key] = saved; return saved; }
        }
        Interlocked.Increment(ref Reads);
        var declared = read(path);
        Memory[key] = declared;
        if (declared != null)
            lock (Gate)
                try
                {
                    disk![key] = declared;
                    foreach (var stale in disk.Keys.Where(k => k.StartsWith(key[..(key.IndexOf('|') + 1)], StringComparison.Ordinal) && k != key).ToArray()) disk.Remove(stale);
                    ModelRecords.WithFileLock(dataRoot, FileName, () => ModelRecords.WriteAtomic(Path.Combine(dataRoot, FileName), JsonSerializer.Serialize(disk, Options)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return declared;
    }
    /// <summary>Forgets the in-memory copy (checks use this to prove the disk cache is read).</summary>
    public static void ForgetMemory() { Memory.Clear(); lock (Gate) disk = null; }
}
