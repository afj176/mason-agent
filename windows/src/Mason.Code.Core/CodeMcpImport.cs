using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>Taking over the servers a project's .mcp.json lists (docs/design/review-fixes.md §20): what each one needs comes
/// along, also its environment variables; what can't be taken over is named with the reason and stops no other server.</summary>
public static partial class CodeMcpNative
{
    /// <summary>One entry of the file: the server it describes, or why Mason can't take it over; and what the user should know about it.</summary>
    sealed record ProjectEntry(string Name, McpRegistration? Server, string Reason = "", string[]? Notes = null);

    /// <summary>The entries of a project's .mcp.json (Claude Code's format: {"mcpServers": {name: {command, args, env} or
    /// {url, headers}}}), or why the file gives none.</summary>
    static (List<ProjectEntry> Entries, string Problem) ProjectEntries(string project)
    {
        var file = Path.Combine(project, ".mcp.json");
        try
        {
            if (!File.Exists(file)) return ([], "This project has no .mcp.json.");
            if (new FileInfo(file).Length > 262144) return ([], "This project's .mcp.json is larger than 256 KiB.");
            var root = JsonNode.Parse(File.ReadAllText(file), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (root is not JsonObject { } top || top["mcpServers"] is not JsonObject { Count: > 0 } listed) return ([], "This project's .mcp.json lists no servers.");
            return (listed.Select(entry => Entry(entry.Key, entry.Value, project)).ToList(), "");
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return ([], "This project's .mcp.json can't be read."); }
    }

    static ProjectEntry Entry(string name, JsonNode? node, string project)
    {
        ProjectEntry No(string reason) => new(name, null, reason);
        // Numbers, true and false are taken as they are written.
        static string? Text(JsonNode? value) => value is not JsonValue given ? null : given.TryGetValue<string>(out var text) ? text : given.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? given.ToJsonString() : null;
        static string? NotText(JsonObject? values) => values?.Where(v => Text(v.Value) == null).Select(v => v.Key).FirstOrDefault();
        static Dictionary<string, string>? Values(JsonObject? values) => values is { Count: > 0 } ? values.ToDictionary(v => v.Key, v => Text(v.Value)!) : null;
        if (node is not JsonObject entry) return No("it doesn't describe a server");
        string? url = Text(entry["url"]), command = Text(entry["command"]), type = Text(entry["type"]);
        if (url == null && command == null) return No("it names no program and no address");
        if (type != null && type.ToLowerInvariant().Replace("-", "").Replace("_", "") is not ("stdio" or "http" or "streamablehttp")) return No("Mason doesn't know its connection type, " + type);
        string[] used = url != null ? ["type", "url", "headers"] : ["type", "command", "args", "env"];
        var notes = new List<string>();
        if (entry.Where(p => !used.Contains(p.Key) && p.Value != null).Select(p => p.Key).ToArray() is { Length: > 0 } unused) notes.Add("Mason doesn't use these settings of " + name + ": " + string.Join(", ", unused) + ".");
        if (url != null)
        {
            var headers = entry["headers"] as JsonObject;
            return NotText(headers) is { } odd ? No("the value of " + odd + " is not text") : new(name, new(name, url, [], Headers: Values(headers)), Notes: [.. notes]);
        }
        var variables = entry["env"] as JsonObject; var arguments = (entry["args"] as JsonArray ?? []).Select(Text).ToArray();
        if (NotText(variables) is { } wrong) return No("the value of " + wrong + " is not text");
        if (arguments.Contains(null)) return No("one of its arguments is not text");
        // A bare program name is found on PATH, so the registration holds its full path.
        if (CodeMcpEnvironment.References(command!).Length == 0)
        {
            if (!Path.IsPathFullyQualified(command!) && command!.IndexOfAny(['/', '\\']) >= 0 && File.Exists(Path.Combine(project, command)))
                return No(command + " is a program of this project, so add the server yourself with the program's full path");
            if (CodeMcpPrograms.Find(command!, project) is not { } program) return No(command + " was not found on this computer");
            command = program;
        }
        foreach (var argument in arguments)
            if (argument!.Length is > 0 and < 1000 && !Path.IsPathFullyQualified(argument) && argument.IndexOfAny(Path.GetInvalidPathChars()) < 0 && File.Exists(Path.Combine(project, argument)))
                notes.Add("The argument " + argument + " of " + name + " is a file in this project. Give its full path, or the server won't find it.");
        return new(name, new(name, "", [], command, arguments!, Env: Values(variables)), Notes: [.. notes]);
    }

    static List<McpRegistration> Registered(string home)
    {
        try { return CodeMcpRegistry.ReadAll(home); } catch (Exception e) when (e is IOException or JsonException) { return []; }
    }

    /// <summary>The project's .mcp.json servers that can be registered and are not yet, by name; empty when there are none.</summary>
    public static List<string> Importable(string project, string home)
    {
        var registered = Registered(home);
        return ProjectEntries(project).Entries.Where(e => e.Server != null && !registered.Any(r => r.Name.Equals(e.Name, StringComparison.OrdinalIgnoreCase))).Select(e => e.Name).ToList();
    }

    /// <summary>Registers the project's .mcp.json servers that are not registered yet, with no tools allowed until the user
    /// chooses. Returns what was done, for the user: also the names of the values that came along, never the values.</summary>
    public static string ImportProject(string project, string home)
    {
        var (entries, problem) = ProjectEntries(project);
        if (problem.Length > 0) return problem;
        var registered = CodeMcpRegistry.ReadAll(home);
        var added = new List<McpRegistration>(); var skipped = new List<string>(); var notes = new List<string>();
        foreach (var entry in entries)
        {
            if (registered.Any(r => r.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase))) continue;
            var reason = entry.Reason;
            if (entry.Server is { } server)
                try { CodeMcp.Validate(server); if (registered.Count >= 16) reason = "Mason keeps at most 16 servers"; }
                catch (InvalidDataException error) { reason = error.Message.TrimEnd('.'); }
            if (reason.Length > 0) { skipped.Add(entry.Name + " (" + reason + ")"); continue; }
            registered.Add(entry.Server!); added.Add(entry.Server!); notes.AddRange(entry.Notes ?? []);
        }
        if (added.Count == 0 && skipped.Count == 0) return "Every server in .mcp.json is registered already.";
        var said = new List<string>();
        if (added.Count > 0)
        {
            CodeMcpRegistry.Save(home, registered);
            said.Add("Registered " + string.Join(", ", added.Select(s => s.Name)) + " from .mcp.json. No tools are allowed yet: choose them with /mcp allow NAME TOOL… in mason.");
            var values = added.SelectMany(s => (s.Env ?? []).Concat(s.Headers ?? [])).ToArray();
            var kept = values.Where(v => CodeMcpEnvironment.References(v.Value).Length == 0).Select(v => v.Key).Distinct().ToArray();
            var read = added.SelectMany(s => (s.Arguments ?? []).Append(s.Endpoint).Append(s.Executable ?? "")).Concat(values.Select(v => v.Value)).SelectMany(CodeMcpEnvironment.References).Distinct().ToArray();
            if (kept.Length > 0) said.Add("Also took over " + Names(kept) + ". " + (kept.Length == 1 ? "It is" : "They are") + " kept in Mason's data folder on this computer.");
            if (read.Length > 0) said.Add(Names(read) + (read.Length == 1 ? " is" : " are") + " read from your environment when the server starts.");
        }
        said.AddRange(notes);
        if (skipped.Count > 0) said.Add("Not registered: " + string.Join("; ", skipped));
        return string.Join("\n", said);
    }

    static string Names(string[] names) => names.Length == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1];
}
