using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>The Models page's one card (docs/design/models-page.md): its states and buttons, the sizes, best fit, coding floor,
/// chips and placement, the memory sentence; the rules for several loaded models; and old sessions that still hold the retired roles.</summary>
internal static class ModelsCardChecks
{
    const double GiB = 1073741824;
    static string Source([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    internal static void Run(string root, Action<bool, string> check)
    {
        // ---- state and buttons ------------------------------------------------------------------------------------
        string Words(ModelCardState state, bool changed = false) => string.Join(" | ", ModelsCard.Buttons(state, 32768, changed).Select(b => b.Main ? "[" + b.Label + "]" : b.Label));
        check(Words(ModelCardState.NotLoaded) == "[Load model]" && Words(ModelCardState.InUse) == "Test speed | Unload" && Words(ModelCardState.Changed) == "[Reload at 32K] | Test speed | Unload",
            "buttons with one model: load, test and unload, and reload when a setting differs");
        check(Words(ModelCardState.OtherInUse) == "Load alongside | [Switch to this model]" && Words(ModelCardState.Loaded) == "Unload | [Use this model]" && Words(ModelCardState.Loading) == "Cancel",
            "buttons beside another model: load alongside or switch, then unload or use");
        check(ModelsCard.State(false, false, false, false, false) == ModelCardState.NotLoaded && ModelsCard.State(false, true, true, true, false) == ModelCardState.InUse && ModelsCard.State(false, true, true, true, true) == ModelCardState.Changed
            && ModelsCard.State(false, false, false, true, false) == ModelCardState.OtherInUse && ModelsCard.State(false, true, false, true, false) == ModelCardState.Loaded && ModelsCard.State(true, false, false, true, false) == ModelCardState.Loading,
            "the card's state follows what is loaded, what is in use and whether a setting changed");
        check(ModelsCard.StateLine(ModelCardState.OtherInUse, "LFM3-Omni-2B") == "Not loaded · LFM3-Omni-2B is running" && ModelsCard.StateLine(ModelCardState.Loaded, "LFM3-Omni-2B") == "Loaded · LFM3-Omni-2B is in use" && ModelsCard.StateLine(ModelCardState.InUse, "") == "Ready",
            "the line over the name says which model is running or in use");

        // ---- sizes come from the model: no fixed list, no upper limit ----------------------------------------------
        int[] million = ContextSizes.Ladder(1_048_576), four = ContextSizes.Ladder(4_194_304);
        bool Doubles(int[] sizes) => sizes[0] == 2048 && Enumerable.Range(1, sizes.Length - 1).All(i => sizes[i] == sizes[i - 1] * 2);
        check(million.Length == 10 && Doubles(million) && million[^1] == 1_048_576 && four.Length == 12 && Doubles(four) && four[^1] == 4_194_304,
            "a model that declares 1M or 4M gets every doubling from 2K, with the declared size last: " + string.Join(" ", four.Select(t => ContextSizes.Label(t))));
        check(ContextSizes.Ladder(200_000).TakeLast(2).SequenceEqual([131072, 200_000]) && ContextSizes.Ladder(128_000)[^1] == 128_000 && ContextSizes.Ladder(1000).SequenceEqual([1000])
            && ContextSizes.Ladder(null)[^1] == 32768 && ContextSizes.Ladder(null).SequenceEqual(ContextSizes.Ladder(32768)),
            "the declared size is always the last one, whatever it is; a model that declares nothing gets sizes up to 32K");
        check(ContextSizes.Label(1_048_576) == "1M" && ContextSizes.Label(1_000_000) == "1M" && ContextSizes.Label(4_194_304) == "4M" && ContextSizes.Label(2_097_152) == "2M" && ContextSizes.Label(1_500_000) == "1.5M" && ContextSizes.Label(1_572_864) == "1.5M" && ContextSizes.Label(262_144) == "256K" && ContextSizes.Label(2_000_000) == "2M" && ContextSizes.Label(1_048_576 + 524_288) == "1.5M" && ContextSizes.Label(40_960) == "40K"
            && ContextSizes.Label(200_000) == "200K" && ContextSizes.Label(128_000) == "128K" && ContextSizes.Label(131_072) == "128K" && ContextSizes.Label(16384) == "16K" && ModelsPage.K(1_048_576) == "1M" && ModelLadder.Label(4_194_304) == "4M",
            "labels read 16K, 128K and 200K below a million and 1M, 2M, 1.5M and 4M from a million");

        // ---- custom size --------------------------------------------------------------------------------------------
        check(ContextSizes.Parse("48k") == 49152 && ContextSizes.Parse("200000") == 200_000 && ContextSizes.Parse("1m") == 1_048_576 && ContextSizes.Parse("1.5M") == 1_572_864 && ContextSizes.Parse("16K") == 16384
            && ContextSizes.Parse("cpu") == null && ContextSizes.Parse("2") == null && ContextSizes.Parse("0k") == null && ContextSizes.Parse("") == null && ModelLadder.Parse("1m") == 1_048_576,
            "a typed size takes 48k, 200000 or 1m, and nothing else");
        check(ContextSizes.Custom("1m", 1_048_576, "Example-1M") == (1_048_576, null) && ContextSizes.Custom("2m", 1_048_576, "Example-1M") == (null, "Example-1M holds up to 1M.")
            && ContextSizes.Custom("300k", 200_000, "Qwen") == (null, "Qwen holds up to 200K.") && ContextSizes.Custom("2m", null, "Quiet").Tokens == 2_097_152 && ContextSizes.Custom("lots", null, "Quiet") == (null, "Type a size like 48k, 200000 or 1m."),
            "a custom size above what the model declares is refused by name; a model that declares nothing takes more");
        check(ContextSizes.Custom("1m", 1_000_000, "Decimal") == (1_000_000, null) && ContextSizes.Custom("128k", 128_000, "Decimal") == (128_000, null) && ContextSizes.Custom("200k", 200_000, "Decimal") == (200_000, null)
            && ContextSizes.Typed(1_048_576, 1_000_000) == 1_000_000 && ContextSizes.Typed(1_048_576, 2_000_000) == 1_048_576 && ContextSizes.Typed(65536, null) == 65536 && ContextSizes.Custom("64k", 1_000_000, "Decimal").Tokens == 65536,
            "k is 1,024 and m is 1,048,576, and a typed size whose label is the declared size's label means the declared size");

        // ---- the coding floor is measured --------------------------------------------------------------------------
        int instructions = ContextSizes.InstructionTokens(), floor = ContextSizes.CodingFloor();
        long rules = Mason.Code.CodeProtocol.NativeHeader.Length + Mason.Code.CodeProtocol.Rules.Length;
        check(instructions > rules / 4 && floor == ContextSizes.CodingFloor(instructions) && floor >= instructions * 4L && floor / 2 < instructions * 4L && ContextSizes.Ladder(floor)[^1] == floor,
            $"the coding floor is Mason's own instructions and tool descriptions ({instructions:N0} tokens) times four, rounded up to the next size ({ContextSizes.Label(floor)})");
        check(ContextSizes.CodingFloor(4000) == 16384 && ContextSizes.CodingFloor(4096) == 16384 && ContextSizes.CodingFloor(4097) == 32768 && ContextSizes.CodingFloor(40_000) == 262144 && ContextSizes.CodingFloor(0) == 2048,
            "longer instructions raise the floor: it follows what is measured");
        var ran = new ModelRecord { Contexts = { ["8192"] = new() { Runs = 3 }, ["32768"] = new() { Runs = 4, RanOutOfRoom = 3 }, ["65536"] = new() { Runs = 4, RanOutOfRoom = 2 } } };
        check(!ContextSizes.Enough(8192, null, 16384) && ContextSizes.Enough(16384, null, 16384) && ContextSizes.Enough(8192, ran, 16384) && !ContextSizes.Enough(32768, ran, 16384) && ContextSizes.Enough(65536, ran, 16384)
            && ContextSizes.Enough(floor, null) && !ContextSizes.Enough(floor / 2, null) && ModelsCard.FloorLine() == "Coding sessions need " + ContextSizes.Label(floor) + " or more",
            "a size is also enough when the record shows coding runs finishing there, and too small when they mostly ran out of room");

        // ---- best fit ----------------------------------------------------------------------------------------------
        check(ContextSizes.BestFit(million, t => t <= 524288, t => t >= 16384, 16384) == (524288, BestFitKind.Coding) && ContextSizes.BestFit(million, _ => true, t => t >= 16384, 16384) == (1_048_576, BestFitKind.Coding),
            "best fit has no ceiling: 512K or the whole 1M when memory allows");
        check(ContextSizes.BestFit(million, t => t <= 8192, t => t >= 16384, 16384) == (8192, BestFitKind.Fits) && ContextSizes.BestFit(million, _ => false, t => t >= 16384, 16384) == (16384, BestFitKind.Overflows)
            && ContextSizes.BestFit([2048, 4096], _ => false, t => t >= 16384, 16384) == (4096, BestFitKind.Overflows) && ContextSizes.BestFit(ContextSizes.Ladder(40960), _ => false, t => t >= 32768, 32768).Tokens == 32768,
            "with no size that is enough for coding, the largest that fits; with none that fits, the coding floor with the overflow in system memory");
        check(ContextSizes.BestFit(million, t => t <= 8192, t => t >= 16384, 16384, t => t is 16384 or 32768) == (16384, BestFitKind.JustFits) && ContextSizes.BestFit(million, t => t <= 16384, t => t >= 16384, 16384, t => t == 32768) == (16384, BestFitKind.Coding)
            && ContextSizes.BestFit([2048, 4096], t => t <= 2048, t => t >= 16384, 16384, t => t == 4096) == (2048, BestFitKind.Fits),
            "one that is enough for coding and just fits comes before a smaller one with room to spare, and before nothing else");
        GpuSample Card(double freeGiB, string name = "Test card") => new(DateTimeOffset.Now, [new GpuReading("0", name, 0, 24 * 1024, (24 - freeGiB) * 1024, freeGiB * 1024)], [], null, null);
        var setup = new LaunchPreset(16384, true, new());
        ContextTile[] Tiles(ModelMemoryProfile profile, GpuSample room, ModelRecord? record = null) => ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, setup), room, t => ModelsCard.Past(record, null, setup, t));
        var light = new ModelMemoryProfile(4 * GiB, 1024, 1 * GiB, 1_048_576, "test") { Blocks = 32 };
        check(ModelsCard.Contexts(light).SequenceEqual(million) && ModelsCard.Best(Tiles(light, Card(22.9))) == (1_048_576, BestFitKind.Coding) && ModelsCard.Short(Tiles(light, Card(22.9))) == ("Up to 1M", true),
            "a model that holds a million and fits there is offered a million");

        bool tooBigLater()
        {
            var profile = new ModelMemoryProfile(16 * GiB, .5 * GiB / 16384, 1 * GiB, 131072, "test") { Blocks = 48 };
            var placed = ModelsCard.Place(profile, Card(20), 131072); var packs = ModelsCard.Place(profile, Card(20), 131072, FitChoice.Pack); string gb = ModelsPage.Gb(placed.MoveGiB);
            return placed.MoveGiB == placed.SystemGiB && packs.MoveGiB == placed.MoveGiB && packs.SystemGiB == 0 && placed.MoveGiB > placed.OverGiB
                && ModelsCard.FitQuestion(131072, placed.MoveGiB) == "128K is " + gb + " too big for this card. How should it fit?"
                && ModelsCard.FitChoices(placed, profile, Card(20))[0].Title == "Put " + gb + " in system memory" && ModelsCard.FitChoices(packs, profile, Card(20))[0].Title == "Put " + gb + " in system memory"
                && Tiles(profile, Card(20)).Last().Verdict == "Slower: " + gb + " too big"
                && ModelsCard.PlacementLine(placed.Setup, "", ModelsCard.View(profile, Card(20), placed.Setup).SystemGiB, 48).Text == gb + " in system memory, slower replies"
                && ModelsCard.Sentence(new(23.9, 0, 19.8, 4, []), null, ModelsCard.View(profile, Card(20), placed.Setup).SystemGiB) == gb + " of this model goes to system memory.";
        }

        // ---- context sizes -----------------------------------------------------------------------------------------
        var memory = new ModelMemoryProfile(16 * GiB, .5 * GiB / 16384, 1 * GiB, 131072, "test") { Blocks = 48 };
        check(ModelsCard.Contexts(memory).SequenceEqual(ContextSizes.Ladder(131072)) && ModelsCard.Contexts(memory with { MaxContext = 40960 })[^1] == 40960
            && ModelsCard.Contexts(memory, 24576).Contains(24576) && ModelsCard.Contexts(memory with { MaxContext = 8192 }).SequenceEqual([2048, 4096, 8192]),
            "sizes go up to the model's own limit, with a custom size kept");
        var tile = ModelsCard.Tile(ModelsCard.Tuned(memory, setup), Card(22.9), 16384, true, 0, null);
        var assessed = ModelMemory.Assess(ModelsCard.Tuned(memory, setup), Card(22.9), 16384);
        check(tile is { Verdict: "Fits", Good: true } && tile.NeedGiB == assessed.LowGiB, "a size's memory is the loader's own estimate: " + tile);
        check(ModelsCard.Tile(memory, Card(10), 16384, true, 0, null) is { Good: false, Verdict: "Slower: 7.5 GB too big" } && ModelsCard.Tile(memory, Card(22.9), 16384, true, 0, true).Verdict == "Ran here before"
            && ModelsCard.Tile(null, Card(22.9), 16384, true, 0, null) is { NeedGiB: null, Verdict: "Checked when it loads" }, "a size says how much too big it is, that it ran here before, or that it is checked when it loads");
        check(ModelsCard.Tile(ModelsCard.Tuned(memory, setup with { Gpu = false }), Card(0), 16384, false, 64, null) is { Good: true, Verdict: "Fits" }, "a model on the processor is measured against system memory, not the graphics card");
        // 24 GB card: 16K and 32K fit, 64K and 128K are tight; with 20 GB free 128K is 1 GB too big.
        var tiles = Tiles(memory, Card(22.9)); int[] sizes = tiles.Select(t => t.Tokens).ToArray(); int best = ModelsCard.Best(tiles).Tokens;
        check(best == 32768 && ModelsCard.Short(tiles) == ("Up to 32K", true) && ModelsCard.Short(Tiles(memory, Card(10))).Text == "Spills at " + ContextSizes.Label(Math.Min(floor, 131072)) && ModelsCard.Short([]).Text == "Checked when it loads",
            "a list row says the largest size that fits, or what happens at the best fit");
        string LineOf(int tokens, ModelRecord? record = null) => ModelsCard.Line(tiles.First(t => t.Tokens == tokens), best, sizes, record).Text;
        check(LineOf(32768) == "Best fit" && LineOf(2048) == (floor > 2048 ? "Short chats only" : "Fits") && LineOf(131072) == "Most this model holds"
            && ModelsCard.Line(Tiles(memory, Card(20)).Last(), 65536, sizes).Text == "Slower: " + ModelsPage.Gb(ModelsCard.Place(memory, Card(20), 131072).MoveGiB) + " too big" && ModelsCard.Line(ModelsCard.Tile(memory, Card(22.9), 16384, true, 0, true), best, sizes) == ("Ran here before", SizeTone.Plain),
            "a size's one line: best fit, ran here before, short chats only, how much too big, or the most the model holds");

        // ---- fit never goes backwards ------------------------------------------------------------------------------
        // 128K started here once, though the estimate calls 64K and 128K a close call: every size below it fits too.
        var started = new ModelRecord { Contexts = { ["131072"] = new() { Starts = 1, MemoryGiB = 21.7 } } };
        var settled = Tiles(memory, Card(22.9), started);
        check(tiles.First(t => t.Tokens == 65536) is { Verdict: "Just fits", Good: false } && settled.Last() is { Verdict: "Ran here before", Good: true } && settled.All(t => t.Good)
            && settled.First(t => t.Tokens == 65536).Verdict == "Fits" && ModelsCard.Best(settled, started).Tokens == 131072 && ModelsCard.Short(settled, started) == ("Up to 128K", true)
            && ModelsCard.Line(settled.First(t => t.Tokens == 65536), 131072, sizes, started) == ("Fits", SizeTone.Plain) && settled.All(t => ModelsCard.Tone(t) == FitTone.Fits),
            "when a size is known to fit, every smaller size reads as fitting too: " + string.Join(" ", settled.Select(t => t.Label + "=" + t.Verdict)));
        var backwards = ModelsCard.Settle([new(16384, 9, "Slower: 0.5 GB too big", false, .5), new(8192, 8, "Didn’t start here before", false, -1), new(32768, 10, "Just fits", false, -.1), new(65536, 12, "Slower: 2.0 GB too big", false, 2)]);
        check(backwards.Select(t => t.Verdict).SequenceEqual(["Just fits", "Just fits", "Just fits", "Slower: 2.0 GB too big"]) && backwards.Take(3).All(t => t.OverGiB <= 0 && ModelsCard.Tone(t) == FitTone.Tight) && ModelsCard.Tone(backwards[3]) == FitTone.TooLarge
            && ModelsCard.Settle([new(8192, 8, "Slower: 0.5 GB too big", false, .5), new(16384, 9, "Fits", true, -1)])[0] is { Verdict: "Fits", Good: true, OverGiB: 0 },
            "a smaller size is never shown as tighter than a larger one");
        check(Tiles(memory, Card(22.9)).Concat(Tiles(memory, Card(20))).Concat(Tiles(memory, Card(10))).All(t => !t.Verdict.Contains("Tight")) && ModelsCard.Short([new(16384, 9, "Just fits", false, -.1)]).Text == "Just fits at 16K",
            "a close call reads Just fits");
        check(tooBigLater(), "the question, its first answer, the chip, the placement line and the sentence under the bar say one number");

        // ---- system memory is checked too ---------------------------------------------------------------------------
        // With 20 GB free packing makes 128K fit; with 17.5 GB free it doesn't.
        var packOnly = ModelsCard.Place(memory, Card(20), 131072, systemFreeGiB: .5); var someRoom = ModelsCard.Place(memory, Card(20), 131072, systemFreeGiB: 8);
        var noRoom = ModelsCard.Place(memory, Card(17.5), 131072, systemFreeGiB: .5);
        check(packOnly is { PackOnly: true, TooBig: false, Asks: false, SystemGiB: 0, Setup.Cache: { Kv: "q8_0", Layers: -1 } } && packOnly.MoveGiB == ModelsCard.Place(memory, Card(20), 131072).MoveGiB
            && ModelsCard.FitChoices(packOnly, memory, Card(20)) is [(FitChoice.Pack, "Pack the conversation tighter", _)] && ModelsCard.Place(memory, Card(20), 131072, FitChoice.Pack, systemFreeGiB: .5).PackOnly
            && someRoom is { TooBig: false, PackOnly: false, Asks: true } && ModelsCard.FitChoices(someRoom, memory, Card(20)).Length == 2 && ModelsCard.Place(memory, Card(20), 131072) is { TooBig: false, PackOnly: false, Asks: true },
            "when system memory can't take the overflow but packing makes the size fit, there is one answer, so nothing is asked and Mason places it that way");
        check(noRoom is { TooBig: true, PackOnly: false, Asks: false, CanPack: false }
            && ModelsCard.PlacementLine(noRoom.Setup, "RTX 5090 Laptop", noRoom.SystemGiB, 48, true, true) == ("Too big for this computer’s memory", SizeTone.Warn)
            && ModelsCard.Tiles(memory, memory, Card(17.5), _ => null, systemFreeGiB: .5).Last().Verdict == "Too big for this computer" && ModelsCard.Tiles(memory, memory, Card(17.5), _ => null, systemFreeGiB: 30).Last().Verdict.StartsWith("Slower: ")
            && ModelsCard.Tiles(memory, memory, Card(20), _ => null, systemFreeGiB: .5).Last().Verdict.StartsWith("Slower: "),
            "only when packing doesn't help is the question skipped: the chip reads Too big for this computer, the placement line Too big for this computer's memory");
        var dry = ModelsCard.Plan("Qwen4-35B-A3B", noRoom.Setup, 65536, memory, Card(17.5), systemFreeGiB: .5);
        check(dry.Length == 2 && dry[1].Contains("Too big for this computer’s memory") && !string.Join(" ", dry).Contains("Put ") && !string.Join(" ", dry).Contains("--kv"), "the terminal says the same instead of offering the split: " + string.Join(" | ", dry));
        var dryPack = ModelsCard.Plan("Qwen4-35B-A3B", packOnly.Setup, 65536, memory, Card(20), systemFreeGiB: .5);
        check(dryPack.Length == 2 && dryPack[1].Contains("All on your Test card, conversation packed tighter") && !string.Join(" ", dryPack).Contains("Put "), "and says it is packed when that is the one way it fits: " + string.Join(" | ", dryPack));

        // ---- just fits ---------------------------------------------------------------------------------------------
        var close = tiles.First(t => t.Tokens == 65536);
        check(close is { Verdict: "Just fits", Good: false } && ModelsCard.Place(memory, Card(22.9), 65536) is { Asks: false, TooBig: false, SystemGiB: 0, Setup: { Gpu: true, Cache: { Kv: "f16", Layers: -1 } } }
            && best < 65536 && ModelsCard.Line(close, best, sizes) == ("Just fits", SizeTone.Warn),
            "a size whose lower estimate fits with no reserve reads Just fits, loads wholly on the card with no question, and isn't the best fit where a smaller one is enough for coding");
        // The coding floor just fits and half of it fits with room to spare. A conversation of 4 GB leaves no room for twice the floor, one of 0.5 GB does.
        (ContextTile[] Tiles, GpuSample Room) Snug(ModelMemoryProfile p) { for (double free = 22.9; ; free -= .05) if (Tiles(p, Card(free)) is var all && !all.First(t => t.Tokens == floor).Good) return (all, Card(free)); }
        ModelMemoryProfile Talks(double gib) => new(8 * GiB, gib * GiB / floor, .5 * GiB, 4 * floor, "test") { Blocks = 32 };
        var snug = Snug(Talks(4)); var both = Snug(Talks(.5)); string named = ContextSizes.Label(floor);
        check(snug.Tiles.First(t => t.Tokens == floor / 2).Good && snug.Tiles.First(t => t.Tokens == floor) is { Verdict: "Just fits", Sits: true, LargerFits: false } own && ModelsCard.Best(snug.Tiles) == (floor, BestFitKind.JustFits)
            && ModelsCard.Short(snug.Tiles) == ("Just fits at " + named, false) && ModelsCard.LabelOf(own) == FitLabel.Best && ModelsCard.Place(Talks(4), snug.Room, floor) is { Asks: false, SystemGiB: 0 },
            "too little context to work with isn't the best fit when enough just fits: " + string.Join(" ", snug.Tiles.Select(t => t.Label + "=" + t.Verdict)));
        check(both.Tiles.First(t => t.Tokens == 2 * floor) is { Verdict: "Just fits" } && ModelsCard.Best(both.Tiles).Tokens == floor && both.Tiles.First(t => t.Tokens == floor).LargerFits,
            "of two that just fit it is the smaller one, which isn't called the largest: " + string.Join(" ", both.Tiles.Select(t => t.Label + "=" + t.Verdict)));
        var failedThere = new ModelRecord { Contexts = { [floor.ToString()] = new() { StartFailures = 1, LastStartError = "Not enough GPU memory" } } };
        check(ModelsCard.Best(Tiles(Talks(4), snug.Room, failedThere), failedThere) == (floor / 2, BestFitKind.Fits) && ModelsCard.Short(Tiles(Talks(4), snug.Room, failedThere), failedThere) == ("Up to " + ContextSizes.Label(floor / 2), true),
            "once it failed to start there, it is the largest that fits again");

        // ---- a model Mason can't estimate --------------------------------------------------------------------------
        var blind = new ModelMemoryProfile(3 * GiB, 0, 0, 262144, "", "The file does not give the sizes.");
        ContextTile[] Blind(GpuSample? room, ModelRecord? record = null) => ModelsCard.Tiles(blind, blind, room, t => ModelsCard.Past(record, null, new LaunchPreset(t, true, new()), t));
        var rough = Blind(Card(8.2));
        check(rough.First(t => t.Tokens == 65536) is { Verdict: "Fits", Good: true } tileRough && Math.Abs(tileRough.NeedGiB!.Value - ModelsPage.CatalogNeed((long)(3 * GiB), 65536)) < .001 && rough.Last() is { Good: false } && rough.Last().Verdict.StartsWith("Slower: ")
            && ModelsCard.Best(rough) == (65536, BestFitKind.Coding) && ModelsCard.Place(blind, Card(8.2), 65536) is { Asks: false } && ModelsCard.Place(blind, Card(8.2), 262144) is { Asks: false, OverGiB: > 0, Setup.Cache.Layers: -1 },
            "a file with no estimate of its own is judged by the rough estimate from its size: " + string.Join(" ", rough.Select(t => t.Label + "=" + t.Verdict)));
        var blindRan = new ModelRecord { Contexts = { ["131072"] = new() { Starts = 1, MemoryGiB = 6.5 }, ["32768"] = new() { StartFailures = 1, LastStartError = "cudaMalloc failed: out of memory" } } };
        var blindFailed = new ModelRecord { Contexts = { ["32768"] = new() { StartFailures = 1, LastStartError = "cudaMalloc failed: out of memory" } } };
        check(ModelsCard.Best(Blind(Card(8.2), blindRan), blindRan).Tokens == 131072 && Blind(Card(8.2), blindRan).First(t => t.Tokens == 131072).Verdict == "Ran here before" && Blind(Card(8.2), blindRan).Where(t => t.Tokens <= 131072).All(t => t.Good)
            && Blind(Card(8.2), blindFailed).First(t => t.Tokens == 32768) is { Good: true } && ModelsCard.Tile(blind, Card(8.2), 32768, true, 0, false) is { Good: false, Verdict: "Didn’t start here before" }
            && ModelsCard.Place(blind, Card(8.2), 131072, ran: true) is { Asks: false },
            "its record counts: a size that started fits, one that failed doesn't (unless a larger one fits)");
        check(Blind(null, blindRan).All(t => !t.Good) && ModelsCard.Best(Blind(null, blindRan), blindRan) == (floor, BestFitKind.Overflows) && ModelsCard.Place(blind, null, floor) is { Asks: false, OverGiB: null },
            "with no memory reading at all nothing is said to fit, and the best fit is the coding floor");

        // ---- the four chips ----------------------------------------------------------------------------------------
        string Chips(int[] of, int fit, int? chosen = null) => string.Join(" ", ContextSizes.Chips(of, fit, chosen).Select(t => ContextSizes.Label(t)));
        check(Chips(ContextSizes.Ladder(131072), 65536) == "16K 32K 64K 128K" && Chips(million, 65536) == "32K 64K 128K 1M", "the chips are the best fit, the size below, the size above and the most the model holds");
        check(Chips(ContextSizes.Ladder(131072), 131072) == "16K 32K 64K 128K" && Chips(million, 2048) == "2K 4K 8K 1M" && Chips(million, 524288) == "128K 256K 512K 1M" && Chips([1000], 1000) == "1K" && Chips(ContextSizes.Ladder(8192), 4096) == "2K 4K 8K",
            "duplicates drop out and the nearest remaining sizes fill in");
        check(Chips(million, 65536, 49152) == "48K 64K 128K 1M" && Chips(million, 65536, 200_000) == "32K 64K 200K 1M" && Chips(million, 65536, 8192) == "8K 64K 128K 1M" && Chips(million, 65536, 131072) == "32K 64K 128K 1M",
            "a size chosen from All sizes or Custom size takes the place of the neighbour nearest to it");

        // ---- placement is automatic --------------------------------------------------------------------------------
        var fitsWhole = ModelsCard.Place(memory, Card(22.9), 32768);
        check(fitsWhole is { Asks: false, SystemGiB: 0, Setup: { Gpu: true, Context: 32768, Cache: { Kv: "f16", Layers: -1 } } }, "a size that fits goes wholly on the graphics card");
        var tooBig = ModelsCard.Place(memory, Card(20), 131072);
        check(tooBig is { Asks: true, PackKv: "q8_0", Choice: FitChoice.SystemMemory, Setup: { Gpu: true, Cache: { Kv: "f16", Layers: 45 } } } && Math.Abs(tooBig.OverGiB!.Value - 1) < .001 && Math.Abs(tooBig.SystemGiB - 1.25) < .001
            && ModelMemory.Assess(tooBig.Setup.Cache!.Apply(memory), null, 131072).LowGiB <= 20 && ModelMemory.Assess(new CachePlan("f16", 46).Apply(memory), null, 131072).LowGiB > 20,
            "a size that is too big keeps the most layers that fit on the card and puts the rest in system memory: " + tooBig);
        var packed = ModelsCard.Place(memory, Card(20), 131072, FitChoice.Pack);
        check(packed is { Asks: true, SystemGiB: 0, Choice: FitChoice.Pack, Setup.Cache: { Kv: "q8_0", Layers: -1 } } && ModelsCard.Place(memory, Card(18.9), 131072, FitChoice.Pack).Setup.Cache!.Kv == "q4_0",
            "packing the conversation tries q8_0, then q4_0");
        var noPack = ModelsCard.Place(memory, Card(17.5), 131072, FitChoice.Pack);
        check(noPack is { CanPack: false, Setup.Cache: { Kv: "f16", Layers: > 0 } } && ModelsCard.FitChoices(noPack, memory, Card(17.5)).Length == 1 && ModelsCard.FitChoices(tooBig, memory, Card(20)).Select(c => c.Choice).SequenceEqual([FitChoice.SystemMemory, FitChoice.Pack]),
            "packing is offered only when it makes the size fit");
        check(ModelsCard.FitQuestion(131072, 1.3) == "128K is 1.3 GB too big for this card. How should it fit?" && ModelsCard.FitChoices(tooBig, memory, Card(20))[0] == (FitChoice.SystemMemory, "Put " + ModelsPage.Gb(tooBig.SystemGiB) + " in system memory", "Full accuracy. Replies are slower.")
            && ModelsCard.FitChoices(packed, memory, Card(20))[1] is (FitChoice.Pack, "Pack the conversation tighter", "Stays on the graphics card at full speed. Very long sessions can lose a little accuracy.") && ModelsCard.FitChoices(packed, memory, Card(20))[0].Title == "Put " + ModelsPage.Gb(tooBig.SystemGiB) + " in system memory",
            "the question and its two answers read as designed");
        check(ModelsCard.Place(memory, Card(.5), 16384) is { Setup.Gpu: false, Asks: false, TooBig: false } && ModelsCard.Place(memory, Card(20), 131072, gguf: false) is { Setup.Cache.Layers: -1, PackKv: null } whole && Math.Abs(whole.SystemGiB - 1) < .001
            && ModelsCard.Place(null, Card(20), 131072) is { Asks: false, Setup.Gpu: true } && ModelsCard.Place(memory, null, 131072) is { Asks: false, OverGiB: null },
            "with no room for one layer it runs on the processor; a file Mason can't split, or one with nothing to compare, stays whole");

        // ---- the size in view --------------------------------------------------------------------------------------
        var laptop = Card(22.9, "NVIDIA GeForce RTX 5090 Laptop GPU");
        check(ModelsCard.CardName(laptop) == "RTX 5090 Laptop" && ModelsCard.PlacementLine(fitsWhole.Setup, ModelsCard.CardName(laptop), 0, 48) == ("All on your RTX 5090 Laptop, full speed", SizeTone.Good)
            && ModelsCard.PlacementLine(tooBig.Setup, "RTX 5090 Laptop", 1.3, 48) == ("1.3 GB in system memory, slower replies", SizeTone.Warn) && ModelsCard.PlacementLine(setup with { Gpu = false }, "", 0, 48).Text == "Runs on the processor, slowest"
            && ModelsCard.PlacementLine(packed.Setup, "RTX 5090 Laptop", 0, 48).Text == "All on your RTX 5090 Laptop, full speed", "the placement line says where the model runs");
        check(ModelsCard.PlacementLine(new LaunchPreset(32768, true, new CachePlan("q4_0", 12)) { ByHand = true }, "RTX 5090 Laptop", 0, 48).Text == "Placed by hand: 12 of 48 layers on the graphics card, conversation packed"
            && ModelsCard.PlacementLine(new LaunchPreset(32768, false) { ByHand = true }, "", 0, 48).Text == "Placed by hand: runs on the processor" && ModelsCard.Valid(new LaunchPreset(32768, true, new CachePlan("q8_0")) { ByHand = true }, memory).ByHand,
            "a model placed by hand in the terminal says what was chosen");
        check(ModelsCard.MemoryLine(setup, 23.8, 23.9, 23.9) == ("23.8 of 23.9 GB graphics memory", SizeTone.Good) && ModelsCard.MemoryLine(setup, 25.2, 23.9, 23.9).Tone == SizeTone.Warn && ModelsCard.MemoryLine(setup with { Gpu = false }, 25.2, 23.9, 0) == ("25.2 of 23.9 GB system memory", SizeTone.Warn)
            && ModelsCard.MemoryLine(setup, null, 23.9, 23.9).Text == "Memory is checked when it loads" && ModelsCard.CodingLine(floor, null, null) == ("Enough for coding sessions", SizeTone.Good) && ModelsCard.CodingLine(floor / 2, null, null).Text == "Small for coding. Short chats only."
            && ModelsCard.Remembers("Qwen4-35B-A3B") == "Mason places the model for you and remembers your choice for Qwen4-35B-A3B.", "the coding and memory lines, and the line over the buttons");
        var view = ModelsCard.View(memory, Card(20), tooBig.Setup);
        check(view.Known && view.NeedGiB <= 20 && Math.Abs(view.SystemGiB - 1.25) < .001 && ModelsCard.View(memory, Card(22.9), fitsWhole.Setup) is { SystemGiB: 0, Known: true }, "the size in view is measured as it is placed");

        // ---- the terminal's plan -----------------------------------------------------------------------------------
        var plan = ModelsCard.Plan("Qwen4-35B-A3B", tooBig.Setup, 65536, memory, Card(20));
        check(plan.Length == 5 && plan[0] == "Qwen4-35B-A3B  128K context · best fit is 64K" && plan[1].Contains(ModelsPage.Gb(tooBig.SystemGiB) + " in system memory, slower replies") && plan[2] == "128K is " + ModelsPage.Gb(tooBig.MoveGiB) + " too big for this card."
            && plan[3].StartsWith("  Put " + ModelsPage.Gb(tooBig.SystemGiB) + " in system memory (chosen)") && plan[4].StartsWith("  Pack the conversation tighter: add --kv q8_0"), "the terminal prints the best fit and, when a size is too big, the two ways it can fit: " + string.Join(" | ", plan));
        check(ModelsCard.Plan("Qwen4-35B-A3B", fitsWhole.Setup, 32768, memory, Card(22.9)) is [var head, var where] && head.EndsWith("32K context · best fit for this computer") && where.Contains("All on your Test card, full speed"), "a size that fits needs two lines");

        // ---- the memory bar's sentence -----------------------------------------------------------------------------
        check(ModelsCard.Sentence(new(23.9, 0, 19.8, 4, [])) == "" && ModelsCard.Sentence(new(23.9, .04, 19.8, 4, [("Idle", .01)])) == "", "with nothing to say there is no sentence, and it never reports zero of anything");
        check(ModelsCard.Sentence(new(23.9, 1.1, 16.4, 1.8, [])) == "Other apps are using 1.1 GB of graphics memory.", ModelsCard.Sentence(new(23.9, 1.1, 16.4, 1.8, [])));
        check(ModelsCard.Sentence(new(23.9, 0, 4.8, 1.7, [("LFM3-Omni-2B", 5.9)])) == "LFM3-Omni-2B is loaded too. Both together: 12.4 GB, which fits." && ModelsCard.Sentence(new(23.9, 0, 4.8, 1.7, []), ("LFM3-Omni-2B", 5.9)) == "LFM3-Omni-2B is running. Both together: 12.4 GB, which fits."
            && ModelsCard.Sentence(new(23.9, 1.1, 16.4, 1.8, [("LFM3-Omni-2B", 5.9)])).EndsWith("Both together: 24.1 GB, which doesn’t fit."), "another loaded model is named, and both together fit or don't");
        check(ModelsCard.Sentence(new(23.9, 0, 19.8, 4, []), null, 1.3) == "1.3 GB of this model goes to system memory.", "the part that goes to system memory is said");

        // ---- no Run on or Context memory menus ---------------------------------------------------------------------
        check(typeof(ModelsCard).GetMember("RunOnChoices").Length == 0 && typeof(ModelsCard).GetMember("MemoryChoices").Length == 0 && typeof(ModelsCard).Assembly.GetType("Mason.RunOn") == null
            && typeof(ModelLadder).GetMember("SuggestedMax").Length == 0 && typeof(ModelRecords).GetMember("AgentMinimumContext").Length == 0 && typeof(ModelRecords).GetMember("SuggestedContext").Length == 0,
            "the Run on and Context memory choices, the 16K minimum and the 128K ceiling are gone from the shared card");
        var page = Path.Combine(Path.GetDirectoryName(Source())!, "..", "..", "src", "MasonAgent");
        if (File.Exists(Path.Combine(page, "MainWindow.ModelsPage.cs")))
        {
            var code = File.ReadAllText(Path.Combine(page, "MainWindow.ModelsPage.cs")) + File.ReadAllText(Path.Combine(page, "MainWindow.ModelsKit.cs"));
            check(!code.Contains("\"Run on\"") && !code.Contains("\"Context memory\"") && !code.Contains("\"Graphics memory\"") && !code.Contains("\"Context window\"") && !code.Contains("StackPanel Option(")
                && code.Contains("\"Context size\"") && !code.Contains("\"Other sizes\"") && code.Contains("BuildButton(m)") && code.Contains("\"Custom size\"") && code.Contains("ModelsCard.FitQuestion") && code.Contains("ContextSizes.Chips(") && code.Contains("second.TextTrimming = TextTrimming.None"),
                "the page has no Run on or Context memory menus: it shows the build, the context sizes, All context sizes, Custom size and the fit question");
        }

        // ---- the setup ---------------------------------------------------------------------------------------------
        var split = setup with { Cache = new CachePlan { Layers = 24 } };
        check(ModelsCard.Same(setup, new(16384, true, null)) && !ModelsCard.Same(setup, setup with { Context = 32768 }) && !ModelsCard.Same(setup, split) && ModelsCard.Same(setup with { Gpu = false }, split with { Gpu = false }), "only a real difference asks for a reload");
        LaunchPreset.Save(root, @"C:\models\a.gguf", 32768, true, split.Cache);
        check(LaunchPreset.Read(root, @"c:\MODELS\a.gguf") is { Context: 32768, Gpu: true, ByHand: false, Cache.Layers: 24 } && LaunchPreset.Read(root, @"C:\models\b.gguf") == null, "the last setup is remembered per model");
        LaunchPreset.Save(root, @"C:\models\hand.gguf", 32768, true, new CachePlan("q4_0", 12), byHand: true);
        check(LaunchPreset.Read(root, @"C:\models\hand.gguf") is { ByHand: true, Cache: { Kv: "q4_0", Layers: 12 } }, "and so is a placement made by hand");
        check(ModelsCard.Valid(new(262144, true, new CachePlan { Layers = 90 }), memory) is { Context: 131072, Cache.Layers: -1 }, "a remembered setup the file can't take falls back");

        // ---- what it can do ---------------------------------------------------------------------------------------
        var file = new LocalModel("m", @"C:\m\m.gguf", "", "GGUF", "Chat", 1 << 30, "");
        var writes = new ModelDeclaration { ToolCalls = true };
        check(ModelsCard.ForCode(file, writes, null) && !ModelsCard.ForCode(file, writes, "OCR") && !ModelsCard.ForCode(file, new ModelDeclaration { Vision = true, ToolCalls = false }, null) && !ModelsCard.ForCode(file, new ModelDeclaration(), null),
            "a model to code with says it does agent work");
        check(ModelsCard.ImagesCell(null) == "Doesn’t say" && ModelsCard.ImagesCell(true) == "Yes" && ModelsCard.ImagesCell(false) == "No", "the Files page's cells");
        check(ModelsCard.Abilities(writes, null, false).Select(a => a.Text).SequenceEqual(["Calls tools", "Can’t read images"]) && ModelsCard.Abilities(writes, null, true).Any(a => a is (true, "Reads images")), "an image reader beside the file counts");

        // ---- when the model can't read images ---------------------------------------------------------------------
        (string, bool?, bool, int, long)[] models = [("blind", false, true, 131072, 9), ("small", true, false, 16384, 3), ("roomy", true, false, 131072, 4), ("silent", null, false, 131072, 9)];
        check(ModelsCard.Seeing(models) == "roomy" && ModelsCard.Seeing([.. models, ("ready", true, true, 16384, 1)]) == "ready" && ModelsCard.Seeing([models[0], models[3]]) == null, "the model offered says it reads images: a loaded one first, then the one with the most room");
        check(ModelsCard.CantSeeTitle("Qwen3-Coder-30B") == "Qwen3-Coder-30B can’t read images" && ModelsCard.CantSee("Inkling-2-Mini", "128K") == "So it can’t look at the page. Inkling-2-Mini can, and it fits at 128K.", "the card names a model that can");

        // ---- several loaded models --------------------------------------------------------------------------------
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), server = Guid.NewGuid();
        check(ModelInUse.Replaces(b, a, [a], false) == a && ModelInUse.Replaces(b, a, [a], true) == null && ModelInUse.Replaces(a, a, [a], true) == a && ModelInUse.Replaces(b, a, [a, b], false) == b
            && ModelInUse.Replaces(b, server, [a], false) == null && ModelInUse.Replaces(b, null, [], false) == null,
            "loading stops the model in use unless it loads alongside; a reload stops only itself; a connected server is never stopped");
        check(ModelInUse.TakesOver(b, a, [a], false, false) && !ModelInUse.TakesOver(b, a, [a], true, false) && ModelInUse.TakesOver(b, null, [], true, false) && !ModelInUse.TakesOver(b, server, [], true, true) && ModelInUse.TakesOver(b, server, [], true, false),
            "a switched model is used at once; one loaded alongside waits while the model in use still answers");
        var shared = new ModelInUse(root); int heard = 0; shared.Changed += () => heard++;
        shared.Use(a); shared.Use(a); shared.Use(b);
        check(heard == 2 && new ModelInUse(root).Id == b, "one model in use is shared by chat and code, heard once per change and kept for the next start");

