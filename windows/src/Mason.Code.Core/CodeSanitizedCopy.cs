using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>The sanitized copy of a session (docs/design/review-fixes.md §12). It starts empty and takes over only what was
/// cleaned, so anything a session comes to hold later stays home until it is added here. What files held is left out; their
/// paths and how many lines it was stay. macOS SanitizedCopy.swift and Linux core/sanitized.cpp leave out the same.</summary>
public sealed class CodeSanitizedCopy
{
    public const string Workspace = "<workspace>";
    /// <summary>What an export says about itself, in the same words on every platform.</summary>
    public const string Sanitized = "The copy leaves out the project's path, likely secrets, pictures, and the text of files that Mason read or changed. What commands and searches showed stays, so look through the copy before you share it.";
    public const string Whole = "The file holds the whole conversation, with the text of files that Mason read or changed.";
    public const string PictureLeftOut = "[picture left out]";

    readonly string[][] roots;

    CodeSanitizedCopy(CodeSession session) => roots = new[] { session.Workspace, session.ListedUnder, session.Experiment?.Parent }
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(r => r.Length)
        .Select(r => r.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length > 1).ToArray();

    public static CodeSession Of(CodeSession session) => new CodeSanitizedCopy(session).Copy(session);

    CodeSession Copy(CodeSession from) => new()
    {
        Id = from.Id, Title = Text(from.Title), Workspace = Workspace, State = from.State, Detail = Text(from.Detail), Updated = from.Updated,
        Mode = from.Mode, Permission = from.Permission, Network = from.Network, Shell = from.Shell, Reasoning = from.Reasoning, Agent = from.Agent,
        ChangesMode = from.ChangesMode, AutomaticCompaction = from.AutomaticCompaction, ClearedResultsBefore = from.ClearedResultsBefore, DroppedThinkingBefore = from.DroppedThinkingBefore,
        PromptTokens = from.PromptTokens, ContextTokens = from.ContextTokens, Ending = from.Ending, Draft = Text(from.Draft),
        RepeatStop = from.RepeatStop is { } stop ? stop with { Subject = Text(stop.Subject) } : null,
        Verification = from.Verification is { } said ? Text(said) : null,
        SuggestedNote = from.SuggestedNote is { } note ? Text(note) : null,
        Ask = from.Ask is { } ask ? new CodeAsk { Kind = ask.Kind, Text = Text(ask.Text), Options = [.. ask.Options.Select(Text)], Recommended = ask.Recommended } : null,
        PlanSteps = from.PlanSteps?.Select(s => s with { Step = Text(s.Step) }).ToList(),
        Milestones = [.. from.Milestones.Select(m => m with { Title = Text(m.Title), Decision = Text(m.Decision), Receipt = null })],
        Messages = [.. from.Messages.Select(Message)],
        Activities = [.. from.Activities.Select(a => new CodeActivity
        {
            Id = a.Id, At = a.At, Tool = a.Tool, Authorization = Text(a.Authorization), State = a.State, ExitCode = a.ExitCode,
            Arguments = Arguments(a.Tool, a.Arguments), Result = Result(a.Tool, a.Result)
        })],
        Turns = [.. from.Turns.Select(Turn)],
        Caught = [.. from.Caught.Select(c => c with { Detail = Text(c.Detail) })],
        Changes = [.. from.Changes.Select(c => new CodeChange
        {
            Path = Text(c.Path), Before = c.Before is { } before ? LeftOut(before) : null, After = c.AfterMissing ? "" : LeftOut(c.After),
            AfterMissing = c.AfterMissing, Restored = c.Restored, Decision = c.Decision
        })]
    };

    CodeTurn Turn(CodeTurn from) => new()
    {
        Id = from.Id, Role = from.Role, Text = Text(from.Role == "user" ? from.Text : WithoutCall(from.Text)), MessageIndex = from.MessageIndex, FirstActivity = from.FirstActivity,
        FirstCaught = from.FirstCaught, ActivityCount = from.ActivityCount, PerformanceSummary = from.PerformanceSummary, Reasoning = Text(WithoutCall(from.Reasoning)),
        Steering = from.Steering?.Select(Text).ToList(), SteeringAt = from.SteeringAt, ThoughtSeconds = from.ThoughtSeconds, BuiltInSkills = from.BuiltInSkills,
        CommandPaths = from.CommandPaths?.Select(Text).ToArray(), CommitStart = null, Undone = from.Undone, UndoNumber = from.UndoNumber, Rewound = from.Rewound,
        Edits = [.. from.Edits.Select(e => new TurnEdit(Text(e.Path), e.Before is { } before ? LeftOut(before) : null, e.Bom, "", e.ExternalChange))]
    };

    CodeMessage Message(CodeMessage from) => new(from.Role, Content(from.Content) + (from.Images is { Count: > 0 } ? "\n" + PictureLeftOut : ""))
    {
        ReasoningContent = from.ReasoningContent is { } thought ? Text(WithoutCall(thought)) : null, Continues = from.Continues
    };

