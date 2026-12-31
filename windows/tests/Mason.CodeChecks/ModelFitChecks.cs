using System.Text;
using Mason;
using Mason.Code;

/// <summary>What fits and where it runs (docs/design/model-fit.md): the engine's devices, shared memory, the engine that can't use
/// the graphics chip, llama.cpp's own figures, and headers over 16 MiB.</summary>
internal static class ModelFitChecks
{
    const double GiB = 1073741824;
    static readonly GpuSample NoDriver = new(DateTimeOffset.Now, [], [], "NVIDIA telemetry unavailable.", null);

    internal static void Run(string root, Action<bool, string> check)
    {
        int floor = ContextSizes.CodingFloor();
        // ---- the engine's device list ------------------------------------------------------------------------------
        const string strix = """
            ggml_vulkan: Found 1 Vulkan devices:
            ggml_vulkan: 0 = AMD Radeon 8065S (RADV STRIX_HALO) (radv) | uma: 1 | fp16: dot2 | bf16: 1 | warp size: 64
            Available devices:
              Vulkan0: AMD Radeon 8065S (RADV STRIX_HALO) (163840 MiB, 158200 MiB free)
            """;
        var apu = EngineDevices.Parse(strix);
        check(apu is [{ Id: "Vulkan0", Name: "AMD Radeon 8065S (RADV STRIX_HALO)", TotalMiB: 163840, FreeMiB: 158200, Shared: true, Backend: "Vulkan" }], "the engine names the chip, its memory and that the memory is shared, whatever brackets the name holds");
        check(EngineDevices.Parse("Available devices:\r\n  CUDA0: NVIDIA GeForce RTX 5090 Laptop GPU (24435 MiB, 23151 MiB free)\r\n  BLAS0: OpenBLAS (0 MiB, 0 MiB free)\r\n") is [{ Id: "CUDA0", Shared: null }]
            && EngineDevices.Parse("Available devices:\n  (none)\n") is [] && EngineDevices.Parse("error: unknown argument --list-devices") == null, "entries without memory are passed over, an empty list means no chip, and no list at all means no answer");
        check(EngineDevices.ShortName("AMD Radeon(TM) 8065S Graphics") == "Radeon 8065S" && EngineDevices.ShortName("AMD Radeon 8065S (RADV STRIX_HALO)") == "Radeon 8065S" && EngineDevices.ShortName("AMD Radeon Graphics") == "Radeon Graphics"
            && EngineDevices.ShortName("NVIDIA GeForce RTX 5090 Laptop GPU") == "RTX 5090 Laptop" && EngineDevices.ShortName("Intel(R) Arc(TM) A770 Graphics") == "Arc A770" && EngineDevices.ShortName("NVIDIA RTX A2000") == "RTX A2000", "names are short and keep the model number");

        // ---- one reading -------------------------------------------------------------------------------------------
        DisplayAdapter radeon = new("AMD Radeon(TM) 8065S Graphics", 512, 90000), geforce = new("NVIDIA GeForce RTX 4090", 24564, 32000), uhd = new("Intel(R) UHD Graphics 770", 128, 32000);
        var halo = EngineDevices.Combine(apu, "vulkan", NoDriver, [radeon], (182.4, 172.8));
        check(halo is { Error: null, Engine: EngineGraphics.Ready, Adapters: [{ Shared: true, Device: "Vulkan0", TotalMiB: 163840 }] } && halo.Adapters[0].FreeMiB == 158200, "the friend's computer: 160 GB of its memory can be used by the chip");
        var low = EngineDevices.Combine(apu, "vulkan", NoDriver, [radeon], (182.4, 20));
        check(low.Adapters[0].FreeMiB == 20 * 1024 + 512, "shared memory is never freer than the system's own, plus what the BIOS set aside");
        EngineDevice[] silent = [new("Vulkan0", "AMD Radeon(TM) 8065S Graphics", 50000, 48000)];
        check(EngineDevices.Combine(silent, "vulkan", NoDriver, [radeon], (64, 40)).Adapters[0].Shared && !EngineDevices.Combine([new("Vulkan0", "AMD Radeon RX 7900 XTX", 24560, 23000)], "vulkan", NoDriver, [new("AMD Radeon RX 7900 XTX", 24500, 32000)], (64, 40)).Adapters[0].Shared,
            "without a word from the engine, a chip that reports more than its own memory shares the computer's");
        var driver = new GpuSample(DateTimeOffset.Now, [new("GPU-1", "NVIDIA GeForce RTX 4090", 3, 24564, 2000, 22564)], [], null, null);
        var both = EngineDevices.Combine([new("Vulkan0", "Intel(R) UHD Graphics 770", 32000, 31000) { Shared = true }, new("Vulkan1", "NVIDIA GeForce RTX 4090", 24564, 24000)], "vulkan", driver, [uhd, geforce], (64, 40));
        check(both.Adapters is [{ Id: "GPU-1", Device: "Vulkan1", FreeMiB: 22564 }] && both.Devices.Length == 2, "a card with its own memory comes before a shared chip, and the driver's fresher reading is used for it");
        check(EngineDevices.Combine([], "cpu", NoDriver, [radeon], (64, 40)) is { Engine: EngineGraphics.NoBackend, Adapters.Length: 0 } && EngineDevices.Combine([], "cuda-13.5", NoDriver, [radeon], (64, 40)).Engine == EngineGraphics.NoBackend
            && EngineDevices.Combine([], "vulkan", NoDriver, [radeon], (64, 40)).Engine == EngineGraphics.NoDevice && EngineDevices.Combine([], "cpu", NoDriver, [], (64, 40)).Engine == EngineGraphics.None
            && EngineDevices.Combine(null, "", NoDriver, [radeon], (64, 40)) is { Engine: EngineGraphics.Unasked, Adapters.Length: 1 }, "no backend, no device, no chip and no answer are four different things");
        check(QuickSetup.Backend(EngineDevices.Combine(null, "", NoDriver, [radeon], (64, 40))) == "vulkan" && QuickSetup.Backend(EngineDevices.Combine(null, "", NoDriver, [uhd, geforce], (64, 40))) == "cuda-13.5" && QuickSetup.Backend(EngineDevices.Combine(null, "", NoDriver, [], (64, 40))) == "cpu",
            "the engine to install follows the chips Windows lists: CUDA for NVIDIA, Vulkan for any other, CPU for none");

        // ---- the screenshot: 54 GB on that computer -----------------------------------------------------------------
        var nemo = new ModelMemoryProfile(54 * GiB, 3.4 * GiB / 32768, 3.5 * GiB, 1_048_576, "test") { Blocks = 52 };
        ContextTile[] Sizes(ModelMemoryProfile p, GpuSample? room) => ModelsCard.Tiles(p, ModelsCard.Tuned(p, new(0, true, new())), room, _ => null, systemFreeGiB: room?.SystemFreeGiB);
        Placement Put(ModelMemoryProfile p, GpuSample? room, int tokens, FitChoice choice = FitChoice.SystemMemory) => ModelsCard.Place(p, room, tokens, choice, systemFreeGiB: room?.SystemFreeGiB);
        string Where(ModelMemoryProfile p, GpuSample? room, Placement placed)
        {
            var view = ModelsCard.View(p, room, placed.Setup); bool shared = ModelsCard.Shared(room);
            return ModelsCard.PlacementLine(placed.Setup, ModelsCard.CardName(room), view.SystemGiB, p.Blocks, view.Known, placed.TooBig, shared, placed.PackOnly, ModelsCard.NoGraphics(room)).Text + " | "
                + ModelsCard.MemoryLine(placed.Setup, view.NeedGiB, placed.Setup.Gpu ? ModelsCard.TotalGiB(room) : room?.SystemTotalGiB ?? 0, view.FreeGiB, view.AtLeast, shared, ModelsCard.InAll(view)).Text;
        }
        var fits = Put(nemo, halo, 32768);
        check(fits is { Asks: false, TooBig: false, Setup.Gpu: true } && Where(nemo, halo, fits) == "All on your Radeon 8065S, full speed | 60.9 of 160.0 GB shared memory", "it runs wholly on the chip: " + Where(nemo, halo, fits));
        var picked = Sizes(nemo, halo); int best = ModelsCard.Best(picked).Tokens;
        check(best >= 262144 && ModelsCard.LabelOf(picked.First(t => t.Tokens == best)) == FitLabel.Best, "and the best fit is a large one: " + ContextSizes.Label(best));
        check(ModelsCard.Sentence(new(160, 9.6, 54, 7, []), null, 0, "Radeon 8065S") == "Your Radeon 8065S shares this computer’s memory. Other apps are using 9.6 GB of it."
            && ModelsCard.Sentence(new(160, 9.6, 150, 7, []), null, 14.3, "Radeon 8065S") == "Your Radeon 8065S can use up to 160.0 GB of this computer’s memory.", "the sentence under the bar says the memory is shared");

        // ---- too big for the chip, and too big for the computer ------------------------------------------------------
        var large = new ModelMemoryProfile(146 * GiB, 4 * GiB / 32768, 2 * GiB, 262144, "test") { Blocks = 60 };
        var roomy = EngineDevices.Combine(apu, "vulkan", NoDriver, [radeon], (190, 175));
        var split = Put(large, roomy, 131072); var sizes = Sizes(large, roomy);
        check(split is { Asks: true, CanPack: true, Setup: { Gpu: true, Cache.Layers: > 0 } } && Where(large, roomy, split).Contains(" runs on the processor, slower replies | 164.0 GB of shared memory in all")
            && ModelsCard.FitQuestion(131072, split.MoveGiB, "Radeon 8065S").Contains("too big for your Radeon 8065S") && ModelsCard.FitChoices(split, large, roomy)[0].Title == "Run " + ModelsPage.Gb(split.MoveGiB) + " on the processor"
            && ModelsCard.FitChoices(split, large, roomy)[1].Hint.StartsWith("Stays on the graphics chip"), "a part of it on the processor, in the same memory: " + Where(large, roomy, split));
        check(sizes.Last().Verdict == ModelsCard.TooBigForComputer && ModelsCard.Line(sizes.Last(), 32768, sizes.Select(t => t.Tokens).ToArray()) == (ModelsCard.TooBigForComputer, SizeTone.Bad) && sizes.First(t => t.Tokens == 131072).Verdict.StartsWith("Slower: "),
            "shared memory is counted once: a model over what the computer has is too big, not half on each side");
        var huge = new ModelMemoryProfile(243 * GiB, GiB / 32768, 3 * GiB, 1_048_576, "test") { Blocks = 80 }; var none = Sizes(huge, halo);
        check(none.All(t => t.Verdict == ModelsCard.TooBigForComputer) && ModelsCard.LabelOf(none.First(t => t.Tokens == ModelsCard.Best(none).Tokens)) == FitLabel.TooBig && ModelsCard.Short(none) == (ModelsCard.TooBigForComputer, false)
            && ModelsCard.TooBigLines(247.1, 172.8) is ("Needs 247.1 GB", "This computer has 172.8 GB free for a model", _), "nothing fits: it says so and what it needs");

        // ---- the engine can't use the chip ---------------------------------------------------------------------------
        var cpu = EngineDevices.Combine([], "cpu", NoDriver, [radeon with { DedicatedMiB = 96 * 1024 }], (182.4, 172.8)); var onCpu = Sizes(nemo, cpu); int most = ModelsCard.Best(onCpu).Tokens; var there = Put(nemo, cpu, most);
        check(there is { Asks: false, TooBig: false, Setup.Gpu: false } && most > floor && ModelsCard.LabelOf(onCpu.First(t => t.Tokens == most)) == FitLabel.Largest && ModelsCard.Line(onCpu.First(t => t.Tokens == most), most, []) == ("Largest that fits", SizeTone.Warn)
            && onCpu.First(t => t.Tokens == floor).Verdict == "Fits, slowest" && Where(nemo, cpu, there).StartsWith("Runs on the processor, slowest | ") && Where(nemo, cpu, there).EndsWith(" of 182.4 GB system memory"),
            "on the processor the largest size that fits system memory is picked, never called a best fit: " + Where(nemo, cpu, there));
        check(ModelsCard.Problem(cpu, nemo, floor) is { Title: "Your engine can’t use your Radeon 8065S", Text: "The Vulkan engine can, and this model would run at full speed.", Button: "Get the Vulkan engine", Backend: "vulkan" }
            && ModelsCard.Problem(cpu, huge, floor)!.Text == "The Vulkan engine can. Models would run much faster." && ModelsCard.Problem(halo, nemo, floor) == null && ModelsCard.Problem(EngineDevices.Combine([], "cpu", NoDriver, [], (64, 40)), nemo, floor) == null
            && ModelsCard.Problem(EngineDevices.Combine([], "vulkan", NoDriver, [radeon], (64, 40)), nemo, floor) is { Title: "Your engine can’t see your Radeon 8065S", Button: "Check again", Backend: null }, "the card names the engine problem and the button that fixes it");
        var bare = EngineDevices.Combine([], "cpu", NoDriver, [], (64, 60)); var small = new ModelMemoryProfile(4 * GiB, .5 * GiB / 32768, GiB, 131072, "test") { Blocks = 32 };
        check(Where(small, bare, Put(small, bare, floor)).StartsWith("Runs on the processor | ") && Sizes(small, bare).First(t => t.Tokens == floor).Verdict == "Fits", "a computer with no graphics chip is not told that the processor is second best");
        check(Where(nemo, EngineDevices.Combine(null, "", NoDriver, [radeon with { DedicatedMiB = 90000 }], (182, 170)), Put(nemo, EngineDevices.Combine(null, "", NoDriver, [radeon with { DedicatedMiB = 90000 }], (182, 170)), 16384)).StartsWith("Checked when it loads"),
            "an engine that wasn't asked is not claimed to use the chip");

        // ---- loaded models and several cards -------------------------------------------------------------------------
        var room = ModelsCard.Room(halo, [new(60, "Vulkan0")], []);
        check(room!.Adapters[0].FreeMiB == 163840 && Math.Abs(ModelsCard.AppsGiB(ModelsCard.Room(halo, [new(2, "Vulkan0")], [new(2, "Vulkan0")])) - (163840 - 158200) / 1024d + 2) < .001 && room.SystemFreeGiB == 182.4,
            "a model that leaves gives its memory back once, to the chip and to the system");
        var set = EngineDevices.Combine([new("Vulkan0", "AMD Radeon 8065S", 112 * 1024, 52 * 1024) { Shared = true }], "vulkan", NoDriver, [radeon with { DedicatedMiB = 96 * 1024 }], (32, 22));
        HeldMemory sixty = new(60, "Vulkan0"); var beside60 = ModelsCard.Room(set, [sixty], [sixty])!; var after60 = ModelsCard.Room(set, [sixty], [])!;
        check(ModelsCard.FreeForModel(beside60) == 58 && beside60.SystemFreeGiB == 22 && ModelsCard.FreeForModel(after60) == 118 && after60.SystemFreeGiB == 22,
            "memory the BIOS set aside is not free while a model fills it, and gives nothing back to the system");
        GpuReading One(string id, double free) => new("GPU-" + id, "NVIDIA GeForce RTX 3090", 0, 24576, 24576 - free * 1024, free * 1024) { Device = "CUDA" + id };
        var pair = new GpuSample(DateTimeOffset.Now, [One("0", 20)], [], null, null) { Devices = [One("0", 20), One("1", 23)], SystemTotalGiB = 64, SystemFreeGiB = 50 };
        var wide = new ModelMemoryProfile(30 * GiB, .5 * GiB / 16384, GiB, 131072, "test") { Blocks = 48 };
        check(ModelsCard.Room(pair, [], [], small)!.Adapters is [{ Device: "CUDA1" }] && ModelsCard.Room(pair, [], [], wide)!.Adapters is [{ Device: "CUDA0,CUDA1", Name: "2 graphics cards" } together] && together.FreeMiB == 42 * 1024
            && ModelsCard.CardName(ModelsCard.Room(pair, [], [], wide)) == "2 graphics cards" && ModelsCard.Room(pair, [new(20, "CUDA1")], [new(20, "CUDA1")], small)!.Adapters[0].Device == "CUDA0", "the card with the most room takes it; cards are used together only when none takes it wholly");
        var gguf = Path.Combine(root, "fit-device.gguf"); File.WriteAllBytes(gguf, [.. "GGUF"u8, 3, 0, 0, 0]); 
        string Args(string device, bool gpu = true) => string.Join(" ", new ModelLaunchOptions(4096) { Device = device }.Placed(gpu));
        check(Args("Vulkan1").Contains("--device Vulkan1 --split-mode none -ngl 999") && Args("CUDA0,CUDA1").Contains("--device CUDA0,CUDA1 -ngl 999") && Args("Vulkan1", false).Contains("--device none --split-mode none -ngl 0"), "the engine is told which device: " + Args("Vulkan1"));

        // ---- llama.cpp's own figures ----------------------------------------------------------------------------------
        const string said = "CUDA0 16332 835 1575\nHost 469 0 126\n";
        check(ModelNeeds.Parse(said, false) == new ModelNeed(16332, 835, 1575, 595) && ModelNeeds.Parse("Host 16800 835 300\n", true) == new ModelNeed(16800, 835, 300) && ModelNeeds.Parse("failed to load", false) == null, "llama-fit-params says what goes where");
        check(ModelNeeds.Arguments("m.gguf", "CUDA0", "f16", true, 16384).Contains("--no-repack") && !ModelNeeds.Arguments("m.gguf", "CUDA0", "f16", false, 16384).Contains("--no-repack") && !Args("CUDA0", false).Contains("--no-repack"), "on the processor every weight is counted, also the ones the engine rearranges; the start is left alone");
        var table = new ModelNeedTable(new Dictionary<string, ModelNeed> { ["f16|16384"] = new(16000, 1000, 1000), ["f16|65536"] = new(16000, 4000, 1000), ["cpu|16384"] = new(16500, 1000, 300) });
        check(table.At("f16", false, 32768) == new ModelNeed(16000, 2000, 1000) && table.At("f16", false, 131072) == null, "a size between two measured ones lies on the line between them; nothing is guessed outside");
        int[] Few(int most) => ModelNeeds.FewSizes(new ModelMemoryProfile(GiB, 1, GiB, most, "test") { ContextDeclared = true });
        check(Few(262144) is [var least, 131072, 262144] && Few(131072).SequenceEqual([least, 131072]) && Few(32768).SequenceEqual([least, 32768]), "three sizes say enough about a model here: the smallest, 128K and the most it holds");
        var measured = new ModelMemoryProfile(20 * GiB, .1 * GiB / 1024, GiB, 131072, "test") { Blocks = 40, Exact = table, ProjectorBytes = GiB };
        check(Math.Abs(ModelMemory.Assess(new CachePlan().Apply(measured), null, 16384).LowGiB!.Value - (18000 / 1024d + 1)) < .001 && Math.Abs(ModelMemory.Assess(new CachePlan("f16", 20).Apply(measured), null, 16384).LowGiB!.Value - (9500 / 1024d + 1)) < .001
            && Math.Abs(ModelMemory.Assess(ModelsCard.Tuned(measured, new(16384, false)), null, 16384).LowGiB!.Value - (17800 / 1024d + 1)) < .001 && ModelMemory.Assess(measured, null, 131072).LowGiB > 20,
            "the exact figure replaces the estimate, with the image reader beside it, in part and on the processor; the estimate stays where there is none");

        var beside = measured with { Exact = new ModelNeedTable(new Dictionary<string, ModelNeed> { ["f16|16384"] = new(16000, 1000, 1000, 10240) }), ProjectorBytes = 0 };
        check(Math.Abs(ModelMemory.Assess(beside, halo, 16384).LowGiB!.Value - 28240 / 1024d) < .001 && Math.Abs(ModelMemory.Assess(beside, pair, 16384).LowGiB!.Value - 18000 / 1024d) < .001,
            "what llama.cpp keeps in system memory counts when the chip shares it, and not on a card with its own");

        // ---- a million tokens ----------------------------------------------------------------------------------------
        var million = new ModelMemoryProfile(20 * GiB, 24 * GiB / 1048576, 2 * GiB, 1_048_576, "test") { Blocks = 40 };
        var big = new GpuSample(DateTimeOffset.Now, [new("GPU-9", "NVIDIA RTX PRO 6000", 0, 97887, 1000, 96887) { Device = "CUDA0" }], [], null, null) { SystemTotalGiB = 128, SystemFreeGiB = 100 };
        foreach (var able in new[] { halo, big })
        {
            var all = Sizes(million, able); var one = Put(million, able, 1_048_576);
            check(ModelsCard.Best(all).Tokens == 1_048_576 && ModelsCard.LabelOf(all.Last()) == FitLabel.Best && one is { Asks: false, TooBig: false, OverGiB: <= 0 or null } && one.Setup is { Gpu: true, Cache.Layers: <= 0 } && ContextSizes.Parse("1m") == 1_048_576 && ContextSizes.Label(1_048_576) == "1M",
                "1M is an ordinary best fit where there is room: " + Where(million, able, one));
        }
        check(ModelLadder.LoadLimit((long)(4 * GiB)) == TimeSpan.FromMinutes(6) && ModelLadder.LoadLimit((long)(150 * GiB)) == TimeSpan.FromMinutes(35), "a large model gets longer to load");

        check(Math.Abs(ModelsCard.Shares(beside, 18000 / 1024d, 16384).Context - 2000 / 1024d) < .001, "the bar keeps the conversation's part when the file is larger than what the chip holds");

        // ---- a header over 16 MiB ------------------------------------------------------------------------------------
        const string template = "{% if tools %}[AVAILABLE_TOOLS]{{ tools }}{% endif %}{{ message.tool_calls }}{{ message.reasoning_content }}";
        string Header(string name, Action<BinaryWriter, Action<string>> more, int count)
        {
            var path = Path.Combine(root, name); using var output = new BinaryWriter(File.Create(path)); void Text(string s) { var b = Encoding.UTF8.GetBytes(s); output.Write((ulong)b.Length); output.Write(b); }
            output.Write(0x46554747u); output.Write(3u); output.Write(1ul); output.Write((ulong)count);
            Text("general.architecture"); output.Write(8u); Text("llama");
            foreach (var (key, value) in new[] { ("context_length", 1048576u), ("block_count", 32u), ("attention.head_count", 32u), ("embedding_length", 4096u) }) { Text("llama." + key); output.Write(4u); output.Write(value); }
            more(output, Text); output.Write(new byte[64]); return path;
        }
        var long16 = Header("long-header.gguf", (o, text) => { text("tokenizer.ggml.merges"); o.Write(9u); o.Write(8u); o.Write(1_200_000ul); for (int i = 0; i < 1_200_000; i++) text("merge" + (i % 90000)); text("tokenizer.chat_template"); o.Write(8u); text("plain"); text("tokenizer.chat_template.tool_use"); o.Write(8u); text(template); }, 8);
        var clock = System.Diagnostics.Stopwatch.StartNew(); var header = GgufHeader.TryRead(long16); var took = clock.Elapsed;
        check(new FileInfo(long16).Length > 17 * 1024 * 1024 && header is { ContextLength: 1048576, ChatTemplate: "plain" } && header.AllTemplates.Contains("AVAILABLE_TOOLS") && ModelDeclaration.FromTemplate(header.AllTemplates) == (true, true) && took < TimeSpan.FromSeconds(5),
            $"a {new FileInfo(long16).Length / 1048576} MiB header is read whole, with every chat template, in {took.TotalMilliseconds:0} ms");
        var memory = ModelMemory.Read(new LocalModel("m", long16, "", "GGUF", "Chat", 1, ""));
        check(memory is { Unknown: null, MaxContext: 1048576, Blocks: 32 }, "and its memory is estimated");
        var broken = Header("broken-header.gguf", (o, text) => { text("tokenizer.ggml.tokens"); o.Write(9u); o.Write(77u); o.Write(5ul); }, 9);
        check(GgufHeader.TryRead(broken) is { Architecture: "llama", ContextLength: 1048576 } && ModelMemory.Read(new LocalModel("m", broken, "", "GGUF", "Chat", 1, "")) is { MaxContext: 1048576, Unknown: null }, "a value that can't be read doesn't take back what was read before it");

        // ---- what a file and a server declare ------------------------------------------------------------------------
        var empty = ModelDeclaration.FromLlamaCpp("""{"chat_template_caps":{"supports_tool_calls":true,"reasoning_effort_levels":[]}}""", null);
        check(empty is { ToolCalls: true, Thinks: null } && ModelDeclaration.Merge(empty, ModelDeclaration.FromFiles("gemma4", 1, null, false, "enable_thinking"))!.Thinks == true && ModelDeclaration.FromLlamaCpp("""{"chat_template_caps":{"reasoning_effort_levels":["low"]}}""", null).Thinks == true,
            "an empty list of thinking levels is not \"doesn't think\"");
        ModelDeclarations.Save(root, "old", new ModelDeclaration { Source = "server", ToolCalls = true, Thinks = false });
        check(ModelDeclarations.Find(root, "old")!.Thinks == null, "an answer saved by an earlier version is read the same way");
        var folder = Directory.CreateDirectory(Path.Combine(root, "transformers")).FullName; File.WriteAllText(Path.Combine(folder, "config.json"), """{"model_type":"nemotron","max_position_embeddings":262144}""");
        File.WriteAllText(Path.Combine(folder, "tokenizer_config.json"), """{"chat_template":[{"name":"default","template":"x"},{"name":"tool_use","template":"{{ m.tool_calls }} [THINK]"}]}""");
        check(ModelDeclaration.FromFolder(folder) is { ToolCalls: true, Thinks: true, TrainContext: 262144, Architecture: "nemotron" }, "a Transformers folder's templates are read too");
        File.WriteAllText(Path.Combine(folder, "config.json"), "[1]"); check(ModelDeclaration.FromFolder(folder) == null, "a malformed folder says nothing and stops nothing");
        string Companion(string name, bool sees, bool hears)
        {
            var path = Path.Combine(root, name); using var output = new BinaryWriter(File.Create(path)); void Text(string s) { var b = Encoding.UTF8.GetBytes(s); output.Write((ulong)b.Length); output.Write(b); }
            output.Write(0x46554747u); output.Write(3u); output.Write(1ul); output.Write(3ul); Text("general.architecture"); output.Write(8u); Text("clip");
            Text("clip.has_vision_encoder"); output.Write(7u); output.Write(sees); Text("clip.has_audio_encoder"); output.Write(7u); output.Write(hears); return path;
        }
        check(ModelProjector.Reads(Companion("mmproj-ears.gguf", false, true)) == (false, true) && ModelProjector.Reads(Companion("mmproj-both.gguf", true, true)) == (true, true) && ModelProjector.Reads(gguf) == (true, false), "a companion file that only hears is not an image reader");
        var unread = new ModelDeclaration { Source = "file", Unreadable = true };
        check(ModelsCard.Abilities(unread, null, false)[0] == (false, "Couldn’t read what it can do") && ModelsCard.Abilities(ModelDeclaration.Merge(empty, unread), null, false)[0].Text == "Calls tools" && ModelsCard.Abilities(new ModelDeclaration(), null, false)[0].Text == "Doesn’t say it writes code",
            "a file Mason couldn't read is not called silent, and the engine's answer replaces it");
    }
}