        ModelRecords.SaveLaunch(root, a, @"C:\models\Qwen4-35B.gguf");
        check(ModelRecords.LaunchedFile(root, a) == @"C:\models\Qwen4-35B.gguf" && ModelRecords.LaunchedFile(root, b) == null
            && ModelRecords.KeyForConnection(root, a, "http://127.0.0.1:18310/", "mason-chat-1") == ModelRecords.Key(@"C:\models\Qwen4-35B.gguf", "", ""), "a loaded model's runs are recorded with its file, whatever port and name it was given");

        // ---- sessions saved before there was one model ------------------------------------------------------------
        var project = Directory.CreateDirectory(Path.Combine(root, "old-session")).FullName; var home = Path.Combine(root, "old-session-home");
        Guid id;
        using (var store = new CodeStore(home)) { var session = store.New(project); session.Title = "Before"; store.Save(session); id = session.Id; }
        var path = Path.Combine(home, "code-sessions", id.ToString("N") + ".json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["ReviewerModel"] = a.ToString(); json["VisualModel"] = b.ToString(); json["RoleCallLimit"] = 12; json["RecordModelDecisions"] = true; json["ManageRoleMemory"] = true; json["ReviewStatus"] = "Reviewed 1 file"; json["Reasoning"] = "max";
        File.WriteAllText(path, json.ToJsonString());
        using (var store = new CodeStore(home))
        {
            var opened = store.Sessions.FirstOrDefault(s => s.Id == id);
            check(opened is { Title: "Before", Reasoning: "high" }, "a session saved with a reviewer, a visual model and role limits still opens");
            if (opened != null) { store.Save(opened); check(!File.ReadAllText(path).Contains("ReviewerModel"), "and is saved without them"); }
        }
    }
}
