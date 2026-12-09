using System.Text.Json;
using Mason.Code;

/// <summary>Stepping out of the Auto sandbox for one command (CodeStepOut), the network default that asks, the model's
/// thinking kept with each reply, and the no-model words.</summary>
static class StepOutChecks
{
    static CodeAction Tool(string name, object arguments) => new("Fixture action.", name, JsonSerializer.SerializeToElement(arguments));
    static readonly CodeAction Stop = Tool("ask_user", new { question = "Done?" });

    static bool Rejects(object arguments)
    {
        try { CodeStepOut.Wanted(JsonSerializer.SerializeToElement(arguments), CodePermission.Auto); return false; }
        catch (ArgumentException) { return true; }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "step-out"); var project = Path.Combine(home, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "README.md"), "# Avixar\n");
        using var store = new CodeStore(Path.Combine(home, "data"));
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

        // The two fields: together, with a short reason; outside Auto they change nothing.
        check(CodeStepOut.Wanted(JsonSerializer.SerializeToElement(new { outside_sandbox = true, reason = "NuGet restore needs the internet." }), CodePermission.Auto) &&
              !CodeStepOut.Wanted(JsonSerializer.SerializeToElement(new { outside_sandbox = true, reason = "NuGet restore needs the internet." }), CodePermission.ReviewEdits) &&
              !CodeStepOut.Wanted(JsonSerializer.SerializeToElement(new { outside_sandbox = false, reason = "" }), CodePermission.Auto),
            "outside_sandbox with a reason steps out in Auto only");
        check(Rejects(new { outside_sandbox = true, reason = " " }) && Rejects(new { outside_sandbox = true }) && Rejects(new { reason = "why" }) &&
              Rejects(new { outside_sandbox = "yes", reason = "why" }) && !Rejects(new { outside_sandbox = true, reason = new string('x', 301) }),
            "outside_sandbox needs a nonblank reason (never refused for its length, agent-loop.md §6), and the two come together");
        var hinted = CodeStepOut.WithHint(JsonSerializer.Serialize(new CodeCommandResult(1, "error NU1301: Unable to load the service index", false)));
        using (var parsed = JsonDocument.Parse(hinted))
            check(parsed.RootElement.GetProperty("ExitCode").GetInt32() == 1 && parsed.RootElement.GetProperty("sandbox").GetString()!.Contains("outside_sandbox true"),
                "a sandboxed failure keeps its JSON and adds the way out");

        // The tools offer the fields without requiring them, and the instructions point at them instead of giving up.
        var tools = CodeSchema.NativeTools(new HashSet<string> { "run_command", "run_shell" });
        foreach (var tool in tools.EnumerateArray())
        {
            var parameters = tool.GetProperty("function").GetProperty("parameters");
            var required = parameters.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToArray();
            check(parameters.GetProperty("properties").TryGetProperty("outside_sandbox", out _) && !required.Contains("outside_sandbox") && !required.Contains("reason") &&
                  tool.GetProperty("function").GetProperty("description").GetString()!.Contains("outside_sandbox"),
                tool.GetProperty("function").GetProperty("name").GetString() + " offers outside_sandbox and reason as optional fields");
        }
        check(CodeProtocol.Instructions.Contains("outside_sandbox") && CodeProtocol.Instructions.Contains("Microsoft.WindowsAppSDK") && CodeProtocol.Instructions.Contains("never offer that as the way forward"),
            "the instructions say to step out instead of giving up, and that WinUI 3 is a package, not a workload");

        // In Auto the user is asked first; allowed, the one command runs outside the sandbox and says so.
        var auto = store.New(project); auto.Mode = "build"; auto.Permission = CodePermission.Auto; auto.Network = CodeNetworkMode.Off;
        CodeApproval? asked = null;
        await new CodeEngine(store, new ScriptedModel(
                Tool("run_command", new { executable = cmd, arguments = new[] { "/d", "/c", "echo stepped-out" }, directory = ".", outside_sandbox = true, reason = "The restore needs nuget.org." }), Stop),
            (request, _) => { asked = request; return Task.FromResult(true); }, () => { }).Run(auto, "Restore the packages.", default);
        var ran = auto.Activities.Single(a => a.Tool == "run_command");
        check(asked != null && asked.Description.StartsWith(CodeStepOut.Title) && asked.Detail.Contains("Why: The restore needs nuget.org.") &&
              ran.State == "Completed" && ran.Result.Contains("stepped-out") && ran.Authorization.StartsWith("Outside the sandbox"),
            "in Auto, outside_sandbox asks the user first and the allowed command runs outside the sandbox");

        // Declined, nothing runs and the model is told not to repeat it.
        var declined = store.New(project); declined.Mode = "build"; declined.Permission = CodePermission.Auto;
        await new CodeEngine(store, new ScriptedModel(
                Tool("run_command", new { executable = cmd, arguments = new[] { "/d", "/c", "echo should-not-run" }, directory = ".", outside_sandbox = true, reason = "Needs the internet." }), Stop),
            (_, _) => Task.FromResult(false), () => { }).Run(declined, "Restore the packages.", default);
        var refused = declined.Activities.Single(a => a.Tool == "run_command");
        check(refused.State != "Completed" && !refused.Result.Contains("should-not-run"), "a declined step-out runs nothing");

        // The internet default: with nothing set, commands ask before each new site.
        var settings = Directory.CreateDirectory(Path.Combine(home, "settings")).FullName;
        check(CodeNetworkSettings.Computer(settings) == CodeNetworkMode.Ask && CodeNetworkSettings.CommandsAsk(CodeNetworkSettings.Computer(settings)),
            "with nothing set, commands in Auto ask before each new site");

        // The model's thinking stays with its reply.
        var thinking = store.New(project); thinking.Mode = "ask";
        await new CodeEngine(store, new ScriptedModel(new CodeAction("The README names the app.", null, default) { ReasoningContent = "  The user asks what the app is called; README.md says Avixar.  " }),
            (_, _) => Task.FromResult(false), () => { }).Run(thinking, "What is the app called?", default);
        check(thinking.Turns.Last().Role == "assistant" && thinking.Turns.Last().Reasoning == "The user asks what the app is called; README.md says Avixar.",
            "a reply keeps the model's thinking, trimmed, for the conversation to show");
        var longThought = new string('a', CodeReasoning.Limit) + "the end";
        check(CodeReasoning.Keep(longThought).EndsWith("the end") && CodeReasoning.Keep(longThought).Length == CodeReasoning.Limit + 1 && CodeReasoning.Keep(null) == "",
            "long thinking keeps its end");

        // No model, or one Mason picked: said in words.
        check(CodeModelWords.Picked("Qwen4", CodeModelWords.PickRunning) == "Using Qwen4 · this session had no model, so Mason picked it because it is the model running now. Change it under ⋯ › More › Model.",
            "a picked model is named with the reason it was picked");
    }
}
