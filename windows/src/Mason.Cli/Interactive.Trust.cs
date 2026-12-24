using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §4: mason asks once whether it may work in a folder. A pipe and `mason exec` have
/// nobody to ask: the run goes on without the parts of the project that act by themselves, and says so.</summary>
internal sealed partial class Interactive
{
    /// <summary>Whether mason goes on in this folder. Nothing of the folder was read yet, and nothing changes when the user leaves.</summary>
    /// <param name="yes">--trust: the user's answer, given beforehand.</param>
    static bool Enter(string host, string folder, bool yes = false)
    {
        if (CodeTrust.Trusted(host, folder)) return true;
        if (!yes && !Term.Interactive) return true;
        // A background run's copy is trusted with its project, so the project is what the user is asked about.
        var asked = CodeTrust.ProjectOf(host, folder);
        if (!yes && !AskTrust(asked)) return false;
        if (CodeTrust.Trust(host, asked) is { } note) Term.Line(Term.Paint(Term.Yellow, "  " + note));
        return true;
    }

    static bool AskTrust(string folder)
    {
        string bar = Term.Paint(Term.Yellow, "  ▌ "); int room = Math.Max(20, Term.Width - 6);
        Term.Line();
        Term.Line(bar + Term.Paint(Term.Bold, CodeTrust.Title));
        var path = CodeVisible.Line(folder);
        for (int at = 0; at < path.Length; at += room) Term.Line(bar + path.Substring(at, Math.Min(room, path.Length - at)));
        foreach (var line in Wrap(CodeTrust.Text, room)) Term.Line(bar + Term.Paint(Term.Dim, line));
        Term.Write("  " + Term.Paint(Term.Accent, "1") + " " + CodeTrust.Accept + "   " + Term.Paint(Term.Accent, "2") + " " + CodeTrust.Leave + "  › ");
        // Ctrl+C leaves too: before the session starts nothing else listens to it.
        using var cancelled = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancelled.Cancel(); };
        Console.CancelKeyPress += stop;
        try
        {
            bool trusted = Choose("12\x1b", cancelled.Token) == '1';
            Term.Line(trusted ? CodeTrust.Accept : CodeTrust.Leave);
            return trusted;
        }
        finally { Console.CancelKeyPress -= stop; }
    }

    static readonly HashSet<string> said = [];
    /// <summary>What a run says about itself, or false for any other activity: what it left out of a folder that isn't trusted,
    /// or saved rules that can't be read. A line of its own in a terminal; a script reads it once, on stderr, apart from the
    /// answers.</summary>
    internal static bool SayAboutRun(CodeActivity activity)
    {
        if (activity.Tool is not (CodeTrust.LeftOutTool or CodeApprovalRules.UnreadTool)) return false;
        if (Term.Interactive)
            foreach (var line in CodeVisible.Wrap("── " + activity.Result + " ──", Math.Max(20, Term.Width - 4))) Term.Line(Term.Paint(Term.Dim, "  " + line));
        else if (said.Add(activity.Result)) Console.Error.WriteLine(activity.Result);
        return true;
    }
}
