namespace Mason.Code;

/// <summary>docs/design/updates-models.md A: what Ready says while something works. Setup closes the programs that use Mason's
/// files, and a background run is one of them, so the restart waits for those runs like for the one in the window.</summary>
public static class CodeUpdateWait
{
    /// <summary>For /update install, which would end them as well.</summary>
    public static string? InTheWay(int background) => background == 0 ? null : background == 1
        ? "A background run is working, and the installer would end it. /bg shows it. Run /update install again when it is done."
        : background + " background runs are working, and the installer would end them. /bg shows them. Run /update install again when they are done.";

    /// <param name="run">A request works in the window.</param>
    /// <param name="answer">A chat message is being answered.</param>
    /// <param name="background">How many background runs work, in any project.</param>
    /// <param name="waits">The restart was chosen, and waits for the work to end.</param>
    /// <param name="onQuit">"When I quit" was chosen.</param>
    public static (string Body, string Restart) Card(string version, bool run, bool answer, int background, bool waits, bool onQuit)
    {
        string here = run || waits && !answer && background == 0 ? "this run" : answer ? "this answer" : "";
        string others = background == 0 ? "" : background == 1 ? "a background run" : background + " background runs";
        bool several = background > 1 || background == 1 && here.Length > 0;
        string restart = background > 0 ? several ? "Restart when they end" : "Restart when it ends" : here.Length > 0 ? "Restart when " + here + " ends" : "Restart now";
        if (onQuit) return ($"Verified. Mason {version} installs when you quit" + (background > 0 ? ", unless a background run still works then." : "."), restart);
        if (background == 0) return (waits ? $"Verified. Mason restarts when {here} ends and reopens this session." : "Verified. Mason restarts and reopens this session.", restart);
        string working = here.Length > 0 ? here + " and " + others : others;
        return ("Verified. " + char.ToUpperInvariant(working[0]) + working[1..] + (several ? " are" : " is") + " working. Mason restarts when " + (several ? "they end" : "it ends") + " and reopens this session.", restart);
    }
}
