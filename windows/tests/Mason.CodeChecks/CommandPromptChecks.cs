using System.Text.Json;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>A command of several lines in Command Prompt, which reads only the first one: it isn't run, and the model is told
/// how to write it.</summary>
static class CommandPromptChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "command-prompt"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var session = store.New(project); session.Mode = "build"; session.Permission = CodePermission.ReviewEdits; session.Shell = CodeShellKind.CommandPrompt; session.ShellExecutable = CodeShells.Find(CodeShellKind.CommandPrompt);
        const string said = "Command Prompt runs one line. Put the commands on one line, with && or & between them.";
        static (string, string) Command(string command) => ("run_command", JsonSerializer.Serialize(new { command }));
        (string, string)[] calls = [Command("echo one> one.txt\necho two> two.txt"), Command("\r\necho one> one.txt&& (echo two> two.txt) & exit 3\r\n"),
            ("run_command", JsonSerializer.Serialize(new { executable = "cmd", arguments = new[] { "/c", "echo three> three.txt\r\necho four> four.txt" } }))];
        var asked = new List<string>();
        var server = new ScriptedModelServer((_, turn) => turn < calls.Length ? Calls("tool_calls", calls[turn]) : Words("Done."));
        await new CodeEngine(store, server.Coder(), (request, _) => { asked.Add(request.Tool + ": " + request.Description); return Task.FromResult(true); }, () => { }).Run(session, "Do it.", default);
        var ran = session.Activities.Where(a => a.Tool == "run_command").ToArray();
        check(ran is [{ State: "Failed" } several, ..] && several.Result.Contains(said) && !File.Exists(Path.Combine(project, "three.txt")), "a command of several lines isn't run, and its result says how to write it: " + (ran.Length > 0 ? ran[0].Result : ""));
        check(asked.All(a => !a.Contains("two.txt") || a.Contains("&&")), "the user isn't asked about it: " + string.Join(" · ", asked).ReplaceLineEndings(" "));
        check(ran is [_, { ExitCode: 3 }, ..] && File.ReadAllText(Path.Combine(project, "one.txt")).Trim() == "one" && File.ReadAllText(Path.Combine(project, "two.txt")).Trim() == "two", "the same commands on one line all run, with their exit code; a line break around them doesn't matter");
        check(ran is [_, _, { State: "Failed" } direct] && direct.Result.Contains(said), "cmd called as a program says the same");
        check(CodeShells.Describe(session).Contains("cmd.exe syntax, on one line with && or & between commands."), "the model is told before");
        session.Shell = CodeShellKind.PowerShell; session.ShellExecutable = CodeShells.Find(CodeShellKind.PowerShell);
        check(CodeShells.Command(session, "echo one\necho two").Arguments[^1] == "echo one\necho two" && !CodeShells.Describe(session).Contains("on one line"), "other shells take several lines as before");
    }
}
