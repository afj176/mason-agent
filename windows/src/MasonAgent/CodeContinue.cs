using Mason.Code;

namespace Mason;

/// <summary>Continue after a pause (docs/design/harness-speed.md §8): the app's card button and the CLI's /continue go
/// through the normal send path (held models, records, the live view) but start the run with <see cref="CodeEngine.Continue"/>,
/// which goes on with the same request, with a fresh step budget, on the same session.</summary>
public static class CodeContinue
{
    public const string Button = "Continue", Command = "/continue";
    /// <summary>The request the engine records for a resume.</summary>
    public const string Request = CodeEngine.ContinueRequest;
    /// <summary>The line under the pause in the CLI. The hint of some endings already names the command; then there is none.</summary>
    public const string Hint = "/continue goes on from where it stopped.";
    public static string? HintFor(CodeSession session) =>
        Offered(session) && !CodeRunEnding.Hint(session.Ending!.Code).Contains(Command, StringComparison.Ordinal) ? Hint : null;
    /// <summary>What the app's button does, for a screen reader.</summary>
    public const string Name = Button + " this request from where it stopped";
    /// <summary>Whether the engine can resume the session (<see cref="CodeEngine.CanContinue"/>): the latest request paused at
    /// its step or time limit, lost its model server, got no answer or was stopped, and nothing is running.</summary>
    public static bool Offered(CodeSession? session) => session != null && CodeEngine.CanContinue(session);
}
