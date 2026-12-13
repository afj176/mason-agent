using System.Globalization;
using Mason.Code;

namespace Mason;

/// <summary>Where the model card's selected model stands (docs/design/models-page.md, the button table).</summary>
public enum ModelCardState { NotLoaded, Loading, InUse, Changed, OtherInUse, Loaded }
/// <summary>The Run on choice.</summary>
public enum RunOn { GraphicsCard, Split, Processor }

/// <summary>One context size of the card: the memory it needs, the verdict, and the GiB that don't fit (negative: room left).</summary>
public sealed record ContextTile(int Tokens, double? NeedGiB, string Verdict, bool Good, double? OverGiB)
{
    public string Label => ModelLadder.Label(Tokens);
    /// <summary>Only the weights are known, so the need is a lower bound.</summary>
    public bool AtLeast { get; init; }
    public string Need => NeedGiB is { } n ? AtLeast ? ModelsPage.Gb(n).Replace(" ", "+ ") : ModelsPage.Gb(n) : "";
}

/// <summary>What fills the graphics card, in GiB: other apps, the model, its context, then other loaded models.
/// <see cref="SystemGiB"/> is set instead of the model and context when it runs on the processor only.</summary>
public sealed record MemoryUse(double Total, double Apps, double Model, double Context, (string Name, double GiB)[] Others, double? SystemGiB = null)
{
    public double Need => Model + Context;
    public bool AtLeast { get; init; }
    public double Free => Total - Apps - Need - Others.Sum(o => o.GiB);
}

/// <summary>
/// The Models page's one card without its window: the model's state, the buttons, the context sizes, the memory sentence
/// and the two settings, from the same estimates the loader uses (<see cref="ModelMemory"/>, <see cref="CachePlan"/>,
/// <see cref="FitHistory"/>). Shared by the app and the mason CLI so both say the same thing.
/// </summary>
public static class ModelsCard
{
    static readonly int[] Sizes = [16384, 32768, 65536, 131072];

    // ---- state and buttons -----------------------------------------------------------------------------------------

    public static ModelCardState State(bool loading, bool loaded, bool inUse, bool anyInUse, bool changed) =>
        loading ? ModelCardState.Loading : inUse ? (changed ? ModelCardState.Changed : ModelCardState.InUse)
        : loaded ? ModelCardState.Loaded : anyInUse ? ModelCardState.OtherInUse : ModelCardState.NotLoaded;

    /// <summary>"Not loaded · LFM3-Omni-2B is running", "Loaded · LFM3-Omni-2B is in use", "Ready".</summary>
    public static string StateLine(ModelCardState state, string inUse) => state switch
    {
        ModelCardState.Loading => "Loading", ModelCardState.InUse or ModelCardState.Changed => "Ready",
        ModelCardState.OtherInUse => "Not loaded · " + inUse + " is running",
        ModelCardState.Loaded => inUse.Length > 0 ? "Loaded · " + inUse + " is in use" : "Loaded", _ => "Not loaded"
    };

    /// <summary>The card's buttons in order, the main one marked.</summary>
    public static (string Label, bool Main)[] Buttons(ModelCardState state, int tokens, bool changed = false) => state switch
    {
        ModelCardState.Loading => [("Cancel", false)],
        ModelCardState.InUse => [("Test speed", false), ("Unload", false)],
        ModelCardState.Changed => [("Reload at " + ModelLadder.Label(tokens), true), ("Test speed", false), ("Unload", false)],
        ModelCardState.OtherInUse => [("Load alongside", false), ("Switch to this model", true)],
        // Loaded beside the one in use: new settings can be loaded without using it.
        ModelCardState.Loaded when changed => [("Unload", false), ("Reload at " + ModelLadder.Label(tokens), false), ("Use this model", true)],
        ModelCardState.Loaded => [("Unload", false), ("Use this model", true)],
        _ => [("Load at " + ModelLadder.Label(tokens), true)]
    };

    // ---- the two settings ------------------------------------------------------------------------------------------

    public static readonly (string Name, string Hint)[] RunOnChoices =
        [("Graphics card", "Fastest"), ("Split", "Half on each. Slower, frees room."), ("Processor only", "Slowest. Leaves the graphics card free.")];
    public static readonly (string Name, string Hint)[] MemoryChoices =
        [("Full quality", "Most accurate"), ("Smaller", "About half the size. Fits more context."), ("Smallest", "About a third. Can hurt long sessions.")];

