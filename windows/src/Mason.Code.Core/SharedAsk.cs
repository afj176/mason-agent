namespace Mason.Code;

/// <summary>One request for everybody who asks for the same thing while it runs. Each of them can stop waiting by itself;
/// the request ends when nobody waits for it any more.</summary>
public sealed class SharedAsk<T>(IEqualityComparer<string>? names = null)
{
    sealed class Asked { public required Task<T> Answer; public required CancellationTokenSource Enough; public int Waiting; }
    readonly Dictionary<string, Asked> open = new(names);

    public async Task<T> Get(string name, Func<CancellationToken, Task<T>> ask, CancellationToken ct)
    {
        Asked? asked;
        lock (open)
        {
            if (!open.TryGetValue(name, out asked))
            {
                var enough = new CancellationTokenSource(); var token = enough.Token;
                open[name] = asked = new() { Answer = Task.Run(() => ask(token), token), Enough = enough };
            }
            asked.Waiting++;
        }
        try { return await asked.Answer.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            lock (open)
            {
                asked.Waiting--;
                // The next one asks again: an answer is only shared by those who waited for it together.
                if ((asked.Waiting == 0 || asked.Answer.IsCompleted) && open.TryGetValue(name, out var now) && now == asked) open.Remove(name);
                if (asked.Waiting == 0)
                {
                    asked.Enough.Cancel();
                    _ = asked.Answer.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
            }
        }
    }
}
