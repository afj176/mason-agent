using System.Diagnostics;

namespace Mason.Code;

/// <summary>One thread with a queue, as the app's window has, that knows how long its longest turn took.</summary>
sealed class WindowThread : SynchronizationContext
{
    readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Work, object? State)> queue = [];
    public override void Post(SendOrPostCallback work, object? state) => queue.Add((work, state));
    public static (TimeSpan Longest, T Result) Run<T>(Func<Task<T>> work)
    {
        var longest = TimeSpan.Zero; T result = default!; Exception? failed = null;
        var thread = new Thread(() =>
        {
            var window = new WindowThread(); SetSynchronizationContext(window); Task<T>? running = null;
            window.Post(_ => { running = work(); running.ContinueWith(_ => window.queue.CompleteAdding(), TaskScheduler.Default); }, null);
            foreach (var (turn, state) in window.queue.GetConsumingEnumerable()) { var clock = Stopwatch.StartNew(); turn(state); if (clock.Elapsed > longest) longest = clock.Elapsed; }
            try { result = running!.GetAwaiter().GetResult(); } catch (Exception e) { failed = e; }
        });
        thread.Start(); thread.Join();
        return failed == null ? (longest, result) : throw failed;
    }
}
