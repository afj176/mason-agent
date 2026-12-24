namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §7: what Mason asks the model's server besides a step's reply (how long a prompt is, a
/// summary) is asked again after a drop, as the reply is. When that doesn't help the run pauses with Continue.</summary>
sealed class CodeSteadyModel(ICodeContextModel model, Action<string>? progress = null) : ICodeContextModel
{
    public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken cancellation) =>
        Asked(() => model.Measure(messages, digest, cancellation), cancellation);
    public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken cancellation) =>
        Asked(() => model.Summarize(messages, cancellation), cancellation);
    public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken cancellation) =>
        model.Next(messages, onMessage, cancellation);

    async Task<T> Asked<T>(Func<Task<T>> ask, CancellationToken cancellation)
    {
        bool again = false;
        var answer = await CodeModelDrops.Retry(ask, (attempt, wait, _) =>
        {
            again = true;
            progress?.Invoke($"The model server dropped the request · asking again in {Math.Max(1, (int)Math.Round(wait.TotalSeconds))}s ({attempt}/{CodeModelDrops.Backoff.Count})");
        }, cancellation);
        if (again) progress?.Invoke("Working · Preparing the next response");
        return answer;
    }
}
