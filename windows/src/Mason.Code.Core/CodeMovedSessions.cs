namespace Mason.Code;

/// <summary>The sessions that moved since the window last drew them (docs/design/live-runs.md). The run in the window and one in
/// the background can both have moved: each is drawn, whichever spoke last.</summary>
public sealed class CodeMovedSessions
{
    readonly List<CodeSession> moved = [];
    bool coming;

    /// <summary>Any thread may say that one moved.</summary>
    /// <returns>Whether the window has to be asked to draw. It is on its way already when this is false.</returns>
    public bool Add(CodeSession session)
    {
        lock (moved)
        {
            if (!moved.Contains(session)) moved.Add(session);
            if (coming) return false;
            return coming = true;
        }
    }

    public CodeSession[] Take()
    {
        lock (moved) { coming = false; var all = moved.ToArray(); moved.Clear(); return all; }
    }

    /// <summary>Whether the taskbar and the notifications tell of this session. They follow the run in the window; one in the
    /// background has notifications of its own, and shows on the taskbar only while nothing works here.</summary>
    /// <param name="working">The session the run in the window works in.</param>
    public static bool Leads(CodeSession session, CodeSession? working) => working == null || session == working;
}
