using Mason;
using Mason.Code;

/// <summary>
/// Model downloads in the terminal session, with the app's words (models-page.md M4): progress as
/// "3.1 of 7.4 GB · 38 MB/s · 2 min left", and Pause, Resume and Cancel. The session keeps one download queue
/// (model-downloads.json under the data folder) for as long as mason runs, so a download can keep going in the
/// background; a paused download, and one still running when mason quits, resumes from its partial file later —
/// in this session, the next one, or the app.
/// </summary>
internal sealed partial class Interactive
{
    ModelDownloads? downloadQueue;
    HubClient? downloadHub;

    /// <summary>The session's download queue, opened on first use. Null when the app holds it (one owner at a time).</summary>
    ModelDownloads? DownloadQueue(bool quiet = false)
    {
        if (downloadQueue != null) return downloadQueue;
        try
        {
            Directory.CreateDirectory(Downloads().Folder);
            downloadHub = Hub();
            downloadQueue = new ModelDownloads(host, downloadHub, ModelDiscovery.CommonLocations().Where(x => x.Name.StartsWith("Hugging Face", StringComparison.Ordinal)).Select(x => x.Path)) { InUse = folder => Loaded.Any(s => s.Model.Path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) };
            if (downloadQueue.Lost is { } lost && !quiet) Term.Line(Term.Paint(Term.Yellow, "  " + lost));
            return downloadQueue;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            downloadHub?.Dispose(); downloadHub = null;
            if (!quiet) Term.Line(Term.Paint(Term.Yellow, e is ModelDownloads.DownloadsElsewhereException ? "  Mason Agent is open and owns the download queue. Pause, resume or cancel downloads there (Models › Files), or close the app and try again." : "  Downloads aren't available: " + e.Message));
            return null;
        }
    }

    /// <summary>At the end of the session: a running download stops safely and stays resumable.</summary>
    public async Task CloseDownloads()
    {
        if (downloadQueue != null)
        {
            bool running = downloadQueue.Snapshot().Any(j => j.Active || j.State == "Queued");
            await downloadQueue.DisposeAsync();
            if (running) Term.Line(Term.Paint(Term.Dim, "  The download is paused. /models resume continues it next time."));
        }
        downloadHub?.Dispose();
        downloadQueue = null; downloadHub = null;
    }

    /// <summary>Downloads as saved, read without taking the queue (the app may hold it).</summary>
    ModelDownload[] SavedDownloads()
    {
        if (downloadQueue != null) return downloadQueue.Snapshot();
        try { return [.. Mason.Code.CodeSavedFile.Read<List<ModelDownload>>(Path.Combine(host, "model-downloads.json"), "The downloads") ?? []]; }
        catch (IOException) { return []; }
    }

    static string DownloadName(ModelDownload j) => (j.Name + " " + QuickSetup.Quant(j.Variant)).Trim();
    static string DownloadProgress(ModelDownload j) => j.Waits ? j.Detail : j is { State: "Downloading", Notice.Length: > 0 } ? j.Notice : ModelsPage.DownloadLine(j.Received, j.Total, j.State, j.BytesPerSecond);

    /// <summary>The DOWNLOADS lines under /models: every download not yet finished, paused ones included.</summary>
    void DownloadsSection()
    {
        var jobs = SavedDownloads().Where(j => !j.Terminal).ToArray();
        if (jobs.Length == 0) return;
        Term.Line();
        Term.Line(Term.Paint(Term.Dim, "  DOWNLOADS"));
        foreach (var j in jobs)
        {
            var words = ModelsPage.DownloadActions(j.State);
            Term.Line("  " + Cell(DownloadName(j), 40) + Term.Paint(j.State == "Downloading" ? Term.Accent : j.State == "Needs attention" ? Term.Red : Term.Dim, Cell(j.Percent.ToString("0") + "%", 6))
                + DownloadProgress(j) + Term.Paint(Term.Dim, "  " + string.Join(" · ", words.Select(w => "/models " + (w == "Retry" ? "resume" : w.ToLowerInvariant()) + " " + j.Name))));
        }
    }

    /// <summary>The one download a name means. No name: the only one that fits; several: say which to name.</summary>
    ModelDownload? NamedDownload(ModelDownload[] jobs, string query, Func<ModelDownload, bool> fits, string verb)
    {
        var found = jobs.Where(fits).Where(j => ModelsPage.DownloadNamed(j.Repository, j.Variant, query.Trim())).ToArray();
        if (found.Length == 1) return found[0];
        if (found.Length == 0) { Term.Line(Term.Paint(Term.Yellow, query.Trim().Length == 0 ? $"  No download to {verb}." : $"  No download to {verb} matches \"{query.Trim()}\".")); return null; }
        Term.Line(Term.Paint(Term.Yellow, $"  More than one download can {verb}. Name one:"));
        foreach (var j in found) Term.Line("    " + Cell(j.Name, 40) + Term.Paint(Term.Dim, DownloadProgress(j)));
        return null;
    }

