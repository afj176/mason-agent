using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Mason.Code;

namespace Mason;

/// <summary>A Hugging Face model on the Models card before it is downloaded (docs/design/model-fit.md, section 9): only the
/// header of its file is read, by the same reader and into the same card as a file on this PC.</summary>
public sealed partial class MainWindow
{
    /// <summary>The Hugging Face build on the card. <see cref="Model"/> stands in for its file; <see cref="Profile"/> comes with the header.</summary>
    sealed record HubCard(HubModel Listed, HubRepository Repository, HubVariant Variant, LocalModel Model)
    {
        public ModelMemoryProfile? Profile { get; init; }
        public (AbilityGroup[] Groups, ModelDeclaration? Merged, string? Specialty)? About { get; init; }
        public bool Failed { get; init; }
    }
    HubCard? hubCard;
    HubCard? HubOf(LocalModel m) => hubCard is { } hub && hub.Model.Path == m.Path ? hub : null;

    /// <summary>The model on the card when a Hugging Face one was opened: its file on this PC once it is there.</summary>
    LocalModel? HubCardModel(LocalModel[] files)
    {
        if (hubCard is not { } hub || cardPath != hub.Model.Path) return null;
        if (OnThisPc(hub.Variant, files) is { } here)
        {
            // The size picked before the download is kept.
            if (setupDrafts.Remove(hub.Model.Path, out var draft)) setupDrafts[here.Path] = draft;
            cardPath = here.Path; hubCard = null; return here;
        }
        return hub.Model;
    }
    static LocalModel? OnThisPc(HubVariant variant, LocalModel[] files) => variant.Weights is not { Length: > 0 } weights ? null
        : files.FirstOrDefault(f => f.Format == "GGUF" && Path.GetFileName(f.Path).Equals(Path.GetFileName(weights[0].Path), StringComparison.OrdinalIgnoreCase) && f.Bytes == weights.Sum(w => w.Size));

    /// <summary>Opens a result on the card and reads its header. Get works meanwhile.</summary>
    async void OpenHub(HubModel listed, HubRepository repository, HubVariant variant)
    {
        if (variant.Weights.Length == 0) return;
        if (OnThisPc(variant, ListedFiles()) is { } here) { cardPath = here.Path; OpenModels(ModelsView.Card); return; }
        var stand = new LocalModel(listed.Name, "hf://" + repository.Id + "/" + repository.Revision + "/" + variant.Weights[0].Path, repository.Id, "GGUF", "Chat", variant.Weights.Sum(f => f.Size), "") { Architecture = listed.Architecture };
        var opened = hubCard = new(listed, repository, variant, stand); cardPath = stand.Path; setupDrafts.Remove(stand.Path);
        OpenModels(ModelsView.Card); ModelsChanged?.Invoke();
        if (modelHub == null || hubPreview != null) return;
        HubCard next;
        try
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            // The header Mason read to work out what fits says it for every build beside it, so it isn't read again for each.
            var model = FamilyOf(repository.Id); var smallest = model == null ? null : Discover.Runnable(model.Build).FirstOrDefault(); if (model != null) await LearnShapes([model], 1, ct.Token, true);
            var read = model != null && smallest != null && Reader().Known(model, variant) != null ? smallest : variant; var header = await modelHub.Header(repository.Id, repository.Revision, read, ct.Token);
            var declared = await Task.Run(() => header.Declared);
            next = opened with
            {
                Model = stand with { Architecture = header.File.Architecture, FileType = read == variant ? header.File.FileType : null, Parameters = header.File.Parameters },
                Profile = (model == null ? null : Reader().Known(model, variant)) ?? header.Profile(variant), About = ([], ModelDeclaration.Merge(null, declared, listed.Declared), ModelDeclaration.Specialty(listed.Task, listed.Tags))
            };
        }
        catch { next = opened with { Failed = true }; }
        if (hubCard != opened) return;
        hubCard = next; ModelsChanged?.Invoke();
    }

    ModelDownload? JobFor(string repository, HubVariant variant) => Queue().LastOrDefault(j => j.Repository.Equals(repository, StringComparison.OrdinalIgnoreCase) && j.Files.Length > 0 && j.Files[0].Path == variant.Files[0].Path && j.State != "Cancelled");
    static string GetLabel(HubVariant variant, ModelDownload? job, bool named = false) => job == null ? $"Get{(named ? " " + Discover.BuildName(variant) : "")}, {ModelsPage.Size(variant.Bytes)}" : job.State == "Ready in library" ? "On this PC" : ModelsPage.QueueCell(job) ?? "Downloading";
    Button HubGet(HubCard hub, bool main)
    {
        var job = JobFor(hub.Repository.Id, hub.Variant);
        var get = Wide(Act(GetLabel(hub.Variant, job, true), () => GetModel(hub.Repository, hub.Variant), main && job == null, 34)); get.IsEnabled = job == null;
        Accessible(get, get.Content + ". " + ModelsPage.Name(hub.Model)); return get;
    }
    /// <summary>The card while the header is read, and when it couldn't be.</summary>
    FrameworkElement HubWaiting(HubCard hub)
    {
        var get = HubGet(hub, true); get.Width = 200;
        return Columns("* auto", 16, Wrapped(hub.Failed ? "Mason couldn’t read the file on Hugging Face. It checks the model after the download." : "Reading the file on Hugging Face…", 13), get);
    }

    // ---- what an empty generation setting means (section 8) ----------------------------------------------------------

    /// <summary>The settings the author of a connection's model recommends, from its file on this PC.</summary>
    Task<CodeSampling?> AuthorSampling(AiEndpointProfile? profile) => FileOf(profile) is { Format: "GGUF" } file
        ? Task.Run(() => GgufHeader.TryRead(file.Path)?.Sampling) : Task.FromResult<CodeSampling?>(null);
    static string EmptySetting(string key, CodeSampling? server, CodeSampling? author) => CodeSampling.InForce(key, server, author) ?? "Model default";
}
