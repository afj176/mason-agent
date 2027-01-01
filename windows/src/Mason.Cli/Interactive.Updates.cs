using Mason;
using Mason.Code;

/// <summary>Newer versions of the models that are here, from the same list as the app's (docs/design/model-pages.md §7).</summary>
internal sealed partial class Interactive
{
    ModelUpdates? modelUpdates; ModelUpdates Newest() => modelUpdates ??= new(host);
    ModelUpdate? NewerOf(LocalModel m) => Newest().Of(m, SavedDownloads(), local);

    /// <summary>Asks Hugging Face for what wasn't asked for today. It gives up after a few seconds: the list matters more.</summary>
    async Task LookForNewer()
    {
        // Without your Hugging Face key: the daily question says nothing about who asks.
        using var hub = new HubClient();
        try { await Busy("Looking for newer versions of your models", async (ct, _) => { using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(8)); return await Newest().Check(local, hub.Inspect, limit.Token); }); }
        catch (OperationCanceledException) { }
    }
    /// <summary>"Newer version available  /models update 3 gets it, 10.4 GB", or how far it is.</summary>
    string? NewerLine(LocalModel m)
    {
        if (ModelUpdates.Coming(m, SavedDownloads()) is { } job) return Term.Paint(job.State == "Needs attention" ? Term.Yellow : Term.Dim, ModelUpdate.Coming(job));
        if (NewerOf(m) is not { } newer) return null; int number = Array.FindIndex(local, x => x.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase)) + 1;
        return Term.Paint(Term.Accent, ModelUpdate.Title) + "  " + Term.Paint(Term.Accent, "/models update" + (number > 0 ? " " + number : "")) + Dim(" gets it, " + ModelsPage.Size(newer.Fetch));
    }
    /// <summary>A newer version that waited for its model to be unloaded takes its place.</summary>
    void NewerInPlace() { if (SavedDownloads().Any(j => j.Waits)) DownloadQueue(quiet: true)?.Unloaded(); }

    /// <summary>/models update [NUMBER|NAME]: the newer version of a file, of the model in use, or of the only one that has one.</summary>
    async Task UpdateModel(string wanted)
    {
        if (local.Length == 0) await Scan(); await LookForNewer(); LocalModel? file;
        if (wanted.Length > 0) file = int.TryParse(wanted, out int n) && n >= 1 && n <= local.Length ? local[n - 1] : local.FirstOrDefault(m => (ModelsPage.Name(m) + " " + ModelLadder.QuantLabel(m)).Contains(wanted, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("No model on this computer matches \"" + wanted + "\". /models library lists them.");
        else
        {
            var all = local.Where(m => NewerOf(m) != null).ToArray(); file = all.FirstOrDefault(m => m.Path == InUse?.Model.Path) ?? (all.Length == 1 ? all[0] : null);
            if (file == null)
            {
                Term.Line(all.Length == 0 ? "  " + Newest().Nothing(local) : "  " + Term.Paint(Term.Bold, ModelUpdate.Title));
                foreach (var m in all) Term.Line("    " + Cell(ModelsPage.Name(m) + " " + BuildOf(m), 48) + NewerLine(m)); return;
            }
        }
        string name = ModelsPage.Name(file) + " " + BuildOf(file);
        if (ModelUpdates.Coming(file, SavedDownloads()) is { } coming) { Term.Line("  " + ModelUpdate.Coming(coming) + Dim(coming.Waits ? "" : "  /models resume " + coming.Name)); return; }
        if (ModelLadder.Repository(file) is not { } repository) { Term.Line("  " + name + Dim(" didn’t come from Hugging Face, so Mason doesn’t know of a newer one.")); return; }
        // An answer from this morning can't start the wrong download: the repository is read once more.
        using var hub = Hub(); HubRepository now;
        try { now = await Busy("Reading " + repository, (ct, _) => hub.Inspect(repository, ct)); }
        catch (Exception e) when (Hubs(e)) { Term.Line("  " + Term.Paint(Term.Yellow, e is HubMissingException ? repository + " isn’t on Hugging Face any more." : Trouble(e))); return; }
        Newest().Learn(now);
        if (ModelUpdates.Newer(file, now.Id, now.Variants, SavedDownloads(), local) is not { } newer) { Term.Line("  " + name + " is up to date."); return; }
        Term.Line("  " + Term.Paint(Term.Bold, ModelUpdate.Title) + "  " + name + Dim("  " + ModelsPage.Size(newer.Fetch) + " to download. " + newer.Hint));
        if (!Confirm("Update it?") || DownloadQueue() is not { } queue) return;
        var job = newer.Old != null ? queue.Update(newer.Old, now, newer.Build) : queue.Enqueue(now, newer.Build, Downloads().Folder);
        if (job.State is "Paused" or "Needs attention") queue.Resume(job.Id);
        if (await Finish(await FollowDownload(queue, job.Id))) local = [];
    }
}
