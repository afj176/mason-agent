using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>A saved answer to an approval, in one project: this tool, for what <see cref="Subject"/> names.</summary>
public sealed record CodeApprovalRule(string Tool, string Subject, bool Allow, DateTimeOffset Created) : IJsonOnDeserialized
{
    // One that doesn't say what it is for can be the one that refuses, so it can't be passed over.
    void IJsonOnDeserialized.OnDeserialized() { if (string.IsNullOrWhiteSpace(Tool) || Subject == null) throw new JsonException("A rule without its tool or its subject."); }
    public string Label => (Allow ? "Always allow " : "Always deny ") + Tool.Replace('_', ' ') + (Subject.Length == 0 ? " (any" + (Idle ? ", no longer used)" : ")") : " · " + Subject);
    /// <summary>What the rule is for, as the list in the settings shows it.</summary>
    [JsonIgnore] public string Covers => Subject.Length == 0 ? Idle ? "Any, no longer used" : "Any" : CodeEditRules.IsEditTool(Tool) || Allow && !CodeCommandRules.IsCommandTool(Tool) ? Subject : "Starts with " + Subject;
    /// <summary>A rule that names nothing. It can refuse, but it no longer allows anything.</summary>
    [JsonIgnore] public bool Idle => Allow && Subject.Trim().Length == 0;
}

