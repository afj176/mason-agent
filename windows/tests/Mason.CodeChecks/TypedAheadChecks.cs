using Mason.Code;

/// <summary>docs/design/review-fixes.md §5: what is typed in the terminal while Mason works or asks is text for the next message.
/// A question takes a key only when it has been in view for 0.7 seconds without another one.</summary>
static class TypedAheadChecks
{
    static ConsoleKeyInfo Key(char c) => c switch
    {
        '\r' => new(c, ConsoleKey.Enter, false, false, false), '\n' => new(c, ConsoleKey.J, false, false, true), '\b' => new(c, ConsoleKey.Backspace, false, false, false),
        '\x1b' => new(c, ConsoleKey.Escape, false, false, false), _ => new(c, char.IsAsciiLetter(c) ? (ConsoleKey)char.ToUpperInvariant(c) : 0, false, false, false)
    };
    static readonly ConsoleKeyInfo Arrow = new('\0', ConsoleKey.UpArrow, false, false, false);

    public static void Run(Action<bool, string> check)
    {
        // ── the text ─────────────────────────────────────────────────────────────────────────
        var typed = new CodeTypedAhead();
        void Type(string keys) { foreach (var c in keys) typed.Add(Key(c)); }
        Type("fix the tesst\b\bt 😀\b é日本"); typed.Add(Arrow); Type("\x1b\t!");
        check(typed.Message == "fix the test  é日本\t!", "keys become text, and Backspace takes one character back: " + typed.Message);
        typed.Clear(); check(typed is { Empty: true, Message: "" }, "nothing is left after it was sent");
        Type("\b\b"); check(typed.Empty, "Backspace in an empty text does nothing");
        Type("one\r\ttwo\r\nthree\n\nfour\r\r"); check(typed.Message == "one\n\ttwo\nthree\n\nfour", "a line end is one line break, whichever characters it came with: " + typed.Message.ReplaceLineEndings("⏎"));
        check(typed.Tail(40) == "one  two three  four  " && typed.Tail(8) == "… four  ", "the status line shows its end on one line: " + typed.Tail(8));
        typed.Clear(); Type("😀😀😀"); check(typed.Tail(4) == "…😀", "and never half a character: " + typed.Tail(4));
        typed.Clear(); typed.Return("first\nsecond"); check(typed.Message == "first\nsecond", "a message that could not be sent is text again");
        typed.Clear(); Type("later"); typed.Return("first"); check(typed.Message == "first\nlater", "before what was typed since: " + typed.Message.ReplaceLineEndings("⏎"));

        // ── a question ───────────────────────────────────────────────────────────────────────
        long now = 0; CodeQuestionKeys question = new(typed, "", 0);
        void Ask(string answers) { typed.Clear(); now = 5000; question = new(typed, answers, now); }
        char? After(int wait, char key) => question.Take(Key(key), now += wait);
        Ask("yan\x1b");
        check(After(0, 'y') == null && After(300, 'e') == null && After(690, 's') == null && After(400, 'a') == null && After(100, 'n') == null, "letters typed for the next message answer nothing");
        check(After(700, 'n') == 'n' && typed.Message == "yesan", "after 0.7 seconds without a key the answer counts, and the text is kept: " + typed.Message);
        Ask("yn\x1b"); check(After(800, 'Y') == 'y' && typed.Empty, "a question that has been in view is answered with one key");
        Ask("yn\x1b"); check(After(900, 'x') == null && After(100, 'y') == null && After(750, 'y') == 'y' && typed.Message == "xy", "a key that answers nothing is text, and the moment begins again");
        Ask("yn\x1b"); check(After(100, 'y') == null && After(200, '\r') == null && After(800, 'y') == 'y' && typed.Empty, "an answer that came too early and was given again leaves nothing behind");
        Ask("yn\x1b"); check(After(100, 'n') == null && After(800, 'y') == 'y' && typed.Message == "n", "another answer than the one typed too early leaves it as text");
        Ask("yn\x1b"); check(After(100, '\x1b') == null && After(800, '\x1b') == '\x1b' && typed.Empty, "Esc answers after the same moment");
        Ask("yn\r\x1b"); check(After(100, '\r') == null && After(800, '\r') == '\r' && typed.Empty, "Enter too, where it is an answer");
        typed.Clear(); foreach (var c in "also fix yy") typed.Add(Key(c)); question = new(typed, "yn", now);
        check(After(100, 'y') == null && After(800, 'y') == 'y' && typed.Message == "also fix yy", "what was typed before the question stays as it was: " + typed.Message);
        Ask(""); check(!question.InView(now + 699) && question.InView(now + 700) && After(500, 'x') == null && !question.InView(now + 300) && question.InView(now + 700), "a question that is answered with a line waits the same moment");
    }
}
