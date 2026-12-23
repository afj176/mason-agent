namespace Mason.Code;

public enum CodeToolRowKind { BuiltIn, Skill, Connector }

/// <summary>One row of the Tools popover. <see cref="Id"/> is the short id /tools prints and matches; <see cref="Tools"/>
/// lists the built-in tools a built-in row switches. <see cref="Locked"/> rows are shown off and cannot be switched from
/// the popover, but nothing stored changes: the lock comes from the session's Access choices.</summary>
public sealed record CodeToolRow(CodeToolRowKind Kind, string Id, string Name, string Detail, bool On, bool AlwaysOn = false, bool Locked = false, string[]? Tools = null)
{
    /// <summary>Counted in the chip: on, or always on, and not locked off.</summary>
    public bool EffectivelyOn => (On || AlwaysOn) && !Locked;
}

/// <summary>A heading and its rows, in popover order. <see cref="Problem"/> says which file could not be read for it.</summary>
public sealed record CodeToolGroup(string Title, IReadOnlyList<CodeToolRow> Rows, string? Problem = null);

/// <summary>What /tools asked for. Verb is list, on, off or add; Target is the row (on/off) or the kind to add.</summary>
public sealed record CodeToolsRequest(string Verb, string? Target, string Argument);

/// <summary>
/// "What Mason can use": the Tools popover, /tools in the CLI and /tools in the app's request box. Rows are built-in tool
/// groups, skills and MCP connectors, switched per project through the same policy, skill and MCP functions Settings uses.
/// </summary>
public static class CodeToolRows
{
    sealed record BuiltIn(string Id, string Name, string? Detail, Func<CodeToolInfo, bool> Member);

    static readonly string[] CommandTools = ["run_command", "run_shell", "run_workflow"];

    /// <summary>The built-in rows, in catalogue order. The catalogue's core group is split into files and commands, the
    /// jobs group joins commands, and open_preview joins the browser row, so each spec row holds the tools it names.</summary>
    static readonly BuiltIn[] Rows =
    [
        new("files", "Files and search", "Read, list and search this project", t => t.Group == "core" && !CommandTools.Contains(t.Name) && t.Name != "open_preview"),
        new("commands", "Run commands", null, t => CommandTools.Contains(t.Name) || t.Group == "jobs"),
        new("code", "Code", "Definitions, references and Git status", t => t.Group == "code"),
        new("documentation", "Docs", "Look up registered documentation", t => t.Group == "docs"),
        new("workflows", "Workflows", "Read the project's skills", t => t.Group == "workflows" && !CommandTools.Contains(t.Name)),
        new("browser", "Browser preview", "Open and check pages of your app", t => t.Group == "browser" || t.Name == "open_preview"),
        new("computer", "Computer use", "See and use apps you allow", t => t.Group == "computer"),
        new("mcp", "MCP", "List and call your connectors' allowed tools", t => t.Group == "mcp"),
        new("web", "Web search and pages", null, t => t.Group == "web"),
    ];

    public const string BuiltInTitle = "Built in", SkillsTitle = "Skills", ConnectorsTitle = "Connectors · MCP";