/// <summary>
/// Per-project approval rules stored in the Mason profile, outside the project. A rule for commands names the first words
/// of a command (<see cref="CodeCommandRules"/>), a rule for edits a file or folder (<see cref="CodeEditRules"/>), and the
/// others their whole subject, such as the server and tool for MCP. A deny rule always wins over an allow rule.
/// </summary>
public static class CodeApprovalRules
{
    const int MaxRules = 200;
    const string What = "This project's saved rules";
    /// <summary>The line of a run that names a file it can't read, the rules' or the workflows' (docs/design/review-fixes.md §1
    /// and §7), and what follows for the rules.</summary>
    public const string UnreadTool = "saved_rules_not_read", Unheld = "Rules that refuse don't apply until it is put right.";
    static string Key(string workspace) => CodeProtocol.Hash(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)).ToLowerInvariant()));
    /// <summary>The folder with every project's rules.</summary>
    public static string Folder(string host) => Path.Combine(host, "approval-rules");
    static string Location(string host, string workspace) => Path.Combine(Folder(host), Key(workspace) + ".json");

    /// <summary>The project's rules. When their file can't be read there are none, so none allows anything, and the problem
    /// names it.</summary>
    public static (IReadOnlyList<CodeApprovalRule> Rules, string? Problem) Read(string host, string workspace)
    {
        try { return (Current(CodeSavedFile.Read<List<CodeApprovalRule>>(Location(host, workspace), What)), null); }
        catch (IOException unread) { return ([], unread.Message); }
    }
    public static IReadOnlyList<CodeApprovalRule> Load(string host, string workspace) => Read(host, workspace).Rules;
    /// <summary>Rules for the retired Windows command sandbox (sandbox_write, sandbox_hide, sandbox_env, sandbox_local) are dropped.</summary>
    static List<CodeApprovalRule> Current(List<CodeApprovalRule>? saved) => (saved ?? []).Where(r => r != null && !r.Tool.StartsWith("sandbox_", StringComparison.Ordinal)).ToList();
    /// <summary>The rules before a change to them: rules that can't be read are not written over.</summary>
    internal static List<CodeApprovalRule> ToChange(string host, string workspace) => Current(CodeSavedFile.ToChange<List<CodeApprovalRule>>(Location(host, workspace), What));

    public static void Save(string host, string workspace, IEnumerable<CodeApprovalRule> rules)
    {
        var list = rules.ToList();
        if (list.Count > MaxRules) throw new InvalidOperationException("A project can keep up to " + MaxRules + " approval rules.");
        if (list.Any(r => string.IsNullOrWhiteSpace(r.Tool) || r.Tool.Length > 64 || r.Subject.Length > 2000)) throw new ArgumentException("Invalid approval rule.");
        var path = Location(host, workspace);
        var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (Path.GetFullPath(path).StartsWith(project + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Store approval rules outside the project.");
        ModelRecords.WriteAtomic(path, JsonSerializer.Serialize(list));
    }

    public static void Add(string host, string workspace, CodeApprovalRule rule)
    {
        // A rule is kept under the tool's current name, and replaces one saved under an older name for the same tool.
        rule = rule with { Tool = CodeSchema.Canonical(rule.Tool) };
        Save(host, workspace, ToChange(host, workspace).Where(r => !(CodeSchema.Canonical(r.Tool) == rule.Tool && r.Subject == rule.Subject)).Append(rule));
    }

    /// <summary>Saves what "Always" stands for on a question. When it can't be saved the answer counts all the same
    /// (docs/design/review-fixes.md §26), and these are the words of the line that says so.</summary>
    public static string? Keep(Action save)
    {
        try { save(); return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return "“Always” was not saved: " + e.Message; }
    }

    public static void Remove(string host, string workspace, CodeApprovalRule rule)
    {
        Save(host, workspace, ToChange(host, workspace).Where(r => !(r.Tool == rule.Tool && r.Subject == rule.Subject && r.Allow == rule.Allow)));
    }

    /// <summary>The question as it can be asked now: "Always allow…" isn't offered while the rules can't be read, since it
    /// could not be saved.</summary>
    public static CodeApproval Asked(string host, CodeSession session, CodeApproval request) =>
        request.Offer != null && request.Choices.Count == 0 && Read(host, Home(session)).Problem != null ? request with { Offer = null } : request;

    /// <summary>The project whose rules a session follows: a background run works in a copy of the project, and a helper in
    /// its parent's folder.</summary>
    public static string Home(CodeSession session) => CodeStore.Home(session.HelperParent ?? session);

    /// <summary>The rule that decides this request, deny first, or null when the user must be asked. Command text whose
    /// shell is not known can only be refused by a rule (docs/design/review-fixes.md §1); give a <see cref="CodeRuleCommand"/>
    /// for one that can be allowed.</summary>
    public static CodeApprovalRule? Match(IReadOnlyList<CodeApprovalRule> rules, string tool, string subject) =>
        CodeCommandRules.IsCommandTool(tool) ? Match(rules, tool, new CodeRuleCommand(subject, CodeRuleShell.Unknown, ".", "."))
        : CodeEditRules.IsEditTool(tool) ? CodeEditRules.Judge(rules, tool, ".", [subject], new AsWritten()).Rule
        : Named(rules, tool, subject);

    /// <summary>The rule that decides this command, deny first, or null when the user must be asked.</summary>
    public static CodeApprovalRule? Match(IReadOnlyList<CodeApprovalRule> rules, string tool, CodeRuleCommand command) => CodeCommandRules.Judge(rules, tool, command).Rule;

    sealed class AsWritten : CodeRuleLookups { public override string Real(string path) => path; }

    /// <summary>Everything that is not a command or an edit, such as a workflow or a server's tool. An allow rule is for
    /// exactly what it names, or with a / at its end for everything below it. One that refuses also holds for longer names:
    /// refusing too much is seen, refusing too little is not.</summary>
    static CodeApprovalRule? Named(IReadOnlyList<CodeApprovalRule> rules, string tool, string subject)
    {
        var mine = rules.Where(r => CodeSchema.Canonical(r.Tool) == CodeSchema.Canonical(tool) || r.Tool == "*").ToArray();
        return mine.FirstOrDefault(r => !r.Allow && subject.StartsWith(r.Subject, StringComparison.OrdinalIgnoreCase))
            ?? mine.FirstOrDefault(r => r.Allow && !r.Idle && (subject == r.Subject || r.Subject.EndsWith('/') && Below(subject, r.Subject)));
    }

    /// <summary>Whether a name is below another. One that leads out again, like site/../private.html, is not.</summary>
    static bool Below(string name, string folder) =>
        name.StartsWith(folder, StringComparison.Ordinal) && !Uri.UnescapeDataString(name[folder.Length..]).Split('/', '\\').Contains("..");

    /// <summary>What the rules say about a request, and what "Always allow…" would save for it.</summary>
    public static CodeRuleVerdict Judge(IReadOnlyList<CodeApprovalRule> rules, CodeApproval request, string project)
    {
        if (request.Command is { } command) return CodeCommandRules.Judge(rules, request.Tool, command);
        if (request.Files is { } files) return CodeEditRules.Judge(rules, request.Tool, project, files);
        var rule = Match(rules, request.Tool, request.RuleSubject);
        return new(rule == null ? CodeRuleAnswer.Ask : rule.Allow ? CodeRuleAnswer.Allow : CodeRuleAnswer.Deny, rule, Offer: request.Offer);
    }

    /// <summary>A rule typed by hand (the settings, /rules, or the text beside "Always allow…"): the rule, or why it can't
    /// be one.</summary>
    public static (CodeApprovalRule? Rule, string? Problem) Make(string tool, bool allow, string typed, string project)
    {
        var text = typed.Trim(); string? problem = null;
        if (CodeEditRules.IsEditTool(tool)) (text, problem) = CodeEditRules.Read(typed, project);
        else if (CodeCommandRules.IsCommandTool(tool)) problem = CodeCommandRules.Problem(text);
        else if (text.Length == 0) problem = "Type what the rule is for.";
        return problem != null ? (null, problem) : (new(CodeEditRules.IsEditTool(tool) ? CodeEditRules.Tool : tool, text, allow, DateTimeOffset.UtcNow), null);
    }

    /// <summary>The rule "Always allow…" saves for a request: what was offered, or what the user typed instead.</summary>
    public static (CodeApprovalRule? Rule, string? Problem) Make(CodeApproval request, string typed, string project) =>
        Make(request.Files != null ? CodeEditRules.Tool : request.Tool, true, typed.Trim().Length == 0 ? request.Offer ?? "" : typed, project);

    const string DeniedBy = "Denied by project rule · ";
    /// <summary>What a step a rule refused shows.</summary>
    public static string Denied(CodeApprovalRule rule) => DeniedBy + (rule.Subject.Length == 0 ? "any" : rule.Subject);
    /// <summary>The same words from a finished step, or null when no rule refused it.</summary>
    public static string? Denied(CodeActivity activity) => activity.State == "Denied" && activity.Authorization.StartsWith(DeniedBy, StringComparison.Ordinal) ? activity.Authorization : null;

    /// <summary>What the model hears when a rule refuses: what the rule names, and not to look for a way around it.</summary>
    public static string Refusal(CodeApprovalRule rule, bool edit)
    {
        bool any = rule.Subject.Trim().Length == 0;
        return "A saved rule for this project says never to " + (edit ? "change " + (any ? "any file" : rule.Subject) : "run " + (any ? "any command" : "\"" + rule.Subject + "\""))
            + ". Don't try it another way. If the request needs it, ask the user.";
    }
}
