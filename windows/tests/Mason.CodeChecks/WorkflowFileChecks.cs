using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §7: a mason.workflows.json that can't be read leaves the workflows out, and the run says
/// which file and why. Fields Mason doesn't know are ignored.</summary>
static class WorkflowFileChecks
{
    const string LeftOut = "This project's workflows were left out. ";

    /// <summary>A model that runs its steps, then answers, and keeps what it was told first.</summary>
    sealed class Model(params CodeAction[] steps) : ICodeModel
    {
        int step; public string System = ""; public string Last = "";
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            System = messages[0].Content; Last = messages[^1].Content;
            return Task.FromResult(step < steps.Length ? steps[step++] : new CodeAction("Done.", null, default));
        }
    }
    static CodeAction Tool(string name, object arguments) => new("", name, JsonSerializer.SerializeToElement(arguments));

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "workflow-file"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile")); int count = 0;
        CodeSession Fresh(string file, CodePermission level = CodePermission.FullAccess)
        {
            var project = Path.Combine(root, "project-" + ++count); Directory.CreateDirectory(Path.Combine(project, "app"));
            File.WriteAllText(Path.Combine(project, "mason.workflows.json"), file); CodeTrust.Trust(store.SettingsRoot, project);
            var session = store.New(project); CodeAccess.Apply(session, level); return session;
        }
        async Task<Model> Ask(CodeSession session, params CodeAction[] steps)
        {
            var model = new Model(steps); await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { }).Run(session, "What does this project do?", default); return model;
        }
        static string[] Notes(CodeSession session) => session.Activities.Where(a => a.Tool == CodeApprovalRules.UnreadTool).Select(a => a.Result).ToArray();
        static string Manifest(string flow, string name = "hi") => "{\"version\":1,\"workflows\":{\"" + name + "\":" + flow + "}}";
        const string good = "{\"executable\":\"cmd.exe\",\"arguments\":[\"/d\",\"/c\",\"echo hello\"]}";

        foreach (var (what, file) in new[]
        {
            ("with fields Mason doesn't know", "{\"$schema\":\"x\",\"version\":1,\"workflows\":{\"hi\":{\"executable\":\"cmd.exe\",\"arguments\":[\"/d\",\"/c\",\"echo hello\"],\"description\":\"Says hello\",\"timeout\":{\"seconds\":5}}}}"),
            ("saved with a mark for its encoding", "\uFEFF" + Manifest(good)), ("with other capitals", "{\"Version\":1,\"Workflows\":{\"hi\":{\"Executable\":\"cmd.exe\",\"Arguments\":[\"/d\",\"/c\",\"echo hello\"],\"Directory\":\"app\"}}}")
        })
        {
            var session = Fresh(file); var model = await Ask(session, Tool("enable_tools", new { group = "workflows" }), Tool("run_workflow", new { name = "hi" }));
            check(session.State == "Completed" && Notes(session).Length == 0 && model.System.Contains("Project workflow names: hi.") && session.Activities[^1] is { Tool: "run_workflow", State: "Completed" } ran && ran.Result.Contains("hello"),
                "a workflow file " + what + " is used: " + session.State + " · " + session.Detail + " · " + string.Join(" / ", session.Activities.Select(a => a.Tool + " " + a.Result)));
        }

        const string version = "mason.workflows.json must be version 1 with at most 24 workflows.", bad = "The workflow hi in mason.workflows.json is not valid.";
        foreach (var (what, file, words) in new[]
        {
            ("a missing comma", "{\n  \"version\": 1\n  \"workflows\": {}\n}", "Line 3 of mason.workflows.json is not valid JSON."), ("nothing in it", "", "Line 1 of mason.workflows.json is not valid JSON."),
            ("a list", "[]", version), ("no workflows", "{\"version\":1}", version), ("another version", "{\"version\":2,\"workflows\":{}}", version), ("a version in words", "{\"version\":\"one\",\"workflows\":{}}", version),
            ("no program", Manifest("{\"executable\":\"\",\"arguments\":[]}"), bad), ("arguments that are not a list", Manifest("{\"executable\":\"cmd.exe\",\"arguments\":\"/c dir\"}"), bad), ("nothing for a workflow", Manifest("null"), bad),
            ("a name with a space", Manifest(good, "say hi"), "The workflow say hi in mason.workflows.json is not valid."),
            ("an unknown moment", Manifest("{\"executable\":\"cmd.exe\",\"events\":[\"onSave\"]}"), "The workflow hi in mason.workflows.json names an event other than afterPlan, afterEdit or beforeVerify."),
            ("a folder that isn't there", Manifest("{\"executable\":\"cmd.exe\",\"directory\":\"nowhere\"}"), "The workflow hi in mason.workflows.json runs in a folder that is not in this project.")
        })
        {
            var session = Fresh(file); var model = await Ask(session);
            check(session.State == "Completed" && session.Turns.Last().Text == "Done." && Notes(session).SequenceEqual([LeftOut + words]) && !model.System.Contains("Project workflow names"),
                "a workflow file with " + what + " leaves the workflows out and says why: " + session.State + " · " + session.Detail + " · " + string.Join(" / ", Notes(session)));
        }

        // What it asks for before a check can't be read either, so the check counts as not run.
        var changed = Fresh(Manifest(good).Replace("}}", ",}}")); var asked = await Ask(changed, Tool("write_file", new { path = "a.txt", content = "alpha\n" }), Tool("enable_tools", new { group = "workflows" }), Tool("run_workflow", new { name = "hi" }));
        check(changed is { State: "Completed", Verification: "Project verification not run" } && changed.Activities[^1] is { Tool: "run_workflow", State: "Failed" } refused && refused.Result.Contains(LeftOut + "Line 1 of mason.workflows.json is not valid JSON."),
            "the check before a commit isn't waived, and the model reads why a workflow doesn't run: " + changed.Verification + " · " + changed.Activities[^1].Result);
        var plan = Fresh("[]", CodePermission.ReadOnly); await Ask(plan);
        check(plan.State == "Completed" && Notes(plan).Length == 1, "it is said at Plan too");
        var none = Fresh(""); File.Delete(Path.Combine(none.Workspace, "mason.workflows.json")); await Ask(none);
        check(none is { State: "Completed", Verification: null } && Notes(none).Length == 0, "a project without the file says nothing");
    }
}
