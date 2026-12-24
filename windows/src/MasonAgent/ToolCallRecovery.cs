using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mason.Code;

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
        foreach (Match m in FencedCall().Matches(text)) { fenced = true; yield return m.Groups["body"].Value; }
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
    [GeneratedRegex(@"```(?:json|tool_call)?\s*\n(?<body>\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)] private static partial Regex FencedCall();
}

/// <summary>The markers a model's chat template puts around a tool call, such as &lt;tool_call&gt; … &lt;/tool_call&gt; or
/// &lt;|tool_call_start|&gt; … &lt;|tool_call_end|&gt;. <see cref="Close"/> is null for a marker that runs to the end of the reply.</summary>
public sealed record CallMarkers(string Open, string? Close);

/// <summary>
/// docs/design/harness-parity.md §3, as on Linux and macOS: a call the model wrote as text is read in the format its chat
/// template uses. The markers come from the template itself (llama.cpp /props, Ollama's /api/show, the GGUF
/// tokenizer.chat_template), bodies may be JSON or &lt;function=…&gt; with &lt;parameter=…&gt; blocks, several calls per reply are
/// accepted and almost-JSON is repaired (<see cref="CodeWrittenJson"/>). Text that is not a call is left alone; a call that
/// cannot be read is reported, so it goes back to the model with the reason.
/// </summary>
public static partial class ToolCallRecovery
{
    /// <summary>Markers every reply is read with, whatever the template says.</summary>
    public static readonly IReadOnlyList<CallMarkers> Common = [new("<tool_call>", "</tool_call>")];
    public const string UnreadablePrefix = "Your tool call was written as text and could not be read: ";
    const string UnreadableBody = "the call inside the markers is neither JSON with name and arguments nor <function=…> with <parameter=…> blocks";
    const string FunctionOpen = "<function=", FunctionClose = "</function>", ParameterOpen = "<parameter=", ParameterClose = "</parameter>", Fence = "```";

    /// <summary>A call read from the text. Cut: the reply stopped inside it (docs/design/review-fixes.md §6).</summary>
    readonly record struct Found(string Name, string Arguments, bool Cut);
    /// <summary>The calls at one place of the reply, from the marker before them to where they end.</summary>
    readonly record struct Place(int At, int End, List<Found> Calls);

    /// <summary>Every call the text holds, what was wrong when it looked like a call that could not be read, and the words
    /// before the first call. <paramref name="lengthLimit"/>: the reply stopped at its length limit.
    /// <paramref name="definitions"/>: the offered tools as they were sent, which say what each parameter takes.</summary>
    public static (IReadOnlyList<AiToolCall> Calls, string? Problem, string Before) RecoverAll(string text, IReadOnlySet<string> tools, IReadOnlyList<CallMarkers>? markers = null, bool lengthLimit = false, JsonElement definitions = default)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000 || tools.Count == 0) return ([], null, text);
        var calls = new List<AiToolCall>();
        string? problem = null; int first = -1;
        // A call may write a file that holds another one, so the one around it is the call.
        var marked = Marked(text, tools, [.. markers ?? [], .. Common], lengthLimit, definitions);
        List<Place>? places = null;
        foreach (var found in new[] { marked, Blocks(text, tools, lengthLimit, definitions), Fenced(text, tools, lengthLimit), Whole(text, tools, lengthLimit) })
            if (found.Any(p => p.Calls.Any(c => tools.Contains(c.Name))) && (places == null || found[0].At < places[0].At && found[0].End > places[0].At)) places = found;
        foreach (var place in places ?? marked)
        {
            if (!place.Calls.Any(c => tools.Contains(c.Name)) && Example(text, place)) continue;
            // Nothing readable, or not even the tool's name arrived.
            if (place.Calls.Count == 0) problem ??= lengthLimit && place.End == text.Length ? CodeCutCallException.Words : UnreadablePrefix + UnreadableBody + Again;
            foreach (var call in place.Calls)
            {
                if (!tools.Contains(call.Name)) { problem ??= UnreadablePrefix + call.Name + " is not one of the offered tools" + Again; continue; }
                if (calls.Count == 0) first = place.At;
                calls.Add(new("recovered_" + Guid.NewGuid().ToString("N")[..8], call.Name, call.Arguments) { Cut = call.Cut });
            }
        }
        if (calls.Count > 32) return ([], "Your reply held more than 32 tool calls. Send at most 32 at a time.", text);
        return calls.Count > 0 ? (calls, null, OpeningAtEnd().Replace(text[..first], "").Trim()) : ([], problem, text);
    }
    const string Again = ". Call the tool again through the tool-call channel, or write it as JSON with name and arguments.";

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

    /// <summary>The calls behind the markers. A marker is one only when a call follows it (docs/design/review-fixes.md §11);
    /// an answer may mention it.</summary>
    static List<Place> Marked(string text, IReadOnlySet<string> tools, IReadOnlyList<CallMarkers> markers, bool lengthLimit, JsonElement definitions)
    {
        var found = new List<Place>();
        foreach (var marker in markers)
        {
            var values = new ValueEnds(text, marker, lengthLimit);
            for (int at = 0; at < text.Length && text.IndexOf(marker.Open, at, StringComparison.Ordinal) is var start and >= 0;)
            {
                at = start + marker.Open.Length;
                if (!CallFollows(text, at, tools, lengthLimit)) continue;
                var calls = ReadCalls(text, at, marker, values, lengthLimit, definitions, out int end);
                found.Add(new(start, end, calls)); at = end;
            }
            if (found.Count > 0) break;
        }
        return found;
    }

    /// <summary>Whether a call follows a marker: a "{" (alone or in a list), a &lt;function=…&gt; block, or the name of an
    /// offered tool where a call's name stands. Nothing after it is a call only when the reply stopped there.</summary>
    static bool CallFollows(string text, int at, IReadOnlySet<string> tools, bool lengthLimit)
    {
        at = Past(text, at);
        if (at < text.Length && text[at] == '[') at = Past(text, at + 1);
        if (at == text.Length) return lengthLimit;
        if (text[at] == '{' || Starts(text, at, FunctionOpen)) return true;
        if (Named().Match(text, at) is { Success: true } named)
        {
            var name = named.Groups["name"].Value;
            if (tools.Contains(name) || tools.Contains(name.Split(':')[0])) return true;
        }
        if (!lengthLimit || text.Length - at > 100) return false;
        var rest = text[at..].TrimEnd();
        return tools.Append(FunctionOpen).Any(begun => begun.StartsWith(rest, StringComparison.Ordinal));
    }

    /// <summary>The calls from a place on: JSON (one, or a list), &lt;function=…&gt; blocks, or a name followed by its JSON
    /// arguments. A file being written may hold the closing marker itself, so a call ends where it ends, not at the first
    /// marker in it.</summary>
    static List<Found> ReadCalls(string text, int from, CallMarkers? marker, ValueEnds values, bool lengthLimit, JsonElement definitions, out int end)
    {
        int at = Past(text, from);
        if (Starts(text, at, FunctionOpen)) return FunctionBlocks(text, at, marker, values, lengthLimit, definitions, out end);
        // "name {json}" or "name\n{json}"; DeepSeek writes "function<sep>name\n```json {…} ```".
        string? name = null;
        if (Named().Match(text, at) is { Success: true } named) { name = named.Groups["name"].Value; at = Past(text, at + named.Length); }
        if (at < text.Length && text[at] == '{' || name == null && at < text.Length && text[at] == '[')
        {
            var read = CodeWrittenJson.Read(text, at);
            if (read.State != CodeWritten.Unreadable)
            {
                end = read.End;
                return name != null ? [new(name, read.Json, !read.Runs(lengthLimit))] : JsonCalls(read, lengthLimit);
            }
        }
        end = MarkersEnd(text, from, marker);
        return name != null && at == text.Length && lengthLimit ? [new(name, "{}", true)] : [];
    }

    /// <summary>Where the markers end a call: the closing one, the next opening one, or the end of the reply.</summary>
    static int MarkersEnd(string text, int from, CallMarkers? marker)
    {
        int end = text.Length;
        if (marker?.Close is { } close && text.IndexOf(close, from, StringComparison.Ordinal) is var closing and >= 0) end = closing;
        if (marker != null && text.IndexOf(marker.Open, from, StringComparison.Ordinal) is var next and >= 0 && next < end) end = next;
        return end;
    }

    static List<Found> JsonCalls(CodeWrittenJson read, bool lengthLimit)
    {
        var node = JsonNode.Parse(read.Json);
        var calls = node is JsonArray list ? list.ToArray() : [node];
        var found = new List<Found>();
        for (int i = 0; i < calls.Length; i++)
        {
            // Only the last call of a list can be the one the reply stopped inside of, and only when it was still open.
            bool cut = i == calls.Length - 1 && !read.Runs(lengthLimit) && (node is not JsonArray || read.Open > 1);
            if (calls[i] is JsonObject one && Call(one, lengthLimit) is { } call) found.Add(cut ? call with { Cut = true } : call);
        }
        return found;
    }

    /// <summary>{"name": …, "arguments": {…}}, the OpenAI shape {"function": {…}}, or "parameters" for the arguments.</summary>
    static Found? Call(JsonObject root, bool lengthLimit)
    {
        try
        {
            var inner = root["function"] as JsonObject ?? root;
            var name = (inner["name"] ?? inner["tool"]) is JsonValue value && value.TryGetValue<string>(out var n) ? n : null;
            if (name == null) return null;
            var raw = inner["arguments"] ?? inner["parameters"];
            if (raw == null) return new(name, "{}", false);
            if (raw is JsonValue text && text.TryGetValue<string>(out var written)) return CodeWrittenJson.Arguments(written, lengthLimit) is { } read ? new(name, read.Json, read.Cut) : null;
            return raw is JsonObject arguments ? new(name, arguments.ToJsonString(CodeProtocol.ModelJson), false) : null;
        }
        catch (ArgumentException) { return null; } // The same field twice.
    }

    /// <summary>&lt;function=name&gt;&lt;parameter=key&gt;value&lt;/parameter&gt;…&lt;/function&gt; blocks (Qwen3 Coder and others). A value without
    /// its closing tag is unfinished, so its call is too.</summary>
    static List<Found> FunctionBlocks(string text, int at, CallMarkers? marker, ValueEnds values, bool lengthLimit, JsonElement definitions, out int end)
    {
        var found = new List<Found>();
        int Next(string what, int from) => text.IndexOf(what, from, StringComparison.Ordinal) is var next and >= 0 ? next : text.Length;
        while (Function().Match(text, at) is { Success: true } function)
        {
            at += function.Length;
            var arguments = new JsonObject(); bool unfinished = false; var tool = function.Groups[1].Value;
            int close = Next(FunctionClose, at), stop = MarkersEnd(text, at, marker);
            while (Next(ParameterOpen, at) is var parameter && parameter < close && parameter < stop)
            {
                int value = Next(">", parameter) + 1, ends = value > text.Length ? text.Length : values.Of(value);
                if (ends == text.Length) { unfinished = true; break; }
                var key = text[(parameter + ParameterOpen.Length)..(value - 1)];
                arguments[key] = Value(text[value..ends], IsText(definitions, tool, key));
                // The value may hold the closing tags as text; the ones that count come after it.
                at = ends + ParameterClose.Length;
                if (close < at) close = Next(FunctionClose, at);
                if (stop < at) stop = MarkersEnd(text, at, marker);
            }
            // What stands after an unfinished value belongs to it, also when it looks like the call's end or another call.
            bool closed = !unfinished && close < stop;
            at = unfinished ? text.Length : closed ? close + FunctionClose.Length : stop;
            found.Add(new(tool, arguments.ToJsonString(CodeProtocol.ModelJson), unfinished || !closed && lengthLimit));
            // Another block before the closing marker.
            if (marker != null && Next(FunctionOpen, at) is var another && another < MarkersEnd(text, at, marker)) at = another;
        }
        end = found.Count > 0 ? at : MarkersEnd(text, at, marker);
        return found;
    }
    /// <summary>Where the values of a reply end. Each tag is looked at once, from the last to the first, because where a value
    /// ends depends on the tags after it. So a reply full of them is still read in one pass.</summary>
    sealed class ValueEnds(string text, CallMarkers? marker, bool lengthLimit)
    {
        /// <summary>The places of the &lt;parameter=…&gt; and &lt;/parameter&gt; tags, and where a value that is still open at each of
        /// them ends; -1 for nowhere.</summary>
        readonly List<int> tags = []; int[]? ends;

        /// <summary>Where the value that starts at a place ends: at the closing tag after which the call goes on, with its next
        /// parameter or its own end, or after which the reply ends. The value may hold other ones: a project's XML, or an example
        /// of a call, whose parameters have closing tags of their own. When none is like that, the first one ends it, or in a
        /// reply that stopped at its length limit none does.</summary>
        public int Of(int from)
        {
            ends ??= Read();
            int tag = tags.BinarySearch(from), end = ends[tag < 0 ? ~tag : tag];
            if (end < 0 && !lengthLimit) end = text.IndexOf(ParameterClose, from, StringComparison.Ordinal);
            return end < 0 ? text.Length : end;
        }
        int[] Read()
        {
            foreach (var tag in ParameterTag().EnumerateMatches(text)) tags.Add(tag.Index);
            var found = new int[tags.Count + 1]; found[^1] = -1;
            var closing = new Stack<int>();
            for (int tag = tags.Count - 1; tag >= 0; tag--)
                if (Starts(text, tags[tag], ParameterClose)) { closing.Push(tag); found[tag] = CallGoesOn(tags[tag] + ParameterClose.Length) ? tags[tag] : found[tag + 1]; }
                // A tag that opens inside a value has a closing tag of its own, which ends only that.
                else found[tag] = closing.TryPop(out int own) ? found[own + 1] : -1;
            return found;
        }
        /// <summary>Whether what stands after a value is the next part of a call, or the end of the reply.</summary>
        bool CallGoesOn(int at)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
            return at == text.Length || new[] { ParameterOpen, FunctionClose, FunctionOpen, marker?.Open, marker?.Close }.Any(next => next != null && Starts(text, at, next));
        }
    }
    /// <summary>A parameter's value, without the line breaks around it. For a parameter that is not text, one that reads as
    /// JSON (a number, true, a list) is that; anything else is text.</summary>
    static JsonNode? Value(string text, bool isText)
    {
        if (text.StartsWith('\n')) text = text[1..];
        if (text.EndsWith('\n')) text = text[..^1];
        if (isText) return JsonValue.Create(text);
        try { return JsonNode.Parse(text) is JsonValue value && value.GetValueKind() == JsonValueKind.String ? JsonValue.Create(text) : JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }
    /// <summary>Whether a parameter of an offered tool takes text.</summary>
    static bool IsText(JsonElement definitions, string tool, string parameter) => definitions.ValueKind == JsonValueKind.Array && definitions.EnumerateArray().Any(offered =>
        offered.TryGetProperty("function", out var function) && function.TryGetProperty("name", out var name) && name.ValueEquals(tool)
        && function.TryGetProperty("parameters", out var takes) && takes.ValueKind == JsonValueKind.Object && takes.TryGetProperty("properties", out var fields) && fields.ValueKind == JsonValueKind.Object
        && fields.TryGetProperty(parameter, out var field) && field.ValueKind == JsonValueKind.Object && field.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("string"));

    /// <summary>&lt;function=…&gt; blocks without markers. Without them, only calls to offered tools count.</summary>
    static List<Place> Blocks(string text, IReadOnlySet<string> tools, bool lengthLimit, JsonElement definitions)
    {
        var found = new List<Place>(); var values = new ValueEnds(text, null, lengthLimit);
        for (int at = 0; text.IndexOf(FunctionOpen, at, StringComparison.Ordinal) is var start and >= 0;)
        {
            var calls = FunctionBlocks(text, start, null, values, lengthLimit, definitions, out int end);
            at = calls.Count > 0 ? end : start + FunctionOpen.Length;
            // The bare tag in a sentence has neither parameters nor an end.
            bool written = calls.Count > 0 && (text.IndexOf(ParameterOpen, start, end - start, StringComparison.Ordinal) >= 0 || text.IndexOf(FunctionClose, start, end - start, StringComparison.Ordinal) >= 0 || calls[^1].Cut);
            if (written && calls.Where(c => tools.Contains(c.Name)).ToList() is { Count: > 0 } offered) found.Add(new(start, end, offered));
        }
        return found;
    }
    /// <summary>The first code block that holds a call.</summary>
    static List<Place> Fenced(string text, IReadOnlySet<string> tools, bool lengthLimit)
    {
        for (int at = 0; text.IndexOf(Fence, at, StringComparison.Ordinal) is var start and >= 0;)
        {
            if (Json(text, start, Past(text, start), tools, lengthLimit) is { } place) return [place];
            at = text.IndexOf(Fence, start + Fence.Length, StringComparison.Ordinal) is var close and >= 0 ? close + Fence.Length : text.Length;
        }
        return [];
    }
    /// <summary>The whole reply as one JSON object.</summary>
    static List<Place> Whole(string text, IReadOnlySet<string> tools, bool lengthLimit)
    {
        int at = text.Length - text.AsSpan().TrimStart().Length;
        return at < text.Length && text[at] == '{' && Json(text, at, at, tools, lengthLimit) is { } reply && text.AsSpan(reply.End).Trim() is var after && (after.Length == 0 || after[^1] == '}') ? [reply] : [];
    }
    static Place? Json(string text, int start, int at, IReadOnlySet<string> tools, bool lengthLimit)
    {
        if (at >= text.Length || text[at] is not ('{' or '[')) return null;
        var read = CodeWrittenJson.Read(text, at);
        if (read.State == CodeWritten.Unreadable) return null;
        return JsonCalls(read, lengthLimit).Where(c => tools.Contains(c.Name)).ToList() is { Count: > 0 } offered ? new(start, read.End, offered) : null;
    }

    /// <summary>What stands in a code block of an answer that goes on after it is an example, unless it calls an offered tool.</summary>
    static bool Example(string text, Place place)
    {
        bool inside = false;
        for (int at = 0; text.IndexOf(Fence, at, StringComparison.Ordinal) is var fence and >= 0 && fence < place.At; at = fence + Fence.Length) inside = !inside;
        return inside && text.IndexOf(Fence, place.End, StringComparison.Ordinal) is var close and >= 0 && text.AsSpan(close + Fence.Length).Trim().Length > 0;
    }

    static bool Starts(string text, int at, string what) => string.CompareOrdinal(text, at, what, 0, what.Length) == 0;
    /// <summary>Past the spaces at a place, and a code fence with its language.</summary>
    static int Past(string text, int at)
    {
        void Spaces() { while (at < text.Length && char.IsWhiteSpace(text[at])) at++; }
        Spaces();
        if (!Starts(text, at, Fence)) return at;
        at += Fence.Length;
        while (at < text.Length && (char.IsAsciiLetter(text[at]) || text[at] == '_')) at++;
        Spaces();
        return at;
    }

    [GeneratedRegex(@"\G\s*<function=([A-Za-z0-9_.:-]+)>")] private static partial Regex Function();
    [GeneratedRegex("<parameter=|</parameter>")] private static partial Regex ParameterTag();
    /// <summary>A tool's name where a call has it: before its arguments, a tag, a line break or the end, not in a sentence.</summary>
    [GeneratedRegex(@"\G(?:(?:function)?\s*<[^<>]*sep[^<>]*>\s*|<invoke name=""|functions\.)?(?<name>[A-Za-z_][A-Za-z0-9_.:-]*)(?=[ \t]*(?:[\r\n{\[<(:""]|$))")] private static partial Regex Named();
    /// <summary>What opens a call right before it: a code fence, or the mark some templates put before the first of several.</summary>
    [GeneratedRegex(@"(?:```[A-Za-z_]*|<｜[^｜<>]*｜>)\s*$")] private static partial Regex OpeningAtEnd();
}
