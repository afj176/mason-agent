using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>llama-server's saved prompts have a limit that follows the computer's memory and what the model leaves of it. They
/// are optional: no model is called too big for them, only the suggested size makes room (docs/design/review-fixes.md §21).</summary>
internal static class SavedPromptChecks
{
    const double GiB = 1073741824;
    const string Variable = "LLAMA_ARG_CACHE_RAM";

    // ---- this program under the name llama-server.exe -------------------------------------------------------------------

    public static bool IsEngine => Path.GetFileName(Environment.ProcessPath ?? "").Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase);
    /// <summary>As much of llama.cpp's server as a start asks for. It ends when Mason stops it.</summary>
    public static void Engine(string[] args)
    {
        if (args.Contains("--help")) { Console.WriteLine("-cram, --cache-ram N   set the maximum cache size in MiB\n-ncmoe, --n-cpu-moe N   keep experts\n--spec-type none,draft-mtp,ngram-mod   kinds"); return; }
        if (args.Contains("--version")) { Console.WriteLine("version: 1.0.0 (build 9999, commit abc)"); return; }
        if (args.Contains("--list-devices")) { Console.WriteLine("ggml_vulkan: 0 = Test Chip (test) | uma: 1 | fp16: 1\nAvailable devices:\n  Vulkan0: Test Chip (test) (48000 MiB, 47000 MiB free)"); return; }
        string Value(string name) => args[Array.IndexOf(args, name) + 1];
        File.WriteAllLines(Value("-m") + ".args", args); File.AppendAllText(Value("-m") + ".tries", string.Join(' ', args) + "\n");
        // Builds that can't do what they are asked (FasterReplyChecks), by the model's name.
        string model = Path.GetFileName(Value("-m")), kinds = args.Contains("--spec-type") ? Value("--spec-type") : "";
        if (model.Contains("refuses-start") || model.Contains("refuses-guess") && kinds.Length > 0 || model.Contains("-layers") && kinds.Contains("draft-mtp"))
        { Console.Error.WriteLine(model.Contains("memory") ? "ggml: failed to allocate buffer, out of memory" : "E srv load_model: failed to create MTP context"); Environment.Exit(1); }
        var listener = new TcpListener(IPAddress.Loopback, int.Parse(Value("--port"))); listener.Start();
        while (true)
        {
            using var client = listener.AcceptTcpClient(); using var stream = client.GetStream(); using var reader = new StreamReader(stream);
            string line = reader.ReadLine() ?? ""; int length = 0;
            for (string? head = reader.ReadLine(); head is { Length: > 0 }; head = reader.ReadLine()) if (head.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(head[15..]);
            for (int i = 0; i < length; i++) reader.Read();
            string body = line.Contains("/v1/models") ? JsonSerializer.Serialize(new { data = new[] { new { id = Value("--alias") } } }) : line.Contains("/chat/completions") ? """{"choices":[{"message":{"role":"assistant","content":"OK"}}]}""" : """{"status":"ok"}""";
            stream.Write(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
        }
    }

    public static async Task Run(string area, Action<bool, string> check)
    {
        area = Directory.CreateDirectory(Path.Combine(area, "saved-prompts")).FullName;
        var set = Environment.GetEnvironmentVariable(Variable); Environment.SetEnvironmentVariable(Variable, null);
        try { Amount(check); await Asked(area, check); Fit(check); await Started(area, check); }
        finally { Environment.SetEnvironmentVariable(Variable, set); }
    }

    static void Amount(Action<bool, string> check)
    {
        // What Windows reports is a little under what is built in.
        (double GiB, int MiB)[] sizes = [(1, 256), (3.8, 512), (7.8, 1024), (15.7, 2048), (24, 3072), (31.8, 4096), (47.7, 6144), (63.7, 8192), (128, 8192), (510, 8192)];
        check(sizes.All(s => SavedPrompts.LimitMiB(s.GiB) == s.MiB), "an eighth of the computer's memory, in steps of 256 MB, at most 8 GB: " + string.Join(", ", sizes.Select(s => SavedPrompts.LimitMiB(s.GiB))));
        (double? Left, int MiB)[] beside = [(null, 8192), (40, 8192), (8, 8192), (7.9, 7936), (4, 4096), (.8, 768), (.3, 256), (.1, 256), (0, 256), (-3000, 256)];
        check(beside.All(b => SavedPrompts.AmountMiB(64, b.Left) == b.MiB) && SavedPrompts.AmountMiB(16, 40) == 2048, "a start gets what the model leaves, in steps of 256 MB: at least one, at most the limit, and the limit when that isn't known: " + string.Join(", ", beside.Select(b => SavedPrompts.AmountMiB(64, b.Left))));
    }

    static async Task Asked(string area, Action<bool, string> check)
    {
        // Windows runs a .cmd like a program, so a script stands in for an engine.
        string Engine(string name, string help)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(area, name)).FullName, "llama-server.cmd");
            File.WriteAllText(file, "@echo asked>>\"%~dp0asked.txt\"\r\n@echo " + help + "\r\n"); return file;
        }
        int Times(string engine) => File.Exists(Path.Combine(Path.GetDirectoryName(engine)!, "asked.txt")) ? File.ReadAllLines(Path.Combine(Path.GetDirectoryName(engine)!, "asked.txt")).Length : 0;
        string current = Engine("current", "-cram, --cache-ram N   set the maximum cache size in MiB"), old = Engine("old", "-c, --ctx-size N   size of the prompt context");
        async Task<bool> Limited(string engine) => SavedPrompts.Limited(await EngineOptions.Ask(engine, default));
        check(await Limited(current) && await Limited(current) && Times(current) == 1, "a build that has the option is told how much; its help is read once: " + Times(current));
        check(SavedPrompts.RoomGiB(old, 64) == 8, "a build that wasn't asked yet counts as one that has it");
        check(!await Limited(old) && SavedPrompts.RoomGiB(old, 64) == 0 && SavedPrompts.RoomGiB(current, 64) == 8, "a build without the option isn't, keeps no prompts and needs no room for them");
        Environment.SetEnvironmentVariable(Variable, "512");
        check(!await Limited(current) && SavedPrompts.RoomGiB(current, 64) == .5, "an amount the user set is left alone, and is the room they get");
        Environment.SetEnvironmentVariable(Variable, "-1"); check(SavedPrompts.RoomGiB(current, 64) == 8, "no limit at all still means Mason's amount of room");
        Environment.SetEnvironmentVariable(Variable, null);
    }

    static void Fit(Action<bool, string> check)
    {
        int floor = ContextSizes.CodingFloor(); string K(int tokens) => ContextSizes.Label(tokens);
        var none = new GpuSample(DateTimeOffset.Now, [], [], "NVIDIA telemetry unavailable.", null);
        DisplayAdapter radeon = new("AMD Radeon(TM) 8065S Graphics", 512, 40000);
        // A model whose sizes go up to `top`, in GB: its weights, what the largest size takes for the conversation, and working memory.
        ModelMemoryProfile Of(double weights, double context, double work, int top) => new(weights * GiB, context * GiB / top, work * GiB, top, "test") { Blocks = 40 };
        GpuSample With(GpuSample sample, double prompts) => sample with { PromptsGiB = prompts };
        GpuSample Room(ModelMemoryProfile p, GpuSample sample) => ModelsCard.Room(sample, [], [], p)!;
        ContextTile[] Sizes(ModelMemoryProfile p, GpuSample sample) { var room = Room(p, sample); return ModelsCard.Tiles(p, ModelsCard.Tuned(p, new(0, true, new())), room, _ => null, systemFreeGiB: room.SystemFreeGiB); }
        // Everything a page says about how a model fits, but which size it suggests.
        string Said(ModelMemoryProfile p, GpuSample sample)
        {
            var room = Room(p, sample); var tiles = Sizes(p, sample);
            return string.Join("; ", tiles.Select(t => $"{t.Label} {t.Verdict} {t.OverGiB:0.0} {ModelsCard.Place(p, room, t.Tokens, systemFreeGiB: room.SystemFreeGiB)}")) + " | " + ModelsCard.Short(tiles) + $" {ModelsCard.FreeForModel(room):0.0} free, {ModelsCard.AppsGiB(room):0.0} and {ModelsCard.SystemUsedGiB(room):0.0} used";
        }
        (int Tokens, string Label) Suggested(ModelMemoryProfile p, GpuSample sample) { var tiles = Sizes(p, sample); var best = tiles.First(t => t.Tokens == ModelsCard.Best(tiles).Tokens); return (best.Tokens, ModelsCard.LabelText(ModelsCard.LabelOf(best))); }
        int Starts(ModelMemoryProfile p, GpuSample sample, LaunchPreset setup) => SavedPrompts.AmountMiB(sample.SystemTotalGiB!.Value, sample.SystemFreeGiB - ModelsCard.SystemShare(p, setup, Room(p, sample)));
        const string Largest = "Largest that fits in memory", BestFit = "Best fit for this computer", Good = "Suggested for this computer";

        // A computer whose memory is almost full: 8 of 64 GB are free, as much as the prompts may take.
        GpuSample Processor(double total, double free) => EngineDevices.Combine([], "cpu", none, [], (total, free));
        var full = Processor(64, 8); var tiny = Of(.6, .4, .3, 8 * floor);
        check(Said(tiny, With(full, 8)) == Said(tiny, full) && Sizes(tiny, With(full, 8)).All(t => t.Good) && ModelsCard.FreeForModel(Room(tiny, With(full, 8))) == 8 && Suggested(tiny, With(full, 8)) == (8 * floor, Largest),
            "a small model with less free memory than their limit is offered as always: " + Said(tiny, With(full, 8)));
        check(Starts(tiny, With(full, 8), new(8 * floor, false, new())) == 6656, "and starts with the 6.7 GB it leaves, in whole steps: " + Starts(tiny, With(full, 8), new(8 * floor, false, new())));

        // 46 GB needed, 50 free.
        var half = Processor(64, 50); var large = Of(40, 4, 2, 2 * floor);
        check(Said(large, With(half, 8)) == Said(large, half) && Sizes(large, With(half, 8)).All(t => t.Good) && Suggested(large, With(half, 8)) == (2 * floor, Largest) && Starts(large, With(half, 8), new(2 * floor, false, new())) == 4096,
            "a large model that fits only without room for them is offered as always, and starts with the 4 GB it leaves: " + Said(large, With(half, 8)));
        // The same with a part of it on a card.
        var card = new GpuSample(DateTimeOffset.Now, [new("GPU-1", "NVIDIA GeForce RTX 4090", 3, 24564, 2000, 22564) { Device = "CUDA0" }], [], null, null) { SystemTotalGiB = 64, SystemFreeGiB = 50 };
        var split = Of(60, 4, 2, 2 * floor); var placed = ModelsCard.Place(split, Room(split, With(card, 8)), floor, systemFreeGiB: 50); double left = 50 - placed.MoveGiB;
        check(Said(split, With(card, 8)) == Said(split, card) && placed is { TooBig: false, Setup: { Gpu: true, Cache.Layers: > 0 } } && left is > 1 and < 8 && Starts(split, With(card, 8), placed.Setup) == (int)(left * 4) * 256,
            $"so is one that is partly on a card, with what its part in system memory leaves: {placed.MoveGiB:0.0} GB there, {Starts(split, With(card, 8), placed.Setup)} MB");
        var wide = Of(26, 2, 1, 2 * floor); var narrow = card with { SystemTotalGiB = 32, SystemFreeGiB = 9 };
        check(Said(wide, With(narrow, 4)) == Said(wide, narrow) && !Said(wide, With(narrow, 4)).Contains(ModelsCard.TooBigForComputer), "they never make the part beside a card too big");

        // A chip that shares the computer's memory: 40 of 64 GB free. Twice a long session fits, and once leaves the prompts their room.
        EngineDevice[] chip = [new("Vulkan0", "AMD Radeon 8065S", 48000, 47000) { Shared = true }];
        GpuSample Shared(double free) => EngineDevices.Combine(chip, "vulkan", none, [radeon], (64, free));
        var nova = Of(14, 16, 1, 8 * floor);
        check(Said(nova, With(Shared(40), 8)) == Said(nova, Shared(40)) && Suggested(nova, Shared(40)) == (8 * floor, BestFit) && Suggested(nova, With(Shared(40), 8)) == (4 * floor, BestFit),
            "the suggested size leaves them room when one enough for coding does: " + Suggested(nova, With(Shared(40), 8)) + ", " + Said(nova, With(Shared(40), 8)));
        check(ModelsCard.Short(Sizes(nova, With(Shared(40), 8))) == ("Up to " + K(8 * floor), true) && Sizes(nova, With(Shared(40), 8)) is var both && ModelsCard.Line(both.Last(), 4 * floor, both.Select(t => t.Tokens).ToArray()) == ("Fits", SizeTone.Plain),
            "the larger one still fits, in every list");
        check(Suggested(nova, With(Shared(23.5), 2.5)) == (floor, BestFit) && Suggested(nova, With(Shared(23.5), 2.5)) == Suggested(nova, Shared(23.5)) && Sizes(nova, With(Shared(23.5), 2.5)) is var tight && tight.First(t => t.Tokens == floor / 2) is { Good: true, Crowded: false } && tight.First(t => t.Tokens == floor).Crowded,
            "a size too small for coding isn't suggested for their sake: then it is the largest that fits");
        // What the BIOS set aside fills first, here with 10 GB of other apps; 86 GB of it are left for the model.
        var on = new LaunchPreset(8 * floor, true, new());
        GpuSample halo = EngineDevices.Combine([new("Vulkan0", "AMD Radeon 8065S", 120 * 1024, 110 * 1024) { Shared = true }], "vulkan", none, [radeon with { DedicatedMiB = 96 * 1024 }], (32, 20));
        check(ModelsCard.SystemShare(nova, on, Room(nova, Shared(40))) == 31 && Starts(nova, With(Shared(32), 8), on) == 1024 && ModelsCard.SystemShare(nova, on, Room(nova, halo)) == 0 && ModelsCard.SystemShare(Of(90, 5, 1, 8 * floor), on, Room(nova, halo)) == 10,
            "on such a chip all of the model counts, past what is left of the BIOS's part: " + ModelsCard.SystemShare(nova, on, Room(nova, Shared(40))) + ", " + ModelsCard.SystemShare(Of(90, 5, 1, 8 * floor), on, Room(nova, halo)));
        check(ModelsCard.Room(With(Shared(30), 2), [new(10, "Vulkan0")], [], nova)!.SystemFreeGiB == 39.5, "a model that leaves gives its memory back");

        // The same on the processor, where the words must not call it the largest.
        var plain = Processor(64, 40);
        check(Suggested(nova, plain) == (8 * floor, Largest) && Suggested(nova, With(plain, 8)) == (4 * floor, Good) && Said(nova, With(plain, 8)) == Said(nova, plain), "on the processor too: " + Suggested(nova, With(plain, 8)));
        string Plan(int size) { var tiles = Sizes(nova, With(plain, 8)); int best = ModelsCard.Best(tiles).Tokens; return ModelsCard.Plan("Nova", new(size, false, new()), best, nova, Room(nova, With(plain, 8)), systemFreeGiB: 40, largest: !tiles.First(t => t.Tokens == best).LargerFits)[0]; }
        check(Plan(4 * floor) == $"Nova  {K(4 * floor)} context · suggested for this computer" && Plan(8 * floor) == $"Nova  {K(8 * floor)} context · suggested size is {K(4 * floor)}", "the terminal says the same: " + Plan(4 * floor) + " / " + Plan(8 * floor));

        // Discover, for a model that isn't here yet.
        var build = new HubVariant("Q4_K_M", "GGUF", [new("Nova-Q4_K_M.gguf", (long)(14 * GiB), "", true)], ""); var model = new DiscoverModel { Id = "maker/Nova", Context = 8 * floor, Build = new("maker/Nova-GGUF", "main", "", false, [build]) };
        DiscoverFit Found(GpuSample sample) => Discover.Fit(model, new(PcMemory.From(sample, 64), Room(nova, sample)), known: (_, _) => nova);
        check(Found(With(Shared(40), 8)) is { Place: DiscoverPlace.Graphics, Room: var room } && room == 4 * floor && Found(Shared(40)).Room == 8 * floor && Found(With(Shared(23.5), 2.5)) is { Place: DiscoverPlace.Graphics, Tight: false } && PcMemory.From(With(Shared(30), 2), 64) is { FreeGiB: 30.5 },
            "Discover judges and suggests the same: " + Found(With(Shared(40), 8)));

        // A card with its own memory.
        var fits = new ModelMemoryProfile(14 * GiB, 2 * GiB / 131072, GiB, 131072, "test") { Blocks = 40, HostWeightBytes = .5 * GiB };
        check(Said(fits, With(card, 8)) == Said(fits, card) && Suggested(fits, With(card, 8)) == Suggested(fits, card) && ModelsCard.SystemShare(fits, new(131072, true, new()), Room(fits, card)) == .5, "nothing changes for a model that runs entirely on the graphics card; only its tables are beside it");
        check(ModelsCard.SystemShare(Of(30, 1, 1, floor), new(floor, true, new()), Room(fits, card)) is { } spill && Math.Abs(spill - (32 - 22564 / 1024d)) < .01, "what a card can't hold is in system memory too");
        check(ModelsCard.SystemShare(null, new(floor, false, new()), full) == null && ModelsCard.SystemShare(new(0, 0, 0, 0, "", "unknown"), new(floor, false, new()), full) == null && ModelsCard.SystemShare(fits, new(floor, true, new()), null) == null, "a share that Mason can't work out isn't guessed");
        check(EngineDevices.ForTransformers(With(Shared(30), 2))!.PromptsGiB == 0, "a Transformers model keeps no prompts");
    }

    /// <summary>A GGUF header without tensors.</summary>
    static byte[] Header(params (string Key, object Value)[] entries)
    {
        using var stream = new MemoryStream(); using var w = new BinaryWriter(stream, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        w.Write(0x46554747u); w.Write(3u); w.Write(0UL); w.Write((ulong)entries.Length);
        foreach (var (key, value) in entries) { Str(key); if (value is string s) { w.Write(8u); Str(s); } else { w.Write(4u); w.Write((uint)value); } }
        w.Write(new byte[128]); return stream.ToArray();
    }

    static async Task Started(string area, Action<bool, string> check)
    {
        var engine = Path.Combine(AppContext.BaseDirectory, "llama-server.exe");
        if (!File.Exists(engine)) File.Copy(Environment.ProcessPath!, engine);
        LocalModel Save(string name, byte[] bytes) { var file = Path.Combine(area, name + ".gguf"); File.WriteAllBytes(file, bytes); return new LocalModel(name, file, "", "GGUF", "Chat", bytes.Length, ""); }
        // One whose header says nothing, and one that needs 2 MB for every token: more than any computer has at a million.
        var silent = Save("Nova-1B-Q4_K_M", [.. "GGUF"u8, 3, 0, 0, 0]);
        var hungry = Save("Hungry-1B-Q4_K_M", Header(("general.architecture", "llama"), ("llama.context_length", 1048576u), ("llama.block_count", 64u), ("llama.embedding_length", 8192u), ("llama.attention.head_count", 64u)));
        using var serving = new ModelServing();
        async Task<string[]> Start(LocalModel model, int context, bool gpu = false) { var live = await serving.Start(model, new([], engine, "") { EmbedGguf = false }, gpu, area, default, options: new(context)); serving.Stop(live); return File.ReadAllLines(model.Path + ".args"); }
        string Amount(string[] args) => args.Count(a => a == "--cache-ram") == 1 ? args[Array.IndexOf(args, "--cache-ram") + 1] : "none";
        string limit = SavedPrompts.LimitMiB(SystemMemory.Read().TotalGiB).ToString(), known = Amount(await Start(silent, 4096)), least = Amount(await Start(hungry, 1048576));
        check(known == limit, "a model whose need isn't known starts with the limit: " + known);
        check(least == "256", "one that leaves nothing starts with the least: " + least);
        var onChip = await Start(hungry, 1048576, true);
        check(Amount(onChip) == "256" && onChip.Contains("Vulkan0") && Amount(await Start(silent, 4096, true)) == limit, "also on a chip that shares the computer's memory: " + string.Join(' ', onChip));
        Environment.SetEnvironmentVariable(Variable, "0"); check(!(await Start(silent, 4096)).Contains("--cache-ram"), "and without it when the user set an amount");
        Environment.SetEnvironmentVariable(Variable, null);
        // The memory of the model it replaces counts only once that one is gone.
        var first = await serving.Start(silent, new([], engine, "") { EmbedGguf = false }, false, area, default, options: new(4096)); int old = first.Owner.ProcessId; bool gone = true;
        serving.Stop(first); await OwnedModelProcess.Ended(old, TimeSpan.FromSeconds(20), default);
        try { using var still = System.Diagnostics.Process.GetProcessById(old); gone = still.HasExited; } catch (ArgumentException) { }
        check(gone, "a server that was stopped has ended before Mason looks at what is free");
    }
}