    /// <summary>Requests, calls and results are JSON in the conversation, each with its own place for what a file held.</summary>
    string Content(string text)
    {
        if (Parse(text, out var rest) is not JsonObject message) return Text(WithoutCall(text));
        try
        {
            var made = new JsonObject();
            var tool = Said(message, "tool_result");
            var beside = Beside(message);
            foreach (var (name, value) in message)
                made[name] = name == "references" ? Clean(value, null, file: true)
                    : name == "result" && tool != null ? Result(tool, value)
                    : name == "tool" && value is JsonObject call && Said(call, "name") is { } called
                        ? new JsonObject { ["name"] = called, ["arguments"] = Clean(call["arguments"], null, WritesFile(called)) }
                    : name == "message" && Said(message, name) is { } said ? Text(WithoutCall(said))
                    : Clean(value, Holds(name, beside), file: false);
            return made.ToJsonString(CodeProtocol.ModelJson) + (rest.Length > 0 ? Text(rest) : "");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return Text(WithoutCall(text)); }
    }

    /// <summary>Where a call that the model wrote as text can start.</summary>
    static readonly string[] CallMarks = ["<tool", "<function", "<|", "[TOOL_CALLS]", "```json", "```tool"];

    /// <summary>A model that writes its calls as text leaves the file it writes in its reply. From the first mark of such a
    /// call on, the reply is left out.</summary>
    string WithoutCall(string text)
    {
        int cut = text.AsSpan().TrimStart() is ['{', ..] ? 0 : text.Length;
        foreach (var mark in CallMarks) if (text.AsSpan(0, cut).IndexOf(mark, StringComparison.Ordinal) is >= 0 and var at) cut = at;
        for (int i = cut; i < text.Length;)
        {
            int from = i;
            while (i < text.Length && (char.IsAsciiLetter(text[i]) || text[i] == '_')) i++;
            if (i > from && WritesFile(text[from..i])) return text[..cut] + LeftOut(text[cut..]);
            if (i == from) i++;
        }
        return text;
    }

