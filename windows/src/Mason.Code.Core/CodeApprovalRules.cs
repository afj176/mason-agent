using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>A saved answer to an approval: this tool, for subjects starting with <see cref="Subject"/>, in one project.</summary>
public sealed record CodeApprovalRule(string Tool, string Subject, bool Allow, DateTimeOffset Created)
{
    public string Label => (Allow ? "Always allow " : "Always deny ") + Tool.Replace('_', ' ') + (Subject.Length == 0 ? " (any)" : " · " + Subject);
}

/// <summary>
/// Per-project approval rules stored in the Mason profile, outside the project. Rules are matched by tool and subject
/// prefix: the command line for commands, the relative path for edits, the server and tool for MCP. A deny rule
/// always wins over an allow rule. Rules only skip or refuse the prompt.
/// </summary>
public static class CodeApprovalRules
{
    const int MaxRules = 200;
    static string Key(string workspace) => CodeProtocol.Hash(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)).ToLowerInvariant()));
    static string Location(string host, string workspace) => Path.Combine(host, "approval-rules", Key(workspace) + ".json");

    public static IReadOnlyList<CodeApprovalRule> Load(string host, string workspace)
    {
        var path = Location(host, workspace);
        if (!File.Exists(path)) return [];
        // Rules for the retired Windows command sandbox (sandbox_write, sandbox_hide, sandbox_env, sandbox_local) are dropped.
        try { return (JsonSerializer.Deserialize<List<CodeApprovalRule>>(File.ReadAllText(path)) ?? []).Where(r => !(r.Tool ?? "").StartsWith("sandbox_", StringComparison.Ordinal)).ToList(); }
        catch (JsonException) { return []; }
    }

    public static void Save(string host, string workspace, IEnumerable<CodeApprovalRule> rules)
    {
        var list = rules.ToList();
        if (list.Count > MaxRules) throw new InvalidOperationException("A project can keep up to " + MaxRules + " approval rules.");
        if (list.Any(r => string.IsNullOrWhiteSpace(r.Tool) || r.Tool.Length > 64 || r.Subject.Length > 2000)) throw new ArgumentException("Invalid approval rule.");
        var path = Location(host, workspace);
        var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (Path.GetFullPath(path).StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Store approval rules outside the project.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(list));
        File.Move(temp, path, true);
    }

    public static void Add(string host, string workspace, CodeApprovalRule rule)
    {
        // A rule is kept under the tool's current name, and replaces one saved under an older name for the same tool.
        rule = rule with { Tool = CodeSchema.Canonical(rule.Tool) };
        Save(host, workspace, Load(host, workspace).Where(r => !(CodeSchema.Canonical(r.Tool) == rule.Tool && r.Subject == rule.Subject)).Append(rule));
    }

    public static void Remove(string host, string workspace, CodeApprovalRule rule)
    {
        Save(host, workspace, Load(host, workspace).Where(r => !(r.Tool == rule.Tool && r.Subject == rule.Subject && r.Allow == rule.Allow)));
    }

    /// <summary>The rule that decides this request, deny first, or null when the user must be asked.</summary>
    public static CodeApprovalRule? Match(IReadOnlyList<CodeApprovalRule> rules, string tool, string subject)
    {
        if (IsCommand(tool)) return MatchCommand(rules, subject);
        bool Applies(CodeApprovalRule r) => (CodeSchema.Canonical(r.Tool) == CodeSchema.Canonical(tool) || r.Tool == "*") && subject.StartsWith(r.Subject, StringComparison.OrdinalIgnoreCase);
        return rules.FirstOrDefault(r => !r.Allow && Applies(r)) ?? rules.FirstOrDefault(r => r.Allow && Applies(r));
    }

    static bool IsCommand(string tool) => CodeSchema.Canonical(tool) is "run_command" or "run_shell";

    /// <summary>small-model-harness.md §3: a chained command runs without asking only when every part is allowed; any
    /// denied part denies it. A part with $( or a backtick always asks.</summary>
    static CodeApprovalRule? MatchCommand(IReadOnlyList<CodeApprovalRule> rules, string command)
    {
        var commandRules = rules.Where(r => r.Tool == "*" || IsCommand(r.Tool)).ToArray();
        var parts = CommandParts(command);
        if (parts == null) return commandRules.FirstOrDefault(r => !r.Allow && r.Subject.Length == 0);
        foreach (var part in parts)
            if (commandRules.FirstOrDefault(r => !r.Allow && PartMatches(r.Subject, part)) is { } denied) return denied;
        if (parts.Count == 0) return null;
        CodeApprovalRule? first = null;
        foreach (var part in parts)
        {
            var allowed = commandRules.FirstOrDefault(r => r.Allow && PartMatches(r.Subject, part));
            if (allowed == null) return null;
            first ??= allowed;
        }
        return first;
    }

    /// <summary>A rule matches a part when its words start the part's words: "dotnet build" matches
    /// "dotnet build -c Release" but not "dotnet buildx". The program is compared by name, so
    /// "C:\Program Files\dotnet\dotnet.exe build" is "dotnet build".</summary>
    static bool PartMatches(string rule, IReadOnlyList<string> part)
    {
        var words = Words(rule);
        if (words.Count == 0) return true;
        if (words.Count > part.Count) return false;
        for (int i = 0; i < words.Count; i++)
            if (!string.Equals(i == 0 ? Program(words[0]) : words[i], i == 0 ? Program(part[0]) : part[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    static string Program(string word)
    {
        var name = Path.GetFileName(word.Replace('/', '\\').TrimEnd('\\'));
        foreach (var ext in new[] { ".exe", ".cmd", ".bat", ".com", ".ps1" })
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return name[..^ext.Length];
        return name;
    }

    static bool IsChangeDirectory(IReadOnlyList<string> part) =>
        part.Count > 0 && Program(part[0]).ToLowerInvariant() is "cd" or "chdir" or "pushd" or "popd" or "set-location" or "sl";

    /// <summary>The command split into parts at &amp;&amp;, ||, ;, |, &amp; and line breaks outside quotes, each part as its
    /// words, with "cd DIR" parts dropped; null when the command has $( or a backtick.</summary>
    public static IReadOnlyList<IReadOnlyList<string>>? CommandParts(string command)
    {
        var parts = new List<IReadOnlyList<string>>();
        var current = new StringBuilder();
        char quote = '\0';
        void Close() { var words = Words(current.ToString()); current.Clear(); if (words.Count > 0 && !IsChangeDirectory(words)) parts.Add(words); }
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote == '\'') { if (c == '\'') quote = '\0'; current.Append(c); continue; }
            if (c == '`' || (c == '$' && i + 1 < command.Length && command[i + 1] == '(')) return null;
            if (quote == '"') { if (c == '"') quote = '\0'; current.Append(c); continue; }
            if (c is '"' or '\'') { quote = c; current.Append(c); continue; }
            if (c is ';' or '\n' or '\r') { Close(); continue; }
            if (c == '|') { Close(); if (i + 1 < command.Length && command[i + 1] == '|') i++; continue; }
            if (c == '&')
            {
                // 2>&1 and &> are redirections, not separators.
                bool redirect = (i > 0 && command[i - 1] is '>' or '<') || (i + 1 < command.Length && command[i + 1] == '>');
                if (redirect) { current.Append(c); continue; }
                Close(); if (i + 1 < command.Length && command[i + 1] == '&') i++; continue;
            }
            current.Append(c);
        }
        Close();
        return parts;
    }

    static List<string> Words(string text)
    {
        var words = new List<string>(); var current = new StringBuilder(); char quote = '\0';
        foreach (var c in text)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else current.Append(c); continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (char.IsWhiteSpace(c)) { if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); } continue; }
            current.Append(c);
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    /// <summary>The broadest sensible subject to offer for "always allow": the program and its first argument for a
    /// command ("git status", "npm test"), never a cd; the folder for an edit; the server and tool for MCP.</summary>
    public static string Suggest(string tool, string subject)
    {
        if (IsCommand(tool))
        {
            var part = (CommandParts(subject) ?? [Words(subject)]).FirstOrDefault(p => p.Count > 0 && !IsChangeDirectory(p));
            if (part == null) return subject.Trim();
            var program = Program(part[0]);
            return part.Count > 1 && !part[1].StartsWith('-') && !part[1].StartsWith('/') ? program + " " + part[1] : program;
        }
        if (tool is "edit_file" or "apply_edits" or "apply_patch" or "write_file" or "replace_file" or "create_file" or "create_directory")
        {
            var slash = subject.Replace('\\', '/').LastIndexOf('/');
            return slash > 0 ? subject[..(slash + 1)] : "";
        }
        return subject;
    }

    static IEnumerable<string> Tokens(string commandLine)
    {
        var current = new StringBuilder(); bool quoted = false;
        foreach (var c in commandLine)
        {
            if (c == '"') { quoted = !quoted; current.Append(c); continue; }
            if (char.IsWhiteSpace(c) && !quoted) { if (current.Length > 0) { yield return current.ToString(); current.Clear(); } continue; }
            current.Append(c);
        }
        if (current.Length > 0) yield return current.ToString();
    }
}
