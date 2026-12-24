using System.Diagnostics;

namespace Mason.Code;

/// <summary>Questions wait in line, one at a time, in the order they came (docs/design/review-fixes.md §16). Helpers that work
/// side by side share the line of the request they work for, so the app and the terminal never have two questions to show at once.</summary>
sealed class CodeQuestionLine
{
    readonly object gate = new();
    Task last = Task.CompletedTask;

    /// <summary>Asks once every question that came before is answered. Stop ends the wait of all of them; none that was still
    /// waiting is asked any more.</summary>
    public async Task<bool> Ask(Func<Task<bool>> ask, CancellationToken stop)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task before;
        lock (gate) { before = last; last = done.Task; }
        try
        {
            await before.WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            return await ask();
        }
        finally
        {
            // One that leaves early doesn't let the next past the question on the screen.
            if (before.IsCompleted) done.SetResult();
            else _ = before.ContinueWith(_ => done.SetResult(), TaskScheduler.Default);
        }
    }
}

/// <summary>The time a request has waited for the user, which never counts toward its time limit (docs/design/agent-loop.md §8).
/// Waits of helpers side by side overlap and count once.</summary>
sealed class CodeWaitClock
{
    readonly object gate = new();
    int open;
    long since, total;

    public bool Waiting { get { lock (gate) return open > 0; } }
    public void Start() { lock (gate) if (open++ == 0) since = Stopwatch.GetTimestamp(); }
    public void Stop() { lock (gate) if (--open == 0) total += Stopwatch.GetTimestamp() - since; }
    public void Reset() { lock (gate) total = 0; }
    public TimeSpan Waited { get { lock (gate) return TimeSpan.FromSeconds((total + (open > 0 ? Stopwatch.GetTimestamp() - since : 0)) / (double)Stopwatch.Frequency); } }
}
