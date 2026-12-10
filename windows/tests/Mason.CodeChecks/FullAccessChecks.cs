using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/access.md, "Full access and Allow all commands this session": the fifth level, what it answers
/// and what still refuses, and the in-memory session allow for commands.</summary>
static class FullAccessChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<int, CodeAction> next) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step > 20) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(step++));
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "full-access");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));

        // ── the level ───────────────────────────────────────────────────────────────────────
        var level = store.New(Directory.CreateDirectory(Path.Combine(root, "levels")).FullName);
        check(CodeAccess.Changes.Select(c => c.Name).SequenceEqual(["Plan", "Ask before changes", "Edit files", "Auto", "Full access"]), "Full access is the fifth level, after Auto");
        check(CodeAccess.Parse("full").Permission == CodePermission.FullAccess && CodeAccess.Parse("Full access").Permission == CodePermission.FullAccess,
            "/access full and /access full access pick Full access");
        CodeAccess.Apply(level, CodePermission.Auto);
        check(CodeAccess.Next(level) == CodePermission.FullAccess, "Shift+Tab goes from Auto to Full access");
        CodeAccess.Apply(level, CodePermission.FullAccess);
        check(CodeAccess.Next(level) == CodePermission.ReadOnly && CodeAccess.IsFull(level) && CodeAccess.Label(level) == "Full access · " + CodeAccess.FullInternet,
            "Full access wraps to Plan, and the chip says the internet is allowed by it");
        check(CodeAccess.PromptLine(level).Contains("Access level: Full access. Edits, runs any command and opens any site without asking."), "the model is told Full access by name");
        check(!CodeAsks.Answers(new CodeAsk { Kind = CodeAsk.AccessKind }).Any(a => a.Level == CodePermission.FullAccess), "request_access never offers Full access");
        var settings = Path.Combine(root, "settings-once");
        check(!CodeFullAccess.Confirmed(settings), "the warning shows the first time");
        CodeFullAccess.SetConfirmed(settings);
        check(CodeFullAccess.Confirmed(settings), "once confirmed, the warning is not shown again on this computer");

        // ── what Full access answers ───────────────────────────────────────────────────────
        int asked = 0;
        CodeEngine Engine(Func<int, CodeAction> next) => new(store, new StepModel(next), (_, _) => { asked++; return Task.FromResult(false); }, () => { });
        CodeSession Fresh(string name, CodePermission permission)
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(workspace, "notes.txt"), "alpha\n");
            var session = store.New(workspace); CodeAccess.Apply(session, permission); return session;
        }
        var echo = new { executable = "cmd.exe", arguments = new[] { "/c", "echo hi" }, directory = "." };

        var full = Fresh("full", CodePermission.FullAccess);
        asked = 0;
        await Engine(step => step switch { 0 => Tool("run_command", echo), _ => Done("Done.") }).Run(full, "Say hi.", default);
        var ran = full.Activities.Single(a => a.Tool == "run_command");
        check(asked == 0 && ran.State == "Completed" && ran.Authorization == CodeFullAccess.Note, "at Full access a command runs without asking: " + ran.Authorization);

        var denied = Fresh("full-deny", CodePermission.FullAccess);
        CodeApprovalRules.Add(store.SettingsRoot, denied.Workspace, new("run_command", "cmd.exe", false, DateTimeOffset.UtcNow));
        asked = 0;
        await Engine(step => step switch { 0 => Tool("run_command", echo), _ => Done("Done.") }).Run(denied, "Say hi.", default);
        var refused = denied.Activities.Single(a => a.Tool == "run_command");
        check(asked == 0 && refused.State == "Denied" && refused.Authorization.StartsWith("Denied by project rule"), "a saved deny rule still refuses at Full access: asked " + asked + ", " + refused.State + ", " + refused.Authorization + ", " + refused.Result.Split((char)10)[0]);

        var review = Fresh("ask-edit", CodePermission.ReviewEdits);
        asked = 0;
        await Engine(step => step switch { 0 => Tool("edit_file", new { path = "notes.txt", old_text = "alpha", new_text = "ALPHA" }), _ => Done("Done.") }).Run(review, "Capitalise.", default);
        check(asked == 1, "Ask before changes still asks before an edit");

        // ── allow all commands this session ────────────────────────────────────────────────
        var auto = Fresh("session-allow", CodePermission.Auto);
        CodeSessionAllows.AllowCommands(auto.Id);
        asked = 0;
        await Engine(step => step switch { 0 => Tool("run_command", echo), _ => Done("Done.") }).Run(auto, "Say hi.", default);
        var allowed = auto.Activities.Single(a => a.Tool == "run_command");
        check(asked == 0 && allowed.State == "Completed" && allowed.Authorization == CodeSessionAllows.Note, "with commands allowed for the session, a command runs without asking");
        var other = Fresh("other-session", CodePermission.Auto);
        asked = 0;
        await Engine(step => step switch { 0 => Tool("run_command", echo), _ => Done("Done.") }).Run(other, "Say hi.", default);
        check(asked == 1, "another session still asks");
        var edits = Fresh("session-allow-edit", CodePermission.ReviewEdits);
        CodeSessionAllows.AllowCommands(edits.Id);
        asked = 0;
        await Engine(step => step switch { 0 => Tool("edit_file", new { path = "notes.txt", old_text = "alpha", new_text = "ALPHA" }), _ => Done("Done.") }).Run(edits, "Capitalise.", default);
        check(asked == 1, "the session allow answers commands only; an edit under Ask before changes still asks");
        CodeAccess.Apply(auto, CodePermission.ReadOnly);
        check(!CodeSessionAllows.Commands(auto.Id), "picking Plan ends the session allow");
        CodeSessionAllows.AllowCommands(edits.Id); CodeSessionAllows.Clear(edits.Id);
        check(!CodeSessionAllows.Commands(edits.Id), "the pill's ✕ ends it");
    }
}