    public static RunOn On(LaunchPreset setup) => !setup.Gpu ? RunOn.Processor : setup.Cache is { Layers: > 0 } ? RunOn.Split : RunOn.GraphicsCard;
    /// <summary>Full quality, Smaller, Smallest: the index of <see cref="CachePlan.Formats"/>.</summary>
    public static int Memory(LaunchPreset setup) => Math.Max(0, Array.IndexOf(CachePlan.Formats, setup.Cache?.Kv ?? "f16"));
    /// <summary>Changes where the model runs. Split puts half of it on the graphics card; a custom amount chosen in the terminal is kept.</summary>
    public static LaunchPreset With(LaunchPreset setup, RunOn on, int blocks)
    {
        var cache = setup.Cache ?? new();
        return setup with { Gpu = on != RunOn.Processor, Cache = cache with { Layers = on == RunOn.Split ? cache.Layers > 0 ? cache.Layers : Math.Max(1, blocks / 2) : -1 } };
    }
    public static LaunchPreset WithMemory(LaunchPreset setup, int choice) => setup with { Cache = (setup.Cache ?? new()) with { Kv = CachePlan.Formats[Math.Clamp(choice, 0, 2)] } };
    /// <summary>A remembered setup whose values this file can no longer take falls back to the full graphics card.</summary>
    public static LaunchPreset Valid(LaunchPreset setup, ModelMemoryProfile? profile)
    {
        var cache = setup.Cache ?? new();
        try { cache.Validate(profile?.Blocks ?? 0); } catch (ArgumentException) { cache = new(); }
        int context = profile is { ContextDeclared: true, MaxContext: > 0 } ? Math.Min(setup.Context, profile.MaxContext) : setup.Context;
        return new(Math.Max(512, context), setup.Gpu, cache);
    }
    /// <summary>Whether two setups load the same server.</summary>
    public static bool Same(LaunchPreset a, LaunchPreset b) => a.Context == b.Context && a.Gpu == b.Gpu && (!a.Gpu || (a.Cache ?? new()) == (b.Cache ?? new()));

    // ---- context sizes ---------------------------------------------------------------------------------------------

    /// <summary>16K, 32K, 64K and 128K up to the model's own maximum, plus a size it already runs at or was set to.</summary>
    public static int[] Contexts(ModelMemoryProfile? profile, params int[] also)
    {
        int max = profile is { ContextDeclared: true, MaxContext: > 0 } ? profile.MaxContext : Sizes[^1];
        var sizes = Sizes.Where(s => s <= max).ToArray();
        if (sizes.Length == 0 || max < Sizes[^1] && max > sizes[^1]) sizes = [.. sizes, max];
        return sizes.Concat(also.Where(a => a > 0 && a <= Math.Max(max, Sizes[^1]))).Distinct().Order().ToArray();
    }

    /// <summary>The graphics reading as it will be when this model loads: what other apps hold, plus the loaded models that stay.</summary>
    public static GpuSample? Room(GpuSample? sample, double staysGiB, double appsGiB)
    {
        if (sample is not { Error: null, Adapters: [{ TotalMiB: > 0 } gpu] }) return sample;
        double used = Math.Min(gpu.TotalMiB!.Value, (staysGiB + appsGiB) * 1024);
        return sample with { At = DateTimeOffset.Now, Adapters = [gpu with { UsedMiB = used, FreeMiB = gpu.TotalMiB - used }] };
    }
    /// <summary>What other apps hold: the reading less the models Mason loaded.</summary>
    public static double Apps(GpuSample? sample, double loadedGiB) =>
        sample is { Error: null, Adapters: [{ UsedMiB: { } used }] } ? Math.Max(0, used / 1024 - loadedGiB) : 0;

    public static ModelMemoryProfile? Tuned(ModelMemoryProfile? profile, LaunchPreset setup, FitHistory? history = null)
    {
        if (profile == null) return null;
        if (!setup.Gpu) return profile with { History = null };
        return (setup.Cache ?? new()).Apply(profile) with { History = history };
    }

