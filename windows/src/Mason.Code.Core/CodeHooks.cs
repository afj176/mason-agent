using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>One hook command: the event it runs for, its matcher (tool events), the command line and where it came from.</summary>
public sealed record CodeHookCommand(string Event, string Matcher, string Command, double TimeoutSeconds = 60, bool Project = false, string Source = "");

/// <summary>What the hooks for one event said.</summary>
public sealed class CodeHookOutcome
{
    /// <summary>PreToolUse: do not run the tool. UserPromptSubmit: do not send the prompt. Stop: keep going.</summary>
    public bool Deny { get; set; }
    /// <summary>PreToolUse: run without asking.</summary>
    public bool Allow { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>Text added for the model.</summary>
    public string Context { get; set; } = "";
    public List<string> Ran { get; } = [];
}

/// <summary>Hooks (docs/design/harness-parity.md §12), in Claude Code's shape: PreToolUse, PostToolUse, UserPromptSubmit,
/// Stop, SessionStart and Notification can each run a command. The command gets the event as JSON on stdin and may answer
/// with JSON that allows, denies or adds context (or exit 2 with a reason to deny). Configured in .mason/hooks.json (the
/// project's and ~/.mason/hooks.json); the same events are read from .claude/settings.json and .claude/settings.local.json.
/// They work at every access level. The same names and JSON shapes as linux/core/hooks.cpp. Commands run with Command
/// Prompt through Mason's own command runner, with the user's account, in the project folder.</summary>
public static class CodeHooks
{
    public static readonly string[] Events = ["PreToolUse", "PostToolUse", "UserPromptSubmit", "Stop", "SessionStart", "Notification"];

    /// <summary>Runs one hook command: the exit code and output (stdout and stderr together), or null when it ran past its
    /// time limit. Checks replace it; the default is the existing command runner with Command Prompt.</summary>
    public static Func<string, string, string, double, CancellationToken, Task<(int ExitCode, string Output)?>> Runner { get; set; } = RunWithCommandPrompt;

