using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/asks.md: ask_user with short answers, request_access at Plan, the open ask saved with the session
/// and cleared by the next message, and how a reply picks an answer.</summary>
static class AsksChecks
{
    static CodeAction Tool(string name, object arguments) => new("Fixture action.", name, JsonSerializer.SerializeToElement(arguments));

    static bool Rejects(object arguments)
    {
        try { CodeAsks.ReadQuestion(JsonSerializer.SerializeToElement(arguments)); return false; }
        catch (CodeResponseException) { return true; }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "asks"); var project = Path.Combine(home, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "README.md"), "# Avixar\n");
        using var store = new CodeStore(Path.Combine(home, "data"));

        // The tool's arguments.
        var plain = CodeAsks.ReadQuestion(JsonSerializer.SerializeToElement(new { question = "Which API version should stay?" }));
        check(plain.Options.Length == 0 && !CodeAsks.HasPanel(plain), "a question without answers is asked in words only");
        check(Rejects(new { question = "Pick", options = new[] { "Only one" } }) && Rejects(new { question = "Pick", options = new[] { "a", "b", "c", "d", "e" } }) &&
              Rejects(new { question = "Pick", options = new[] { "Same", "same" } }) && Rejects(new { question = "Pick", options = new[] { "a", "b" }, recommended = 3 }) &&
              !Rejects(new { question = "Pick", options = new[] { "a", new string('x', 81) } }) && Rejects(new { question = "Pick", options = new[] { "a", "b" }, extra = 1 }),
            "ask_user options are 2–4 different answers (never refused for length, agent-loop.md §6) and recommended names one of them");

        // ask_user with answers stops the run, keeps the question in the reply and the ask on the session.
        var asked = store.New(project); asked.Mode = "ask";
        await new CodeEngine(store, new ScriptedModel(Tool("ask_user", new { question = "Real app or a mock-up first?", options = new[] { "Build the WinUI 3 app", "HTML mock-up first", "Mock-up, then the app" }, recommended = 1 })),
            (_, _) => Task.FromResult(false), () => { }).Run(asked, "Build Avixar.", default);
        var ask = asked.Ask;
        check(asked.State == "Waiting for input" && ask != null && ask.Kind == CodeAsk.QuestionKind && ask.Options.Length == 3 && ask.Recommended == 1 &&
              asked.Turns.Last().Text.Contains("Real app or a mock-up first?") && CodeAsks.Title(ask) == "Real app or a mock-up first?" &&
              CodeAsks.Answers(ask)[0].Note == "recommended" && CodeAsks.Hint(ask) == "1–3 or Enter",
            "ask_user with answers waits for the user with the answers on the session");
        var reread = JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(Directory.GetFiles(Path.Combine(home, "data"), asked.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single()))!;
        check(reread.Ask?.Options.SequenceEqual(ask!.Options) == true && reread.Ask.Recommended == 1, "the open ask is saved with the session");
        check(CodeAsks.Pick(ask, "2")?.Message == "HTML mock-up first" && CodeAsks.Pick(ask, "4") == null && CodeAsks.Pick(ask, "the second one") == null && CodeAsks.Pick(plain, "1") == null,
            "a bare number picks that answer; anything else is sent as typed");
        await new CodeEngine(store, new ScriptedModel(new CodeAction("Building the app.", null, default)), (_, _) => Task.FromResult(false), () => { }).Run(asked, "Build the WinUI 3 app", default);
        check(asked.Ask == null, "the next message clears the open ask");

        // request_access: offered only at Plan, never to a helper, and it stops the run with the four levels.
        var plan = store.New(project); plan.Mode = "ask";
        var build = store.New(project); build.Mode = "build"; build.Permission = CodePermission.WorkspaceEdits;
        var helper = store.New(project); helper.Mode = "ask"; helper.EditScope = ["README.md"];
        check(CodeSchema.Available(plan).Contains("request_access") && !CodeSchema.Available(build).Contains("request_access") && !CodeSchema.Available(helper).Contains("request_access"),
            "request_access is offered at Plan only, and not to a helper");
        check(CodeAccess.PromptLine(plan).Contains("call request_access") && !CodeAccess.PromptLine(build).Contains("request_access"),
            "the Plan prompt line tells the model to call request_access");
        await new CodeEngine(store, new ScriptedModel(Tool("request_access", new { reason = "Building Avixar creates the project and about 14 files here." })),
            (_, _) => Task.FromResult(false), () => { }).Run(plan, "Build Avixar.", default);
        var access = plan.Ask;
        var answers = access == null ? [] : CodeAsks.Answers(access);
        check(plan.State == "Waiting for input" && access?.Kind == CodeAsk.AccessKind && plan.Turns.Last().Text.Contains("about 14 files") &&
              CodeAsks.Title(access) == "Let Mason change files?" && answers.Select(a => a.Label).SequenceEqual(["Edit files", "Ask before changes", "Auto", "Stay in Plan"]) &&
              answers[0].Note.StartsWith("recommended") && CodeAsks.Hint(access) == "1–4 or Enter · sets the access chip",
            "request_access stops the run and offers Edit files (recommended), Ask before changes, Auto and Stay in Plan");
        var edits = CodeAsks.Pick(access, "1")!;
        var message = CodeAsks.Choose(plan, edits);
        check(message == "Access is now Edit files. Go ahead." && plan.Mode == "build" && plan.Permission == CodePermission.WorkspaceEdits,
            "choosing Edit files sets the level and sends that it changed");
        var stay = CodeAsks.Answers(access!)[3];
        var still = store.New(project); still.Mode = "ask";
        check(CodeAsks.Choose(still, stay) == CodeAsks.StayMessage && still.Mode == "ask", "Stay in Plan leaves the level and asks for a description instead");
        try { CodeAsks.ReadAccess(JsonSerializer.SerializeToElement(new { reason = " " })); check(false, "a blank access reason is rejected"); }
        catch (CodeResponseException) { check(true, "a blank access reason is rejected"); }
    }
}