    /// <summary>One size: what it needs and "Fits", "Tight", "Spills 2.4 GB" or "Ran here before". <paramref name="room"/> is
    /// the reading from <see cref="Room"/>, <paramref name="systemFreeGiB"/> the free system memory for Processor only.
    /// <paramref name="past"/> says what Mason's record holds for this size: true ran, false only failed to start.</summary>
    public static ContextTile Tile(ModelMemoryProfile? tuned, GpuSample? room, int tokens, bool gpu, double systemFreeGiB, bool? past)
    {
        var fit = ModelMemory.Assess(tuned, room, tokens);
        return Verdict(fit, tokens, gpu, systemFreeGiB, past) with { AtLeast = !fit.Estimated };
    }
    static ContextTile Verdict(ModelFit fit, int tokens, bool gpu, double systemFreeGiB, bool? past)
    {
        bool ranHere = past == true;
        if (fit.LowGiB is not { } need) return new(tokens, null, ranHere ? "Ran here before" : "Checked when it loads", ranHere, null);
        if (!gpu)
        {
            double over = need - systemFreeGiB;
            return new(tokens, need, over > 0 ? "Needs " + ModelsPage.Gb(over) + " more memory" : ranHere ? "Ran here before" : "Fits", over <= 0, over);
        }
        if (fit.FreeGiB is not { } free) return new(tokens, need, ranHere ? "Ran here before" : "Checked when it loads", ranHere, null);
        double spill = need - free;
        if (spill > 0) return new(tokens, need, "Spills " + ModelsPage.Gb(Math.Max(.1, spill)), false, spill);
        if (ranHere) return new(tokens, need, "Ran here before", true, spill);
        if (past == false) return new(tokens, need, "Didn’t start here before", false, spill);
        return fit.State == ModelFit.Unverified ? new(tokens, need, "Checked when it loads", false, spill)
            : new(tokens, need, fit.State == ModelFit.Tight ? "Tight" : "Fits", fit.State == ModelFit.Fits, spill);
    }

    /// <summary>What the record and the starts at this exact setup say about a size: true ran here, false only failed, null nothing.</summary>
    public static bool? Past(ModelRecord? record, FitHistory? history, LaunchPreset setup, int tokens)
    {
        if (history?.Evidence(tokens).Length > 0) return true;
        if (On(setup) != RunOn.GraphicsCard || Memory(setup) != 0 || record?.At(tokens) is not { } at) return null;
        // A measured start was on the graphics card; a failure counts only when it was for memory.
        return at.MemoryGiB != null ? true : at.Starts == 0 && at.StartFailures > 0 && ModelLadder.OutOfMemory(at.LastStartError) ? false : null;
    }

    /// <summary>The size to select first: the largest that fits, else the smallest.</summary>
    public static int Best(IReadOnlyList<ContextTile> tiles) => tiles.LastOrDefault(t => t.Good)?.Tokens ?? tiles.Select(t => t.Tokens).DefaultIfEmpty(Sizes[0]).First();
    /// <summary>"Up to 64K", "Tight at 16K", "Spills at 16K": the fit in a list row, and whether it is good.</summary>
    public static (string Text, bool Good) Short(IReadOnlyList<ContextTile> tiles)
    {
        if (tiles.LastOrDefault(t => t.Good) is { } best) return ("Up to " + best.Label, true);
        if (tiles.Count == 0 || tiles[0].OverGiB is not { } over) return ("Checked when it loads", false);
        return ((over > 0 ? "Spills at " : "Tight at ") + tiles[0].Label, false);
    }

    // ---- the graphics memory sentence ------------------------------------------------------------------------------

    /// <summary>"If you load it: 18.2 GB for the model and its context, 1.1 GB for other apps, 4.6 GB free."</summary>
    /// <param name="bothGiB">With another model running and this one not loaded: what both need, to say whether it fits.</param>
    public static string Sentence(ModelCardState state, MemoryUse use, string inUse = "", double? bothGiB = null)
    {
        string lead = state switch
        {
            ModelCardState.InUse => "In use: ", ModelCardState.Changed => "If you reload: ", ModelCardState.Loaded => "Loaded: ",
            ModelCardState.OtherInUse when inUse.Length > 0 => "If you switch, " + inUse + " stops first: ", ModelCardState.Loading => "Loading: ", _ => "If you load it: "
        };
        string least = use.AtLeast ? "at least " : "";
        var parts = new List<string> { use.SystemGiB is { } system ? least + ModelsPage.Gb(system) + " of system memory for the model and its context" : least + ModelsPage.Gb(use.Need) + " for the model and its context" };
        if (use.Others.Length == 1) parts.Add(ModelsPage.Gb(use.Others[0].GiB) + " for " + use.Others[0].Name);
        else if (use.Others.Length > 1) parts.Add(ModelsPage.Gb(use.Others.Sum(o => o.GiB)) + " for " + use.Others.Length.ToString(CultureInfo.InvariantCulture) + " other models");
        parts.Add(ModelsPage.Gb(use.Apps) + " for other apps");
        parts.Add(use.Free < 0 ? ModelsPage.Gb(-use.Free) + " spills into system memory." : (use.AtLeast ? "up to " : "") + ModelsPage.Gb(use.Free) + (use.SystemGiB != null ? " of graphics memory" : "") + " free.");
        string both = bothGiB is { } together ? $" Both together: {ModelsPage.Gb(together)}, {(together > use.Total - use.Apps ? "which spills." : "which fits.")}" : "";
        return lead + string.Join(", ", parts) + both;
    }

