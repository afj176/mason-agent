using Microsoft.Playwright;

namespace Mason.Code;

/// <summary>A script that never pauses keeps its page from answering, and what was asked of the page never comes back. A page
/// that is silent for <see cref="Patience"/> has its script stopped, which lets the step that waited go on, and the visit
/// says so. A page that needs that again and again is closed.</summary>
internal sealed class CodePageWatch : IAsyncDisposable
{
    internal static TimeSpan Patience = TimeSpan.FromSeconds(10);
    internal const string Stopped = "A script on the page ran without a pause and was stopped, so the page may not have done all it should.", Closed = "A script on the page runs without a pause each time, so the page was closed.";
    readonly CancellationTokenSource over = new();
    readonly Task watching;
    public CodePageWatch(IPage page, ICDPSession session, Action<string> say) => watching = Watch(page, session, say, over.Token);

    static async Task Watch(IPage page, ICDPSession session, Action<string> say, CancellationToken ct)
    {
        try
        {
            for (int stops = 0; ; )
            {
                await Task.Delay(500, ct);
                var answer = Quiet(session.SendAsync("Runtime.evaluate", new() { ["expression"] = "1" }));
                if (await Task.WhenAny(answer, Task.Delay(Patience, ct)) == answer) continue;
                ct.ThrowIfCancellationRequested();
                if (++stops == 3) { say(Closed); await Quiet(page.CloseAsync()); return; }
                say(Stopped);
                await Quiet(session.SendAsync("Runtime.terminateExecution"));
            }
        }
        catch (OperationCanceledException) { }
    }
    /// <summary>The page can go elsewhere or close while it is asked.</summary>
    static async Task Quiet(Task asked)
    {
        try { await asked; }
        catch (Exception e) when (e is PlaywrightException or TimeoutException or ObjectDisposedException or OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync() { over.Cancel(); await watching; over.Dispose(); }
}
