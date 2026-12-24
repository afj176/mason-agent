using System.Text;

namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §5: what is typed in the terminal while Mason works or asks something. It is text for
/// the next message until it is sent; a question takes none of it, and what is left goes back to the prompt.</summary>
public sealed class CodeTypedAhead
{
    readonly StringBuilder text = new();
    bool returned;

    public bool Empty => text.Length == 0;
    public int Length => text.Length;
    /// <summary>The text as a message: without the spaces and line breaks around it.</summary>
    public string Message => text.ToString().Trim();
    public void Clear() => text.Clear();
    /// <summary>A message that could not be sent, before what was typed since.</summary>
    public void Return(string message) => text.Insert(0, Empty ? message : message + "\n");

    /// <summary>Enter, also as the line break of a pasted text.</summary>
    public static bool IsEnter(ConsoleKeyInfo key) => key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n';

    /// <summary>One key. Enter is a line break, Backspace takes the last character back, and a key that writes nothing is left out.</summary>
    public void Add(ConsoleKeyInfo key)
    {
        // A pasted line may end with both characters.
        bool second = returned && key.KeyChar == '\n'; returned = key.KeyChar == '\r';
        if (second) return;
        if (IsEnter(key)) text.Append('\n');
        else if (key.Key == ConsoleKey.Backspace)
        {
            // A character outside the basic plane is two halves.
            int last = text.Length > 1 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]) ? 2 : 1;
            text.Length = Math.Max(0, text.Length - last);
        }
        else if (key.KeyChar == '\t' || !char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
    }

    /// <summary>The end of the text on one line, for the status line.</summary>
    public string Tail(int room)
    {
        var line = string.Concat(text.ToString().Select(c => char.IsControl(c) ? ' ' : c));
        if (line.Length <= room) return line;
        int start = line.Length - room + 1;
        return "…" + line[(char.IsLowSurrogate(line[start]) ? start + 1 : start)..];
    }

    /// <summary>Takes back what was typed from a place on when it is one key and nothing else.</summary>
    internal void Forget(int from, char key)
    {
        if (from < text.Length && text.ToString(from, text.Length - from).All(c => c == '\n' || char.ToLowerInvariant(c) == key)) text.Length = from;
    }
}

/// <summary>The keys of one question in the terminal (docs/design/review-fixes.md §5). They are text for the next message until the
/// question has been in view for 0.7 seconds without another key; then the first one that answers counts. An answer that
/// came too early and was given again was no text.</summary>
public sealed class CodeQuestionKeys(CodeTypedAhead typed, string answers, long now)
{
    /// <summary>How long, in milliseconds.</summary>
    public const int Moment = 700;
    readonly int before = typed.Length;
    long last = now;

    /// <summary>Whether the question has been in view long enough to be answered.</summary>
    public bool InView(long now) => now - last >= Moment;

    /// <summary>The answer this key gives, or null when it was text.</summary>
    public char? Take(ConsoleKeyInfo key, long now)
    {
        bool counts = InView(now); last = now;
        char pressed = key.Key == ConsoleKey.Escape ? '\x1b' : char.ToLowerInvariant(key.KeyChar);
        if (!counts || !answers.Contains(pressed)) { typed.Add(key); return null; }
        typed.Forget(before, pressed);
        return pressed;
    }
}
