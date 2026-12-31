using System.Globalization;
using Mason.Code;

namespace Mason;

/// <summary>Where the model card's selected model stands (docs/design/models-page.md, the button table).</summary>
public enum ModelCardState { NotLoaded, Loading, InUse, Changed, OtherInUse, Loaded }
/// <summary>The answer to "How should it fit?" when a size is too big for graphics memory.</summary>
public enum FitChoice { SystemMemory, Pack }
/// <summary>How a line reads: a green tick, an amber mark, or plain.</summary>
public enum SizeTone { Good, Warn, Plain, Bad }

/// <summary>Where Mason puts a size (docs/design/models-page.md, "Placement is automatic"): the setup to load, how much
/// the size is too big for the card (null: nothing to compare), what goes to system memory, and the packing that would
/// make it fit (null: none does, so it is not offered).</summary>
public sealed record Placement(LaunchPreset Setup, double? OverGiB, double SystemGiB, string? PackKv)
{
    /// <summary>The size is too big for the graphics chip and there are two ways to fit it, so the card asks which. With one
    /// way the placement line says it.</summary>
    public bool Asks => !TooBig && !PackOnly && CanPack && OverGiB is { } over && ModelsCard.Shown(over);
    public bool CanPack => PackKv != null;
    /// <summary>What goes to system memory when that is the answer, whichever answer is chosen: the one number the
    /// question, its first answer, the placement line and the sentence under the bar all say.</summary>
    public double MoveGiB { get; init; }
    /// <summary>The part that would go to system memory is more than the system memory that is free, and packing doesn't
    /// make it fit either: the size reads "Too big for this computer" and the question is not asked.</summary>
    public bool TooBig { get; init; }
    /// <summary>System memory can't take the overflow but packing makes the size fit on the card: the one way, so Mason
    /// places it that way and the placement line says so.</summary>
    public bool PackOnly { get; init; }
    public FitChoice Choice => Setup.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory;
}

/// <summary>One context size of the card: the memory it needs, the verdict, and the GiB that don't fit (negative: room left).</summary>
public sealed record ContextTile(int Tokens, double? NeedGiB, string Verdict, bool Good, double? OverGiB)
{
    public string Label => ModelLadder.Label(Tokens);
    /// <summary>Only the weights are known, so the need is a lower bound.</summary>
    public bool AtLeast { get; init; }
    /// <summary>Judged on the processor, against system memory: no graphics chip can take any of it.</summary>
    public bool Processor { get; init; }
    /// <summary>It fits, but leaves no room beside it for the prompts llama-server keeps (<see cref="SavedPrompts"/>).</summary>
    public bool Crowded { get; init; }
    /// <summary>A larger size fits as well, so this one isn't called the largest.</summary>
    public bool LargerFits { get; init; }
    /// <summary>It fits, if only just.</summary>
    public bool Sits => Good || Verdict == ModelsCard.JustFits;
    public string Need => NeedGiB is { } n ? AtLeast ? ModelsPage.Gb(n).Replace(" ", "+ ") : ModelsPage.Gb(n) : "";
}

/// <summary>What a loaded model holds: on a device, or in system memory when it runs on the processor. A device that isn't
/// named is the one there is.</summary>
public sealed record HeldMemory(double GiB, string Device = "", bool Processor = false);

/// <summary>How the size Mason picked is called: it sits wholly on the graphics chip, part of it does, it runs on the
/// processor, or nothing fits.</summary>
public enum FitLabel { Best, Suggested, Largest, TooBig }

/// <summary>What the card says when the engine can't use the graphics chip that is there. <see cref="Backend"/> is the engine to
/// get, or null when the button checks again.</summary>
public sealed record EngineNotice(string Title, string Text, string Button, string? Backend);

/// <summary>What fills the memory the model goes in, in GiB: other apps, the model, its context, then other loaded models.
/// <see cref="SystemGiB"/> is set as well when that memory is system memory, for a model on the processor.</summary>
public sealed record MemoryUse(double Total, double Apps, double Model, double Context, (string Name, double GiB)[] Others, double? SystemGiB = null)
{
    public double Need => Model + Context;
    public bool AtLeast { get; init; }
    public double Free => Total - Apps - Need - Others.Sum(o => o.GiB);
}

