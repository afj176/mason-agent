using Mason.Code;

/// <summary>docs/design/review-fixes.md §24 on Windows: edit_file and the line endings of the file it changes. A CRLF is never taken
/// apart, and new lines end as the ones they replace, or else as most of the file's lines do.</summary>
static class EditEndingsChecks
{
    public static void Run(Action<bool, string> check)
    {
        void Same(string text, string old, string put, string wanted, string what, bool all = false)
        {
            string now; try { now = CodeEdits.Apply("f", text, [new(old, put, all)]).Content; } catch (Exception e) when (e is ArgumentException or InvalidDataException) { now = e.Message; }
            check(now == wanted, "an edit keeps line endings, " + what + ": " + now.Replace("\r", "␍").Replace("\n", "␊"));
        }
        const string text = "one\r\ntwo\r\nthree\r\n";
        Same(text, "\ntwo", "\nTWO", "one\r\nTWO\r\nthree\r\n", "a bare line break first");
        Same(text, "\ntwo", "\nTWO\nmore", "one\r\nTWO\r\nmore\r\nthree\r\n", "and a new line");
        Same(text, "\ntwo\nthree", "\nTWO\nTHREE", "one\r\nTWO\r\nTHREE\r\n", "with a line break in it as well");
        Same(text, "\ntwo", "", "one\r\nthree\r\n", "the line goes with its break");
        Same(text, "two\n", "TWO\n", "one\r\nTWO\r\nthree\r\n", "a bare line break last");
        Same(text, "two\n", "", "one\r\nthree\r\n", "the line goes with its break then too");
        Same(text, "\r\ntwo", "\r\nTWO", "one\r\nTWO\r\nthree\r\n", "written as the file has it");
        Same(text, "\ntwo", " two", "one two\r\nthree\r\n", "two lines become one");
        Same("one\n\ntwo\r\nthree\r\n", "\ntwo", "\nTWO", "one\n\nTWO\r\nthree\r\n", "in a file with both kinds, at a line break without a CR");
        Same("one\r\ntwo\nthree\n", "three", "THREE\nmore", "one\r\ntwo\nTHREE\nmore\n", "one stray CRLF does not give new lines a CR");
        Same("one\r\ntwo\r\nthree\nfour\nfive\r\n", "three\nfour", "THREE\nmore\nFOUR", "one\r\ntwo\r\nTHREE\nmore\nFOUR\nfive\r\n", "lines without a CR stay so among others that have one");
        Same("one\ntwo\nthree\n", "two", "TWO\r\nmore", "one\nTWO\nmore\nthree\n", "nor does the model's own text");
        Same("one\ntwo\nthree\n", "one\r\ntwo\r\n", "ONE\r\nTWO\r\n", "ONE\nTWO\nthree\n", "nor what it takes for the file's");
        Same("a\rb\ntwo\n", "two", "TWO", "a\rb\nTWO\n", "a CR that stands alone stays");
        Same("a\r\nx\r\nb\r\nx\r\n", "\nx", "\ny", "a\r\ny\r\nb\r\ny\r\n", "every place of several", all: true);
        Same("a\r\nx\r\nb\nx\nc\r\n", "x", "x\ny", "a\r\nx\r\ny\r\nb\nx\r\ny\nc\r\n", "a line without a break in it takes the usual one", all: true);
        Same("\tone\r\n\ttwo\r\n", "one\ntwo", "ONE\ntwo", "\tONE\r\n\ttwo\r\n", "matched without its indentation");
    }
}
