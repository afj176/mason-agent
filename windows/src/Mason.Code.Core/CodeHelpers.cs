using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>One file a helper changed, with its line counts.</summary>
public sealed record CodeHelperFile(string Path, int Added, int Removed);
/// <summary>One check a helper ran (a command, a page check or the request's checks) and whether it passed.</summary>
public sealed record CodeHelperCheck(string What, bool Passed);
/// <summary>What a helper hands back to the main run. <see cref="Json"/> is the exact tool result the model reads.</summary>
public sealed record CodeHelperReport(bool Done, string Summary, CodeHelperFile[] FilesChanged, CodeHelperCheck[] Checks, int Caught, int Steps, string? StoppedBecause)
{
    public string Json()
    {
        var report = new JsonObject
        {
            ["done"] = Done,
            ["summary"] = Summary,
            ["files_changed"] = new JsonArray(FilesChanged.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["added"] = f.Added, ["removed"] = f.Removed }).ToArray()),
            ["checks"] = new JsonArray(Checks.Select(c => (JsonNode)new JsonObject { ["what"] = c.What, ["passed"] = c.Passed }).ToArray()),
            ["caught"] = Caught,
            ["steps"] = Steps,
        };
        if (StoppedBecause != null) report["stopped_because"] = StoppedBecause;
        return report.ToJsonString(CodeProtocol.ModelJson);
    }
}

/// <summary>H1: a helper started with delegate_task. It lives in the parent session; its steps are copied here on every
/// save of the helper's own (unsaved) session, so the app and the CLI can show it live.</summary>
public sealed class CodeHelperRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>The parent's delegate_task call.</summary>
    public Guid ActivityId { get; set; }
    public string Task { get; set; } = "";
    public string[] Files { get; set; } = [];
    public string Check { get; set; } = "";
    public string Model { get; set; } = "";
    public CodePermission Permission { get; set; }
    /// <summary>Tokens in the helper's fresh context when it started (measured, or estimated from its prompt).</summary>
    public int ContextTokens { get; set; }
    /// <summary>The user's step limit when the helper started; null (the default) for none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? StepLimit { get; set; }
    public string State { get; set; } = "Running";
    public string Detail { get; set; } = "";
    public int Step { get; set; }
    public DateTimeOffset Started { get; set; } = DateTimeOffset.UtcNow;
    public List<CodeActivity> Activities { get; set; } = [];
    public List<CodeCaught> Caught { get; set; } = [];
    public List<CodeHelperFile> Changed { get; set; } = [];
    public CodeHelperReport? Report { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Running => Report == null;

    /// <summary>The first line of the task, for titles.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Headline => Task.ReplaceLineEndings("\n").Split('\n')[0].Trim() is { Length: > 0 } line ? (line.Length > 80 ? line[..79] + "…" : line) : "helper";

    internal void Follow(CodeSession child)
    {
        Activities = child.Activities.ToList();
        Caught = child.Caught.ToList();
        Changed = CodeHelpers.Files(child);
        Step = child.Turns.Count(t => t.Role == "assistant");
        State = child.State; Detail = child.Detail;
        if (child.PromptTokens is > 0 && ContextTokens == 0) ContextTokens = child.PromptTokens.Value;
    }
}

public static class CodeHelpers
{
    /// <summary>harness-like-codex-claude.md §1: a helper has no step limit unless the user set one (like Claude Code and
    /// Codex); its file scope bounds it and the loop guard ends repeats.</summary>
    public const int MaxFiles = 12, MaxTask = 2000, MaxCheck = 500, SummaryLimit = 600;

    /// <summary>The exact refusal for a write outside the helper's files.</summary>
    public static string Refusal(IEnumerable<string> files) => "Not written: this helper may only change " + string.Join(", ", files) + ".";

    /// <summary>What a helper's system prompt adds to the usual one.</summary>
    public static string SystemNote(IEnumerable<string> files) =>
        "You are a helper for Mason's main run, with a fresh context: only this task, the files you may change and the project's notes. " +
        "Do the task, change only these files (Mason refuses any other write): " + string.Join(", ", files) + ". " +
        "Read other files when you need to. Check your work the way the task says if it gives a check. " +
        "Then finish with a short summary of what you did and anything left undone. You cannot start helpers.";

