using System.Collections.Concurrent;

namespace Mason.Code;

/// <summary>A command from the project's own files that Mason starts by itself: a workflow before a check, the server Compare
/// needs. It is a command like any other (docs/design/review-fixes.md §4): the user sees it and answers, unless a saved rule or
/// the access level did.</summary>
public static class CodeProjectCommand
{
    internal static CodeApproval Question(string project, string directory, string executable, IReadOnlyList<string> arguments, string what)
    {
        var line = CodeCommand.Shown(executable, arguments);
        var folder = directory.Replace('\\', '/').Trim('/') is { Length: > 0 } inside ? inside : ".";
        return new("run_command", line, "in " + (folder == "." ? "the project" : folder) + "\n\n" + what)
        {
            Subject = line, Exact = folder, Command = CodeRuleCommand.Program(project, Path.GetFullPath(Path.Combine(project, folder)), executable, arguments)
        };
    }

    /// <summary>The answer nobody has to be asked for, with the note for the command's row; null when the user decides, and
    /// then the question holds what "Always allow…" would save.</summary>
    /// <param name="workflow">The workflow's name, which a rule may allow as well: one saved when the model asked to run it.</param>
    internal static (bool Allowed, string Note)? Answered(string settingsRoot, CodeSession session, ref CodeApproval request, string? workflow = null)
    {
        if (Ruled(settingsRoot, session, ref request, workflow) is { } rule)
            return rule.Allow ? (true, "Allowed by project rule · " + (rule.Subject.Length == 0 ? "any" : rule.Subject)) : (false, CodeApprovalRules.Denied(rule));
        if (CodeAccess.IsFull(session)) return (true, CodeFullAccess.Note);
        return CodeSessionAllows.Commands(CodeEngine.Asking(session)) ? (true, CodeSessionAllows.Note) : null;
    }

    /// <summary>The saved rule for the command or for the workflow's name, when there is one. One that refuses wins.</summary>
    static CodeApprovalRule? Ruled(string settingsRoot, CodeSession session, ref CodeApproval request, string? workflow)
    {
        var rules = CodeApprovalRules.Load(settingsRoot, CodeApprovalRules.Home(session));
        var said = CodeApprovalRules.Judge(rules, request, request.Command!.Project);
        request = request with { Offer = said.Offer };
        CodeApprovalRule?[] saved = [said.Rule, workflow == null ? null : CodeApprovalRules.Match(rules, "run_workflow", workflow)];
        return saved.FirstOrDefault(r => r is { Allow: false }) ?? saved.FirstOrDefault(r => r != null);
    }

    /// <summary>Whether the workflow of a milestone may run now: a saved rule answers before the access level. Throws when a
    /// rule refuses it. A milestone without a workflow, which the user checks by eye, needs no answer.</summary>
    public static bool MayCheck(string settingsRoot, CodeWorkspace scope, CodeSession session, string name)
    {
        if (name.Length > 0 && ProjectWorkflows.Load(scope).Workflows.TryGetValue(name, out var workflow))
        {
            var request = Question(scope.Root, workflow.Directory, workflow.Executable, workflow.Arguments, "");
            if (Ruled(settingsRoot, session, ref request, name) is { } rule)
                return rule.Allow ? true : throw new UnauthorizedAccessException("A saved rule for this project says never to run this command.");
        }
        return session.Mode != "ask" && session.Permission >= CodePermission.Auto;
    }

    static readonly ConcurrentDictionary<(Guid Session, string Command), bool> allowed = new();

    /// <summary>Whether the project's preview server may start for Compare. The user is asked once per command and session; in a
    /// folder that isn't trusted it never starts.</summary>
    internal static async Task<bool> Preview(string settingsRoot, CodeSession session, string executable, string[] arguments, Func<CodeApproval, CancellationToken, Task<bool>> ask, CancellationToken token)
    {
        if (!CodeTrust.Trusted(settingsRoot, session.Workspace)) return false;
        var request = Question(session.Workspace, ".", executable, arguments, "The project's own server, from its launch.json. Compare opens the built page there. It runs with your Windows account until Mason closes.");
        if (Answered(settingsRoot, session, ref request) is { } known) return known.Allowed;
        if (allowed.ContainsKey((session.Id, request.RuleSubject))) return true;
        if (!await ask(CodeApprovalRules.Asked(settingsRoot, session, request), token)) return false;
        allowed[(session.Id, request.RuleSubject)] = true;
        return true;
    }
}