    /// <summary>The model and context shares of a size, from the profile the settings produce.</summary>
    public static (double Model, double Context) Shares(ModelMemoryProfile? tuned, double needGiB)
    {
        double model = Math.Min(needGiB, (tuned?.WeightBytes ?? 0) / ModelsPage.GiB);
        return (model, needGiB - model);
    }

    // ---- what it can do --------------------------------------------------------------------------------------------

    /// <summary>True, false, or null when nothing says: an image reader beside the file counts.</summary>
    public static bool? ReadsImages(ModelDeclaration? declared, bool reader) =>
        reader || declared?.ReadsImages == true ? true : declared == null || !declared.ImagesDeclared && declared.ToolCalls == null && declared.Thinks == null ? null : false;
    public static bool Thinks(ModelDeclaration? declared) => declared?.Thinks == true || declared?.Reasoning.Length > 0;
    /// <summary>Whether Mason's coding test makes sense: not for a model whose card names another purpose, one that says
    /// nothing about tools, thinking or images ("Doesn't say it writes code"), or one that only reads images.</summary>
    public static bool ForCode(LocalModel model, ModelDeclaration? declared, string? specialty) =>
        model.Launchable && specialty == null && (declared?.ToolCalls == true || Thinks(declared) || declared?.ReadsImages == true && declared.ToolCalls == null);

    /// <summary>The card's ability line: "Calls tools", "Thinks", "Reads images", or what is missing.</summary>
    public static (bool Can, string Text)[] Abilities(ModelDeclaration? declared, string? specialty, bool reader)
    {
        var list = new List<(bool, string)>();
        bool tools = declared?.ToolCalls == true;
        list.Add(tools && specialty == null ? (true, "Calls tools") : (false, specialty != null ? "Made for " + specialty + ", not code" : "Doesn’t say it writes code"));
        if (Thinks(declared)) list.Add((true, "Thinks"));
        if (ReadsImages(declared, reader) is { } reads) list.Add(reads ? (true, "Reads images") : (false, NoImages));
        return list.ToArray();
    }
    public const string NoImages = "Can’t read images";
    /// <summary>The Files page's cell: Yes, No or Doesn't say.</summary>
    public static string ImagesCell(bool? reads) => reads switch { true => "Yes", false => "No", _ => "Doesn’t say" };
    /// <summary>The Files page's Coding test cell.</summary>
    public static string TestCell(bool forCode, TestRecord? test) => !forCode ? "Not for code" : test == null ? "Not tested" : test.NeedsRetest ? "Test again" : $"{test.Passing} of {test.Of} passed";

    /// <summary>The model to offer when the one in use can't read images: one that says it can, loaded ones first, then the one
    /// with the most room, then the largest file. Null when none can.</summary>
    public static T? Seeing<T>(IEnumerable<(T Model, bool? Reads, bool Loaded, int FitsTo, long Bytes)> models) where T : class =>
        models.Where(m => m.Reads == true).OrderByDescending(m => m.Loaded).ThenByDescending(m => m.FitsTo).ThenByDescending(m => m.Bytes).Select(m => m.Model).FirstOrDefault();

    // ---- the card shown when a page or window has to be looked at ---------------------------------------------------

    public static string CantSeeTitle(string model) => model + " can’t read images";
    public static string CantSee(string? other, string? fits) => other == null
        ? "So it can’t look at the page. None of your models says it can."
        : $"So it can’t look at the page. {other} can" + (fits == null ? "." : $", and it fits at {fits}.");
}
