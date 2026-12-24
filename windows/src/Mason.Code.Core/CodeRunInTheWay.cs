namespace Mason.Code;

/// <summary>What a click is told when a run is in its way (docs/design/review-fixes.md §25). A run is never in the way of adding a
/// project, starting a session or opening one, and of nothing in another session but a second run and changes to files.</summary>
public static class CodeRunInTheWay
{
    public const string Here = "Stop the run first.", Access = "Change access after the current run.",
        Internet = "Change the network after the current run.", Tools = "Change the tools after the current run.";
    public static string Elsewhere(string session) => "A request is running in " + session + ". Wait for it to finish, or stop it there.";

    static bool Works(string state) => state is "Running" or "Awaiting review";
    /// <summary>Why a session can't be deleted now, or null. Only the one that works itself is kept.</summary>
    public static string? Delete(string state) => Works(state) ? "Stop the run before deleting this session." : null;
    /// <summary>Why a project with sessions in these states can't be taken off the list now, or null.</summary>
    public static string? Remove(IEnumerable<string> states) => states.Any(Works) ? "Finish or stop the project's active run before removing it." : null;
}