    async Task<ModelDownload> WaitFor(ModelDownloads queue, Guid id, Func<ModelDownload, bool> done)
    {
        var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        var job = queue.Snapshot().First(j => j.Id == id);
        while (!done(job) && DateTimeOffset.UtcNow < until) { await Task.Delay(100); job = queue.Snapshot().First(j => j.Id == id); }
        return job;
    }

    /// <summary>/models pause [name]: stops a download safely; its partial file stays for /models resume.</summary>
    async Task PauseDownload(string name)
    {
        if (DownloadQueue() is not { } queue) return;
        if (NamedDownload(queue.Snapshot(), name, j => j.Active || j.State == "Queued", "pause") is not { } job) return;
        queue.Pause(job.Id);
        job = await WaitFor(queue, job.Id, j => j.State != "Pausing");
        Term.Line("  " + Term.Paint(Term.Yellow, "Paused " + DownloadName(job)) + Term.Paint(Term.Dim, " · " + DownloadProgress(job)));
        Term.Line(Term.Paint(Term.Dim, $"  /models resume {job.Name} continues it, now or after mason restarts."));
    }

    /// <summary>/models resume [name]: continues a paused (or failed) download from its partial file.</summary>
    async Task ResumeDownload(string name)
    {
        if (DownloadQueue() is not { } queue) return;
        if (NamedDownload(queue.Snapshot(), name, j => j.State is "Paused" or "Needs attention", "resume") is not { } job) return;
        queue.Resume(job.Id);
        Term.Line("  " + Term.Paint(Term.Bold, "Resuming " + DownloadName(job)) + Term.Paint(Term.Dim, " · " + DownloadProgress(job with { State = "Downloading", BytesPerSecond = 0 })));
        await Finish(await FollowDownload(queue, job.Id));
    }

    /// <summary>/models cancel [name]: stops a download and deletes its partial file.</summary>
    async Task CancelDownload(string name)
    {
        if (DownloadQueue() is not { } queue) return;
        if (NamedDownload(queue.Snapshot(), name, j => !j.Terminal, "cancel") is not { } job) return;
        if (!Confirm($"Cancel the download of {DownloadName(job)}? Its partial file is deleted.")) return;
        queue.Pause(job.Id, cancel: true);
        job = await WaitFor(queue, job.Id, j => j.State == "Cancelled");
        Term.Line("  Cancelled " + DownloadName(job) + Term.Paint(Term.Dim, " · " + job.Detail));
    }

    /// <summary>Shows one download's progress. Esc pauses it; Enter leaves it going in the background.</summary>
    async Task<ModelDownload> FollowDownload(ModelDownloads queue, Guid id)
    {
        using var stop = new CancellationTokenSource(); run = stop; bool pausing = false;
        var job = queue.Snapshot().First(j => j.Id == id);
        try
        {
            while (true)
            {
                job = queue.Snapshot().First(j => j.Id == id);
                if (job.State is "Ready in library" or "Cancelled" or "Needs attention" or "Paused") break;
                bool leave = false;
                if (Term.Interactive) foreach (var key in Term.Keys())
                    if (key.Key == ConsoleKey.Escape) stop.Cancel();
                    else if (CodeTypedAhead.IsEnter(key) && !pausing) leave = true;
                    else Typed.Add(key);
                if (leave) break;
                if (stop.IsCancellationRequested && !pausing) { pausing = true; queue.Pause(id); }
                string line = job.State == "Verifying files" ? $"Verifying files · {job.VerifiedFiles} of {job.Files.Length}" : ModelsPage.DownloadChip(DownloadName(job), job.State, job.Percent) + " · " + DownloadProgress(job);
                Term.Status($"  {line}  ·  Esc pauses · Enter keeps it going in the background");
                await Task.Delay(200);
            }
        }
        finally { run = null; Term.Status(""); }
        return job;
    }

    /// <summary>What a followed download ended as. True when it is in the library.</summary>
    async Task<bool> Finish(ModelDownload job)
    {
        switch (job.State)
        {
            case "Ready in library":
                Term.Line(Term.Paint(Term.Green, "  ✓ Downloaded and verified") + Term.Paint(Term.Dim, "  " + job.Folder));
                await Task.CompletedTask;
                return true;
            case "Paused" when job.Waits:
                Term.Line(Term.Paint(Term.Green, "  ✓ ") + job.Detail + Term.Paint(Term.Dim, "  /models stop unloads it."));
                return false;
            case "Paused":
                Term.Line(Term.Paint(Term.Yellow, $"  Paused at {job.Percent:0}% · {DownloadProgress(job)}") + Term.Paint(Term.Dim, $"  /models resume {job.Name} continues it, now or after mason restarts."));
                return false;
            case "Cancelled":
                Term.Line("  Cancelled " + DownloadName(job) + Term.Paint(Term.Dim, " · " + job.Detail));
                return false;
            case "Needs attention":
                Term.Line(Term.Paint(Term.Red, "  ✗ Needs attention. ") + job.Detail + Term.Paint(Term.Dim, $"  /models resume {job.Name} tries again."));
                return false;
            default:
                Term.Line(Term.Paint(Term.Dim, $"  Still downloading in the background · /models shows it · /models pause {job.Name} pauses it."));
                return false;
        }
    }
}
