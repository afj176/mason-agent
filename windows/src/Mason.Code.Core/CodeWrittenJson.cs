using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>What stood where a model wrote JSON.</summary>
public enum CodeWritten
{
    /// <summary>It is complete.</summary>
    Whole,
    /// <summary>Only closing brackets were missing; they were added.</summary>
    Closed,
    /// <summary>The reply stopped inside it. What was complete before that is kept.</summary>
    Cut,
    /// <summary>It is not JSON.</summary>
    Unreadable
}

/// <summary>
/// One JSON object or list a model wrote (docs/design/review-fixes.md §6 and §11). What reads as it stands is taken as it
/// stands. Otherwise only the space between values is repaired: a comma before a closing bracket is dropped and missing
/// closing brackets are added. What stands between quotes is never changed, and an unfinished piece of text is never
/// closed: that is half a file.
/// </summary>
/// <param name="Json">The value as JSON; for a cut one, its complete part.</param>
/// <param name="End">Where it ended in the text.</param>
/// <param name="Open">How many brackets were still open where it ended.</param>
public readonly record struct CodeWrittenJson(CodeWritten State, string Json, int End, int Open)
{
    /// <summary>Whether the call it holds may run. A reply that stopped at its length limit closed nothing itself, so a
    /// call that needed any completion was cut there.</summary>
    public bool Runs(bool lengthLimit) => State == CodeWritten.Whole || State == CodeWritten.Closed && !lengthLimit;

    /// <summary>The same JSON with every half of a character pair that stands alone (\ud83d without its \ude00) as �: such a
    /// half can't be read as text (docs/design/review-fixes.md §7). Nothing else changes, and the length stays the same.</summary>
    public static string Mended(string json)
    {
        if (!json.Contains("\\ud", StringComparison.OrdinalIgnoreCase)) return json;
        var mended = json.ToCharArray();
        for (int at = 0; at < json.Length; at++)
        {
            if (json[at] != '\\') continue;
            if (Unit(at) is not { } unit || !char.IsSurrogate(unit)) at++; // What follows a backslash belongs to it.
            else if (char.IsHighSurrogate(unit) && Unit(at + 6) is { } other && char.IsLowSurrogate(other)) at += 11;
            else { "\\ufffd".CopyTo(0, mended, at, 6); at += 5; }
        }
        return new(mended);

        char? Unit(int from) => from + 6 <= json.Length && json[from] == '\\' && json[from + 1] == 'u' &&
            ushort.TryParse(json.AsSpan(from + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var value) ? (char)value : null;
    }

    public static CodeWrittenJson Read(string text, int start = 0)
    {
        text = Mended(text);
        if (start >= text.Length || text[start] is not ('{' or '[')) return new(CodeWritten.Unreadable, "", start, 0);
        var written = new StringBuilder(); var open = new Stack<char>();
        // Where the text between quotes began, the comma nothing has followed yet, and the end of the last complete value.
        int quote = -1, comma = -1, complete = 0, at = start; bool escaped = false;
        for (; at < text.Length; at++)
        {
            char c = text[at];
            if (quote >= 0)
            {
                written.Append(c);
                if (escaped) escaped = false; else if (c == '\\') escaped = true; else if (c == '"') quote = -1;
                continue;
            }
            // Nothing else stands between JSON values: a closing marker or a code fence ends it, anything else is not JSON.
            if (!char.IsWhiteSpace(c) && !char.IsAsciiLetterOrDigit(c) && c is not ('{' or '}' or '[' or ']' or ':' or ',' or '"' or '-' or '+' or '.')) break;
            if (c is '}' or ']')
            {
                if (comma >= 0) written.Length = comma;
                written.Append(c); comma = -1; complete = written.Length;
                if (open.Count > 0) open.Pop();
                if (open.Count > 0) continue;
                at++;
                // Read as it was written when it can be, so nothing in it is rewritten.
                var own = text[start..at];
                if (Parses(own)) return new(CodeWritten.Whole, own, at, 0);
                return Parses(written.ToString()) ? new(CodeWritten.Whole, written.ToString(), at, 0) : new(CodeWritten.Unreadable, "", at, 0);
            }
            if (c is '{' or '[') { open.Push(c == '{' ? '}' : ']'); written.Append(c); comma = -1; complete = written.Length; continue; }
            if (c == ',') { complete = comma = written.Length; written.Append(c); continue; }
            if (c == '"') quote = written.Length;
            if (!char.IsWhiteSpace(c)) comma = -1;
            written.Append(c);
        }
        var closers = new string(open.ToArray());
        if (quote < 0 && (at == text.Length || text[at] is '<' or '`'))
        {
            var closed = (comma >= 0 ? written.ToString(0, comma) : written.ToString()) + closers;
            if (Parses(closed)) return new(CodeWritten.Closed, closed, at, open.Count);
        }
        // Stopped in the middle, unless it was not JSON up to there.
        if (at < text.Length && quote < 0 || !Begins(written.ToString(0, quote < 0 ? written.Length : quote))) return new(CodeWritten.Unreadable, "", at, open.Count);
        var part = written.ToString(0, complete) + closers;
        return new(CodeWritten.Cut, Parses(part) ? part : closers.Length > 0 && closers[^1] == ']' ? "[]" : "{}", at, open.Count);
    }

    internal static bool Parses(string json)
    {
        try { using var _ = JsonDocument.Parse(json); return true; }
        catch (JsonException) { return false; }
    }
    /// <summary>Whether the text is the beginning of a JSON value.</summary>
    static bool Begins(string json)
    {
        try { var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), isFinalBlock: false, default); while (reader.Read()) { } return true; }
        catch (JsonException) { return false; }
    }

    /// <summary>What a tool call's arguments say, and whether the reply stopped inside them. Null when they are not a JSON object.</summary>
    public static (string Json, bool Cut)? Arguments(string written, bool lengthLimit)
    {
        if (string.IsNullOrWhiteSpace(written)) return ("{}", false);
        int open = written.IndexOf('{');
        if (open < 0) return null;
        var read = Read(written, open);
        return read.State == CodeWritten.Unreadable ? null : (read.Json, !read.Runs(lengthLimit));
    }

    /// <summary>The calls of a fallback reply (harness-like-codex-claude.md §4) that stopped before it ended: the complete
    /// ones, then the one it stopped inside of. Null when the reply is whole or no call had begun.</summary>
    public static CodeAction? Calls(string reply, bool lengthLimit)
    {
        int start = reply.IndexOf('{');
        if (start < 0) return null;
        var read = Read(reply, start);
        if (read.State == CodeWritten.Unreadable || read.Runs(lengthLimit) || JsonNode.Parse(read.Json) is not JsonObject root) return null;
        var message = root["message"] is JsonValue said && said.TryGetValue<string>(out var words) ? words : "";
        var several = root["tools"] as JsonArray;
        var written = several?.ToArray() ?? (root["tool"] is JsonObject one ? [one] : []);
        // Still inside the last call when more is open than the reply itself and its list.
        bool inside = read.Open > (several == null ? 1 : 2);
        var calls = new List<CodeAction>();
        for (int i = 0; i < written.Length; i++)
        {
            bool cut = inside && i == written.Length - 1;
            var name = (written[i] as JsonObject)?["name"] is JsonValue given && given.TryGetValue<string>(out var called) ? called : null;
            // A final answer that was cut has nothing to run; the model is asked for it again.
            if (cut && name is null or "finish") break;
            if (!cut) { calls.Add(CodeProtocol.Parse(new JsonObject { ["version"] = 1, ["message"] = "", ["tool"] = written[i]?.DeepClone() }.ToJsonString())); continue; }
            using var arguments = JsonDocument.Parse(((written[i] as JsonObject)?["arguments"] as JsonObject)?.ToJsonString() ?? "{}");
            calls.Add(new("", name, arguments.RootElement.Clone()) { Unfinished = true });
        }
        if (calls.Count is 0 or > CodeProtocol.MaxCallsPerReply || calls.Count > 1 && calls.Any(c => c.Tool == null)) return null;
        return calls[0] with { Message = calls[0].Tool == null ? calls[0].Message : message, More = calls.Skip(1).ToArray() };
    }
}

/// <summary>A call the reply stopped inside of (docs/design/review-fixes.md §6): it is not run, and the model reads why.</summary>
public sealed class CodeCutCallException() : InvalidOperationException(Words)
{
    /// <summary>In Chat, which writes no files.</summary>
    public const string InChat = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts.";
    public const string Words = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts: for a long file, write the first part with write_file, then add the rest with edit_file.";
}
