using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>docs/design/harness-like-codex-claude.md §3: a call to an accepted-but-not-offered name runs exactly as the
/// offered tool would, and its step line shows the offered name. Mason rewrites the call before it is recorded:
/// read_lines → read_file, search_text → search_files, create_file and replace_file → write_file, apply_edits → edit_file,
/// run_shell → run_command, navigate_code, repository_map and inspect_symbol → find_symbol, check_page → browse_page.
/// apply_patch (a patch can add, move and delete files) and create_directory keep running as themselves; Canonical maps
/// them for rules and hooks.</summary>
public static class CodeToolAliases
{
    /// <summary>The call as the offered tool, or the same call when its name is offered already or it cannot be read.</summary>
    public static CodeAction Offered(CodeAction action)
    {
        if (action.Tool is not { } tool || action.Arguments.ValueKind != JsonValueKind.Object) return action;
        JsonObject a;
        try { a = JsonNode.Parse(action.Arguments.GetRawText()) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return action; }
        JsonObject? b = tool switch
        {
            "read_lines" => Rename(a, ("start", "offset"), ("count", "limit")),
            "search_text" => Rename(a, ("query", "pattern")),
            "create_file" or "replace_file" => a,
            "apply_edits" => a,
            "run_shell" => a,
            "navigate_code" => Navigate(a),
            "repository_map" => Rename(a, ("query", "name")).Also("kind", "definition"),
            "inspect_symbol" => Inspect(a),
            "check_page" => Rename(a, ("path", "url"), ("steps_json", "steps")),
            _ => null
        };
        if (b == null) return action;
        using var document = JsonDocument.Parse(b.ToJsonString());
        return action with { Tool = CodeSchema.Canonical(tool), Arguments = document.RootElement.Clone() };
    }

    static JsonObject Rename(JsonObject a, params (string From, string To)[] names)
    {
        var b = new JsonObject();
        foreach (var (key, value) in a)
        {
            var renamed = names.FirstOrDefault(n => n.From == key).To ?? key;
            if (!b.ContainsKey(renamed)) b[renamed] = value?.DeepClone();
        }
        return b;
    }
    static JsonObject Also(this JsonObject a, string key, string value) { if (!a.ContainsKey(key)) a[key] = value; return a; }

    /// <summary>navigate_code's plural modes are find_symbol's singular definition; the rest keep their word.</summary>
    static string Kind(JsonNode? mode) => (mode?.GetValueKind() == JsonValueKind.String ? mode.GetValue<string>() : "") switch
    {
        "definitions" => "definition", var other => other
    };
    static JsonObject Navigate(JsonObject a)
    {
        var b = Rename(a, ("symbol", "name"), ("mode", "kind"));
        if (b.ContainsKey("kind")) b["kind"] = Kind(a["mode"]);
        return b;
    }
    static JsonObject Inspect(JsonObject a)
    {
        var b = Rename(a, ("mode", "kind"));
        if (b.ContainsKey("kind")) b["kind"] = Kind(a["mode"]);
        return b;
    }
}