    static async Task<(int ExitCode, string Output)?> RunWithCommandPrompt(string command, string input, string folder, double seconds, CancellationToken ct)
    {
        var events = Path.Combine(Path.GetTempPath(), "mason-hook-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(events, input, new UTF8Encoding(false));
        try
        {
            var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            // The event arrives on stdin from a file; the project folder is named the way Claude Code names it.
            var script = "set \"MASON_PROJECT_DIR=" + folder + "\"&& set \"CLAUDE_PROJECT_DIR=" + folder + "\"&& (" + command + ") < \"" + events + "\"";
            var ran = await CodeCommand.Run(cmd, ["/d", "/s", "/c", script], folder, ct, timeout: TimeSpan.FromSeconds(seconds));
            return ran.TimedOut ? null : (ran.ExitCode, ran.Output);
        }
        finally { try { File.Delete(events); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>Commands from text: either {"hooks": {...}} or the events at the top level.</summary>
    public static List<CodeHookCommand> Parse(string text, string source, bool project)
    {
        var commands = new List<CodeHookCommand>();
        if (string.IsNullOrWhiteSpace(text)) return commands;
        JsonNode? root;
        try { root = JsonNode.Parse(text, documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException) { return commands; }
        if (root is not JsonObject top) return commands;
        var hooks = top["hooks"] as JsonObject ?? top;
        foreach (var name in Events)
        {
            if (hooks[name] is not JsonArray groups) continue;
            foreach (var group in groups.OfType<JsonObject>())
            {
                var matcher = group["matcher"] is JsonValue m && m.TryGetValue<string>(out var given) ? given : "";
                // {"matcher", "hooks": [{"type": "command", "command", "timeout"}]}, or a command written directly in the group.
                var list = group["hooks"] is JsonArray inner ? inner.OfType<JsonObject>().ToList() : [group];
                foreach (var hook in list)
                {
                    if (hook["command"] is not JsonValue c || !c.TryGetValue<string>(out var command)) continue;
                    if (hook["type"] is JsonValue t && (!t.TryGetValue<string>(out var type) || type != "command")) continue;
                    double timeout = 60;
                    if (hook["timeout"] is JsonValue s && s.TryGetValue<double>(out var seconds)) timeout = Math.Clamp(seconds, 1, 600);
                    commands.Add(new(name, matcher, command, timeout, project, source));
                }
            }
        }
        return commands;
    }

    static string ReadOrEmpty(string file)
    {
        try { return File.Exists(file) && new FileInfo(file).Length <= 1024 * 1024 ? File.ReadAllText(file) : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Every hook command that applies to project, from the user's files and the project's.</summary>
    public static List<CodeHookCommand> Load(string project, string? home = null)
    {
        home ??= CodeInstructions.Home;
        var all = new List<CodeHookCommand>();
        void Add(string file, bool fromProject) => all.AddRange(Parse(ReadOrEmpty(file), file, fromProject));
        Add(Path.Combine(home, ".mason", "hooks.json"), false);
        Add(Path.Combine(home, ".claude", "settings.json"), false);
        if (!Path.GetFullPath(project).TrimEnd('\\').Equals(Path.GetFullPath(home).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            Add(Path.Combine(project, ".mason", "hooks.json"), true);
            Add(Path.Combine(project, ".claude", "settings.json"), true);
            Add(Path.Combine(project, ".claude", "settings.local.json"), true);
        }
        return all;
    }

    // Claude Code's names for Mason's tools match too, so hooks written for it carry over (the same table as Linux).
    static readonly Dictionary<string, string[]> Aliases = new(StringComparer.Ordinal)
    {
        ["run_command"] = ["Bash"], ["run_shell"] = ["Bash"], ["read_file"] = ["Read"], ["edit_file"] = ["Edit", "MultiEdit"], ["apply_edits"] = ["Edit", "MultiEdit"],
        ["write_file"] = ["Write"], ["create_file"] = ["Write"], ["replace_file"] = ["Write"], ["apply_patch"] = ["Edit"], ["search_files"] = ["Grep"],
        ["search_text"] = ["Grep"], ["list_files"] = ["Glob", "LS"], ["web_fetch"] = ["WebFetch"], ["web_search"] = ["WebSearch"], ["update_plan"] = ["TodoWrite"]
    };

    /// <summary>Whether a matcher covers a tool name: empty and "*" match all; otherwise a regular expression or names split by |.</summary>
    public static bool Matches(string matcher, string tool)
    {
        var pattern = matcher.Trim();
        if (pattern.Length == 0 || pattern == "*") return true;
        var names = new List<string> { tool };
        if (Aliases.TryGetValue(tool, out var more)) names.AddRange(more);
        foreach (var name in names)
        {
            try { if (Regex.IsMatch(name, "^(?:" + pattern + ")$", RegexOptions.None, TimeSpan.FromSeconds(1))) return true; }
            catch (ArgumentException) { if (pattern.Split('|').Any(part => part.Trim() == name)) return true; }
        }
        return false;
    }

    static string Prefix(string text, int length) => text.Length <= length ? text : text[..length];

    static JsonObject? Reply(string output)
    {
        var text = output.Trim();
        foreach (var candidate in new[] { text }.Concat(text.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('{')).Reverse()))
        {
            try { if (JsonNode.Parse(candidate) is JsonObject found) return found; }
            catch (JsonException) { }
        }
        return null;
    }

    /// <summary>Runs the commands for eventName whose matcher covers subject (the tool name, for tool events), in project,
    /// with input (the event's JSON; hook_event_name, cwd and session_id are added).</summary>
    public static async Task<CodeHookOutcome> Run(IReadOnlyList<CodeHookCommand> commands, string eventName, string subject, JsonObject input, string project, string sessionId, CancellationToken ct)
    {
        var outcome = new CodeHookOutcome();
        input["hook_event_name"] = eventName;
        input["cwd"] = project;
        input["session_id"] = sessionId;
        var body = input.ToJsonString();
        void AddContext(string text) => outcome.Context += (outcome.Context.Length == 0 ? "" : "\n") + text;
        void AddReason(string text) => outcome.Reason += (outcome.Reason.Length == 0 ? "" : "\n") + text;
        foreach (var command in commands)
        {
            if (command.Event != eventName) continue;
            if (eventName is "PreToolUse" or "PostToolUse" && !Matches(command.Matcher, subject)) continue;
            (int ExitCode, string Output)? ran;
            try { ran = await Runner(command.Command, body, project, command.TimeoutSeconds, ct); }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                outcome.Ran.Add(command.Command);
                AddContext("[The " + eventName + " hook \"" + Prefix(command.Command, 80) + "\" could not start: " + e.Message + "]");
                continue;
            }
            outcome.Ran.Add(command.Command);
            if (ran is not { } done)
            {
                AddContext("[The " + eventName + " hook \"" + Prefix(command.Command, 80) + "\" ran past its time limit and was stopped.]");
                continue;
            }
            // Exit 2: deny, with what it wrote as the reason (Claude Code's rule).
            if (done.ExitCode == 2) { outcome.Deny = true; AddReason(done.Output.Trim()); continue; }
            if (Reply(done.Output) is { } reply)
            {
                string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                string decision = Text(reply["decision"]), reason = Text(reply["reason"]);
                if (reply["hookSpecificOutput"] is JsonObject specific)
                {
                    if (Text(specific["permissionDecision"]) is { Length: > 0 } d) decision = d;
                    if (Text(specific["permissionDecisionReason"]) is { Length: > 0 } r) reason = r;
                    if (Text(specific["additionalContext"]) is { Length: > 0 } c) AddContext(c);
                }
                if (Text(reply["additionalContext"]) is { Length: > 0 } extra) AddContext(extra);
                if (reply["continue"] is JsonValue go && go.TryGetValue<bool>(out var keep) && !keep)
                {
                    decision = "deny";
                    if (reason.Length == 0) reason = Text(reply["stopReason"]);
                }
                if (decision is "deny" or "block") { outcome.Deny = true; AddReason(reason.Length == 0 ? "A hook refused it." : reason); }
                else if (decision is "allow" or "approve") outcome.Allow = true;
            }
            else if (done.ExitCode == 0 && done.Output.Trim().Length > 0 && eventName is "UserPromptSubmit" or "SessionStart")
                AddContext(Prefix(done.Output.Trim(), 8000)); // plain output from these events is context, as in Claude Code
        }
        if (outcome.Deny) outcome.Allow = false;
        return outcome;
    }

    /// <summary>A stable key for the project's hook commands, so approving them once covers them until they change.</summary>
    public static string Fingerprint(IEnumerable<CodeHookCommand> commands)
    {
        var text = new StringBuilder();
        foreach (var command in commands.Where(c => c.Project)) text.Append(command.Event).Append('\x1f').Append(command.Matcher).Append('\x1f').Append(command.Command).Append('\x1e');
        ulong hash = 1469598103934665603UL;
        foreach (var b in Encoding.UTF8.GetBytes(text.ToString())) { hash ^= b; hash *= 1099511628211UL; }
        return hash.ToString("x16");
    }

    /// <summary>What the user is asked before a project's own hooks run (the user's own run as they are).</summary>
    public static CodeApproval? ProjectApproval(IReadOnlyList<CodeHookCommand> commands)
    {
        var listed = string.Join("\n", commands.Where(c => c.Project).Select(c => c.Event + (c.Matcher.Length == 0 ? "" : " (" + c.Matcher + ")") + ": " + c.Command));
        return listed.Length == 0 ? null : new CodeApproval("hooks", "Run this project's hooks", "The project's hook files ask Mason to run these commands with your account, at every access level:\n" + listed) { Subject = "hooks:" + Fingerprint(commands) };
    }
}

/// <summary>The hooks of one run, with what the last PreToolUse said, so the engine's steps can share them.</summary>
public sealed class CodeHookRun(IReadOnlyList<CodeHookCommand> commands, string project, string sessionId)
{
    public IReadOnlyList<CodeHookCommand> Commands { get; } = commands;
    public bool Any => Commands.Count > 0;
    /// <summary>The last PreToolUse allowed its call: approvals for it are not asked.</summary>
    public bool AllowsCurrent { get; private set; }
    /// <summary>The project has hooks that were left out because the user hasn't trusted its folder (CodeTrust).</summary>
    public bool LeftOut { get; private init; }
    public int StopBlocks { get; set; }
    public Task<CodeHookOutcome> Run(string eventName, string subject, JsonObject input, CancellationToken ct) => CodeHooks.Run(Commands, eventName, subject, input, project, sessionId, ct);

    /// <summary>The hooks for a request: the user's run as they are; the project's only in a folder the user trusts, asked
    /// about (unless a saved rule answers), and again whenever they change. A helper runs none.</summary>
    public static async Task<CodeHookRun> Start(string settingsRoot, CodeSession session, string project, bool trusted, Func<CodeApproval, CancellationToken, Task<bool>> approve, Action<bool> awaiting, CancellationToken ct)
    {
        if (session.HelperParent != null) return new([], project, session.Id.ToString());
        var found = CodeHooks.Load(project);
        bool leftOut = !trusted && found.RemoveAll(c => c.Project) > 0;
        if (CodeHooks.ProjectApproval(found) is { } ask)
        {
            bool allowed;
            if (CodeApprovalRules.Match(CodeApprovalRules.Load(settingsRoot, CodeApprovalRules.Home(session)), ask.Tool, ask.RuleSubject) is { } rule) allowed = rule.Allow;
            else
            {
                var notify = new CodeHookRun(found.Where(c => !c.Project).ToList(), project, session.Id.ToString());
                await notify.Notify(ask.Description, ct);
                awaiting(true);
                try { allowed = await approve(ask, ct); } finally { awaiting(false); }
            }
            if (!allowed) found.RemoveAll(c => c.Project);
        }
        return new(found, project, session.Id.ToString()) { LeftOut = leftOut };
    }

    /// <summary>SessionStart (the first request of a session) and UserPromptSubmit: the request with any context the hooks
    /// added, or null with the reason when a UserPromptSubmit hook refused it.</summary>
    public async Task<(string? Request, string Reason)> Submit(string request, string typed, bool firstRequest, CancellationToken ct)
    {
        if (!Any) return (request, "");
        if (firstRequest)
        {
            var started = await Run("SessionStart", "", new JsonObject { ["source"] = "startup" }, ct);
            if (started.Context.Length > 0) request = "[From the SessionStart hook:]\n" + started.Context + "\n\n" + request;
        }
        var submitted = await Run("UserPromptSubmit", "", new JsonObject { ["prompt"] = typed }, ct);
        if (submitted.Deny) return (null, "A UserPromptSubmit hook refused this request" + (submitted.Reason.Length == 0 ? "." : ": " + submitted.Reason));
        if (submitted.Context.Length > 0) request += "\n\n[From the UserPromptSubmit hook:]\n" + submitted.Context;
        return (request, "");
    }

    /// <summary>PreToolUse: throws when a hook refuses the call; returns context to add to its result, or null.</summary>
    public async Task<string?> Before(string tool, JsonElement arguments, CancellationToken ct)
    {
        AllowsCurrent = false;
        if (!Any) return null;
        var before = await Run("PreToolUse", tool, new JsonObject { ["tool_name"] = tool, ["tool_input"] = JsonNode.Parse(arguments.ValueKind == JsonValueKind.Object ? arguments.GetRawText() : "{}") }, ct);
        if (before.Deny) throw new UnauthorizedAccessException("A PreToolUse hook refused this call" + (before.Reason.Length == 0 ? "." : ": " + before.Reason));
        AllowsCurrent = before.Allow;
        return before.Context.Length == 0 ? null : "[From the PreToolUse hook:] " + before.Context;
    }

    /// <summary>PostToolUse: a note for the model, or null.</summary>
    public async Task<string?> After(string tool, JsonElement arguments, string result, CancellationToken ct)
    {
        AllowsCurrent = false;
        if (!Any) return null;
        var after = await Run("PostToolUse", tool, new JsonObject { ["tool_name"] = tool, ["tool_input"] = JsonNode.Parse(arguments.ValueKind == JsonValueKind.Object ? arguments.GetRawText() : "{}"), ["tool_response"] = result.Length <= 32000 ? result : result[..32000] }, ct);
        var note = (after.Deny ? "[A PostToolUse hook flagged this: " + after.Reason + "]" : "") + (after.Context.Length == 0 ? "" : (after.Deny ? "\n" : "") + "[From the PostToolUse hook:] " + after.Context);
        return note.Length == 0 ? null : note;
    }

    /// <summary>Stop: the message that sends the model back to work, or null (at most three times a request).</summary>
    public async Task<string?> Stop(string lastMessage, CancellationToken ct)
    {
        if (!Any || StopBlocks >= 3) return null;
        var stop = await Run("Stop", "", new JsonObject { ["stop_hook_active"] = StopBlocks > 0, ["last_assistant_message"] = lastMessage }, ct);
        if (!stop.Deny) return null;
        StopBlocks++;
        return "A Stop hook asked you to keep going: " + (stop.Reason.Length == 0 ? "it did not say why." : stop.Reason);
    }

    /// <summary>Notification: Mason needs the user's permission.</summary>
    public async Task Notify(string title, CancellationToken ct)
    {
        if (Any) await Run("Notification", "", new JsonObject { ["message"] = "Mason needs your permission: " + title }, ct);
    }

    /// <summary>Joins two notes for one tool result.</summary>
    public static string? Join(string? first, string? second) => first == null ? second : second == null ? first : first + "\n" + second;
}
