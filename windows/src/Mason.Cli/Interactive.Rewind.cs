using System.Diagnostics;
using Mason.Code;

/// <summary>
/// /rewind (steps-and-rewind.md §5): rewind the session to before one of your messages, putting back the files, the
/// conversation, or both. On a terminal it is a list of your messages to pick with the arrows; Enter rewinds both,
/// f the files only, c the conversation only, Esc leaves. Piped, it is /rewind N [files|conversation|both]. Esc Esc on
/// an empty prompt opens it. The request text then goes back on the prompt line, ready to change and send again.
/// </summary>
internal sealed partial class Interactive
{
    void RewindTo(string rest)
    {
        var requests = CodeTurnRewind.Requests(store, session);
        if (requests.Count == 0) { Term.Line(Term.Paint(Term.Dim, "  Nothing to rewind: you haven't sent a message in this session yet.")); return; }
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int? number = words.Length > 0 && int.TryParse(words[0], out var n) ? n : null;
        RewindScope? scope = RewindScope.Both;
        if (words.Length > 1) scope = CodeTurnRewind.ParseScope(string.Join(' ', words[1..]));
        if (words.Length > 0 && (number == null || scope == null))
            throw new ArgumentException("Use /rewind NUMBER [files|conversation|both], with a number from the /rewind list.");
        if (number == null)
        {
            if (!Term.Interactive || !Term.Ansi) { ListRequests(requests); return; }
            (number, scope) = PickRequest(requests);
            if (number == null) { Term.Line(Term.Paint(Term.Dim, "  Left as it was.")); return; }
        }
        if (number < 1 || number > requests.Count) throw new ArgumentException("Use a number from 1 to " + requests.Count + ".");
        var done = CodeTurnRewind.Apply(store, session, requests[number.Value - 1].Turn.Id, scope!.Value);
        Term.Line(Term.Paint(Term.Green, "  ✓ " + done.Summary));
        // Your message goes back on the prompt line so you can change it and send it again.
        if (scope != RewindScope.Files && Term.Interactive) Term.Type(done.Draft);
    }

    static void ListRequests(IReadOnlyList<(int Number, CodeTurn Turn, int Files)> requests)
    {
        Term.Line();
        foreach (var (number, turn, files) in requests)
            Term.Line($"  {Term.Paint(Term.Dim, number.ToString().PadLeft(2))}  {Term.Clip(turn.Text.ReplaceLineEndings(" "), Math.Max(20, Term.Width - 30))}" + Term.Paint(Term.Dim, "  ·  " + FilesWord(files)));
        Term.Line(Term.Paint(Term.Dim, "  Rewind to before one with /rewind NUMBER [files|conversation|both]. Both is the default."));
    }

    static string FilesWord(int files) => files == 0 ? "no files" : files == 1 ? "1 file" : files + " files";

    /// <summary>The list on a terminal, newest message chosen. Returns the number and what to put back, or null when left.</summary>
    (int?, RewindScope?) PickRequest(IReadOnlyList<(int Number, CodeTurn Turn, int Files)> requests)
    {
        int at = requests.Count - 1, height = 0;
        int first = Math.Max(0, requests.Count - 12);
        List<string> Draw()
        {
            first = Math.Clamp(first, Math.Max(0, at - 11), at);
            var lines = new List<string> { "", Term.Paint(Term.Bold, "  Rewind to before which message?") };
            for (int i = first; i < Math.Min(requests.Count, first + 12); i++)
            {
                var (number, turn, files) = requests[i];
                string text = Term.Clip(turn.Text.ReplaceLineEndings(" "), Math.Max(20, Term.Width - 28));
                lines.Add(i == at
                    ? "  " + Term.Paint(Term.Accent + Term.Bold, "›") + " " + Term.Paint(Term.Dim, number.ToString().PadLeft(2)) + "  " + Term.Paint(Term.Bold, text) + Term.Paint(Term.Dim, "  ·  " + FilesWord(files))
                    : "    " + Term.Paint(Term.Dim, number.ToString().PadLeft(2)) + "  " + text + Term.Paint(Term.Dim, "  ·  " + FilesWord(files)));
            }
            lines.Add(Term.Paint(Term.Dim, "  ↑↓ choose · Enter files and conversation · f files only · c conversation only · Esc cancel"));
            return lines;
        }
        DrainKeys();
        height = Term.Block(Draw(), 0);
        while (true)
        {
            var key = Console.ReadKey(true);
            switch (key.Key)
            {
                case ConsoleKey.UpArrow: at = Math.Max(0, at - 1); break;
                case ConsoleKey.DownArrow: at = Math.Min(requests.Count - 1, at + 1); break;
                case ConsoleKey.Home: at = 0; break;
                case ConsoleKey.End: at = requests.Count - 1; break;
                case ConsoleKey.Enter: return (requests[at].Number, RewindScope.Both);
                case ConsoleKey.F: return (requests[at].Number, RewindScope.Files);
                case ConsoleKey.C: return (requests[at].Number, RewindScope.Conversation);
                case ConsoleKey.Escape or ConsoleKey.Q: return (null, null);
                default:
                    if (key.KeyChar is >= '1' and <= '9' && key.KeyChar - '0' <= requests.Count) at = key.KeyChar - '1';
                    break;
            }
            height = Term.Block(Draw(), height);
        }
    }

    enum PromptStart { Typed, Rewind, Interrupt }

    /// <summary>
    /// Waits for the first key of a prompt. Esc then Esc within about 0.7 s asks for /rewind; any other keys are put back
    /// into the console's input so ReadLine sees them as typed. Ctrl+C is reported rather than lost.
    /// </summary>
    async Task<PromptStart> FirstKey()
    {
        while (!Console.KeyAvailable)
        {
            if (Volatile.Read(ref interrupts) > 0) return PromptStart.Interrupt;
            await Task.Delay(15);
        }
        var key = Console.ReadKey(true);
        if (key.Key == ConsoleKey.Escape)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 700 && !Console.KeyAvailable) await Task.Delay(15);
            if (!Console.KeyAvailable) return PromptStart.Typed;
            var second = Console.ReadKey(true);
            if (second.Key == ConsoleKey.Escape) return PromptStart.Rewind;
            key = second;
        }
        var keys = new List<ConsoleKeyInfo> { key };
        while (Console.KeyAvailable) keys.Add(Console.ReadKey(true));
        Term.Type(keys);
        return PromptStart.Typed;
    }
}