/// <summary>
/// The Models page's one card without its window: the model's state, the buttons, the context sizes, where Mason places
/// each and the memory sentence, from the same estimates the loader uses (<see cref="ModelMemory"/>, <see cref="CachePlan"/>,
/// <see cref="FitHistory"/>). Shared by the app and the mason CLI so both say the same thing.
/// </summary>
public static class ModelsCard
{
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
        _ => [("Load model", true)]
    };

    // ---- another build of the same model (docs/design/model-pages.md §1) -------------------------------------------

    /// <summary>The state line while another build of the model on the card is in use: "Q4_K_M is in use".</summary>
    public static string BuildInUse(string used) => used + " is in use";
    /// <summary>The buttons then. One that isn't here yet has its Get in the place of the switch.</summary>
    public static (string Label, bool Main)[] SwitchButtons(string used, string next) => [("Switch to " + next, true), ("Keep " + used, false)];
    public static string KeepsRunning(string used, string next, bool here) => used + " keeps running until you switch." + (here ? $" Mason unloads it first, then loads {next}." : "");
    /// <summary>"2 of 10 builds are on this computer"; empty when there is only the one that is here.</summary>
    public static string BuildsHere(int here, int? all) => all is { } n && n > 1 ? $"{here} of {n} builds {(here == 1 ? "is" : "are")} on this computer" : here > 1 ? $"{here} builds are on this computer" : "";

    // ---- nothing else open (docs/design/model-pages.md §5) ----------------------------------------------------------

    public const string FitsAlone = "Fits with nothing else open";
    /// <summary>The words over the headline when the answer is another one with nothing else open: they say which one it is.</summary>
    public static string When(string label, bool alone) => label.Replace(" for this computer", alone ? " with nothing else open" : " right now", StringComparison.Ordinal);
    /// <summary>"RTX 4090, 15.8 of 24 GB free": what is free once the model in use has made room.</summary>
    public static string FreeLine(GpuSample? room)
    {
        var chip = Chip(room); double total = chip != null ? TotalGiB(room) : room?.SystemTotalGiB ?? 0; if (total <= 0) return "";
        double free = chip != null ? (chip.FreeMiB ?? 0) / 1024 : room?.SystemFreeGiB ?? 0;
        return (chip != null && CardName(room) is { Length: > 0 } name ? name : "This computer") + $", {free.ToString("0.0", CultureInfo.InvariantCulture)} of {total.ToString("0", CultureInfo.InvariantCulture)} GB free";
    }

    /// <summary>"23.2 GB free", or with <paramref name="kind"/> "23.2 GB graphics memory free".</summary>
    public static string FreeOnly(GpuSample? room, bool kind = false)
    {
        var chip = Chip(room); double free = chip != null ? (chip.FreeMiB ?? 0) / 1024 : room?.SystemFreeGiB ?? 0;
        return ModelsPage.Gb(free) + (kind ? chip == null ? " system memory" : chip.Shared ? " shared memory" : " graphics memory" : "") + " free";
    }
    /// <summary>What other apps hold of each memory a model can go in: one that the graphics share is one memory.</summary>
    public static (string Name, double AppsGiB, double TotalGiB)[] AppsHold(GpuSample? room)
    {
        var all = new List<(string, double, double)>(); double system = room?.SystemAppsGiB ?? SystemUsedGiB(room);
        if (Chip(room) is { } chip && TotalGiB(room) > 0) all.Add((chip.Shared ? "Shared memory" : "Graphics memory", AppsGiB(room), TotalGiB(room)));
        if (room?.SystemTotalGiB is > 0 and var total && !Shared(room)) all.Add(("System memory", system, total)); return [.. all];
    }

    // ---- the setup ------------------------------------------------------------------------------------------------

    /// <summary>A remembered setup whose values this file can no longer take falls back to the full graphics card.</summary>
    public static LaunchPreset Valid(LaunchPreset setup, ModelMemoryProfile? profile)
    {
        var cache = setup.Cache ?? new();
        try { cache.Validate(profile?.Blocks ?? 0); } catch (ArgumentException) { cache = new(); }
        int context = profile is { ContextDeclared: true, MaxContext: > 0 } ? Math.Min(setup.Context, profile.MaxContext) : setup.Context;
        return new(Math.Max(1, context), setup.Gpu, cache) { ByHand = setup.ByHand };
    }
    /// <summary>Whether two setups load the same server.</summary>
    public static bool Same(LaunchPreset a, LaunchPreset b)
    {
        // Mason settles by itself, at every start, whether there is room for guessing ahead: that isn't another setup.
        static CachePlan Chosen(LaunchPreset setup) => (setup.Cache ?? new()) with { Predicts = false };
        return a.Context == b.Context && a.Gpu == b.Gpu && (!a.Gpu || Chosen(a) == Chosen(b));
    }

    // ---- context sizes ---------------------------------------------------------------------------------------------

    /// <summary>Every size the model offers (<see cref="ContextSizes.Ladder"/>), plus a size it already runs at or was set to.</summary>
    public static int[] Contexts(ModelMemoryProfile? profile, params int[] also) =>
        ModelLadder.Steps(profile).Concat(also.Where(a => a > 0)).Distinct().Order().ToArray();

    /// <summary>The reading as it will be when this model loads: every device with what other apps and the loaded models that
    /// stay hold, and the one the model goes on (docs/design/model-fit.md, section 1). A card with its own memory comes
    /// before a shared chip, then the one with the most free; cards are used together only when none takes the model
    /// wholly at a size enough for coding.</summary>
    /// <param name="least">With nothing else open: other apps hold no more than the least they ever did (<see cref="LeastUsed"/>).</param>
    public static GpuSample? Room(GpuSample? sample, IReadOnlyList<HeldMemory> loaded, IReadOnlyList<HeldMemory> stays, ModelMemoryProfile? profile = null, LeastUse? least = null)
    {
        if (sample is not { Error: null }) return sample;
        var devices = sample.Devices.Length > 0 ? sample.Devices : sample.Adapters;
        // A model on several cards holds an equal part of each.
        double On(IReadOnlyList<HeldMemory> held, GpuReading d, bool chipOnly = false) => held.Sum(h =>
        {
            if (h.Processor) return d.Shared && !chipOnly ? h.GiB : 0;
            var on = h.Device.Split(',');
            return h.Device.Length == 0 || d.Device.Length == 0 || devices.Length == 1 ? h.GiB : on.Contains(d.Device) ? h.GiB / on.Length : 0;
        });
        var after = devices.Where(d => d is { TotalMiB: > 0, UsedMiB: not null }).Select(d =>
        {
            double apps = Math.Min(least?.On(d) ?? double.MaxValue, Math.Max(0, d.UsedMiB!.Value - On(loaded, d) * 1024)), used = Math.Min(d.TotalMiB!.Value, apps + On(stays, d) * 1024);
            // What the BIOS set aside for the chip fills first, with other apps and the models on it.
            return d with { AppsMiB = apps, UsedMiB = used, FreeMiB = d.TotalMiB - used, SetAsideMiB = Math.Max(0, d.SetAsideMiB - apps - On(stays, d, true) * 1024) };
        }).ToArray();
        // Models that leave the processor or a shared chip give system memory back.
        double Shares(IReadOnlyList<HeldMemory> held) => held.Where(h => h.Processor).Sum(h => h.GiB) + devices.Where(d => d.Shared).Sum(d => Math.Max(0, On(held, d, true) - d.SetAsideMiB / 1024));
        double? system = sample.SystemFreeGiB is { } now ? Math.Min(sample.SystemTotalGiB ?? double.MaxValue, now + Math.Max(0, Shares(loaded) - Shares(stays))) : null;
        double? others = system is { } left && sample.SystemTotalGiB is { } all ? Math.Max(0, all - left - Shares(stays)) : null;
        if (least?.SystemGiB is { } lowest && others > lowest) { system += others - lowest; others = lowest; }
        var next = sample with { At = DateTimeOffset.Now, SystemFreeGiB = system, SystemAppsGiB = others };
        if (after.Length == 0) return next;
        var best = EngineDevices.Order(after).First();
        if (!best.Shared && profile != null && EngineDevices.Together(after) is { } together)
        {
            int floor = ContextSizes.CodingFloor(); if (ModelLadder.Declared(profile) is { } most) floor = Math.Min(floor, most);
            if (ModelMemory.Assess(Tuned(profile, new(floor, true, new())), null, floor).LowGiB is { } need && need > best.FreeMiB / 1024) best = together;
        }
        return next with { Adapters = [best] };
    }
    /// <summary>What other apps hold where the model goes, from <see cref="Room"/>'s reading.</summary>
    public static double AppsGiB(GpuSample? room) => room is { Error: null, Adapters: [{ } gpu] } ? (gpu.AppsMiB ?? gpu.UsedMiB ?? 0) / 1024 : 0;
    /// <summary>What everything but this model holds of system memory.</summary>
    public static double SystemUsedGiB(GpuSample? room) => room is { SystemTotalGiB: { } total, SystemFreeGiB: { } free } ? Math.Max(0, total - free) : 0;

    /// <summary>The reading says no graphics chip can take a model: the engine can use none, or there is none.</summary>
    public static bool NoChip(GpuSample? room) => room is { Error: null, Adapters.Length: 0, Engine: EngineGraphics.NoBackend or EngineGraphics.NoDevice or EngineGraphics.None };
    static GpuReading? Chip(GpuSample? room) => room is { Error: null, Adapters: [{ } gpu] } ? gpu : null;
    /// <summary>The device a model goes on uses the computer's own memory.</summary>
    public static bool Shared(GpuSample? room) => Chip(room)?.Shared == true;
    /// <summary>The memory reading is the system's own: nothing says yet that the engine can use the chip.</summary>
    static bool Unasked(GpuSample? room) => room?.Engine == EngineGraphics.Unasked;

    public static ModelMemoryProfile? Tuned(ModelMemoryProfile? profile, LaunchPreset setup, FitHistory? history = null)
    {
        if (profile == null) return null;
        if (!setup.Gpu) return profile with { History = null, OnProcessor = true, Plan = new() { Predicts = setup.Cache?.Predicts == true } };
        return (setup.Cache ?? new()).Apply(profile) with { History = history };
    }

    public const string RanHere = "Ran here before", Unchecked = "Checked when it loads";

    /// <summary>One size, wholly on the graphics card: what it needs and "Fits", "Just fits", "Slower: 2.4 GB too big" or "Ran here
    /// before". <paramref name="room"/> is the reading from <see cref="Room"/>, <paramref name="systemFreeGiB"/> the free
    /// system memory for a model placed on the processor. <paramref name="past"/> says what Mason's record holds for this
    /// size: true ran, false only failed to start.</summary>
    public static ContextTile Tile(ModelMemoryProfile? tuned, GpuSample? room, int tokens, bool gpu, double systemFreeGiB, bool? past)
    {
        var fit = ModelMemory.Assess(tuned, room, tokens);
        if (gpu && Rough(tuned, fit, tokens) is { } rough)
        {
            // A file Mason can't estimate: the rough estimate from its size, and the record. Sizes that started fit,
            // sizes that failed don't.
            double spill = rough - fit.FreeGiB!.Value;
            return past == true ? new(tokens, rough, RanHere, true, Math.Min(0, spill))
                : past == false ? new(tokens, rough, "Didn’t start here before", false, spill)
                : spill > 0 ? new(tokens, rough, "Slower: " + ModelsPage.Gb(Math.Max(.1, spill)) + " too big", false, spill) : new(tokens, rough, "Fits", true, spill);
        }
        return Verdict(fit, tokens, gpu, systemFreeGiB, past) with { AtLeast = !fit.Estimated };
    }
    /// <summary>What a size of a file with no estimate of its own needs, by <see cref="ModelsPage.CatalogNeed"/>; null
    /// for a file Mason can estimate, and when there is no memory reading to compare with (then nothing is said to fit).</summary>
    static double? Rough(ModelMemoryProfile? profile, ModelFit fit, int tokens) =>
        profile is { WeightBytes: > 0 } && !fit.Estimated && fit.FreeGiB != null ? ModelsPage.CatalogNeed((long)profile.WeightBytes, tokens) : null;
    /// <summary>The placement line, and the shorter line of a chip and an All sizes row.</summary>
    public const string TooBigForMemory = "Too big for this computer’s memory", TooBigForComputer = "Too big for this computer";
    static ContextTile Verdict(ModelFit fit, int tokens, bool gpu, double systemFreeGiB, bool? past)
    {
        bool ranHere = past == true;
        if (fit.LowGiB is not { } need) return new(tokens, null, ranHere ? RanHere : Unchecked, ranHere, null);
        if (!gpu)
        {
            double over = need - systemFreeGiB;
            return new(tokens, need, over > 0 ? TooBigForComputer : ranHere ? RanHere : "Fits", over <= 0, over);
        }
        // With no memory reading nothing is said to fit, for a file Mason can't estimate.
        if (fit.FreeGiB is not { } free) return new(tokens, need, ranHere ? RanHere : Unchecked, ranHere && fit.Estimated, null);
        double spill = need - free;
        if (spill > 0) return new(tokens, need, "Slower: " + ModelsPage.Gb(Math.Max(.1, spill)) + " too big", false, spill);
        if (ranHere) return new(tokens, need, RanHere, true, spill);
        if (past == false) return new(tokens, need, "Didn’t start here before", false, spill);
        return fit.State == ModelFit.Unverified ? new(tokens, need, Unchecked, false, spill)
            : new(tokens, need, fit.State == ModelFit.Tight ? JustFits : "Fits", fit.State == ModelFit.Fits, spill);
    }

    public const string JustFits = "Just fits";
    /// <summary>The one place that judges how a model's sizes fit: every size (and any other size asked for) as it would
    /// sit wholly on the graphics card, then <see cref="Settle"/>. A size that is too big says the amount that would go
    /// to system memory (<see cref="Placement.MoveGiB"/>), the same number the card's question uses.</summary>
    /// <param name="systemFreeGiB">The system memory that is free; null when it isn't checked.</param>
    public static ContextTile[] Tiles(ModelMemoryProfile? profile, ModelMemoryProfile? tuned, GpuSample? room, Func<int, bool?> past, bool gguf = true, FitHistory? history = null, double? systemFreeGiB = null, params int[] also)
    {
        bool processor = OnProcessor(profile, room, gguf, history); var sizes = Contexts(profile, also);
        var tiles = Settle(sizes.Select(t =>
        {
            if (processor) return ProcessorTile(profile, room, t, systemFreeGiB);
            var tile = Tile(tuned, room, t, true, 0, past(t));
            if (tile is not { Good: false, OverGiB: > 0 }) return tile;
            var placed = Place(profile, room, t, FitChoice.SystemMemory, gguf, history, systemFreeGiB);
            return placed.TooBig ? tile with { Verdict = TooBigForComputer }
                : Shown(placed.MoveGiB) ? tile with { Verdict = "Slower: " + ModelsPage.Gb(Math.Max(.1, placed.MoveGiB)) + " too big" } : tile;
        }).ToArray());
        // Saved prompts are optional and the model comes first (docs/design/review-fixes.md §21): they make no size too big, but
        // the one Mason suggests leaves them room when it can. A model wholly on a card with its own memory takes none of theirs.
        ContextTile[]? roomy = null;
        if (room is { PromptsGiB: > 0 and var prompts })
        {
            if (processor) roomy = Settle(sizes.Select(t => ProcessorTile(profile, room, t, systemFreeGiB - prompts)).ToArray());
            else if (Chip(room) is { Shared: true, FreeMiB: { } free } chip && (systemFreeGiB ?? room.SystemFreeGiB) is { } whole)
            {
                var less = room with { Adapters = [chip with { FreeMiB = Math.Min(free, Math.Max(0, whole - prompts) * 1024 + chip.SetAsideMiB) }] };
                roomy = Settle(sizes.Select(t => Tile(tuned, less, t, true, 0, past(t))).ToArray());
            }
        }
        int largest = Array.FindLastIndex(tiles, t => t.Good);
        // Nor is one that just fits the largest, when another one does the same.
        int tight = Array.FindLastIndex(tiles, t => t.Sits);
        return tiles.Select((t, i) => t with { Crowded = t.Good && roomy?[i].Good == false, LargerFits = i < largest || !t.Good && i < tight }).ToArray();
    }
    /// <summary>Whether the model runs on the processor whatever the size: no graphics chip, or one too small for any of it at
    /// a size enough for coding.</summary>
    public static bool OnProcessor(ModelMemoryProfile? profile, GpuSample? room, bool gguf = true, FitHistory? history = null)
    {
        if (profile is not { WeightBytes: > 0 }) return false;
        if (NoChip(room)) return true;
        int floor = ContextSizes.CodingFloor(); if (ModelLadder.Declared(profile) is { } most) floor = Math.Min(floor, most);
        return Chip(room) != null && !Place(profile, room, floor, FitChoice.SystemMemory, gguf, history).Setup.Gpu && !Place(profile, room, ModelLadder.Steps(profile)[0], FitChoice.SystemMemory, gguf, history).Setup.Gpu;
    }
    /// <summary>What a size needs in system memory when it runs on the processor.</summary>
    static double? ProcessorNeed(ModelMemoryProfile? profile, int tokens, CachePlan? plan = null)
    {
        var fit = ModelMemory.Assess(Tuned(profile, new(tokens, false, plan)), null, tokens);
        return fit.LowGiB == null ? null : fit.Estimated ? fit.LowGiB : ModelsPage.CatalogNeed((long)profile!.WeightBytes, tokens);
    }
    static ContextTile ProcessorTile(ModelMemoryProfile? profile, GpuSample? room, int tokens, double? systemFreeGiB)
    {
        if (ProcessorNeed(profile, tokens) is not { } need || systemFreeGiB is not { } free) return new(tokens, ProcessorNeed(profile, tokens), Unchecked, false, null) { Processor = true };
        double over = need - free, reserve = Math.Max(.5, (room?.SystemTotalGiB ?? free) * .05);
        return new(tokens, need, over > 0 ? TooBigForComputer : over + reserve > 0 ? JustFits : room is { Engine: EngineGraphics.None } ? "Fits" : "Fits, slowest", over + reserve <= 0, over) { Processor = true };
    }
    /// <summary>Fit never goes backwards: below a size that fits (by the estimate or because it ran here), every size fits
    /// too, and below one that just fits nothing reads worse than that.</summary>
    public static ContextTile[] Settle(IReadOnlyList<ContextTile> tiles)
    {
        var settled = tiles.OrderBy(t => t.Tokens).ToArray(); bool fits = false, just = false;
        for (int i = settled.Length - 1; i >= 0; i--)
        {
            var tile = settled[i];
            if (tile.Good) fits = true;
            else if (fits) settled[i] = tile with { Verdict = tiles.FirstOrDefault(t => t.Processor && t.Good)?.Verdict ?? "Fits", Good = true, OverGiB = tile.OverGiB is > 0 ? 0 : tile.OverGiB };
            else if (tile.Verdict == JustFits) just = true;
            else if (just) settled[i] = tile with { Verdict = JustFits, OverGiB = tile.OverGiB is > 0 ? 0 : tile.OverGiB };
        }
        return settled;
    }
    /// <summary>A settled size as the terminal's fit symbols colour it.</summary>
    public static FitTone Tone(ContextTile tile) => tile.Good ? FitTone.Fits : tile.OverGiB is > 0 ? FitTone.TooLarge : tile.Verdict == JustFits ? FitTone.Tight : FitTone.Muted;

    /// <summary>What the record and the starts at this exact setup say about a size: true ran here, false only failed, null nothing.</summary>
    public static bool? Past(ModelRecord? record, FitHistory? history, LaunchPreset setup, int tokens)
    {
        if (history?.Evidence(tokens).Length > 0) return true;
        if (!setup.Gpu || setup.Cache is { Split: true } or { Kv: not "f16" } || record?.At(tokens) is not { } at) return null;
        // A measured start was on the graphics card; a failure counts only when it was for memory.
        return at.MemoryGiB != null ? true : at.Starts == 0 && at.StartFailures > 0 && ModelLadder.OutOfMemory(at.LastStartError) ? false : null;
    }

    /// <summary>The best fit among a model's sizes (<see cref="ContextSizes.BestFit"/>): a size fits when its tile is good. One that
    /// is enough for coding and leaves room for the prompts llama-server keeps comes before a larger one that doesn't.</summary>
    public static (int Tokens, BestFitKind Kind) Best(IReadOnlyList<ContextTile> tiles, ModelRecord? record = null)
    {
        int floor = ContextSizes.CodingFloor();
        (int Tokens, BestFitKind Kind) Among(Func<ContextTile, bool> fits)
        {
            var good = tiles.Where(fits).Select(t => t.Tokens).ToHashSet();
            return ContextSizes.BestFit(tiles.Select(t => t.Tokens).ToArray(), good.Contains, t => ContextSizes.Enough(t, record, floor), floor, t => tiles.Any(o => o.Tokens == t && o.Verdict == JustFits));
        }
        if (Among(t => t.Good && !t.Crowded) is { Kind: BestFitKind.Coding } roomy) return roomy;
        var best = Among(t => t.Good);
        // The coding floor is too big for the computer but a smaller size isn't: that one, for short chats.
        if (best.Kind == BestFitKind.Overflows && tiles.FirstOrDefault(t => t.Tokens == best.Tokens)?.Verdict == TooBigForComputer
            && tiles.LastOrDefault(t => t.Tokens < best.Tokens && t.Verdict != TooBigForComputer) is { } smaller) return (smaller.Tokens, BestFitKind.Overflows);
        return best;
    }
    /// <summary>What the size Mason picked is called. "Best fit" is said only of a size wholly on the graphics chip, "largest"
    /// only when no larger one fits.</summary>
    public static FitLabel LabelOf(ContextTile best) => best.Verdict == TooBigForComputer ? FitLabel.TooBig : best.Processor ? best.LargerFits ? FitLabel.Suggested : FitLabel.Largest
        : best.Good || best.OverGiB is <= 0 ? FitLabel.Best : FitLabel.Suggested;
    /// <summary>The words over the headline, and the shorter ones on a chip.</summary>
    public static string LabelText(FitLabel label) => label switch { FitLabel.Best => "Best fit for this computer", FitLabel.Suggested => "Suggested for this computer", FitLabel.Largest => "Largest that fits in memory", _ => TooBigForComputer };
    static (string Text, SizeTone Tone) LabelLine(ContextTile best) => LabelOf(best) switch
    {
        FitLabel.Best => ("Best fit", SizeTone.Good), FitLabel.Suggested => ("Suggested", SizeTone.Plain),
        FitLabel.Largest => ("Largest that fits", best.Verdict == "Fits" ? SizeTone.Good : SizeTone.Warn), _ => (TooBigForComputer, SizeTone.Bad)
    };
    /// <summary>"Up to 64K", "Just fits at 16K", "Spills at 16K": the fit in a list row, and whether it is good. With nothing
    /// that fits, or when the best fit just does, it speaks of the best fit.</summary>
    public static (string Text, bool Good) Short(IReadOnlyList<ContextTile> tiles, ModelRecord? record = null)
    {
        if (tiles.Count == 0) return (Unchecked, false);
        int at = Best(tiles, record).Tokens; var tile = tiles.First(t => t.Tokens == at);
        if (tile.Verdict != JustFits && tiles.LastOrDefault(t => t.Good) is { } best) return ("Up to " + best.Label, true);
        if (tile.Verdict == TooBigForComputer) return (TooBigForComputer, false);
        return tile.OverGiB is not { } over ? (Unchecked, false) : ((over > 0 ? "Spills at " : "Just fits at ") + tile.Label, false);
    }

    /// <summary>The same words for a build that isn't on this PC, from its header.</summary>
    public static (string Text, bool Good) Rate(ModelMemoryProfile profile, GpuSample? sample)
    {
        var room = Room(sample, [], [], profile);
        return Short(Tiles(profile, Tuned(profile, new(0, true, new())), room, _ => null, systemFreeGiB: room?.SystemFreeGiB));
    }

    /// <summary>The one line under a size, the same on a chip, in All sizes, in the Files page and in the terminal: "Best fit",
    /// "Ran here before", "Short chats only", "Fits", "Slower: 1.3 GB too big" or "Most this model holds" (the last
    /// size, when it is shown as the most and not as the size after the best fit).</summary>
    public static (string Text, SizeTone Tone) Line(ContextTile tile, int best, IReadOnlyList<int> sizes, ModelRecord? record = null)
    {
        if (tile.Tokens == best) return LabelLine(tile);
        if (tile.Verdict == TooBigForComputer) return (TooBigForComputer, SizeTone.Bad);
        if (tile.Verdict == RanHere) return (RanHere, SizeTone.Plain);
        if (!ContextSizes.Enough(tile.Tokens, record)) return ("Short chats only", SizeTone.Plain);
        int at = sizes.ToList().IndexOf(best);
        bool most = sizes.Count > 0 && tile.Tokens == sizes[^1], afterBest = at >= 0 && at + 1 < sizes.Count && sizes[at + 1] == tile.Tokens;
        if (most && !afterBest) return ("Most this model holds", tile.Good ? SizeTone.Plain : SizeTone.Warn);
        return (tile.Verdict, tile.Good && !(tile.Processor && tile.Verdict != "Fits") || tile.Verdict == Unchecked ? SizeTone.Plain : SizeTone.Warn);
    }
    /// <summary>"Coding sessions need 64K or more": the number is the coding floor.</summary>
    public static string FloorLine() => "Coding sessions need " + ContextSizes.Label(ContextSizes.CodingFloor()) + " or more";

    // ---- placement -------------------------------------------------------------------------------------------------

    /// <summary>Whether an amount is worth saying: it never reads "0.0 GB".</summary>
    public static bool Shown(double gib) => gib >= .05;

    /// <summary>The setup with the model's own prediction layers guessing ahead, when there is room for them beside the model
    /// (docs/design/faster-replies.md §2). A model wholly on the card, or on the processor, needs the reserve free as well:
    /// it does without them before it gives anything else up.</summary>
    public static LaunchPreset Predicting(ModelMemoryProfile? profile, LaunchPreset setup, GpuSample? room, double? systemFreeGiB = null)
    {
        var cache = (setup.Cache ?? new()) with { Predicts = false }; var plain = setup with { Cache = cache };
        if (profile?.Prediction == null || room is not { Options.Predicts: true }) return plain;
        var with = setup with { Cache = cache with { Predicts = true } };
        if (!setup.Gpu)
            return (systemFreeGiB ?? room.SystemFreeGiB) is { } free && ProcessorNeed(profile, setup.Context, with.Cache) is { } need && need + Math.Max(.5, (room.SystemTotalGiB ?? free) * .05) <= free ? with : plain;
        try { return ModelMemory.Assess(with.Cache!.Apply(profile), room, setup.Context) is { Estimated: true, LowGiB: { } low, FreeGiB: { } left } fit && (cache.Split ? low <= left : fit.State == ModelFit.Fits) ? with : plain; }
        catch (ArgumentException) { return plain; }
    }
    /// <summary>The part of a model that stays on the card when it doesn't fit whole: every layer without the experts of the first
    /// ones, as few as it takes, or else as many whole layers as fit. Either leaves room for the model's own prediction
    /// layers first, which make up for the little more that goes. Null when nothing of it fits.</summary>
    static CachePlan? Split(ModelMemoryProfile profile, GpuSample? room, Func<CachePlan, bool> fits)
    {
        // More layers never need less, so the edge is found by halving.
        int Least(int most, Func<int, bool> good) { int low = 1, high = most + 1; while (low < high) { int middle = (low + high) / 2; if (good(middle)) high = middle; else low = middle + 1; } return low; }
        bool predicts = profile.Prediction != null && room?.Options.Predicts == true; bool[] ways = predicts ? [true, false] : [false];
        // Several cards share the layers by themselves, and a chip in the computer's own memory gains no room by this.
        if (room?.Options.ExpertsOut == true && Chip(room) is { Shared: false } chip && !chip.Device.Contains(',') && profile.ExpertBytes.Sum() > 0)
            foreach (var ahead in ways)
            {
                int most = profile.Blocks - (ahead ? 0 : profile.Prediction?.Layers ?? 0), out_ = Least(most, n => fits(new() { ExpertsOut = n, Predicts = ahead }));
                if (out_ <= most) return new() { ExpertsOut = out_, Predicts = ahead };
            }
        foreach (var ahead in ways)
            if (Least(profile.Blocks - 1, gone => fits(new("f16", profile.Blocks - gone) { Predicts = ahead })) is var away && away < profile.Blocks) return new("f16", profile.Blocks - away) { Predicts = ahead };
        return null;
    }

    /// <summary>Places a size by itself. One that fits goes wholly on the graphics card. One that doesn't keeps as much on
    /// the card as <see cref="Split"/> says and puts the rest in system memory, or packs the
    /// conversation (q8_0, then q4_0) when <paramref name="choice"/> says so and packing makes it fit.
    /// <paramref name="room"/> is the reading from <see cref="Room"/>; <paramref name="history"/> the measured starts of
    /// the whole-card setup.</summary>
    /// <param name="systemFreeGiB">The system memory that is free; null when it isn't checked.</param>
    /// <param name="ran">This size started here wholly on the card, so it fits whatever the estimate says.</param>
    public static Placement Place(ModelMemoryProfile? profile, GpuSample? room, int tokens, FitChoice choice = FitChoice.SystemMemory, bool gguf = true, FitHistory? history = null, double? systemFreeGiB = null, bool ran = false)
    {
        var whole = new LaunchPreset(tokens, true, new());
        if (NoChip(room))
        {
            // The engine can use no graphics chip: the processor, whatever the size.
            if (ProcessorNeed(profile, tokens) is not { } all) return new(whole with { Gpu = false }, null, 0, null);
            return new(Predicting(profile, whole with { Gpu = false }, room, systemFreeGiB), null, all, null) { MoveGiB = all, TooBig = systemFreeGiB is { } left && all > left };
        }
        var fit = ModelMemory.Assess(Tuned(profile, whole, history), room, tokens);
        if (profile == null || fit.LowGiB is not { } need || fit.FreeGiB is not { } free) return new(whole, null, 0, null);
        // A file Mason can't estimate is judged by the rough estimate from its size, and stays whole: Mason can't say
        // what a layer of it takes.
        bool rough = Rough(profile, fit, tokens) is not null; if (rough) need = Rough(profile, fit, tokens)!.Value;
        double over = need - free;
        // The lower estimate fits (a size that just fits too): wholly on the card, no question.
        if (over <= 0 || ran) return new(Predicting(profile, whole, room), Math.Min(0, over), 0, null);
        double? Need(CachePlan plan) { try { return ModelMemory.Assess(plan.Apply(profile), room, tokens).LowGiB; } catch (ArgumentException) { return null; } }
        string? pack = gguf && fit.Estimated ? CachePlan.Formats.Skip(1).FirstOrDefault(kv => Need(new(kv)) <= free) : null;
        // In system memory: what fits stays on the card. A file Mason can't split stays whole and the driver moves what
        // doesn't fit.
        var system = new Placement(whole, over, over, pack) { MoveGiB = over };
        if (gguf && !rough && profile.Blocks > 1)
        {
            // Not even one layer fits beside what the card already holds: it runs on the processor.
            double all = ProcessorNeed(profile, tokens) ?? need;
            system = new(Predicting(profile, whole with { Gpu = false }, room, systemFreeGiB), over, all, pack) { MoveGiB = all };
            if (profile.Splits && Split(profile, room, plan => Need(plan) <= free) is { } part)
            {
                // Without the prediction layers, which are no part of what the size needs, on both sides.
                double moved = need - Need(part with { Predicts = false })!.Value;
                system = new(whole with { Cache = part }, over, moved, pack) { MoveGiB = moved };
            }
        }
        // System memory is checked too: when it can't take the overflow, packing is the only answer, if it helps. A shared
        // chip's memory is system memory, so there the whole model has to fit in it (and in what the BIOS set aside).
        // The tables that always stay in system memory need room beside the layers that go there.
        bool shared = Shared(room); double beside = system.Setup.Gpu ? system.MoveGiB + profile.HostWeightBytes / ModelsPage.GiB : system.MoveGiB;
        if (systemFreeGiB is { } spare && (shared ? need > spare + Chip(room)!.SetAsideMiB / 1024 : beside > spare))
            return pack != null ? new(Predicting(profile, whole with { Cache = new(pack) }, room), over, 0, pack) { MoveGiB = system.MoveGiB, PackOnly = true } : system with { TooBig = true };
        return choice == FitChoice.Pack && pack != null ? new(Predicting(profile, whole with { Cache = new(pack) }, room), over, 0, pack) { MoveGiB = system.MoveGiB } : system;
    }

    /// <summary>What a setup that is loaded, or was placed by hand, puts in system memory: the layers kept off the card.</summary>
    public static double SystemGiB(ModelMemoryProfile? profile, LaunchPreset setup)
    {
        if (profile == null || !setup.Gpu || setup.Cache is not { Split: true } cache) return 0;
        try
        {
            var plain = cache with { Predicts = false }; var whole = ModelMemory.Assess((plain with { Layers = -1, ExpertsOut = 0 }).Apply(profile), null, setup.Context).LowGiB;
            var part = ModelMemory.Assess(plain.Apply(profile), null, setup.Context).LowGiB;
            return whole is { } w && part is { } p ? Math.Max(0, w - p) : 0;
        }
        catch (ArgumentException) { return 0; }
    }

    /// <summary>What a setup takes of the computer's own memory, to know what is left beside it: all of it on the processor or on a
    /// chip that shares that memory (past what the BIOS set aside), the layers and tables kept off a card, and what doesn't fit
    /// on it. Null when Mason can't work it out. <paramref name="room"/> holds the device it goes on.</summary>
    public static double? SystemShare(ModelMemoryProfile? profile, LaunchPreset setup, GpuSample? room)
    {
        var view = View(profile, room, setup);
        if (profile == null || view.WholeGiB is not { } all) return null;
        if (!setup.Gpu) return all;
        if (Chip(room) is not { } chip) return null;
        // Of a file Mason can't estimate only the weights are known, so the rough estimate from its size counts.
        if (chip.Shared) return Math.Max(0, (view.AtLeast ? ModelsPage.CatalogNeed((long)profile.WeightBytes, setup.Context) : all) - chip.SetAsideMiB / 1024);
        return view.SystemGiB + Math.Max(profile.HostWeightBytes, profile.Exact?.HostBytes(setup.Cache ?? new(), false, setup.Context) ?? 0) / ModelsPage.GiB;
    }

    /// <summary>A setup as it sits with the memory there is now: what it needs where it runs, the free graphics memory,
    /// whether both are known, and what goes to system memory.</summary>
    public sealed record SizeView(double? NeedGiB, double FreeGiB, bool Known, double SystemGiB, bool AtLeast)
    {
        /// <summary>All it needs, on the chip and beside it.</summary>
        public double? WholeGiB { get; init; }
    }
    public static SizeView View(ModelMemoryProfile? profile, GpuSample? room, LaunchPreset setup, FitHistory? history = null)
    {
        var fit = ModelMemory.Assess(Tuned(profile, setup, history), setup.Gpu ? room : null, setup.Context);
        if (!setup.Gpu) return new(ProcessorNeed(profile, setup.Context, setup.Cache) ?? fit.LowGiB, room?.SystemFreeGiB ?? 0, fit.LowGiB != null, 0, false) { WholeGiB = ProcessorNeed(profile, setup.Context, setup.Cache) ?? fit.LowGiB };
        bool known = fit.LowGiB != null && fit.FreeGiB != null && !Unasked(room);
        double system = setup.Cache is { Split: true } ? SystemGiB(profile, setup) : known ? Math.Max(0, fit.LowGiB!.Value - fit.FreeGiB!.Value) : 0;
        return new(fit.LowGiB, fit.FreeGiB ?? 0, known, system, !fit.Estimated) { WholeGiB = fit.LowGiB + (setup.Cache is { Split: true } ? system + (Shared(room) ? 0 : (profile?.HostWeightBytes ?? 0) / ModelsPage.GiB) : 0) };
    }
    /// <summary>For <see cref="MemoryLine"/>: all of a model whose parts share one memory, when part of it is off the chip; else 0.</summary>
    public static double InAll(SizeView view) => Shown(view.SystemGiB) ? view.WholeGiB ?? 0 : 0;
    /// <summary>The one graphics card's memory in GiB; 0 when there is no usable reading.</summary>
    public static double TotalGiB(GpuSample? sample) => sample is { Error: null, Adapters: [{ TotalMiB: > 0 } gpu] } ? gpu.TotalMiB!.Value / 1024 : 0;

    /// <summary>What the terminal prints for a setup before it loads (/models setup, --dry-run): the size and the best fit,
    /// the card's three lines, and, when the size is too big for the card, the two ways it can fit.</summary>
    /// <param name="largest">No size larger than <paramref name="best"/> fits.</param>
    public static string[] Plan(string name, LaunchPreset setup, int best, ModelMemoryProfile? profile, GpuSample? room, ModelRecord? record = null, bool gguf = true, FitHistory? history = null, double? systemFreeGiB = null, bool largest = true)
    {
        var placed = setup.ByHand ? null : Place(profile, room, setup.Context, setup.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory, gguf, history, systemFreeGiB, Past(record, history, new(setup.Context, true, new()), setup.Context) == true);
        var view = View(profile, room, setup, history); bool shared = Shared(room); string size = ModelLadder.Label(setup.Context);
        var lines = new List<string>
        {
            $"{name}  {size} context · " + (placed?.TooBig == true ? "too big for this computer" : setup.Context != best ? (setup.Gpu ? "best fit is " : largest ? "largest that fits is " : "suggested size is ") + ModelLadder.Label(best)
                : !setup.Gpu && largest ? "largest that fits in memory" : !setup.Gpu || Shown(view.SystemGiB) ? "suggested for this computer" : "best fit for this computer"),
            string.Join(" · ", CodingLine(setup.Context, record, profile).Text, PlacementLine(setup, CardName(room), view.SystemGiB, profile?.Blocks ?? 0, view.Known, placed?.TooBig == true, shared, placed?.PackOnly == true, NoGraphics(room)).Text,
                MemoryLine(setup, view.NeedGiB, setup.Gpu ? TotalGiB(room) : room?.SystemTotalGiB ?? 0, view.FreeGiB, view.AtLeast, shared, InAll(view)).Text)
        };
        if (placed is not { Asks: true }) return lines.ToArray();
        lines.Add(FitQuestion(setup.Context, placed.MoveGiB, shared ? CardName(room) : "").Replace(" How should it fit?", ""));
        foreach (var (choice, title, hint) in FitChoices(placed, profile, room, gguf))
            lines.Add("  " + title + (choice == placed.Choice ? " (chosen)" : choice == FitChoice.Pack ? ": add --kv " + placed.PackKv : "") + " · " + hint);
        return lines.ToArray();
    }

    /// <summary>"RTX 5090 Laptop" from the adapter's name, for "All on your RTX 5090 Laptop".</summary>
    public static string CardName(GpuSample? sample) => Chip(sample) is { Name.Length: > 0 } chip ? EngineDevices.ShortName(chip.Name) : "";
    /// <summary>The computer has no graphics chip at all, so the processor is not second best.</summary>
    public static bool NoGraphics(GpuSample? room) => room is { Engine: EngineGraphics.None, Adapters.Length: 0 };

    /// <summary>The engine can't use the graphics chip that is there (docs/design/model-fit.md, section 2); null when it can, or
    /// when there is none.</summary>
    public static EngineNotice? Problem(GpuSample? room, ModelMemoryProfile? profile, int tokens)
    {
        if (room is not { Error: null, Engine: EngineGraphics.NoBackend or EngineGraphics.NoDevice }) return null;
        string full = room.Chip?.Name ?? room.Listed.FirstOrDefault() ?? "", name = full.Length > 0 ? EngineDevices.ShortName(full) : "graphics card";
        if (room.Engine == EngineGraphics.NoDevice) return new($"Your engine can’t see your {name}", "Update its graphics driver, then check again.", "Check again", null);
        bool nvidia = full.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase); string engine = nvidia ? "CUDA" : "Vulkan";
        bool whole = room.Chip is { } chip && Place(profile, room with { Adapters = [chip], Engine = EngineGraphics.Ready }, tokens).OverGiB is <= 0;
        return new($"Your engine can’t use your {name}", $"The {engine} engine can" + (whole ? ", and this model would run at full speed." : ". Models would run much faster."), $"Get the {engine} engine", QuickSetup.Backend(room));
    }

    /// <summary>What a model that was squeezed too far says, whatever its context (docs/design/repeating-replies.md §2).</summary>
    public const string SqueezedTooFar = "Squeezed too far to follow instructions. Try a 4-bit size.";
    /// <summary>The coding line: "Enough for coding sessions" or "Small for coding. Short chats only."</summary>
    public static (string Text, SizeTone Tone) CodingLine(int tokens, ModelRecord? record, ModelMemoryProfile? profile) =>
        profile?.SqueezedTooFar == true ? (SqueezedTooFar, SizeTone.Warn) : ContextSizes.Enough(tokens, record) ? ("Enough for coding sessions", SizeTone.Good) : ("Small for coding. Short chats only.", SizeTone.Warn);

    /// <summary>The placement line: "All on your RTX 5090 Laptop, full speed", "1.3 GB in system memory, slower replies",
    /// "Runs on the processor, slowest", or what was chosen by hand in the terminal.</summary>
    public static (string Text, SizeTone Tone) PlacementLine(LaunchPreset setup, string card, double systemGiB, int blocks, bool known = true, bool tooBig = false, bool shared = false, bool packed = false, bool noGraphics = false)
    {
        var cache = setup.Cache ?? new();
        if (tooBig && !setup.ByHand) return (TooBigForMemory, SizeTone.Warn);
        if (setup.ByHand)
        {
            string where = !setup.Gpu ? "runs on the processor" : cache.Layers > 0 ? $"{cache.Layers} of {blocks} layers on the graphics card" : "all on the graphics card";
            return ("Placed by hand: " + where + (setup.Gpu && cache.Kv != "f16" ? ", conversation packed" : ""), SizeTone.Plain);
        }
        if (!setup.Gpu) return noGraphics ? ("Runs on the processor", SizeTone.Plain) : ("Runs on the processor, slowest", SizeTone.Warn);
        if (!known) return (Unchecked, SizeTone.Plain);
        if (Shown(systemGiB)) return (ModelsPage.Gb(systemGiB) + (shared ? " runs on the processor, slower replies" : " in system memory, slower replies"), SizeTone.Warn);
        if (packed) return ("All on " + (card.Length > 0 ? "your " + card : "the graphics card") + ", conversation packed tighter", SizeTone.Good);
        return ("All on " + (card.Length > 0 ? "your " + card : "the graphics card") + ", full speed", SizeTone.Good);
    }

    /// <summary>The memory line: "23.8 of 23.9 GB graphics memory", or the system memory a model on the processor takes.</summary>
    public static (string Text, SizeTone Tone) MemoryLine(LaunchPreset setup, double? onCardGiB, double totalGiB, double freeGiB, bool atLeast = false, bool shared = false, double allGiB = 0)
    {
        if (onCardGiB is not { } need) return ("Memory is checked when it loads", SizeTone.Plain);
        string amount = (atLeast ? "At least " : "") + need.ToString("0.0", CultureInfo.InvariantCulture);
        if (!setup.Gpu) return totalGiB > 0 ? (amount + " of " + ModelsPage.Gb(totalGiB) + " system memory", need <= freeGiB ? SizeTone.Good : SizeTone.Warn) : (amount + " GB of system memory", SizeTone.Plain);
        // The part on the processor is in the same memory, so one number says it all.
        if (shared && allGiB > 0) return (ModelsPage.Gb(allGiB) + " of shared memory in all", SizeTone.Warn);
        if (shared && totalGiB > 0) return (amount + " of " + ModelsPage.Gb(totalGiB) + " shared memory", need <= freeGiB ? SizeTone.Good : SizeTone.Warn);
        if (totalGiB <= 0) return (amount + " GB graphics memory", SizeTone.Plain);
        return (amount + " of " + ModelsPage.Gb(totalGiB) + " graphics memory", need <= freeGiB ? SizeTone.Good : SizeTone.Warn);
    }

    /// <summary>"128K is 1.3 GB too big for this card. How should it fit?"</summary>
    /// <param name="overGiB"><see cref="Placement.MoveGiB"/>: what would go to system memory.</param>
    /// <param name="chip">The name of a chip that shares the computer's memory: it is not "this card".</param>
    public static string FitQuestion(int tokens, double overGiB, string chip = "") => $"{ModelLadder.Label(tokens)} is {ModelsPage.Gb(Math.Max(.1, overGiB))} too big for {(chip.Length > 0 ? "your " + chip : "this card")}. How should it fit?";
    /// <summary>The answers, the default first. Packing is there only when it makes the size fit.</summary>
    public static (FitChoice Choice, string Title, string Hint)[] FitChoices(Placement placed, ModelMemoryProfile? profile, GpuSample? room, bool gguf = true)
    {
        var list = new List<(FitChoice, string, string)>(); bool shared = Shared(room);
        if (!placed.PackOnly)
        {
            bool card = placed.Choice == FitChoice.SystemMemory ? placed.Setup.Gpu : Place(profile, room, placed.Setup.Context, FitChoice.SystemMemory, gguf).Setup.Gpu;
            list.Add((FitChoice.SystemMemory, card ? (shared ? "Run " : "Put ") + ModelsPage.Gb(Math.Max(.1, placed.MoveGiB)) + (shared ? " on the processor" : " in system memory") : "Run it on the processor", card ? "Full accuracy. Replies are slower." : "Full accuracy. Replies are slowest."));
        }
        if (placed.CanPack) list.Add((FitChoice.Pack, "Pack the conversation tighter", $"Stays on the graphics {(shared ? "chip" : "card")} at full speed. Very long sessions can lose a little accuracy."));
        return list.ToArray();
    }
    /// <summary>What the card says instead of the size's three lines when it is too big for the computer: the headline and two lines.</summary>
    public static (string Headline, string Free, string Risk) TooBigLines(double needGiB, double freeGiB) =>
        ("Needs " + ModelsPage.Gb(needGiB), "This computer has " + ModelsPage.Gb(freeGiB) + " free for a model", "It is likely to fail or stop responding if you load it");
    /// <summary>What is free for a model on this computer: the shared memory, or the card's and the system's together.</summary>
    public static double FreeForModel(GpuSample? room) => (room?.SystemFreeGiB ?? 0) + (Chip(room) is { } chip ? chip.Shared ? chip.SetAsideMiB / 1024 : (chip.FreeMiB ?? 0) / 1024 : 0);
    public const string NotDownloaded = "Worked out from the file on Hugging Face.";
    public static string Remembers(string name) => $"Mason places the model for you and remembers your choice for {name}.";

    // ---- the memory bar's sentence ---------------------------------------------------------------------------------

    /// <summary>The sentence under the memory bar, only when there is something to say: other apps are using graphics
    /// memory, another model is loaded ("Both together: N GB, which fits."), or part of this one goes to system memory.
    /// Empty otherwise. It never reports zero of anything.</summary>
    /// <param name="beside">A running model this one would be loaded alongside, and what it holds.</param>
    public static string Sentence(MemoryUse use, (string Name, double GiB)? beside = null, double systemGiB = 0, string sharedChip = "")
    {
        var parts = new List<string>();
        if (use.SystemGiB != null) return Shown(use.Apps) ? "Other apps are using " + ModelsPage.Gb(use.Apps) + " of system memory." : "";
        if (sharedChip.Length > 0)
        {
            if (Shown(systemGiB)) return $"Your {sharedChip} can use up to {ModelsPage.Gb(use.Total)} of this computer’s memory.";
            parts.Add($"Your {sharedChip} shares this computer’s memory." + (Shown(use.Apps) ? $" Other apps are using {ModelsPage.Gb(use.Apps)} of it." : ""));
        }
        else if (Shown(use.Apps)) parts.Add("Other apps are using " + ModelsPage.Gb(use.Apps) + " of graphics memory.");
        var others = use.Others.Where(o => Shown(o.GiB)).ToArray(); bool loaded = others.Length > 0;
        if (!loaded && beside is { } b && Shown(b.GiB)) others = [b];
        if (others.Length > 0)
        {
            double together = use.Need + others.Sum(o => o.GiB);
            string who = others.Length == 1 ? others[0].Name + (loaded ? " is loaded too." : " is running.") : others.Length.ToString(CultureInfo.InvariantCulture) + " other models are loaded.";
            parts.Add($"{who} {(others.Length == 1 ? "Both" : "All")} together: {ModelsPage.Gb(together)}, which {(together > use.Total - use.Apps ? "doesn’t fit" : "fits")}.");
        }
        if (Shown(systemGiB)) parts.Add(ModelsPage.Gb(systemGiB) + " of this model goes to system memory.");
        return string.Join(" ", parts);
    }

    /// <summary>The model and context shares of a size, from the profile the settings produce.</summary>
    public static (double Model, double Context) Shares(ModelMemoryProfile? tuned, double needGiB, int tokens, bool shared = false)
    {
        if (tuned is { OnProcessor: false } && (tuned.Exact?.At(tuned.Plan.Kv, false, tokens) ?? tuned.Exact?.At("f16", false, tokens)) is { } parts)
        {
            double part = tuned.Plan.Layers > 0 && tuned.Blocks > 0 ? Math.Min(1, (double)tuned.Plan.Layers / tuned.Blocks) : 1;
            double context = Math.Min(needGiB, (parts.Context * part + parts.Compute) / 1024);
            return (needGiB - context, context);
        }
        double model = Math.Min(needGiB, (tuned == null ? 0 : ModelMemory.WeightsAt(tuned, shared)) / ModelsPage.GiB);
        return (model, needGiB - model);
    }

    // ---- what it can do --------------------------------------------------------------------------------------------

    /// <summary>True, false, or null when nothing says: an image reader beside the file counts.</summary>
    /// <summary>What a model does while it runs without its image reader, whatever its file or an earlier start said.</summary>
    public static ModelDeclaration? WithoutReader(ModelDeclaration? declared) => declared == null ? null : declared with { Vision = false, CompanionVision = false };
    public static bool? ReadsImages(ModelDeclaration? declared, bool reader) =>
        reader || declared?.ReadsImages == true ? true : declared == null || !declared.ImagesDeclared && declared.ToolCalls == null && declared.Thinks == null ? null : false;
    public static bool Thinks(ModelDeclaration? declared) => declared?.Thinks == true || declared?.Reasoning.Length > 0;
    /// <summary>Whether a model is one to code with: not one whose card names another purpose, one that says nothing
    /// about tools, thinking or images ("Doesn't say it writes code"), or one that only reads images.</summary>
    public static bool ForCode(LocalModel model, ModelDeclaration? declared, string? specialty) =>
        model.Launchable && specialty == null && (declared?.Unreadable == true || declared?.ToolCalls == true || Thinks(declared) || declared?.ReadsImages == true && declared.ToolCalls == null);

    /// <summary>The card's ability line: "Calls tools", "Thinks", "Reads images", or what is missing.</summary>
    public static (bool Can, string Text)[] Abilities(ModelDeclaration? declared, string? specialty, bool reader)
    {
        var list = new List<(bool, string)>();
        bool tools = declared?.ToolCalls == true;
        list.Add(tools && specialty == null ? (true, "Calls tools") : (false, specialty != null ? "Made for " + specialty + ", not code" : declared?.Unreadable == true ? "Couldn’t read what it can do" : "Doesn’t say it writes code"));
        if (Thinks(declared)) list.Add((true, "Thinks"));
        if (ReadsImages(declared, reader) is { } reads) list.Add(reads ? (true, "Reads images") : (false, NoImages));
        return list.ToArray();
    }
    public const string NoImages = "Can’t read images";
    /// <summary>The Files page's cell: Yes, No or Doesn't say.</summary>
    public static string ImagesCell(bool? reads) => reads switch { true => "Yes", false => "No", _ => "Doesn’t say" };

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