    /// <summary>The words for why a helper stopped before it was done, from its ending code.</summary>
    public static string? StoppedBecause(CodeRunEnding? ending, string state) => (ending?.Code ?? CodeRunEnding.FromState(state)) switch
    {
        CodeRunEnding.Done => null,
        CodeRunEnding.StepLimit => "step limit",
        CodeRunEnding.ModelLoop => "loop",
        CodeRunEnding.ModelStuck => "stuck",
        CodeRunEnding.TimeLimit => "time limit",
        CodeRunEnding.Stopped => "stopped",
        CodeRunEnding.Question => "asked a question",
        CodeRunEnding.ModelUnavailable => "model unavailable",
        CodeRunEnding.ModelDropped => "model server dropped",
        CodeRunEnding.EmptyReply => "empty replies",
        CodeRunEnding.Blocked => "blocked",
        _ => "failed"
    };

    internal static List<CodeHelperFile> Files(CodeSession child) => child.Changes.Where(c => !c.Restored && c.AfterHash.Length > 0).Select(c =>
    {
        var rows = CodeProtocol.Diff(c.Before, c.After).ToArray();
        return new CodeHelperFile(c.Path.Replace('\\', '/'), rows.Count(r => r.Kind == '+'), rows.Count(r => r.Kind == '-'));
    }).ToList();

    /// <summary>The checks a helper ran: commands and workflows by exit code, page checks by result.</summary>
    public static CodeHelperCheck[] Checks(IEnumerable<CodeActivity> activities) => activities
        .Where(a => a.State is "Completed" or "Failed" && a.Tool is "run_command" or "run_shell" or "run_workflow" or "check_page" or "browse_page")
        .Select(a => new CodeHelperCheck(a.Tool switch
        {
            "check_page" or "browse_page" => "check " + (CodeScenes.Argument(a, "url") ?? CodeScenes.Argument(a, "path") ?? "page"),
            _ => CodeActivityText.Command(a) is { Length: > 120 } long_ ? long_[..119] + "…" : CodeActivityText.Command(a)
        }, a.State == "Completed")).ToArray();

    /// <summary>The report from a finished helper session.</summary>
    public static CodeHelperReport Report(CodeSession child)
    {
        var said = child.Turns.LastOrDefault(t => t.Role == "assistant")?.Text?.Trim() ?? "";
        if (said.Length == 0) said = child.Detail;
        if (said.Length > SummaryLimit) said = said[..(SummaryLimit - 1)] + "…";
        bool done = child.State == "Completed";
        return new(done, said, Files(child).ToArray(), Checks(child.Activities), child.Caught.Count, child.Turns.Count(t => t.Role == "assistant"),
            done ? null : StoppedBecause(child.Ending, child.State));
    }

