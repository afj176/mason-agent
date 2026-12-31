using System.Text;

namespace Mason.Code;

/// <summary>Notices while a reply arrives that its end is the same piece over and over (docs/design/repeating-replies.md §1).
/// A model that got into that does not get out by itself. <paramref name="written"/>: text that may hold copies on purpose,
/// such as a file.</summary>
public sealed class CodeReplyRepeats(bool written)
{
    /// <summary>How much of the end is looked at, and after how many new characters.</summary>
    public const int Window = 12_000, Every = 400;
    /// <summary>The copies and the characters together that stop words, the letters a piece of them has at least, and what
    /// stops written text.</summary>
    public const int Copies = 4, Characters = 800, Letters = 12, WrittenCopies = 20, WrittenCharacters = 4000;
    /// <summary>The same call with the same arguments this often in one reply.</summary>
    public const int SameCalls = 5;
    /// <summary>How often a step is asked again before the run ends.</summary>
    public const int Retries = 2;
    /// <summary>What the model reads after <see cref="CodeProtocol.ResponseRepairPrefix"/>.</summary>
    public const string AskAgain = "it repeated the same text over and over, so it was stopped. Take the next step now with one tool call, or answer in a few sentences. Say everything once.";

    readonly char[] tail = new char[2 * Window]; readonly int[] same = new int[Window];
    int held, fresh; long total, kept;

    /// <summary>The end repeats: nothing that comes after it is looked at.</summary>
    public bool Found { get; private set; }
    /// <summary>How many characters at the end of the text so far come after the first copy.</summary>
    public int Excess => Found ? (int)Math.Min(int.MaxValue, total - kept) : 0;

    /// <summary>Takes the next part of the text. True once the end repeats.</summary>
    public bool Add(ReadOnlySpan<char> part)
    {
        while (part.Length > 0 && !Found)
        {
            // The looks come at the same places however the text was cut into parts.
            int take = Math.Min(part.Length, Every - fresh);
            if (held + take > tail.Length) { Array.Copy(tail, held - Window, tail, 0, Window); held = Window; }
            part[..take].CopyTo(tail.AsSpan(held)); held += take; fresh += take; total += take; part = part[take..];
            if (fresh == Every) { fresh = 0; Look(); }
        }
        total += part.Length;
        return Found;
    }

    void Look()
    {
        int length = Math.Min(held, Window), last = held - 1;
        if (length < Characters) return;
        // same[p]: for how many characters, from the end, the text equals itself p characters earlier (the Z function).
        for (int p = 1, from = 0, to = 0; p <= length / Copies; p++)
        {
            int run = p < to ? Math.Min(to - p, same[p - from]) : 0;
            while (p + run < length && tail[last - run] == tail[last - p - run]) run++;
            same[p] = run; if (p + run > to) (from, to) = (p, p + run);
            int span = p + run;
            if (span < Characters || span < Copies * p) continue;
            // The shortest piece decides: a longer one is only several of it.
            bool words = !written && Lettered(tail.AsSpan(held - p, p));
            if (!words && (span < WrittenCharacters || span < WrittenCopies * p)) return;
            int first = held - span + p;
            Found = true; kept = total - held + first + ToEnd(tail.AsSpan(0, held), first, p); return;
        }
    }
    /// <summary>The copies seem to begin early when the text before them ends the same way. The first one is kept to the end
    /// of its line, or of its sentence when it has no line break.</summary>
    static int ToEnd(ReadOnlySpan<char> text, int first, int piece)
    {
        for (int i = 0; i < piece; i++) if (text[first + i - 1] == '\n') return i;
        for (int i = 0; i < piece; i++) if (first + i > 1 && text[first + i - 1] == ' ' && text[first + i - 2] is '.' or '!' or '?') return i;
        return 0;
    }
    static bool Lettered(ReadOnlySpan<char> piece)
    {
        int letters = 0;
        foreach (char c in piece) if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '\u00C0' and < '\u2000' or >= '\u3040' and < '\uD800' && ++letters >= Letters) return true;
        return false;
    }
}

/// <summary>The model's reply repeated itself and was stopped (docs/design/repeating-replies.md §1). Never retried as a
/// dropped connection.</summary>
public sealed class CodeReplyRepeatsException(int answer = 0, int thinking = 0) : IOException(Words)
{
    public const string Words = "The model kept repeating itself, so Mason stopped the reply. Try again, or choose another model.";
    /// <summary>What a Chat answer that ended this way is called.</summary>
    public const string State = "Repeated itself";
    /// <summary>Takes the copies after the first one off the text that arrived.</summary>
    public void Trim(StringBuilder answered, StringBuilder thought)
    {
        lock (answered) answered.Length -= Math.Min(answered.Length, answer);
        lock (thought) thought.Length -= Math.Min(thought.Length, thinking);
    }
}
