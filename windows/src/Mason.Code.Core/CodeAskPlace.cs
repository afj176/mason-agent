namespace Mason.Code;

/// <summary>How the question of a waiting session shows: not at all, as a line over the message box that says there is one, or
/// with its answers in the box's place.</summary>
public enum CodeAskLook { None, Line, Answers }

/// <summary>Where the keyboard is: in the message box, in a menu or form that is open, in another field, or in none of them.</summary>
public enum CodeKeyboard { Elsewhere, MessageBox, Menu, OtherField }

/// <summary>What brings a question up: the page is only drawn again; the user opened its session, or the run that asked ended in
/// the session that is open; or the user wants to see it.</summary>
public enum CodeAskCause { Redraw, Arrived, Opened }

/// <summary>Where a session that waits for an answer shows its question (docs/design/asks.md §1, review-fixes.md §5). The answers
/// take the message box's place, so they never come over a box that is in use: until it is empty and left, a line over it says
/// that there is a question. They take the keyboard only from someone who came for them, never in the middle of a word.</summary>
public sealed class CodeAskPlace
{
    public const string ShowIt = "Show it";
    public static string Waiting(string session) => session + " has a question.";

    object? question; bool opened;

    /// <param name="asked">The question that waits in the open session, or null.</param>
    /// <param name="text">Whether the message box holds text.</param>
    /// <returns>How it shows, and whether its answers take the keyboard when they come up.</returns>
    public (CodeAskLook Look, bool Keyboard) Show(object? asked, bool text, CodeKeyboard keyboard, CodeAskCause cause)
    {
        if (!Equals(asked, question)) { question = asked; opened = false; }
        if (asked == null) return (CodeAskLook.None, false);
        if (cause == CodeAskCause.Opened) opened = true;
        if (opened) return (CodeAskLook.Answers, true);
        if (text || keyboard == CodeKeyboard.Menu || keyboard == CodeKeyboard.MessageBox && cause == CodeAskCause.Redraw) return (CodeAskLook.Line, false);
        return (CodeAskLook.Answers, cause == CodeAskCause.Arrived && keyboard != CodeKeyboard.OtherField);
    }

    /// <summary>Text was put into the box while the answers are in its place: the box comes back.</summary>
    public void TextCame() => opened = false;
}