    /// <summary>The helper's first message: the task, what it may change, the check and the files as they are now.</summary>
    public static string Prompt(CodeWorkspace scope, string task, string[] files, string check)
    {
        var text = new System.Text.StringBuilder();
        text.Append("Task: ").AppendLine(task.Trim());
        text.Append("You may change only: ").AppendLine(string.Join(", ", files));
        if (check.Trim().Length > 0) text.Append("Check: ").AppendLine(check.Trim());
        text.AppendLine("The files you may change, as they are now:");
        int budget = 16_000 - text.Length - 200, each = Math.Max(400, budget / Math.Max(1, files.Length));
        foreach (var path in files)
        {
            string body;
            try
            {
                var file = scope.Read(path);
                body = file.Content.Length > each ? file.Content[..each] + "\n[clipped; read the rest with read_lines]" : file.Content;
                text.Append("--- ").Append(file.Path).Append(" (sha256 ").Append(file.Sha256).AppendLine(")");
            }
            catch (FileNotFoundException) { body = "(does not exist yet; create it)"; text.Append("--- ").AppendLine(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { body = "(could not be read: " + e.Message + ")"; text.Append("--- ").AppendLine(path); }
            if (text.Length + body.Length > 15_900) body = body[..Math.Max(0, 15_900 - text.Length)];
            text.AppendLine(body);
        }
        var result = text.ToString();
        return result.Length > 16_000 ? result[..16_000] : result;
    }
}

public sealed partial class CodeEngine
{
    /// <summary>The tool result for delegate_task: runs a helper with the same model and engine and a fresh context.</summary>
    async Task<CodeToolResult> Delegate(CodeWorkspace scope, CodeSession session, JsonElement a, CodeActivity activity, CancellationToken ct)
    {
        if (a.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a JSON object.");
        var keys = a.EnumerateObject().Select(p => p.Name).ToArray();
        if (keys.Contains("check")) CodeProtocol.Exact(a, "task", "files", "check"); else CodeProtocol.Exact(a, "task", "files");
        if (session.EditScope != null || session.HelperParent != null) throw new UnauthorizedAccessException("Helpers cannot start helpers.");
        if (session.Mode != "build" || session.Permission == CodePermission.ReadOnly) throw new UnauthorizedAccessException("Helpers need an access level that can change files: Ask before changes, Edit files or Auto.");
        string task = S(a, "task"), check = keys.Contains("check") ? S(a, "check") : "";
        if (string.IsNullOrWhiteSpace(task) || task.Length > CodeHelpers.MaxTask) throw new ArgumentException("Describe the helper's task in 1–2,000 characters: what to do and what done looks like.");
        if (check.Length > CodeHelpers.MaxCheck) throw new ArgumentException("Keep the check to 500 characters.");
        if (a.GetProperty("files").ValueKind != JsonValueKind.Array) throw new ArgumentException("files must be a list of 1–12 workspace paths.");
        var given = a.GetProperty("files").EnumerateArray().Select(x => x.GetString() ?? throw new ArgumentException("files must be workspace paths.")).ToArray();
        if (given.Length is < 1 or > CodeHelpers.MaxFiles) throw new ArgumentException("Give the helper 1–12 files it may change.");
        var files = given.Select(p => scope.Relative(scope.ResolveAgentCreate(p, directory: false)).Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return await Helper(scope, session, activity, task, files, check, ct);
    }

    /// <summary>Runs one helper on the same model with a fresh context; its changes become the parent's. Used by
    /// delegate_task and by the host (design variants, design-tools.md §4.5).</summary>
    async Task<CodeToolResult> Helper(CodeWorkspace scope, CodeSession session, CodeActivity activity, string task, string[] files, string check, CancellationToken ct)
    {
        // A helper's work lands in the parent's ledger and changes, so the parent's request turn is where it is recorded.
        var parentTurn = session.Turns.Last(t => t.Role == "user");
        int? steps = CodeStepLimit.ForRun(store.SettingsRoot);
        var helper = new CodeHelperRun { ActivityId = activity.Id, Task = task, Files = files, Check = check, Model = ModelName, Permission = session.Permission, StepLimit = steps };
        var child = new CodeSession
        {
            Title = "Helper · " + helper.Headline, Workspace = session.Workspace, Mode = "build", Permission = session.Permission,
            Shell = session.Shell, ShellExecutable = session.ShellExecutable, Network = session.Network, Reasoning = session.Reasoning,
            ActionLimit = steps, Model = session.Model, ContextTokens = session.ContextTokens, Agent = session.Agent,
            EditScope = files, HelperParent = session, HelperRun = helper
        };
        var prompt = CodeHelpers.Prompt(scope, task, files, check);
        helper.ContextTokens = Math.Max(1, prompt.Length / 4);
        session.Helpers.Add(helper);
        session.Detail = "Helper · " + helper.Headline; store.Save(session); Changed();
        // The helper asks through the parent's approval path, in the parent's line, and never gets more than the parent's
        // permission. What "Always allow" would save stays the file or command itself.
        var engine = new CodeEngine(store, model, (request, token) => approve(request with { Subject = request.RuleSubject, Description = "Helper · " + request.Description }, token), changed, diagnostic)
            { ModelName = ModelName, Assists = Assists, Answers = Answers, HelperOf = this };
        try { await engine.Run(child, prompt, ct); }
        finally
        {
            helper.Follow(child);
            helper.Report = CodeHelpers.Report(child);
            // What the helper changed is the parent's change too: its diff, undo and ledger include it.
            foreach (var change in child.Changes.Where(c => c.AfterHash.Length > 0))
            {
                var mine = session.Changes.FirstOrDefault(c => c.Path.Equals(change.Path, StringComparison.OrdinalIgnoreCase) && !c.Restored);
                if (mine == null) session.Changes.Add(change);
                else { mine.After = change.After; mine.AfterHash = change.AfterHash; }
            }
            foreach (var edit in child.Turns.Where(t => t.Role == "user").SelectMany(t => t.Edits))
            {
                int i = parentTurn.Edits.FindIndex(e => e.Path.Equals(edit.Path, StringComparison.OrdinalIgnoreCase));
                if (i < 0) parentTurn.Edits.Add(edit); else parentTurn.Edits[i] = parentTurn.Edits[i] with { AfterHash = edit.AfterHash, ExternalChange = parentTurn.Edits[i].ExternalChange || edit.ExternalChange };
            }
            foreach (var entry in child.Caught) session.Caught.Add(entry with { ActivityId = activity.Id, Detail = "Helper: " + entry.Detail });
            store.Save(session); Changed();
        }
        ct.ThrowIfCancellationRequested();
        var report = helper.Report!;
        return new(report.Json(), Failed: !report.Done) { HelperChanged = report.FilesChanged.Select(f => f.Path).ToArray() };
    }
}
