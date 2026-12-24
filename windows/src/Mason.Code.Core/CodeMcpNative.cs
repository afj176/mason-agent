using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>docs/design/harness-parity.md §11 on Windows: each allowed MCP tool is a native function,
/// mcp__&lt;server&gt;__&lt;tool&gt;, with the server's own input schema; a stdio server is started for its schemas only once
/// the user let Mason start it; a project's .mcp.json is offered for import (CodeMcpImport.cs). Names and words follow linux/core/mcp.cpp.</summary>
public static partial class CodeMcpNative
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
    /// <summary>How tools are listed; checks replace it. A server that does not answer offers nothing.</summary>
    public static Func<McpRegistration, string, CancellationToken, Task<McpToolInfo[]>> Lister { get; set; } = (server, home, ct) => CodeMcpRegistry.Discover(server, ct, home, signIn: false);
    /// <summary>Forgets what servers listed, so the next request asks again.</summary>
    public static void Forget() { lock (known) known.Clear(); }

    /// <summary>How long a server that did not answer is left alone before it is asked again: npx may still have been downloading it.
    /// Checks shorten it.</summary>
    internal static TimeSpan AskedAgain { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Every tool one server offers, as it said before or says now.</summary>
    static async Task<McpToolInfo[]> ToolsOf(McpRegistration server, string home, CancellationToken ct)
    {
        var key = server.Name + "\x1f" + server.Endpoint + server.Executable + "\x1f" + string.Join("\x1f", server.Arguments ?? []) + CodeMcpEnvironment.Key(server);
        Known? before;
        lock (known) before = known.GetValueOrDefault(key);
        if (before != null && (before.Tools.Length > 0 || DateTimeOffset.UtcNow - before.At < AskedAgain)) return before.Tools;
        // Its full time is waited out once, so a server that hangs doesn't hold up a run again and again.
        var asked = before == null ? server : server with { TimeoutSeconds = Math.Min(server.Timeout.TotalSeconds, 2) };
        McpToolInfo[] tools;
        try { tools = await Lister(asked, home, ct); }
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
        try { servers = CodeMcp.Usable(home); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return []; }
        if (servers.Length == 0) return [];
        try { if (CodeProjectPolicy.Load(home, session.Workspace)?.DisabledTools.Contains("mcp_call", StringComparer.Ordinal) == true) return []; }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { }
        bool plan = session.Mode == "ask" || session.Permission == CodePermission.ReadOnly;
        // Asked side by side, so several slow ones take no longer than one. Stop ends the wait.
        servers = servers.Where(s => s.Tools.Length > 0 && StartApproved(s, home)).ToArray();
        var answers = await Task.WhenAll(servers.Select(s => Task.Run(() => ToolsOf(s, home, ct), ct))).WaitAsync(ct);
        var names = new List<string>(); int size = 0;
        foreach (var (server, tools) in servers.Zip(answers))
            foreach (var tool in tools)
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
        try { servers = CodeMcp.Usable(home); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { return null; }
        var current = servers.FirstOrDefault(s => s.Name == found.Server.Name);
        return current != null && current.Tools.Contains(found.Tool.Name, StringComparer.Ordinal) && StartApproved(current, home) ? (current, found.Tool) : null;
    }

    // Whether the user already let Mason start this stdio server, as it is registered now (name, program, arguments and variables).
    static string StartedFile(string home) => Path.Combine(home, "mcp-started.json");
    static string StartKey(McpRegistration server)
    {
        ulong hash = 1469598103934665603UL;
        foreach (var b in Encoding.UTF8.GetBytes(server.Executable + string.Concat((server.Arguments ?? []).Select(a => "\x1f" + a)) + CodeMcpEnvironment.Key(server))) { hash ^= b; hash *= 1099511628211UL; }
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
        var saved = CodeSavedFile.ReadOrPutAside<JsonObject>(StartedFile(home)) ?? new JsonObject();
        saved[server.Name] = StartKey(server);
        ModelRecords.WriteAtomic(StartedFile(home), saved.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
