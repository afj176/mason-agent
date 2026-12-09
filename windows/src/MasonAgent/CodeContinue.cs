using Mason.Code;

namespace Mason;

/// <summary>Continue after the step limit (docs/design/harness-speed.md §8): the app's card button and the CLI's
/// /continue send the same request through the normal send path, and the engine starts it with a fresh step budget on
/// the same session, so the model picks up where it paused.</summary>
public static class CodeContinue
{
    public const string Button = "Continue", Command = "/continue";
    /// <summary>The request both surfaces send to resume.</summary>
    public const string Request = "Continue from where you paused.";
    /// <summary>The line under the pause in the CLI.</summary>
    public const string Hint = "/continue resumes it with a fresh step budget.";
    /// <summary>Whether the session ended paused at the step limit and is not running.</summary>
    public static bool Offered(CodeSession? session) => session is { Ending.Code: CodeRunEnding.StepLimit } && session.State is not ("Running" or "Awaiting review");
}
