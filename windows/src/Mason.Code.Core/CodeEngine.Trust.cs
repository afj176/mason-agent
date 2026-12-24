namespace Mason.Code;

public sealed partial class CodeEngine
{
    bool leftOutSaid;
    /// <summary>The run goes on without the parts of an untrusted project that act by themselves, and says so once.</summary>
    void LeftOut(CodeSession session)
    {
        // A helper works for a run that says it.
        if (leftOutSaid || session.HelperParent != null) return;
        leftOutSaid = true;
        session.Activities.Add(new CodeActivity { Tool = CodeTrust.LeftOutTool, State = "Completed", Result = CodeTrust.LeftOut });
        store.Save(session); Changed();
    }

    bool rulesNotReadSaid;
    /// <summary>A run whose saved rules can't be read says so once, at every access level: those that refuse don't hold in it
    /// (docs/design/review-fixes.md §1).</summary>
    void RulesNotRead(CodeSession session)
    {
        if (rulesNotReadSaid || session.HelperParent != null || CodeApprovalRules.Read(store.SettingsRoot, CodeApprovalRules.Home(session)).Problem is not { } problem) return;
        rulesNotReadSaid = true;
        session.Activities.Add(new CodeActivity { Tool = CodeApprovalRules.UnreadTool, State = "Completed", Result = problem + " " + CodeApprovalRules.Unheld });
        store.Save(session); Changed();
    }

    readonly HashSet<string> notReadSaid = [];
    /// <summary>A run goes on without workflows or language servers of the user's own that can't be read, and says once which
    /// file is wrong (docs/design/review-fixes.md §7, §26).</summary>
    void NotRead(CodeSession session, string? problem)
    {
        if (problem == null || session.HelperParent != null || !notReadSaid.Add(problem)) return;
        session.Activities.Add(new CodeActivity { Tool = CodeApprovalRules.UnreadTool, State = "Completed", Result = problem });
        store.Save(session); Changed();
    }

    /// <summary>Whether a workflow Mason starts by itself may run, as the note for its row; null when it may not. It is a
    /// command like any other (docs/design/review-fixes.md §4): saved rules answer first, then the access level or the user.</summary>
    async Task<string?> StartsWorkflow(CodeWorkspace scope, CodeSession session, string name, ProjectWorkflow workflow, CodeHookRun? hooks, CancellationToken cancellation)
    {
        var request = CodeProjectCommand.Question(scope.Root, workflow.Directory, workflow.Executable, workflow.Arguments,
            "The project's workflow " + name + ", from mason.workflows.json. Mason runs it by itself, with your Windows account.");
        if (CodeProjectCommand.Answered(store.SettingsRoot, session, ref request, name) is { } known) return known.Allowed ? known.Note : null;
        if (hooks != null) await hooks.Notify(request.Description, cancellation);
        var (state, detail) = (session.State, session.Detail);
        session.State = "Awaiting review"; session.Detail = "Review required · run command"; store.Save(session); Changed();
        string? note = null;
        bool allowed = await AskOncePerRun(request, cancellation, () =>
        {
            var again = request;
            if (CodeProjectCommand.Answered(store.SettingsRoot, session, ref again, name) is not { } settled) return null;
            note = settled.Note; return settled.Allowed;
        });
        cancellation.ThrowIfCancellationRequested();
        session.State = state; session.Detail = detail; store.Save(session); Changed();
        return !allowed ? null : note ?? (CodeSessionAllows.Commands(Asking(session)) ? CodeSessionAllows.Note : "Allowed once");
    }
}
