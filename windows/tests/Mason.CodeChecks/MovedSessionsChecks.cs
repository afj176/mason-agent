using Mason.Code;

/// <summary>docs/design/live-runs.md: an open background session goes on while a run works in another one.</summary>
static class MovedSessionsChecks
{
    public static void Run(Action<bool, string> check)
    {
        CodeSession background = new() { Title = "Background" }, here = new() { Title = "Here" };
        var moved = new CodeMovedSessions();
        check(moved.Add(background), "the first session that moved brings the window");
        check(!moved.Add(here) && !moved.Add(here), "what moves before it comes doesn't ask again");
        var drawn = moved.Take();
        check(drawn.SequenceEqual([background, here]), "the window draws the background session and the one with the run, each once");
        check(moved.Take().Length == 0 && moved.Add(here) && moved.Take().Single() == here, "afterwards the next move brings it again");

        // The engine speaks from its own threads, faster than the window draws.
        var sessions = Enumerable.Range(0, 4).Select(_ => new CodeSession()).ToArray(); var wanted = new int[4]; var seen = new int[4]; int asked = 0, waiting = 0;
        void Draw() { foreach (var session in moved.Take()) { int i = Array.IndexOf(sessions, session); seen[i] = Volatile.Read(ref wanted[i]); } }
        var writers = sessions.Select((session, i) => Task.Run(() =>
        {
            for (int n = 0; n < 2000; n++) { Interlocked.Increment(ref wanted[i]); if (moved.Add(session)) { Interlocked.Increment(ref asked); Interlocked.Increment(ref waiting); } }
        })).ToArray();
        while (!Task.WaitAll(writers, 0) || Volatile.Read(ref waiting) > 0) if (Volatile.Read(ref waiting) > 0) { Interlocked.Decrement(ref waiting); Draw(); }
        check(seen.SequenceEqual(wanted), $"no last word of a session is lost ({asked} times drawn for {wanted.Sum()} moves)");

        check(CodeMovedSessions.Leads(here, here) && !CodeMovedSessions.Leads(background, here), "the taskbar and “Mason finished” follow the run in the window, not the background one");
        check(CodeMovedSessions.Leads(background, null), "with nothing working here the open background run shows on the taskbar");
    }
}