    /// <summary>Every group with its rows for a project and a session's access. When a file can't be read, its group says so.</summary>
    public static IReadOnlyList<CodeToolGroup> Groups(string root, string workspace, CodePermission access, CodeNetworkMode internet)
    {
        HashSet<string> off; string? policy = null, unlisted = null;
        try { off = CodeProjectPolicy.Off(CodeProjectPolicy.Load(root, workspace)?.DisabledTools ?? []); }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException) { off = new(StringComparer.Ordinal); policy = e.Message; }
        var builtIn = new List<CodeToolRow>();
        foreach (var row in Rows)
        {
            var tools = CodeToolCatalog.All.Where(row.Member).ToArray();
            if (tools.Length == 0) continue;
            bool always = tools.All(t => t.AlwaysOn);
            bool on = always || tools.Any(t => !t.AlwaysOn && !off.Contains(t.Name));
            string detail = row.Detail ?? "";
            bool locked = false;
            if (row.Id == "commands")
            {
                locked = access == CodePermission.ReadOnly;
                detail = access == CodePermission.ReadOnly ? "Off in Plan" : "Asks before each run";
            }
            else if (row.Id == "web")
            {
                locked = internet == CodeNetworkMode.Off;
                detail = locked ? "Off while Internet is off" : "Asks before each new site";
            }
            builtIn.Add(new(CodeToolRowKind.BuiltIn, row.Id, row.Name, detail, on, always, locked, tools.Select(t => t.Name).ToArray()));
        }
        var skills = new List<CodeToolRow>();
        try
        {
            foreach (var skill in CodeSkills.List(root, workspace).Where(s => !s.Hidden))
                skills.Add(new(CodeToolRowKind.Skill, skill.Name, skill.Name, skill.Path == null ? "Your skill" : "Project skill", skill.Enabled));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException) { unlisted = e.Message; }
        return [new(BuiltInTitle, builtIn, policy), new(SkillsTitle, skills, unlisted), Connectors(root)];
    }

    public static IReadOnlyList<CodeToolGroup> Groups(string root, CodeSession session) =>
        Groups(root, session.Workspace, CodeAccess.EffectivePermission(session), CodeAccess.EffectiveInternet(session));

    /// <summary>The MCP rows: one per registered server, from the profile's own list.</summary>
    static CodeToolGroup Connectors(string root)
    {
        try { return new(ConnectorsTitle, CodeMcpRegistry.ReadAll(root).Select(s => new CodeToolRow(CodeToolRowKind.Connector, s.Name, s.Name, ConnectorDetail(s), s.Enabled)).ToList()); }
        catch (IOException e) { return new(ConnectorsTitle, [], e.Message); }
    }

    /// <summary>"Local program · 3 tools", "HTTP on this computer" or "HTTPS on docs.example.com"; the count is left out until tools have been chosen.</summary>
    public static string ConnectorDetail(McpRegistration server) =>
        (server.Executable != null ? "Local program" : CodeMcp.RemoteHost(server) is { Length: > 0 } host ? "HTTPS on " + host : "HTTP on this computer") + (server.Tools.Length > 0 ? " · " + server.Tools.Length + " tool" + (server.Tools.Length == 1 ? "" : "s") : "");

    /// <summary>How many rows are effectively on: the chip's count.</summary>
    public static int CountOn(IEnumerable<CodeToolGroup> groups) => groups.Sum(g => g.Rows.Count(r => r.EffectivelyOn));

    /// <summary>A row by short id or display name, ignoring case; built-in rows first, then skills, then connectors.</summary>
    public static CodeToolRow? Find(IEnumerable<CodeToolGroup> groups, string name)
    {
        var all = groups.SelectMany(g => g.Rows).ToArray();
        name = name.Trim();
        return all.FirstOrDefault(r => r.Id.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Switches a row with the function Settings uses for it: the project policy for built-in tools (every tool in
    /// the row at once), the project's skill list, or the MCP server's own switch.</summary>
    public static void Switch(string root, string workspace, CodeToolRow row, bool on)
    {
        switch (row.Kind)
        {
            case CodeToolRowKind.BuiltIn:
                if (row.AlwaysOn) throw new InvalidOperationException(row.Name + " is always on: Mason cannot work without it.");
                var names = (row.Tools ?? []).Where(t => CodeToolCatalog.Find(t)?.AlwaysOn != true).ToArray();
                CodeProjectPolicy.Edit(root, workspace, p => p with
                {
                    DisabledTools = on ? p.DisabledTools.Where(t => !names.Any(n => CodeSchema.Canonical(n) == CodeSchema.Canonical(t))).ToArray() : CodeProjectPolicy.Canonical(p.DisabledTools.Concat(names))
                });
                break;
            case CodeToolRowKind.Skill:
                CodeSkills.Switch(root, workspace, row.Id, on);
                break;
            case CodeToolRowKind.Connector:
                var all = CodeMcpRegistry.ReadAll(root);
                var at = all.FindIndex(s => s.Name == row.Id);
                if (at < 0) throw new ArgumentException("No MCP server named " + row.Id + ".");
                all[at] = all[at] with { Enabled = on };
                CodeMcpRegistry.Save(root, all);
                break;
        }
    }

    /// <summary>The kinds /tools add offers, with one line each.</summary>
    public static readonly (string Kind, string Line)[] AddKinds =
    [
        ("skill", "Instructions for recurring work (runs /skills new)"),
        ("connector", "A tool server (MCP) on this computer (runs /mcp add)"),
        ("extension", "A bundle of skills and connectors (runs /bundle install)"),
        ("language", "Precise code navigation for a language (runs /languages install)"),
    ];

    public const string Usage = "Use /tools, /tools on NAME, /tools off NAME, or /tools add [skill|connector|extension|language].";

    /// <summary>Reads the words after /tools. Unknown words throw ArgumentException with the usage.</summary>
    public static CodeToolsRequest Parse(string rest)
    {
        var trimmed = rest.Trim();
        if (trimmed.Length == 0) return new("list", null, "");
        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var verb = parts[0].ToLowerInvariant(); var tail = parts.Length > 1 ? parts[1] : "";
        switch (verb)
        {
            case "on" or "off":
                if (tail.Length == 0) throw new ArgumentException("Use /tools " + verb + " NAME. /tools lists the names.");
                return new(verb, tail, "");
            case "add":
                if (tail.Length == 0) return new("add", null, "");
                var words = tail.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var kind = words[0].ToLowerInvariant() switch
                {
                    "skill" or "skills" => "skill", "connector" or "connectors" or "mcp" => "connector",
                    "extension" or "extensions" or "bundle" => "extension", "language" or "languages" => "language",
                    _ => throw new ArgumentException("Use /tools add skill, connector, extension or language.")
                };
                return new("add", kind, words.Length > 1 ? words[1] : "");
            default:
                throw new ArgumentException(Usage);
        }
    }

    /// <summary>/tools with no words: the popover as text.</summary>
    public static string Render(IReadOnlyList<CodeToolGroup> groups)
    {
        var lines = new List<string> { "What Mason can use · in this project · " + CountOn(groups) + " on" };
        int idWidth = Math.Clamp(groups.SelectMany(g => g.Rows).Select(r => r.Id.Length).DefaultIfEmpty(8).Max(), 8, 24);
        int nameWidth = Math.Clamp(groups.SelectMany(g => g.Rows).Select(r => r.Name.Length).DefaultIfEmpty(8).Max(), 8, 28);
        foreach (var group in groups)
        {
            lines.Add(group.Title.ToUpperInvariant());
            if (group.Problem != null) lines.Add("  " + group.Problem);
            else if (group.Rows.Count == 0) lines.Add("  None yet");
            foreach (var row in group.Rows)
                lines.Add("  " + (row.EffectivelyOn ? "●" : "○") + " " + Clip(row.Id, idWidth).PadRight(idWidth) + "  " + Clip(row.Name, nameWidth).PadRight(nameWidth) + "  " +
                          (row.AlwaysOn ? "Always on · " + row.Detail : row.Detail).Trim(' ', '·'));
        }
        lines.Add("/tools on NAME · /tools off NAME · /tools add");
        return string.Join("\n", lines);
    }

    static string Clip(string text, int width) => text.Length <= width ? text : text[..(width - 1)] + "…";

    /// <summary>/tools add with no kind: what can be added.</summary>
    public static string AddList() => "Add tools\n" + string.Join("\n", AddKinds.Select(k => "  " + k.Kind.PadRight(10) + "  " + k.Line)) + "\n/tools add skill · /tools add connector · /tools add extension · /tools add language";

    /// <summary>/tools on|off NAME: switches the row and says what it is now. A name that is no row but is a single
    /// built-in tool switches that tool, as /tools on|off did before rows.</summary>
    public static string SwitchCommand(string root, CodeSession session, string name, bool on)
    {
        var groups = Groups(root, session);
        if (Find(groups, name) is { } row)
        {
            Switch(root, session.Workspace, row, on);
            var now = Find(Groups(root, session), row.Id) ?? row;
            return row.Name + " is " + (on ? "on" : "off") + " in this project." + (now.Locked ? " " + now.Detail + "." : "");
        }
        if (CodeToolCatalog.Find(name) is { } tool)
        {
            CodeProjectPolicy.SwitchTool(root, session.Workspace, tool.Name, on);
            return tool.Name + " is " + (on ? "on" : "off") + " for this project.";
        }
        throw new ArgumentException("There is no tool named " + name + ". /tools lists them.");
    }
}
