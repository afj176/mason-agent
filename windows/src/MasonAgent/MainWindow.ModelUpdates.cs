using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

/// <summary>Newer versions of the models that are here (docs/design/model-pages.md §7): the card, Files and a model's page say so
/// from one list, and one button gets it.</summary>
public sealed partial class MainWindow
{
    ModelUpdates? modelUpdates; ModelUpdates Newest() => modelUpdates ??= new(Store.Root);
    bool lookingForNewer; readonly HashSet<string> gettingNewer = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Design review only: stands in for what Hugging Face has.</summary>
    Func<LocalModel, ModelUpdate?>? newerPreview;

    ModelUpdate? NewerOf(LocalModel m) => HubOf(m) != null ? null : newerPreview != null ? newerPreview(m) : loadedPreview != null ? null : Newest().Of(m, Queue(), libraryFiles);
    /// <summary>Asks Hugging Face while Models is open, for each repository once a day.</summary>
    async Task LookForNewer()
    {
        if (lookingForNewer || loadedPreview != null || modelScan != null) return; lookingForNewer = true;
        // Without your Hugging Face key: the daily question says nothing about who asks.
        using var hub = new HubClient();
        try { var files = ListedFiles(); if (await Task.Run(() => Newest().Check(files, hub.Inspect, discoverClosing.Token))) ModelsChanged?.Invoke(); }
        catch (OperationCanceledException) { }
        finally { lookingForNewer = false; }
    }
    /// <summary>"Newer version available" with its button, or how far it is. Null when there is none.</summary>
    FrameworkElement? NewerLine(LocalModel m)
    {
        if (ModelUpdates.Coming(m, Queue()) is { } job)
        {
            bool stopped = job.State == "Needs attention"; var far = Txt(ModelUpdate.Coming(job), 13, stopped ? Ink.Warn : Ink.Muted); far.TextWrapping = TextWrapping.WrapWholeWords;
            var open = stopped ? Link("See why", () => OpenModels(ModelsView.Files), 13) : null; return open == null ? far : Across(10, far, open);
        }
        if (NewerOf(m) is not { } newer) return null;
        bool asking = gettingNewer.Contains(m.Path); var get = Bold(asking ? "Asking Hugging Face…" : newer.Button, () => GetNewer(m), false, 30); get.IsEnabled = !asking; Accessible(get, newer.Button + ". " + ModelsPage.Name(m) + " " + BuildNameOf(m)); ToolTipService.SetToolTip(get, newer.Hint);
        return Across(12, Across(8, Spot(Ink.Accent, 7), Txt(ModelUpdate.Title, 13, strong: true)), get);
    }
    /// <summary>Reads the repository once more, so an answer from this morning can't start the wrong download, and gets what changed.</summary>
    async void GetNewer(LocalModel m)
    {
        if (loadedPreview != null || NewerOf(m) is not { } known || !gettingNewer.Add(m.Path)) return; ModelsChanged?.Invoke();
        try
        {
            if (!DownloadsReady() || modelHub == null || modelDownloads == null) { await Notice("Download", downloadsProblem ?? "Downloads aren’t available."); return; }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60)); var repository = await modelHub.Inspect(known.Repository, limit.Token); Newest().Learn(repository);
            if (ModelUpdates.Newer(m, repository.Id, repository.Variants, Queue(), libraryFiles) is not { } newer) return;
            var job = newer.Old != null ? modelDownloads.Update(newer.Old, repository, newer.Build) : modelDownloads.Enqueue(repository, newer.Build, downloadSettings.Folder);
            if (job.State is "Paused" or "Needs attention") modelDownloads.Resume(job.Id);
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or System.Text.Json.JsonException or HubSilentException) { await Notice("Download", "Hugging Face didn’t answer. Try again in a few minutes."); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { await Notice("Download", e.Message); }
        finally { gettingNewer.Remove(m.Path); ModelsChanged?.Invoke(); }
    }
}
