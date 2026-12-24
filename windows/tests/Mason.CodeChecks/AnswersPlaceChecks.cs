using Mason.Code;
using static Mason.Code.CodeAskCause;
using static Mason.Code.CodeKeyboard;

/// <summary>docs/design/asks.md §1, review-fixes.md §5: the answers never take the place of a message box that is in use, and
/// never take the keyboard in the middle of a word. The question is said over the box until it is free.</summary>
static class AnswersPlaceChecks
{
    public static void Run(Action<bool, string> check)
    {
        var ask = new CodeAsk { Text = "Which theme?", Options = ["Light", "Dark"] };
        static CodeAskPlace New() => new();
        const CodeAskLook none = CodeAskLook.None, line = CodeAskLook.Line, answers = CodeAskLook.Answers;

        check(New().Show(ask, false, Elsewhere, Arrived) == (answers, true), "opening a session that waits shows the answers, and the keyboard is theirs");
        check(New().Show(ask, false, MessageBox, Arrived) == (answers, true), "so does a run that ends with a question while the box is empty, also after Enter in it");
        check(New().Show(ask, true, Elsewhere, Arrived) == (line, false) && New().Show(ask, true, MessageBox, Arrived) == (line, false), "a box that holds text stays, with a line over it");
        check(New().Show(ask, false, OtherField, Arrived) == (answers, false), "someone who writes in another field, such as a note, keeps the keyboard");
        check(New().Show(ask, false, Menu, Arrived) == (line, false), "nothing comes up behind a menu or a form that is open");
        check(CodeAskPlace.Waiting("Beta") == "Beta has a question.", "the line names the session");

        // Alpha runs; Beta waits for an answer, is open, and someone writes in its box. Then Alpha's run ends.
        var place = New();
        check(place.Show(null, false, Elsewhere, Arrived) == (none, false), "while a run works nothing is asked");
        check(place.Show(ask, true, MessageBox, Redraw) == (line, false), "when it ends, what is being written stays");
        check(place.Show(ask, false, MessageBox, Redraw) == (line, false), "also when the box is emptied and still has the keyboard");
        check(place.Show(ask, false, Elsewhere, Redraw) == (answers, false), "empty and left, it makes room for the answers, which don't take the keyboard");
        check(place.Show(ask, false, OtherField, Redraw) == (answers, false), "and they stay");

        place = New(); place.Show(ask, true, MessageBox, Redraw);
        check(place.Show(ask, true, MessageBox, Opened) == (answers, true), "the line's button shows them over a text, with the keyboard");
        check(place.Show(ask, true, Elsewhere, Redraw) == (answers, true), "and they stay when the page is drawn again");
        place.TextCame();
        check(place.Show(ask, true, Elsewhere, Redraw) == (line, false), "text that something puts into the box brings the box back");

        place = New(); place.Show(ask, false, Elsewhere, Opened);
        var next = new CodeAsk { Text = "Which font?", Options = ["Serif", "Sans"] };
        check(place.Show(next, true, MessageBox, Redraw) == (line, false), "the next question is not shown because the last one was");
        check(place.Show(null, false, Elsewhere, Redraw) == (none, false) && place.Show(ask, true, MessageBox, Redraw) == (line, false), "nor is one that comes again after a run");
        check(New().Show("design/home.html", true, Elsewhere, Opened) == (answers, true), "a question the user calls for comes at once");
    }
}
