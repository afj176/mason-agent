namespace Mason.Code;

/// <summary>A message on its way into a session that did not come from its box, or had to wait outside it.</summary>
/// <param name="Resume">Continue on a paused request.</param>
/// <param name="Work">What the app starts in the session in place of a message (design variants).</param>
public sealed record CodeOutgoing(Guid Session, string Text, bool Resume = false, Func<CodeEngine, CodeSession, CancellationToken, Task>? Work = null);

/// <summary>docs/design/review-fixes.md §18: the messages waiting for a model. Each waits in the session it was sent in, with
/// the text it had, whatever is open meanwhile. The text leaves the message box but stays in the session's draft until the run
/// has it, so a failed load, Cancel and closing Mason all bring it back.</summary>
public sealed class CodeHeldMessages
{
    readonly List<CodeOutgoing> waiting = [];
    readonly Dictionary<Guid, string> boxes = []; // what is typed in a session's box beside what waits there

    /// <summary>The one to send next: they go in the order they were sent.</summary>
    public CodeOutgoing? Next => waiting.Count > 0 ? waiting[0] : null;
    public bool In(Guid session) => waiting.Any(m => m.Session == session);

    /// <summary>A second message in the same session joins the one waiting there, so both go as one request.</summary>
    public void Add(CodeOutgoing message)
    {
        int last = waiting.FindLastIndex(m => m.Session == message.Session);
        if (last < 0 || message.Work != null || waiting[last].Work != null) { waiting.Add(message); return; }
        var first = waiting[last];
        if (first.Text == message.Text) return;
        waiting[last] = first with { Text = Join(first.Text, message.Text), Resume = false };
    }

    /// <summary>What the session's draft says while <paramref name="box"/> is in its message box: what waits, then that.
    /// Continue and work the app starts are not text of the user's, so they are not in it.</summary>
    public string Draft(Guid session, string box)
    {
        if (!In(session)) { boxes.Remove(session); return box; }
        boxes[session] = box;
        return waiting.Where(m => m.Session == session && m is { Resume: false, Work: null }).Select(m => m.Text).Append(box).Aggregate(Join);
    }
    /// <summary>What the message box shows for a session with this draft: what waits is left out.</summary>
    public string Box(Guid session, string draft) => In(session) ? boxes.GetValueOrDefault(session, "") : draft;

    public void Remove(CodeOutgoing message) => waiting.Remove(message);
    /// <summary>The run has it now. What stays in its session's draft: what else waits there, and what is typed in its box.</summary>
    public string Taken(CodeOutgoing message, string draft)
    {
        string box = Box(message.Session, draft);
        waiting.Remove(message);
        return Draft(message.Session, box);
    }
    /// <summary>What stays in the draft of a session that isn't open any more, when <paramref name="text"/> went from its box
    /// another way: what waits there, and what was typed since.</summary>
    public string Sent(Guid session, string draft, string text)
    {
        string box = Box(session, draft);
        return Draft(session, box.Trim() == text.Trim() ? "" : box);
    }
    /// <summary>What waits in one session, or everywhere, is not sent. The text goes back to its box: the draft says it already.</summary>
    public void GiveBack(Guid? session = null) => waiting.RemoveAll(m => session == null || m.Session == session);

    /// <summary>What stays in a message box when <paramref name="sent"/> has gone from it: what was typed after it.</summary>
    public static string Rest(string box, string sent) => sent.Length > 0 && box.StartsWith(sent, StringComparison.Ordinal) ? box[sent.Length..] : box;

    static string Join(string first, string then) => then.Trim().Length == 0 ? first : first.Length == 0 ? then : first + "\n\n" + then;
}
