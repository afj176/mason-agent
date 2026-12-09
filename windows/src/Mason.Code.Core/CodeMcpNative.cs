using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>docs/design/harness-parity.md §11 on Windows: each allowed MCP tool is a native function,
/// mcp__&lt;server&gt;__&lt;tool&gt;, with the server's own input schema; a stdio server is started for its schemas only once
/// the user let Mason start it; a project's .mcp.json is offered for import. Names and words follow linux/core/mcp.cpp.</summary>
public static class CodeMcpNative
{
    /// <summary>The most native MCP functions, and their total definition size, one request offers, so the built-in tools
    /// and the model server's limits (64 tools, 32,000 characters) still fit. The rest stay reachable with mcp_call.</summary>
    public const int MostTools = 16, MostCharacters = 9000;

    /// <summary>A native tool's name: mcp__&lt;server&gt;__&lt;tool&gt;, with characters a function name cannot hold turned into _.</summary>
    public static string NativeName(string server, string tool)
    {
        var name = new StringBuilder("mcp__" + server + "__" + tool);
        for (int i = 0; i < name.Length; i++) if (!char.IsAsciiLetterOrDigit(name[i]) && name[i] != '_' && name[i] != '-') name[i] = '_';
        return name.Length > 64 ? name.ToString(0, 64) : name.ToString();
    }

    sealed record Known(McpToolInfo[] Tools, DateTimeOffset At);
    static readonly Dictionary<string, Known> known = new(StringComparer.Ordinal);
    static readonly Dictionary<string, (McpRegistration Server, McpToolInfo Tool)> offered = new(StringComparer.Ordinal);
    /// <summary>How tools are listed; checks replace it. A server that does not answer offers nothing (asked again after a minute).</summary>
    public static Func<McpRegistration, string, CancellationToken, Task<McpToolInfo[]>> Lister { get; set; } = (server, home, ct) => CodeMcpRegistry.Discover(server, ct, home, signIn: false);
    /// <summary>Forgets what servers listed, so the next request asks again.</summary>
    public static void Forget() { lock (known) known.Clear(); }

