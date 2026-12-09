using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mason;

/// <summary>
/// Recovers a tool call that a local model wrote as text instead of in its template's tool format, for example
/// Qwen2.5-Coder answering with &lt;tools&gt;{"name":…}&lt;/tools&gt; or a fenced JSON block. Only a single call to a
/// tool that was actually offered is accepted; anything ambiguous stays an ordinary text answer. The coding agent, which
/// runs several calls per response in order (harness-speed §2), accepts several tagged calls with <see cref="TryParseAll"/>.
/// </summary>
public static partial class ToolCallRecovery
{
    /// <summary>Every recovered call in order when <paramref name="several"/>; otherwise at most one, as <see cref="TryParse"/>.</summary>
    public static IReadOnlyList<AiToolCall> TryParseAll(string text, IReadOnlySet<string> tools, bool several)
    {
        if (!several) return TryParse(text, tools) is { } one ? [one] : [];
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000 || tools.Count == 0) return [];
        var found = new List<AiToolCall>();
        foreach (var candidate in Candidates(text))
        {
            if (Parse(candidate, tools) is not { } call) return []; // A candidate that is not a valid call leaves the text as text.
            found.Add(call);
            if (found.Count > 32) return [];
        }
        return found;
    }
    public static AiToolCall? TryParse(string text, IReadOnlySet<string> tools)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000 || tools.Count == 0) return null;
        var found = new List<AiToolCall>();
        foreach (var candidate in Candidates(text))
        {
            if (Parse(candidate, tools) is { } call) found.Add(call);
            if (found.Count > 1) return null; // Parallel calls are not accepted by the sequential harness.
        }
        return found.SingleOrDefault();
    }

    public static IReadOnlySet<string> Names(JsonElement definitions) =>
        definitions.ValueKind != JsonValueKind.Array ? new HashSet<string>() :
        definitions.EnumerateArray().Select(d => d.TryGetProperty("function", out var f) && f.TryGetProperty("name", out var n) ? n.GetString() : null)
            .Where(n => n != null).Select(n => n!).ToHashSet(StringComparer.Ordinal);

    static IEnumerable<string> Candidates(string text)
    {
        bool tagged = false;
        foreach (Match m in Tagged().Matches(text)) { tagged = true; yield return m.Groups["body"].Value; }
        if (tagged) yield break;
        bool fenced = false;
        foreach (Match m in Fenced().Matches(text)) { fenced = true; yield return m.Groups["body"].Value; }
        if (fenced) yield break;
        var trimmed = text.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) yield return trimmed;
    }

    static AiToolCall? Parse(string json, IReadOnlySet<string> tools)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.Trim(), new JsonDocumentOptions { AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array) return root.GetArrayLength() == 1 ? Parse(root[0].GetRawText(), tools) : null;
            if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var wrapper in new[] { "tool_call", "function_call", "function" })
                if (root.TryGetProperty(wrapper, out var inner) && inner.ValueKind == JsonValueKind.Object && !root.TryGetProperty("name", out _))
                    return Parse(inner.GetRawText(), tools);
            string? name = null;
            foreach (var key in new[] { "name", "tool", "tool_name" })
                if (root.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.String) { name = n.GetString(); break; }
            if (name == null || !tools.Contains(name)) return null;
            JsonElement arguments = default; bool has = false;
            foreach (var key in new[] { "arguments", "parameters", "args", "input" })
                if (root.TryGetProperty(key, out arguments)) { has = true; break; }
            string text = !has ? "{}" : arguments.ValueKind == JsonValueKind.String ? arguments.GetString() ?? "{}" : arguments.GetRawText();
            using (var check = JsonDocument.Parse(text)) if (check.RootElement.ValueKind != JsonValueKind.Object) return null;
            return new("recovered-" + Guid.NewGuid().ToString("N")[..12], name, text);
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"<(?<tag>tool_call|tools|tool|function_call|functioncall)>\s*(?<body>[\s\S]*?)\s*</\k<tag>>", RegexOptions.IgnoreCase)] private static partial Regex Tagged();
    [GeneratedRegex(@"```(?:json|tool_call)?\s*\n(?<body>\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)] private static partial Regex Fenced();
}

/// <summary>The markers a model's chat template puts around a tool call, such as &lt;tool_call&gt; … &lt;/tool_call&gt; or
/// &lt;|tool_call_start|&gt; … &lt;|tool_call_end|&gt;. <see cref="Close"/> is null for a marker that runs to the end of the reply.</summary>
public sealed record CallMarkers(string Open, string? Close);

/// <summary>
/// docs/design/harness-parity.md §3, as on Linux and macOS: a call the model wrote as text is read in the format its chat
/// template uses. The markers come from the template itself (llama.cpp /props, Ollama's /api/show, the GGUF
/// tokenizer.chat_template), bodies may be JSON or &lt;function=…&gt; with &lt;parameter=…&gt; blocks, several calls per reply are
/// accepted and almost-JSON is repaired. Text that is not a call is left alone; a call that cannot be read is reported,
/// so it goes back to the model with the reason.
/// </summary>
public static partial class ToolCallRecovery
{
    /// <summary>Markers every reply is read with, whatever the template says.</summary>
    public static readonly IReadOnlyList<CallMarkers> Common = [new("<tool_call>", "</tool_call>")];
    public const string UnreadablePrefix = "Your tool call was written as text and could not be read: ";

    /// <summary>Every call the text holds, and what was wrong when it looked like a call that could not be read.</summary>
    public static (IReadOnlyList<AiToolCall> Calls, string? Problem) RecoverAll(string text, IReadOnlySet<string> tools, IReadOnlyList<CallMarkers>? markers = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000 || tools.Count == 0) return ([], null);
        var calls = new List<AiToolCall>();
        var problems = new List<string>();
        var marked = Segments(text, [.. markers ?? [], .. Common]);
        foreach (var body in marked)
        {
            var found = ParseBody(body);
            if (found.Count == 0) { problems.Add("the call inside the markers is neither JSON with name and arguments nor <function=…> with <parameter=…> blocks"); continue; }
            foreach (var (name, arguments) in found)
            {
                if (!tools.Contains(name)) { problems.Add(name + " is not one of the offered tools"); continue; }
                calls.Add(Recovered(name, arguments));
            }
        }
        if (calls.Count == 0 && marked.Count == 0)
        {
            // Unmarked: XML-style function blocks, fenced blocks, then the whole reply as one JSON object.
            foreach (var (name, arguments) in FunctionBlocks(text)) if (tools.Contains(name)) calls.Add(Recovered(name, arguments));
            if (calls.Count == 0)
                foreach (var candidate in UnmarkedCandidates(text))
                {
                    foreach (var (name, arguments) in ParseBody(candidate)) if (tools.Contains(name)) calls.Add(Recovered(name, arguments));
                    if (calls.Count > 0) break;
                }
        }
        if (calls.Count > 32) return ([], "Your reply held more than 32 tool calls. Send at most 32 at a time.");
        if (calls.Count > 0) return (calls, null);
        return ([], problems.Count == 0 ? null : UnreadablePrefix + problems[0] + ". Call the tool again through the tool-call channel, or write it as JSON with name and arguments.");
    }
    /// <summary>The words a reply says before the call it wrote as text.</summary>
    public static string Before(string text, IReadOnlyList<CallMarkers>? markers = null)
    {
        int cut = text.Length;
        foreach (var open in (markers ?? []).Concat(Common).Select(m => m.Open).Append("<function=").Append("```"))
            if (text.IndexOf(open, StringComparison.Ordinal) is var at and >= 0 && at < cut) cut = at;
        if (cut == text.Length && text.TrimStart().StartsWith('{')) cut = 0;
        return text[..cut].Trim();
    }
    static AiToolCall Recovered(string name, string arguments) => new("recovered_" + Guid.NewGuid().ToString("N")[..8], name, arguments);

    /// <summary>The call markers a chat template uses, read from the template text.</summary>
    public static IReadOnlyList<CallMarkers> Markers(string template)
    {
        if (string.IsNullOrEmpty(template)) return [];
        var opens = new List<string>();
        foreach (var pattern in new[] { @"<\|?[A-Za-z_]*tool[_ ]?calls?(?:_(?:start|begin))?\|?>", @"<｜[^｜<>]*tool▁calls?▁begin｜>", @"\[TOOL_CALLS\]", @"<\|python_tag\|>", @"<function_calls>" })
            foreach (Match match in Regex.Matches(template, pattern, RegexOptions.IgnoreCase))
                if (!opens.Contains(match.Value)) opens.Add(match.Value);
        var found = new List<CallMarkers>();
        foreach (var open in opens.Where(o => !o.StartsWith("</", StringComparison.Ordinal)))
        {
            string? close = open.Contains("start", StringComparison.Ordinal) ? open.Replace("start", "end", StringComparison.Ordinal)
                : open.Contains("begin", StringComparison.Ordinal) ? open.Replace("begin", "end", StringComparison.Ordinal)
                : open.StartsWith("<|", StringComparison.Ordinal) || open.StartsWith('[') ? null : "</" + open[1..];
            // A closing marker the template never writes is not waited for.
            var marker = new CallMarkers(open, close != null && template.Contains(close, StringComparison.Ordinal) ? close : null);
            if (!found.Contains(marker)) found.Add(marker);
        }
        // The calls section markers (DeepSeek's "calls begin") hold single-call markers inside; the single ones are enough.
        if (found.Any(m => m.Open.Contains("call▁begin", StringComparison.Ordinal))) found.RemoveAll(m => m.Open.Contains("calls▁begin", StringComparison.Ordinal));
        return found;
    }

    /// <summary>The text between each open marker and its close (or the next open marker, or the end).</summary>
    static List<string> Segments(string text, IReadOnlyList<CallMarkers> markers)
    {
        var found = new List<string>();
        foreach (var marker in markers)
        {
            int at = 0;
            while (at < text.Length && text.IndexOf(marker.Open, at, StringComparison.Ordinal) is var start and >= 0)
            {
                int from = start + marker.Open.Length, end = text.Length;
                if (marker.Close != null && text.IndexOf(marker.Close, from, StringComparison.Ordinal) is var closing and >= 0) end = closing;
                if (text.IndexOf(marker.Open, from, StringComparison.Ordinal) is var next and >= 0 && next < end) end = next;
                var body = text[from..end].Trim();
                if (body.Length > 0) found.Add(body);
                at = end;
                if (marker.Close != null && text.AsSpan(at).StartsWith(marker.Close, StringComparison.Ordinal)) at += marker.Close.Length;
            }
            if (found.Count > 0) break;
        }
        return found;
    }

    /// <summary>The calls in one body: a JSON object or array, &lt;function=…&gt; blocks, or a name followed by JSON arguments.</summary>
    static List<(string Name, string Arguments)> ParseBody(string body)
    {
        var blocks = FunctionBlocks(body);
        if (blocks.Count > 0) return blocks;
        var text = body;
        // DeepSeek-style: "function<sep>name\n```json {…} ```": the name sits after the separator marker.
        if (Regex.Match(text, @"^(?:function)?\s*<[^<>]*sep[^<>]*>\s*([A-Za-z0-9_.:-]+)\s*(.*)$", RegexOptions.Singleline) is { Success: true } separated && Repair(separated.Groups[2].Value) is { } separatedArguments)
            return [(separated.Groups[1].Value, separatedArguments)];
        if (text.StartsWith("```", StringComparison.Ordinal)) text = Unfenced(text);
        try
        {
            if (JsonNode.Parse(text) is JsonArray array) return array.OfType<JsonObject>().Select(Call).Where(c => c != null).Select(c => c!.Value).ToList();
        }
        catch (JsonException) { }
        if (Repair(text) is { } repaired && JsonNode.Parse(repaired) is JsonObject one && Call(one) is { } call) return [call];
        // "name {json}" or "name\n{json}".
        if (Regex.Match(text, @"^([A-Za-z_][A-Za-z0-9_.-]*)\s*(\{.*)$", RegexOptions.Singleline) is { Success: true } named && Repair(named.Groups[2].Value) is { } namedArguments)
            return [(named.Groups[1].Value, namedArguments)];
        return [];
    }

    /// <summary>{"name": …, "arguments": {…}}, the OpenAI shape {"function": {…}}, or "parameters" for the arguments.</summary>
    static (string Name, string Arguments)? Call(JsonObject root)
    {
        var inner = root["function"] as JsonObject ?? root;
        var name = (inner["name"] ?? inner["tool"]) is JsonValue value && value.TryGetValue<string>(out var n) ? n : null;
        if (name == null) return null;
        var raw = inner["arguments"] ?? inner["parameters"];
        if (raw == null) return (name, "{}");
        if (raw is JsonValue text && text.TryGetValue<string>(out var written)) return Repair(written) is { } fixedText ? (name, fixedText) : null;
        return raw is JsonObject arguments ? (name, arguments.ToJsonString()) : null;
    }

    /// <summary>&lt;function=name&gt;&lt;parameter=key&gt;value&lt;/parameter&gt;…&lt;/function&gt; blocks (Qwen3 Coder and others). A value that
    /// reads as JSON (a number, true, a list) is kept as that; anything else is text.</summary>
    static List<(string Name, string Arguments)> FunctionBlocks(string text)
    {
        var found = new List<(string, string)>();
        foreach (Match block in Regex.Matches(text, @"<function=([A-Za-z0-9_.:-]+)>(.*?)(?:</function>|$)", RegexOptions.Singleline))
        {
            var arguments = new JsonObject();
            foreach (Match parameter in Regex.Matches(block.Groups[2].Value, @"<parameter=([A-Za-z0-9_.-]+)>\n?(.*?)\n?</parameter>", RegexOptions.Singleline))
            {
                var value = parameter.Groups[2].Value;
                JsonNode? parsed;
                try { parsed = JsonNode.Parse(value); } catch (JsonException) { parsed = JsonValue.Create(value); }
                if (parsed is JsonValue fragment && fragment.GetValueKind() == JsonValueKind.String) parsed = JsonValue.Create(value);
                arguments[parameter.Groups[1].Value] = parsed;
            }
            found.Add((block.Groups[1].Value, arguments.ToJsonString()));
        }
        return found;
    }

    /// <summary>JSON object texts worth trying when nothing was marked: fenced blocks, then the whole reply.</summary>
    static IEnumerable<string> UnmarkedCandidates(string text)
    {
        var found = new List<string>();
        foreach (Match match in Regex.Matches(text, @"```[A-Za-z_]*\s*\n([\s\S]*?)```")) found.Add(match.Groups[1].Value.Trim());
        var trimmed = text.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) found.Add(trimmed);
        return found.Where(f => f.StartsWith('{') || f.StartsWith('['));
    }

    static string Unfenced(string text)
    {
        int line = text.IndexOf('\n'), fence = text.LastIndexOf("```", StringComparison.Ordinal);
        return line < 0 || fence <= line ? text : text[(line + 1)..fence].Trim();
    }

    /// <summary>Tool arguments written as almost-JSON: inside a code fence, with trailing commas, or with closing brackets
    /// or a closing quote missing (as Linux's repair_arguments and macOS's repair). The repaired object as JSON, or null.</summary>
    public static string? Repair(string written)
    {
        var text = written.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal)) text = Unfenced(text);
        int open = text.IndexOf('{');
        if (open < 0) return null;
        text = Regex.Replace(text[open..], @",\s*([}\]])", "$1");
        var closers = new Stack<char>();
        bool quoted = false, escaped = false;
        int end = text.Length;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted) { if (escaped) escaped = false; else if (c == '\\') escaped = true; else if (c == '"') quoted = false; }
            else if (c == '"') quoted = true;
            else if (c == '{') closers.Push('}');
            else if (c == '[') closers.Push(']');
            else if ((c == '}' || c == ']') && closers.Count > 0) { closers.Pop(); if (closers.Count == 0) { end = i + 1; break; } }
        }
        text = text[..end];
        if (quoted) text += "\"";
        text += new string(closers.ToArray());
        try { return JsonNode.Parse(text) is JsonObject repaired ? repaired.ToJsonString() : null; }
        catch (JsonException) { return null; }
    }
}
