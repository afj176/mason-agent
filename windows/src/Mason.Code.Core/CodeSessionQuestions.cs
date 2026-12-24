namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §5 and §16: what waits for the user's answer. Each session has a line of its own: its
/// questions come up one at a time, in the order they were asked, and only that session shows and answers them.</summary>
/// <param name="clock">Milliseconds that only go up.</param>
public sealed class CodeSessionQuestions(Func<long>? clock = null)
{
    /// <summary>How long a question is on screen before an answer counts, so a double click never answers the next one too.</summary>
    public const int GlanceMilliseconds = 400;

    sealed class Question
    {
        public readonly TaskCompletionSource Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Up; // it is the one being asked
        public long Since;
    }
    readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    readonly Dictionary<Guid, List<Question>> lines = [];
    Guid open;

    /// <summary>A question came up, or the last one of a session is answered.</summary>
    public event Action? Changed;

    /// <summary>The session on screen now. The questions of the others wait there, unanswered.</summary>
    public void Open(Guid session)
    {
        lock (lines)
        {
            if (open == session) return;
            open = session;
            if (First(session) is { } question) question.Since = now();
        }
    }
    /// <summary>Whether this session waits for an answer; the session list marks it.</summary>
    public bool Waits(Guid session) { lock (lines) return First(session) != null; }
    /// <summary>Whether an answer to this session's question counts: it is on screen, and has been for a moment.</summary>
    public bool Counts(Guid session) { lock (lines) return open == session && First(session) is { Up: true } question && now() - question.Since >= GlanceMilliseconds; }

    /// <summary>Asks once the session's earlier questions have their answers. Stop cancels the one on screen and all behind it.</summary>
    public async Task<T> Ask<T>(Guid session, Func<Task<T>> ask, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var question = new Question();
        lock (lines)
        {
            if (!lines.TryGetValue(session, out var line)) lines[session] = line = [];
            line.Add(question);
        }
        BringUp(session);
        try
        {
            using (cancellation.Register(() => question.Turn.TrySetCanceled(cancellation))) await question.Turn.Task;
            return await ask();
        }
        finally
        {
            lock (lines) if (lines[session] is var line && line.Remove(question) && line.Count == 0) lines.Remove(session);
            BringUp(session);
        }
    }

    void BringUp(Guid session)
    {
        Question? first;
        lock (lines)
        {
            first = First(session);
            if (first is { Up: true }) return;
            if (first != null) { first.Up = true; first.Since = now(); }
        }
        first?.Turn.TrySetResult();
        Changed?.Invoke();
    }
    Question? First(Guid session) => lines.TryGetValue(session, out var line) ? line[0] : null;
}
