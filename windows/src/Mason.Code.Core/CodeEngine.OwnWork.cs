namespace Mason.Code;

public sealed partial class CodeEngine
{
    /// <summary>What the user saves while the request is at work (docs/design/review-fixes.md §2). A helper's steps are its run's.</summary>
    CodeUserSaves? userSaves;
    CodeUserSaves? Saves => HelperOf == null ? userSaves : HelperOf.Saves;
    /// <summary>How many steps of its own this engine is in, one inside the other.</summary>
    int working;
    /// <summary>What a step looks at again once a question in the middle of it is answered.</summary>
    Func<Task>? answered;

    /// <summary>Tools that change no file of the project by themselves. The edit tools and helpers note what they change, and what a job or
    /// a terminal does goes on between the steps.</summary>
    static bool LeavesFiles(string tool) => ReadOnlyTools.Contains(tool) || ChangesFiles(tool) || tool is "search_files" or "git_status" or "repository_map" or "navigate_code"
        or "find_symbol" or "inspect_symbol" or "web_fetch" or "web_search" or "read_documentation" or "read_skill" or "enable_tools" or "suggest_note" or "delegate_task" or "delegate_readonly"
        or "poll_job" or "stop_job" or "terminal_status" or "terminal_input" or "terminal_stop" or CodePlanStep.Tool or CodeDesignTools.ViewTool;

    /// <summary>A step in which Mason's own work can change files without an edit tool, until it is disposed. What it changes is Mason's,
    /// and what changed since the last one is the user's.</summary>
    async Task<IAsyncDisposable> Work(CodeSession session, CodeWorkspace scope)
    {
        var versions = OwnVersions(session, scope);
        if (working++ == 0 && Saves is { } saves) await saves.Enter();
        versions.Work();
        return new OwnWork(this, versions);
    }

    sealed class OwnWork(CodeEngine engine, CodeOwnVersions versions) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            versions.Done();
            if (--engine.working == 0 && engine.Saves is { } saves) await saves.Leave();
        }
    }

    /// <summary>While a question is open Mason does nothing, so what changes then is the user's.</summary>
    async Task<T> Paused<T>(Func<Task<T>> question)
    {
        var (versions, saves) = working > 0 ? (ownVersions, Saves) : default;
        versions?.Done();
        if (saves != null) await saves.Leave();
        T said;
        try { said = await question(); }
        finally
        {
            if (saves != null) await saves.Enter();
            versions?.Work();
        }
        if (answered != null) await answered();
        return said;
    }

    bool TerminalsRun(CodeSession session) => session.Terminals.Count > 0 && new LocalTasks(store.SettingsRoot) is var tasks && session.Terminals.Any(id => tasks.Status(id).Active);
}