    string Arguments(string tool, string text)
    {
        try { if (Parse(text, out _) is { } arguments) return Clean(arguments, null, WritesFile(tool))!.ToJsonString(CodeProtocol.ModelJson); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        // A call that writes a file and cannot be read is all file text, as far as anyone can tell.
        return WritesFile(tool) && text.Length > 0 ? new JsonObject { ["content"] = LeftOut(text) }.ToJsonString() : Text(text);
    }

    string Result(string tool, string text)
    {
        try { if (Parse(text, out var rest) is { } result && rest.Trim().Length == 0) return Clean(result, null, ReadsFile(tool))!.ToJsonString(CodeProtocol.ModelJson); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        return Text(text);
    }
    JsonNode? Result(string tool, JsonNode? value) => value is JsonValue single && single.TryGetValue(out string? text) ? Result(tool, text) : Clean(value, null, ReadsFile(tool));

    static bool WritesFile(string tool) => CodeSchema.Canonical(tool) is "write_file" or "edit_file";
    static bool ReadsFile(string tool) => CodeSchema.Canonical(tool) is "read_file" or "open_file";
    static string? Said(JsonObject from, string name) => from[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    /// <summary>What the field called value holds when the one beside it says that it is a secret: API_KEY for {"name":
    /// "API_KEY", "value": "…"}.</summary>
    static string? Beside(JsonObject fields)
    {
        foreach (var (name, _) in fields) if (Said(fields, name) is { } text && CodeSecrets.NamesSecret(name, text)) return text;
        return null;
    }
    /// <summary>The name that says what a field holds: its own, or the one beside it.</summary>
    static string Holds(string name, string? beside) => beside != null && CodeSecrets.IsValue(name) && !CodeSecrets.Named(name) ? beside : name;

    /// <summary>Every text in <paramref name="node"/> cleaned. In a call or result that carries a file, everything but the
    /// file's name is what the file held.</summary>
    JsonNode? Clean(JsonNode? node, string? name, bool file)
    {
        switch (node)
        {
            case JsonObject fields:
                var made = new JsonObject();
                var beside = Beside(fields);
                foreach (var (key, value) in fields) made[Text(key)] = Clean(value, Holds(key, beside), file);
                return made;
            case JsonArray items:
                return new JsonArray([.. items.Select(item => Clean(item, name, file))]);
            case JsonValue value when value.TryGetValue(out string? text):
                if (text.Length == 0) return text;
                if (name != null && CodeSecrets.Named(name, text)) return CodeSecrets.Hidden;
                return file && !(name?.ToLowerInvariant() is "path" or "file_path" or "file" or "filename" or "directory" or "sha256" or "expected_sha256") ? LeftOut(text) : Text(text);
            case JsonValue value when name != null && value.GetValueKind() == JsonValueKind.Number && CodeSecrets.Named(name):
                return CodeSecrets.Hidden;
            default: return node?.DeepClone();
        }
    }

    /// <summary>The JSON value a text starts with, and what follows it; null when it does not start with one.</summary>
    static JsonNode? Parse(string text, out string rest)
    {
        rest = "";
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..]) return null;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 });
            var node = JsonNode.Parse(ref reader);
            rest = Encoding.UTF8.GetString(bytes, (int)reader.BytesConsumed, bytes.Length - (int)reader.BytesConsumed);
            return node;
        }
        catch (JsonException) { return null; }
    }

    // ---- text -----------------------------------------------------------------------------------------------------------

    string Text(string text) => text.Length == 0 ? text : CodeSecrets.Hide(WithoutPath(WithoutFileLines(text)));

    static string Lines(int count) => count == 1 ? "[1 line left out]" : "[" + count + " lines left out]";

    /// <summary>What stands where a file's text was. A patch keeps the lines that name its files.</summary>
    string LeftOut(string text)
    {
        if (!text.Contains("*** Begin Patch", StringComparison.Ordinal) && !text.Contains("*** Update File:", StringComparison.Ordinal))
            return text.Length == 0 ? "" : Lines(text.AsSpan().TrimEnd("\r\n").Count('\n') + 1);
        return Text(Runs(text, line => !line.StartsWith("*** ", StringComparison.Ordinal)));
    }

    /// <summary>Results show a file's lines with their numbers (12, a tab, the text); those lines are the file's.</summary>
    static string WithoutFileLines(string text) => !text.Contains('\t') ? text : Runs(text, line =>
    {
        line = line.TrimStart(' ');
        int digits = 0;
        while (digits < line.Length && char.IsAsciiDigit(line[digits])) digits++;
        return digits > 0 && digits < line.Length && line[digits] == '\t';
    });

    delegate bool LineTest(ReadOnlySpan<char> line);

    /// <summary>The text with each run of matching lines replaced by how many they were.</summary>
    static string Runs(string text, LineTest leave)
    {
        var made = new StringBuilder(); int run = 0, at = 0;
        while (at <= text.Length)
        {
            int end = text.IndexOf('\n', at); bool last = end < 0; if (last) end = text.Length;
            var line = text.AsSpan(at, end - at);
            if (leave(line.TrimEnd('\r'))) run++;
            else
            {
                if (run > 0) { made.Append(Lines(run)).Append('\n'); run = 0; }
                made.Append(line);
                if (!last) made.Append('\n');
            }
            at = end + 1;
        }
        if (run > 0) made.Append(Lines(run));
        return made.ToString();
    }

    /// <summary>The project's folder, written with either slash, with slashes doubled inside JSON, or as Git Bash and WSL write
    /// it (/d/projects/shop, /mnt/d/projects/shop).</summary>
    string WithoutPath(string text)
    {
        foreach (var parts in roots)
        {
            StringBuilder? made = null; int copied = 0;
            char first = char.ToLowerInvariant(parts[0][0]); bool drive = parts[0].Length == 2 && parts[0][1] == ':';
            for (int i = 0; i < text.Length; i++)
            {
                int from = i, at;
                if (drive && char.ToLowerInvariant(text[i]) == first && i + 1 < text.Length && text[i + 1] == ':') at = i + 2;
                else if (drive && text[i] == '/' && i + 2 < text.Length && char.ToLowerInvariant(text[i + 1]) == first && text[i + 2] == '/')
                {
                    at = i + 2;
                    if (i >= copied + 4 && string.CompareOrdinal(text, i - 4, "/mnt", 0, 4) == 0) from = i - 4;
                }
                else if (!drive && text[i] is '\\' or '/' && Part(text, Slashes(text, i), parts[0]) is > 0 and var server) at = server;
                else continue;
                foreach (var part in parts.AsSpan(1))
                {
                    int next = Slashes(text, at);
                    at = next > at ? Part(text, next, part) : 0;
                    if (at == 0) break;
                }
                if (at == 0) continue;
                (made ??= new StringBuilder(text.Length)).Append(text, copied, from - copied).Append(Workspace);
                copied = at; i = at - 1;
            }
            if (made != null) text = made.Append(text, copied, text.Length - copied).ToString();
        }
        return text;
    }

    static int Slashes(string text, int at) { int i = at; while (i < text.Length && i - at < 32 && text[i] is '\\' or '/') i++; return i; }

    /// <summary>Where one folder's name ends when it stands at <paramref name="at"/>, 0 when another one does. Letters may be
    /// written as \u00fc.</summary>
    static int Part(string text, int at, string name)
    {
        foreach (char wanted in name)
        {
            if (at >= text.Length) return 0;
            if (char.ToLowerInvariant(text[at]) == char.ToLowerInvariant(wanted)) { at++; continue; }
            // The backslash of \u00fc is already past when the name starts with that letter.
            int code = text[at] == '\\' ? Slashes(text, at) : at;
            if (code + 5 > text.Length || text[code] != 'u' || !ushort.TryParse(text.AsSpan(code + 1, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var letter) ||
                char.ToLowerInvariant((char)letter) != char.ToLowerInvariant(wanted)) return 0;
            at = code + 5;
        }
        return at;
    }
}
