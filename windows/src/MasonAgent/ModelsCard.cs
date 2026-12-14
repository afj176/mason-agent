using System.Globalization;
using Mason.Code;

namespace Mason;

/// <summary>Where the model card's selected model stands (docs/design/models-page.md, the button table).</summary>
public enum ModelCardState { NotLoaded, Loading, InUse, Changed, OtherInUse, Loaded }
/// <summary>The answer to "How should it fit?" when a size is too big for graphics memory.</summary>
public enum FitChoice { SystemMemory, Pack }
/// <summary>How a line reads: a green tick, an amber mark, or plain.</summary>
public enum SizeTone { Good, Warn, Plain }

/// <summary>Where Mason puts a size (docs/design/models-page.md, "Placement is automatic"): the setup to load, how much
/// the size is too big for the card (null: nothing to compare), what goes to system memory, and the packing that would
/// make it fit (null: none does, so it is not offered).</summary>
public sealed record Placement(LaunchPreset Setup, double? OverGiB, double SystemGiB, string? PackKv)
{
    /// <summary>The size is too big for the card, so the card asks how it should fit.</summary>
    public bool Asks => !TooBig && OverGiB is { } over && ModelsCard.Shown(over);
    public bool CanPack => PackKv != null;
    /// <summary>What goes to system memory when that is the answer, whichever answer is chosen: the one number the
    /// question, its first answer, the placement line and the sentence under the bar all say.</summary>
    public double MoveGiB { get; init; }
    /// <summary>The part that would go to system memory is more than the system memory that is free, and packing doesn't
    /// make it fit either: the size reads "Too big for this computer" and the question is not asked.</summary>
    public bool TooBig { get; init; }
    /// <summary>System memory can't take the overflow but packing makes the size fit on the card: the question is
    /// asked with that one answer, and Mason places it that way.</summary>
    public bool PackOnly { get; init; }
    public FitChoice Choice => Setup.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory;
}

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
    public static bool Same(LaunchPreset a, LaunchPreset b) => a.Context == b.Context && a.Gpu == b.Gpu && (!a.Gpu || (a.Cache ?? new()) == (b.Cache ?? new()));

    // ---- context sizes ---------------------------------------------------------------------------------------------

    /// <summary>Every size the model offers (<see cref="ContextSizes.Ladder"/>), plus a size it already runs at or was set to.</summary>
    public static int[] Contexts(ModelMemoryProfile? profile, params int[] also) =>
        ModelLadder.Steps(profile).Concat(also.Where(a => a > 0)).Distinct().Order().ToArray();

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
            return new(tokens, need, over > 0 ? "Needs " + ModelsPage.Gb(over) + " more memory" : ranHere ? RanHere : "Fits", over <= 0, over);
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
    public static ContextTile[] Tiles(ModelMemoryProfile? profile, ModelMemoryProfile? tuned, GpuSample? room, Func<int, bool?> past, bool gguf = true, FitHistory? history = null, double? systemFreeGiB = null, params int[] also) =>
        Settle(Contexts(profile, also).Select(t =>
        {
            var tile = Tile(tuned, room, t, true, 0, past(t));
            if (tile is not { Good: false, OverGiB: > 0 }) return tile;
            var placed = Place(profile, room, t, FitChoice.SystemMemory, gguf, history, systemFreeGiB);
            return placed.TooBig ? tile with { Verdict = TooBigForComputer }
                : placed is { Asks: true, MoveGiB: > 0 } ? tile with { Verdict = "Slower: " + ModelsPage.Gb(Math.Max(.1, placed.MoveGiB)) + " too big" } : tile;
        }).ToArray());
    /// <summary>Fit never goes backwards: below a size that fits (by the estimate or because it ran here), every size fits
    /// too, and below one that just fits nothing reads worse than that.</summary>
    public static ContextTile[] Settle(IReadOnlyList<ContextTile> tiles)
    {
        var settled = tiles.OrderBy(t => t.Tokens).ToArray(); bool fits = false, just = false;
        for (int i = settled.Length - 1; i >= 0; i--)
        {
            var tile = settled[i];
            if (tile.Good) fits = true;
            else if (fits) settled[i] = tile with { Verdict = "Fits", Good = true, OverGiB = tile.OverGiB is > 0 ? 0 : tile.OverGiB };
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
        if (!setup.Gpu || setup.Cache is { Layers: > 0 } or { Kv: not "f16" } || record?.At(tokens) is not { } at) return null;
        // A measured start was on the graphics card; a failure counts only when it was for memory.
        return at.MemoryGiB != null ? true : at.Starts == 0 && at.StartFailures > 0 && ModelLadder.OutOfMemory(at.LastStartError) ? false : null;
    }

    /// <summary>The best fit among a model's sizes (<see cref="ContextSizes.BestFit"/>): a size fits when its tile is good.</summary>
    public static (int Tokens, BestFitKind Kind) Best(IReadOnlyList<ContextTile> tiles, ModelRecord? record = null)
    {
        int floor = ContextSizes.CodingFloor();
        var good = tiles.Where(t => t.Good).Select(t => t.Tokens).ToHashSet();
        return ContextSizes.BestFit(tiles.Select(t => t.Tokens).ToArray(), good.Contains, t => ContextSizes.Enough(t, record, floor), floor);
    }
    /// <summary>"Up to 64K", "Just fits at 16K", "Spills at 16K": the fit in a list row, and whether it is good. With nothing
    /// that fits it speaks of the best fit, which is the coding floor.</summary>
    public static (string Text, bool Good) Short(IReadOnlyList<ContextTile> tiles, ModelRecord? record = null)
    {
        if (tiles.LastOrDefault(t => t.Good) is { } best) return ("Up to " + best.Label, true);
        if (tiles.Count == 0) return (Unchecked, false);
        int at = Best(tiles, record).Tokens; var tile = tiles.First(t => t.Tokens == at);
        return tile.OverGiB is not { } over ? (Unchecked, false) : ((over > 0 ? "Spills at " : "Just fits at ") + tile.Label, false);
    }

    /// <summary>The one line under a size, the same on a chip, in All sizes, in the Files page and in the terminal: "Best fit",
    /// "Ran here before", "Short chats only", "Fits", "Slower: 1.3 GB too big" or "Most this model holds" (the last
    /// size, when it is shown as the most and not as the size after the best fit).</summary>
    public static (string Text, SizeTone Tone) Line(ContextTile tile, int best, IReadOnlyList<int> sizes, ModelRecord? record = null)
    {
        if (tile.Tokens == best) return ("Best fit", SizeTone.Good);
        if (tile.Verdict == RanHere) return (RanHere, SizeTone.Plain);
        if (!ContextSizes.Enough(tile.Tokens, record)) return ("Short chats only", SizeTone.Plain);
        int at = sizes.ToList().IndexOf(best);
        bool most = sizes.Count > 0 && tile.Tokens == sizes[^1], afterBest = at >= 0 && at + 1 < sizes.Count && sizes[at + 1] == tile.Tokens;
        if (most && !afterBest) return ("Most this model holds", tile.Good ? SizeTone.Plain : SizeTone.Warn);
        return (tile.Verdict, tile.Good || tile.Verdict == Unchecked ? SizeTone.Plain : SizeTone.Warn);
    }
    /// <summary>"Coding sessions need 64K or more": the number is the coding floor.</summary>
    public static string FloorLine() => "Coding sessions need " + ContextSizes.Label(ContextSizes.CodingFloor()) + " or more";

    // ---- placement -------------------------------------------------------------------------------------------------

    /// <summary>Whether an amount is worth saying: it never reads "0.0 GB".</summary>
    public static bool Shown(double gib) => gib >= .05;

    /// <summary>Places a size by itself. One that fits goes wholly on the graphics card. One that doesn't keeps as many
    /// layers on the card as the partial-offload estimate says fit and puts the rest in system memory, or packs the
    /// conversation (q8_0, then q4_0) when <paramref name="choice"/> says so and packing makes it fit.
    /// <paramref name="room"/> is the reading from <see cref="Room"/>; <paramref name="history"/> the measured starts of
    /// the whole-card setup.</summary>
    /// <param name="systemFreeGiB">The system memory that is free; null when it isn't checked.</param>
    /// <param name="ran">This size started here wholly on the card, so it fits whatever the estimate says.</param>
    public static Placement Place(ModelMemoryProfile? profile, GpuSample? room, int tokens, FitChoice choice = FitChoice.SystemMemory, bool gguf = true, FitHistory? history = null, double? systemFreeGiB = null, bool ran = false)
    {
        var whole = new LaunchPreset(tokens, true, new());
        var fit = ModelMemory.Assess(Tuned(profile, whole, history), room, tokens);
        if (profile == null || fit.LowGiB is not { } need || fit.FreeGiB is not { } free) return new(whole, null, 0, null);
        // A file Mason can't estimate is judged by the rough estimate from its size, and stays whole: Mason can't say
        // what a layer of it takes.
        bool rough = Rough(profile, fit, tokens) is not null; if (rough) need = Rough(profile, fit, tokens)!.Value;
        double over = need - free;
        // The lower estimate fits (a size that just fits too): wholly on the card, no question.
        if (over <= 0 || ran) return new(whole, Math.Min(0, over), 0, null);
        double? Need(CachePlan plan) { try { return ModelMemory.Assess(plan.Apply(profile), null, tokens).LowGiB; } catch (ArgumentException) { return null; } }
        string? pack = gguf && fit.Estimated ? CachePlan.Formats.Skip(1).FirstOrDefault(kv => Need(new(kv)) <= free) : null;
        // In system memory: the most layers that fit stay on the card. A file Mason can't split stays whole and the
        // driver moves what doesn't fit.
        var system = new Placement(whole, over, over, pack) { MoveGiB = over };
        if (gguf && !rough && profile.Blocks > 1)
        {
            // Not even one layer fits beside what the card already holds: it runs on the processor.
            system = new(whole with { Gpu = false }, over, need, pack) { MoveGiB = need };
            for (int layers = profile.Blocks - 1; layers >= 1; layers--)
                if (Need(new("f16", layers)) is { } part && part <= free) { system = new(whole with { Cache = new("f16", layers) }, over, need - part, pack) { MoveGiB = need - part }; break; }
        }
        // System memory is checked too.
        // System memory is checked too: when it can't take the overflow, packing is the only answer, if it helps.
        if (systemFreeGiB is { } spare && system.MoveGiB > spare)
            return pack != null ? new(whole with { Cache = new(pack) }, over, 0, pack) { MoveGiB = system.MoveGiB, PackOnly = true } : system with { TooBig = true };
        return choice == FitChoice.Pack && pack != null ? new(whole with { Cache = new(pack) }, over, 0, pack) { MoveGiB = system.MoveGiB } : system;
    }

    /// <summary>What a setup that is loaded, or was placed by hand, puts in system memory: the layers kept off the card.</summary>
    public static double SystemGiB(ModelMemoryProfile? profile, LaunchPreset setup)
    {
        if (profile == null || !setup.Gpu || setup.Cache is not { Layers: > 0 } cache) return 0;
        try
        {
            var whole = ModelMemory.Assess((cache with { Layers = -1 }).Apply(profile), null, setup.Context).LowGiB;
            var part = ModelMemory.Assess(cache.Apply(profile), null, setup.Context).LowGiB;
            return whole is { } w && part is { } p ? Math.Max(0, w - p) : 0;
        }
        catch (ArgumentException) { return 0; }
    }

    /// <summary>A setup as it sits with the memory there is now: what it needs where it runs, the free graphics memory,
    /// whether both are known, and what goes to system memory.</summary>
    public sealed record SizeView(double? NeedGiB, double FreeGiB, bool Known, double SystemGiB, bool AtLeast);
    public static SizeView View(ModelMemoryProfile? profile, GpuSample? room, LaunchPreset setup, FitHistory? history = null)
    {
        var fit = ModelMemory.Assess(Tuned(profile, setup, history), setup.Gpu ? room : null, setup.Context);
        bool known = fit.LowGiB != null && fit.FreeGiB != null;
        double system = !setup.Gpu ? 0 : setup.Cache is { Layers: > 0 } ? SystemGiB(profile, setup) : known ? Math.Max(0, fit.LowGiB!.Value - fit.FreeGiB!.Value) : 0;
        return new(fit.LowGiB, fit.FreeGiB ?? 0, known, system, !fit.Estimated);
    }
    /// <summary>The one graphics card's memory in GiB; 0 when there is no usable reading.</summary>
    public static double TotalGiB(GpuSample? sample) => sample is { Error: null, Adapters: [{ TotalMiB: > 0 } gpu] } ? gpu.TotalMiB!.Value / 1024 : 0;

    /// <summary>What the terminal prints for a setup before it loads (/models setup, --dry-run): the size and the best fit,
    /// the card's three lines, and, when the size is too big for the card, the two ways it can fit.</summary>
    public static string[] Plan(string name, LaunchPreset setup, int best, ModelMemoryProfile? profile, GpuSample? room, ModelRecord? record = null, bool gguf = true, FitHistory? history = null, double? systemFreeGiB = null)
    {
        var placed = setup.ByHand ? null : Place(profile, room, setup.Context, setup.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory, gguf, history, systemFreeGiB, Past(record, history, new(setup.Context, true, new()), setup.Context) == true);
        var view = View(profile, room, setup, history); string size = ModelLadder.Label(setup.Context);
        var lines = new List<string>
        {
            $"{name}  {size} context · " + (setup.Context == best ? "best fit for this computer" : "best fit is " + ModelLadder.Label(best)),
            string.Join(" · ", CodingLine(setup.Context, record).Text, PlacementLine(setup, CardName(room), view.SystemGiB, profile?.Blocks ?? 0, view.Known, placed?.TooBig == true).Text, MemoryLine(setup, view.NeedGiB, TotalGiB(room), view.FreeGiB, view.AtLeast).Text)
        };
        if (placed is not { Asks: true }) return lines.ToArray();
        lines.Add(FitQuestion(setup.Context, placed.MoveGiB).Replace(" How should it fit?", ""));
        foreach (var (choice, title, hint) in FitChoices(placed, profile, room, gguf))
            lines.Add("  " + title + (choice == placed.Choice ? " (chosen)" : choice == FitChoice.Pack ? ": add --kv " + placed.PackKv : "") + " · " + hint);
        return lines.ToArray();
    }

    /// <summary>"RTX 5090 Laptop" from the adapter's name, for "All on your RTX 5090 Laptop".</summary>
    public static string CardName(GpuSample? sample) => sample is { Error: null, Adapters: [{ Name: { Length: > 0 } name }] }
        ? System.Text.RegularExpressions.Regex.Replace(ModelLadder.Short(name), @"\s+GPU$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase) : "";

    /// <summary>The coding line: "Enough for coding sessions" or "Small for coding. Short chats only."</summary>
    public static (string Text, SizeTone Tone) CodingLine(int tokens, ModelRecord? record) =>
        ContextSizes.Enough(tokens, record) ? ("Enough for coding sessions", SizeTone.Good) : ("Small for coding. Short chats only.", SizeTone.Warn);

    /// <summary>The placement line: "All on your RTX 5090 Laptop, full speed", "1.3 GB in system memory, slower replies",
    /// "Runs on the processor, slowest", or what was chosen by hand in the terminal.</summary>
    public static (string Text, SizeTone Tone) PlacementLine(LaunchPreset setup, string card, double systemGiB, int blocks, bool known = true, bool tooBig = false)
    {
        var cache = setup.Cache ?? new();
        if (tooBig && !setup.ByHand) return (TooBigForMemory, SizeTone.Warn);
        if (setup.ByHand)
        {
            string where = !setup.Gpu ? "runs on the processor" : cache.Layers > 0 ? $"{cache.Layers} of {blocks} layers on the graphics card" : "all on the graphics card";
            return ("Placed by hand: " + where + (setup.Gpu && cache.Kv != "f16" ? ", conversation packed" : ""), SizeTone.Plain);
        }
        if (!setup.Gpu) return ("Runs on the processor, slowest", SizeTone.Warn);
        if (Shown(systemGiB)) return (ModelsPage.Gb(systemGiB) + " in system memory, slower replies", SizeTone.Warn);
        if (!known) return (Unchecked, SizeTone.Plain);
        return ("All on " + (card.Length > 0 ? "your " + card : "the graphics card") + ", full speed", SizeTone.Good);
    }

    /// <summary>The memory line: "23.8 of 23.9 GB graphics memory", or the system memory a model on the processor takes.</summary>
    public static (string Text, SizeTone Tone) MemoryLine(LaunchPreset setup, double? onCardGiB, double totalGiB, double freeGiB, bool atLeast = false)
    {
        if (onCardGiB is not { } need) return ("Memory is checked when it loads", SizeTone.Plain);
        string amount = (atLeast ? "At least " : "") + need.ToString("0.0", CultureInfo.InvariantCulture);
        if (!setup.Gpu) return (amount + " GB of system memory", SizeTone.Plain);
        if (totalGiB <= 0) return (amount + " GB graphics memory", SizeTone.Plain);
        return (amount + " of " + ModelsPage.Gb(totalGiB) + " graphics memory", need <= freeGiB ? SizeTone.Good : SizeTone.Warn);
    }

    /// <summary>"128K is 1.3 GB too big for this card. How should it fit?"</summary>
    /// <param name="overGiB"><see cref="Placement.MoveGiB"/>: what would go to system memory.</param>
    public static string FitQuestion(int tokens, double overGiB) => $"{ModelLadder.Label(tokens)} is {ModelsPage.Gb(Math.Max(.1, overGiB))} too big for this card. How should it fit?";
    /// <summary>The answers, the default first. Packing is there only when it makes the size fit.</summary>
    public static (FitChoice Choice, string Title, string Hint)[] FitChoices(Placement placed, ModelMemoryProfile? profile, GpuSample? room, bool gguf = true)
    {
        var list = new List<(FitChoice, string, string)>();
        if (!placed.PackOnly)
        {
            bool card = placed.Choice == FitChoice.SystemMemory ? placed.Setup.Gpu : Place(profile, room, placed.Setup.Context, FitChoice.SystemMemory, gguf).Setup.Gpu;
            list.Add((FitChoice.SystemMemory, card ? "Put " + ModelsPage.Gb(Math.Max(.1, placed.MoveGiB)) + " in system memory" : "Run it on the processor", card ? "Full accuracy. Replies are slower." : "Full accuracy. Replies are slowest."));
        }
        if (placed.CanPack) list.Add((FitChoice.Pack, "Pack the conversation tighter", "Stays on the graphics card at full speed. Very long sessions can lose a little accuracy."));
        return list.ToArray();
    }
    public static string Remembers(string name) => $"Mason places the model for you and remembers your choice for {name}.";

    // ---- the memory bar's sentence ---------------------------------------------------------------------------------

    /// <summary>The sentence under the memory bar, only when there is something to say: other apps are using graphics
    /// memory, another model is loaded ("Both together: N GB, which fits."), or part of this one goes to system memory.
    /// Empty otherwise. It never reports zero of anything.</summary>
    /// <param name="beside">A running model this one would be loaded alongside, and what it holds.</param>
    public static string Sentence(MemoryUse use, (string Name, double GiB)? beside = null, double systemGiB = 0)
    {
        var parts = new List<string>();
        if (Shown(use.Apps)) parts.Add("Other apps are using " + ModelsPage.Gb(use.Apps) + " of graphics memory.");
        var others = use.Others.Where(o => Shown(o.GiB)).ToArray(); bool loaded = others.Length > 0;
        if (!loaded && beside is { } b && Shown(b.GiB)) others = [b];
        if (others.Length > 0 && use.SystemGiB == null)
        {
            double together = use.Need + others.Sum(o => o.GiB);
            string who = others.Length == 1 ? others[0].Name + (loaded ? " is loaded too." : " is running.") : others.Length.ToString(CultureInfo.InvariantCulture) + " other models are loaded.";
            parts.Add($"{who} {(others.Length == 1 ? "Both" : "All")} together: {ModelsPage.Gb(together)}, which {(together > use.Total - use.Apps ? "doesn’t fit" : "fits")}.");
        }
        if (Shown(systemGiB)) parts.Add(ModelsPage.Gb(systemGiB) + " of this model goes to system memory.");
        return string.Join(" ", parts);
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