    static async Task<McpToolInfo[]> ToolsOf(McpRegistration server, string home, CancellationToken ct)
    {
        var key = server.Name + "\x1f" + server.Endpoint + server.Executable + "\x1f" + string.Join("\x1f", server.Arguments ?? []);
        lock (known) if (known.TryGetValue(key, out var cached) && (cached.Tools.Length > 0 || DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(1))) return cached.Tools;
        McpToolInfo[] tools;
        try { tools = await Lister(server, home, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { tools = []; }
        lock (known) known[key] = new(tools, DateTimeOffset.UtcNow);
        return tools;
    }

    /// <summary>The native MCP functions for this step: the allowed tools of switched-on servers Mason may start, within the
    /// size budget. At Plan only tools that declare they only read (readOnlyHint) are offered; every call still asks.</summary>
    public static async Task<string[]> Offered(string home, CodeSession session, CancellationToken ct)
    {
        McpRegistration[] servers;
        try { servers = CodeMcp.Read(home); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return []; }
        if (servers.Length == 0) return [];
        try { if (CodeProjectPolicy.Load(home, session.Workspace)?.DisabledTools.Contains("mcp_call", StringComparer.Ordinal) == true) return []; }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { }
        bool plan = session.Mode == "ask" || session.Permission == CodePermission.ReadOnly;
        var names = new List<string>(); int size = 0;
        foreach (var server in servers.Where(s => s.Tools.Length > 0 && StartApproved(s, home)))
            foreach (var tool in await ToolsOf(server, home, ct))
            {
                if (!server.Tools.Contains(tool.Name, StringComparer.Ordinal) || plan && tool.ReadOnly != true) continue;
                var name = NativeName(server.Name, tool.Name);
                int cost = name.Length + Description(server, tool).Length + Schema(tool).GetRawText().Length + 80;
                if (names.Count >= MostTools || size + cost > MostCharacters) continue;
                size += cost; names.Add(name);
                lock (offered) offered[name] = (server, tool);
            }
        return [.. names];
    }

    static string Description(McpRegistration server, McpToolInfo tool)
    {
        var said = tool.Description.Length == 0 ? "A tool of the MCP server " + server.Name + "." : tool.Description.Length > 1000 ? tool.Description[..1000] : tool.Description;
        return said + " (MCP server " + server.Name + "; the user is asked first.)";
    }
    static JsonElement Schema(McpToolInfo tool)
    {
        var schema = tool.Schema is { ValueKind: JsonValueKind.Object } given ? JsonNode.Parse(given.GetRawText())!.AsObject() : new JsonObject();
        schema["type"] ??= "object";
        // The tool guide lists each function's fields, so every schema has properties, even an empty one.
        schema["properties"] ??= new JsonObject();
        return JsonSerializer.SerializeToElement(schema);
    }
    /// <summary>The definition pieces for an offered native function, or null when it is not one.</summary>
    public static (string Description, JsonElement Schema)? Definition(string name)
    {
        lock (offered) return offered.TryGetValue(name, out var found) ? (Description(found.Server, found.Tool), Schema(found.Tool)) : null;
    }
    /// <summary>The server and tool behind a native name, from the registrations as they are now; null when it is not
    /// one Mason may call now.</summary>
    public static (McpRegistration Server, McpToolInfo Tool)? Find(string name, string home)
    {
        (McpRegistration Server, McpToolInfo Tool) found;
        lock (offered) if (!offered.TryGetValue(name, out found)) return null;
        McpRegistration[] servers;
        try { servers = CodeMcp.Read(home); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { return null; }
        var current = servers.FirstOrDefault(s => s.Name == found.Server.Name);
        return current != null && current.Tools.Contains(found.Tool.Name, StringComparer.Ordinal) && StartApproved(current, home) ? (current, found.Tool) : null;
    }

    // Whether the user already let Mason start this stdio server, as it is registered now (name, program and arguments).
    static string StartedFile(string home) => Path.Combine(home, "mcp-started.json");
    static string StartKey(McpRegistration server)
    {
        ulong hash = 1469598103934665603UL;
        foreach (var b in Encoding.UTF8.GetBytes(server.Executable + string.Concat((server.Arguments ?? []).Select(a => "\x1f" + a)))) { hash ^= b; hash *= 1099511628211UL; }
        return hash.ToString("x16");
    }
    /// <summary>HTTP servers need no such approval; a changed command needs it again.</summary>
    public static bool StartApproved(McpRegistration server, string home)
    {
        if (server.Executable == null) return true;
        try { return File.Exists(StartedFile(home)) && JsonNode.Parse(File.ReadAllText(StartedFile(home))) is JsonObject saved && saved[server.Name]?.GetValue<string>() == StartKey(server); }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { return false; }
    }
    /// <summary>Remembers that the user let Mason start this stdio server.</summary>
    public static void RememberStart(McpRegistration server, string home)
    {
        if (server.Executable == null) return;
        JsonObject saved;
        try { saved = File.Exists(StartedFile(home)) && JsonNode.Parse(File.ReadAllText(StartedFile(home))) is JsonObject read ? read : new JsonObject(); }
        catch (Exception e) when (e is IOException or JsonException) { saved = new JsonObject(); }
        saved[server.Name] = StartKey(server);
        Directory.CreateDirectory(home);
        var temporary = StartedFile(home) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temporary, saved.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); File.Move(temporary, StartedFile(home), true);
    }

    /// <summary>The servers a project's .mcp.json lists (Claude Code's format: {"mcpServers": {name: {command, args} or
    /// {url, headers}}}), for the user to import. Nothing when there is none.</summary>
    public static List<McpRegistration> ProjectServers(string project)
    {
        var servers = new List<McpRegistration>();
        var file = Path.Combine(project, ".mcp.json");
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > 262144) return servers;
            if (JsonNode.Parse(File.ReadAllText(file), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject root || root["mcpServers"] is not JsonObject listed) return servers;
            foreach (var (name, node) in listed)
            {
                if (node is not JsonObject entry) continue;
                string? Text(string key) => entry[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                Dictionary<string, string>? headers = entry["headers"] is JsonObject h ? h.Where(p => p.Value is JsonValue v && v.TryGetValue<string>(out _)).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()) : null;
                if (Text("url") is { } url) servers.Add(new(name, url, [], Headers: headers is { Count: > 0 } ? headers : null));
                else if (Text("command") is { } command)
                {
                    // A bare program name is found on PATH (with its .exe), so the registration holds its full path.
                    if (!Path.IsPathFullyQualified(command) && command.IndexOfAny(['/', '\\']) < 0)
                        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                        {
                            try
                            {
                                var candidate = Path.Combine(folder.Trim('"'), command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? command : command + ".exe");
                                if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate)) { command = candidate; break; }
                            }
                            catch (ArgumentException) { }
                        }
                    var arguments = entry["args"] is JsonArray a ? a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToArray() : [];
                    servers.Add(new(name, "", [], command, arguments));
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        return servers;
    }

    /// <summary>The project's .mcp.json servers that are not registered yet, by name; empty when there are none.</summary>
    public static List<string> Importable(string project, string home)
    {
        List<McpRegistration> registered;
        try { registered = CodeMcpRegistry.ReadAll(home); } catch (Exception e) when (e is IOException or JsonException) { registered = []; }
        return ProjectServers(project).Where(s => !registered.Any(r => r.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase))).Select(s => s.Name).ToList();
    }

    /// <summary>Registers the project's .mcp.json servers that are not registered yet, with no tools allowed until the user
    /// chooses. Returns what was done, for the user.</summary>
    public static string ImportProject(string project, string home)
    {
        var registered = CodeMcpRegistry.ReadAll(home);
        var added = new List<string>(); var skipped = new List<string>();
        foreach (var server in ProjectServers(project))
        {
            if (registered.Any(r => r.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase))) continue;
            try { CodeMcp.Validate(server); }
            catch (InvalidDataException error) { skipped.Add(server.Name + " (" + error.Message + ")"); continue; }
            registered.Add(server); added.Add(server.Name);
        }
        if (added.Count == 0 && skipped.Count == 0) return "Every server in .mcp.json is registered already.";
        if (added.Count > 0) CodeMcpRegistry.Save(home, registered);
        var said = added.Count == 0 ? "" : "Registered " + string.Join(", ", added) + " from .mcp.json. No tools are allowed yet: choose them with /mcp allow NAME TOOL… in mason.";
        if (skipped.Count > 0) said += (said.Length == 0 ? "" : "\n") + "Not registered: " + string.Join("; ", skipped);
        return said;
    }
}
