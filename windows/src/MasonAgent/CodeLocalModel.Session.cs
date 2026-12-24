using Mason.Code;

namespace Mason;

/// <summary>The one model a session works with (docs/design/models-page.md): it writes the code, reviews it and looks at
/// pages. It takes its turn on the graphics card and names each side call in the live run. The engine keeps the workspace,
/// permission and completion checks.</summary>
public sealed class SessionModel(CodeLocalModel model, string profileRoot, Action<string>? progress = null, bool background = false, Action<bool>? waitingForGpu = null) :
    ICodeContextModel, ICodeBrowserOperator, ICodeChangeReviewer, ICodeInvestigator, ICodeVisualJudge, ICodeImageReader
{
    public Task<bool> ReadsImages(CancellationToken ct) => model.CanSeeImages(ct);
    public Task<string?> VisualJudge(CancellationToken ct) => model.VisualJudge(ct);
    /// <summary>Carries the request on with another model, after the user chose to switch (models-page.md).</summary>
    public void SwitchTo(AiEndpointProfile next, string key) => model.SwitchTo(next, key);

    async Task<T> Invoke<T>(string purpose, Func<Task<T>> work, CancellationToken ct, string? label = null)
    {
        // A secondary call shows as a named live row with its time (live-runs.md); a step shows its own thinking and text.
        var sink = label == null ? null : CodeLive.Sink.Value;
        sink?.ModelCallStarted(purpose, label!);
        try
        {
            // B7: one request at a time on the GPU across the app, the CLI and background runs; the foreground goes first.
            progress?.Invoke("Waiting for " + model.ModelIdentity);
            using (await CodeGpuTurns.Take(profileRoot, background, waiting => { if (waiting) progress?.Invoke(CodeGpuTurns.Waiting); waitingForGpu?.Invoke(waiting); }, ct))
            {
                progress?.Invoke(model.ModelIdentity);
                return await work();
            }
        }
        finally { sink?.ModelCallEnded(purpose); }
    }
    public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> text, CancellationToken ct) =>
        Invoke("Step", () => model.Next(messages, text, ct), ct);
    public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct) =>
        Invoke("Context", () => model.Measure(messages, digest, ct), ct);
    public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) =>
        Invoke("Context", () => model.Summarize(messages, ct), ct, "Compacting the conversation");
    public Task<ReviewFinding[]> ReviewChanges(string request, IReadOnlyList<ReviewSource> sources, CancellationToken ct) =>
        Invoke("Review", () => model.ReviewChanges(request, sources, ct), ct, "Reading the changes");
    public Task<WorkerFinding[]> Investigate(string question, CodeFile[] files, CancellationToken ct) =>
        Invoke("Question", () => model.Investigate(question, files, ct), ct, "Looking into it");
    public Task<ComputerAction> ChooseAction(string task, ComputerObservation observation, IReadOnlyList<string> history, CancellationToken ct) =>
        Invoke("Page", () => model.ChooseAction(task, observation, history, ct), ct, "Trying the page in a browser");
    public Task<CodeVisualVerdict> JudgePage(string request, DesktopFrame frame, CancellationToken ct) =>
        Invoke("Page", () => model.JudgePage(request, frame, ct), ct, "Looking at the page");
}

public sealed partial class CodeLocalModel
{
    /// <summary>The name shown while it works: the saved name, else the server's model.</summary>
    public string ModelIdentity => profile.Name == "Local AI connection" ? profile.Model : profile.DisplayName;
    internal void SwitchTo(AiEndpointProfile next, string nextKey)
    {
        lock (serverGate) { profile = next; key = nextKey; server = null; declaresVision = null; learned = null; }
    }
    // The server's identity and controls (/v1/models, /props), read once per run (live-runs.md) and again after a minute
    // or after a failed request. Each step's model call no longer asks twice.
    readonly object serverGate = new(); (ChatServerInfo Info, DateTime At)? server;
    async Task<ChatServerInfo> Server(LocalAiClient client, CancellationToken ct)
    {
        lock (serverGate) if (server is { } known && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(1)) return known.Info;
        var info = await client.ChatServer(profile, key, ct).ConfigureAwait(false);
        lock (serverGate) server = (info, DateTime.UtcNow);
        return info;
    }
}
