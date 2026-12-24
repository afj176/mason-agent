using System.Text;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §5: what is typed while Mason works or asks belongs to the next message.</summary>
internal sealed partial class Interactive
{
    static readonly CodeTypedAhead Typed = new();

    /// <summary>Waits for one of the given keys; a question takes them once it has been in view for a moment. Returns '\0' when
    /// cancelled or when there is no terminal to ask.</summary>
    static char Choose(string keys, CancellationToken cancellation)
    {
        if (!Term.Interactive) return '\0';
        var question = new CodeQuestionKeys(Typed, keys, Environment.TickCount64);
        while (!cancellation.IsCancellationRequested)
        {
            if (!Console.KeyAvailable) { Thread.Sleep(30); continue; }
            if (question.Take(Console.ReadKey(true), Environment.TickCount64) is { } answer) return answer;
        }
        return '\0';
    }

    /// <summary>The same moment for a question that is answered with a line: Enter pressed for something else doesn't answer it.
    /// <paramref name="below"/>: the question's line has ended, so what is typed meanwhile shows under it.</summary>
    static void ComesIntoView(bool below = false)
    {
        if (!Term.Interactive) return;
        var question = new CodeQuestionKeys(Typed, "", Environment.TickCount64);
        while (!question.InView(Environment.TickCount64))
        {
            if (!Console.KeyAvailable) { Thread.Sleep(30); continue; }
            question.Take(Console.ReadKey(true), Environment.TickCount64);
            if (below) Term.Status(TypedLine(Later));
        }
        if (below) Term.Status("");
    }
    /// <summary>The answer to a question that is answered with a line; null when it was left, or without a terminal to ask.</summary>
    static string? AnswerLine()
    {
        if (!Term.Interactive) return null;
        ComesIntoView();
        var answer = Console.ReadLine();
        // An answer typed too early and given again is no text.
        if (answer != null && Typed.Message.Equals(answer.Trim(), StringComparison.OrdinalIgnoreCase)) Typed.Clear();
        return answer;
    }
    const string Later = "for your next message";
    static string TypedLine(string note) => Typed.Empty ? "" : "  " + Term.Paint(Term.Accent + Term.Bold, "›") + " " + Typed.Tail(Math.Max(20, Term.Width - 10 - note.Length)) + Term.Paint(Term.Dim, "  · " + note);

    /// <summary>Whether Esc was pressed while Mason works. Anything else that was typed is kept for the prompt.</summary>
    static bool EscapePressed()
    {
        bool escape = false;
        if (Term.Interactive) foreach (var key in Term.Keys()) if (key.Key == ConsoleKey.Escape) escape = true; else Typed.Add(key);
        return escape;
    }

    /// <summary>Whether an Enter just read is a line break of a pasted text: the next line is there at once.</summary>
    static bool MoreFollows()
    {
        if (!Console.KeyAvailable) Thread.Sleep(25);
        return Console.KeyAvailable;
    }

    /// <summary>What was typed and not sent comes back to the prompt: its last line to go on with, the lines before it as entered.
    /// False when nothing was typed.</summary>
    static bool PutBack(StringBuilder text)
    {
        if (!Term.Interactive || Typed.Empty) return false;
        // Keys that came after it stay behind it.
        var after = Term.Keys(); var lines = Typed.Message.Split('\n'); Typed.Clear();
        foreach (var line in lines[..^1]) { Term.Line(line); Term.Write(Term.Paint(Term.Dim, "  … ")); text.Append(line).Append('\n'); }
        Term.Type(lines[^1]); Term.Type(after);
        return true;
    }
}
