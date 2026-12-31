using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>Replies come sooner when something guesses ahead, and a model with experts is split by them
/// (docs/design/faster-replies.md). shared/tests/faster-replies.json holds the cases every platform runs.</summary>
static class FasterReplyChecks
{
    const double MiB = 1048576, GiB = 1073741824;
    const string Kinds = "LLAMA_ARG_SPEC_TYPE", Experts = "LLAMA_ARG_N_CPU_MOE";

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Directory.CreateDirectory(Path.Combine(root, "faster-replies")).FullName;
        string? folder = AppContext.BaseDirectory;
        while (folder != null && !File.Exists(Path.Combine(folder, "shared", "tests", "faster-replies.json"))) folder = Path.GetDirectoryName(folder);
        using var shared = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder ?? throw new FileNotFoundException("shared/tests/faster-replies.json"), "shared", "tests", "faster-replies.json")));
        var set = new[] { Kinds, Experts }.ToDictionary(v => v, Environment.GetEnvironmentVariable); foreach (var v in set.Keys) Environment.SetEnvironmentVariable(v, null);
        try { Words(shared.RootElement, check); Files(shared.RootElement, check); Places(shared.RootElement, check); await Asked(root, check); await StartedAfresh(root, check); }
        finally { foreach (var (name, value) in set) Environment.SetEnvironmentVariable(name, value); }
    }

    static void Words(JsonElement shared, Action<bool, string> check)
    {
        foreach (var one in shared.GetProperty("engines").EnumerateArray())
        {
            bool B(string name) => one.GetProperty(name).GetBoolean(); var read = EngineOptions.Parse(one.GetProperty("help").GetString()!);
            check(read == new EngineOptions(B("cacheRam"), B("guessAhead"), B("predicts"), B("expertsOut")), "what a build's help says: " + one.GetProperty("name").GetString() + " · " + read);
        }
        foreach (var one in shared.GetProperty("guesses").EnumerateArray())
            check(EngineOptions.Guessing(one.GetProperty("conversation").GetBoolean(), one.GetProperty("layers").GetBoolean()).SequenceEqual(one.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!)), "the arguments for guessing: " + one.GetProperty("arguments"));
    }

    static void Files(JsonElement shared, Action<bool, string> check)
    {
        foreach (var one in shared.GetProperty("files").EnumerateArray())
        {
            string name = "a file: " + one.GetProperty("name").GetString(); using var stream = new MemoryStream(Bytes(one)); var header = GgufHeader.Read(stream);
            var p = ModelMemory.FromHeader(header, header.Tensors, stream.Length); var experts = one.GetProperty("experts").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            var want = one.GetProperty("prediction"); bool predicts = want.ValueKind == JsonValueKind.Object;
            check(p.Unknown == null && p.WeightBytes == one.GetProperty("card").GetDouble() && p.ExpertBytes.SequenceEqual(experts) && (p.Prediction != null) == predicts, $"{name} · {p.WeightBytes} on the chip, experts {string.Join(", ", p.ExpertBytes)}, {p.Prediction}");
            if (!predicts) { check(p.PredictionBytes(4096, true) == 0 && (p with { Plan = new() { Predicts = true } }).PredictionBytes(4096, true) == 0, name + ", nothing to add"); continue; }
            double weight = want.GetProperty("weightBytes").GetDouble(), each = want.GetProperty("kvBytesPerToken").GetDouble(), working = want.GetProperty("workingBytes").GetDouble(); var on = p with { Plan = new() { Predicts = true } };
            check(p.Prediction!.Layers == want.GetProperty("layers").GetInt32() && p.PredictionBytes(4096, true) == 0 && on.PredictionBytes(4096, true) == weight + working + 4096 * each && on.PredictionBytes(4096, false) == weight + working
                && (on with { OnProcessor = true }).PredictionBytes(4096, true) == weight + want.GetProperty("workingBytesOnProcessor").GetDouble() + 4096 * each
                && (on with { Plan = new() { Predicts = true, ExpertsOut = p.Blocks } }).PredictionBytes(4096, false) == weight + working - experts[^1], name + ", what they take beside the model, and without their experts");
            var both = GgufTensors.Sum([header.Tensors, header.Tensors])!; check(both.Predicts && both.Experts.SequenceEqual(experts.Select(e => 2 * e)), name + ", the parts of a split file together");
            var build = new HubVariant("other", "GGUF", [new("m.gguf", stream.Length * 2, "", true)], ""); var twice = HubHeader.Scale(p, stream.Length, build);
            check(Math.Abs(twice.ExpertBytes[0] / p.ExpertBytes[0] - twice.WeightBytes / p.WeightBytes) < 1e-9 && Math.Abs(twice.Prediction!.WeightBytes / weight - twice.WeightBytes / p.WeightBytes) < 1e-9, name + ", another build of the same model");
            check(JsonSerializer.Deserialize<ModelMemoryProfile>(JsonSerializer.Serialize(p)) is { Facts: ModelMemoryProfile.CurrentFacts } kept && kept.Prediction == p.Prediction && kept.ExpertBytes.SequenceEqual(experts), name + ", kept and read again");
        }
        check(JsonSerializer.Serialize(new CachePlan("q8_0", 12)) == """{"Kv":"q8_0","Layers":12}""" && JsonSerializer.Deserialize<CachePlan>(JsonSerializer.Serialize(new CachePlan { ExpertsOut = 4, Predicts = true })) == new CachePlan { ExpertsOut = 4, Predicts = true },
            "a plan without either is written as before, so what was measured with it still counts");
    }

    static ModelMemoryProfile Model(JsonElement m, int tokens)
    {
        double[] List(string name) => [.. m.GetProperty(name).EnumerateArray().Select(b => b.GetDouble() * MiB)]; var figure = m.GetProperty("figure"); double F(string part) => figure.GetProperty(part).GetDouble();
        double[] layers = List("layers"), experts = List("experts"); int blocks = m.GetProperty("blocks").GetInt32(), ahead = 0; ModelPrediction? prediction = null;
        if (m.GetProperty("prediction") is { ValueKind: JsonValueKind.Object } p) { ahead = p.GetProperty("layers").GetInt32(); prediction = new(ahead, layers.TakeLast(ahead).Sum(), p.GetProperty("kvBytesPerToken").GetDouble(), p.GetProperty("hidden").GetDouble()); }
        double weight = m.GetProperty("rest").GetDouble() * MiB + layers.SkipLast(ahead).Sum();
        return new(weight, 1, 1, 262144, "") { Blocks = blocks, LayerBytes = [.. layers.Select((b, i) => i < blocks - ahead ? b : 0)], ExpertBytes = experts, Experts = experts.Length > 0, Prediction = prediction,
            Exact = new(new Dictionary<string, ModelNeed> { ["f16|" + tokens] = new(F("model"), F("context"), F("compute"), F("host")) }) };
    }

    static void Places(JsonElement shared, Action<bool, string> check)
    {
        int tokens = shared.GetProperty("tokens").GetInt32(); var models = shared.GetProperty("models").EnumerateObject().ToDictionary(m => m.Name, m => Model(m.Value, tokens));
        GpuSample Room(double free, double total, double systemFree, double systemTotal, EngineOptions options, bool shares = false, int cards = 1) =>
            new(DateTimeOffset.Now, [new("GPU-1", "NVIDIA GeForce RTX 4070", 3, total, total - free, free) { Device = cards == 1 ? "CUDA0" : "CUDA0,CUDA1", Shared = shares, SetAsideMiB = shares ? total : 0 }], [], null, null) { SystemFreeGiB = systemFree / 1024, SystemTotalGiB = systemTotal / 1024, Options = options };
        foreach (var one in shared.GetProperty("places").EnumerateArray())
        {
            double N(string name) => one.GetProperty(name).GetDouble(); var options = EngineOptions.Current;
            if (one.TryGetProperty("engine", out var engine)) options = options with { Predicts = !engine.TryGetProperty("predicts", out var a) || a.GetBoolean(), ExpertsOut = !engine.TryGetProperty("expertsOut", out var b) || b.GetBoolean() };
            var profile = models[one.GetProperty("model").GetString()!]; var room = Room(N("free"), N("total"), N("systemFree"), N("systemTotal"), options, one.TryGetProperty("shared", out _), one.TryGetProperty("cards", out var cards) ? cards.GetInt32() : 1);
            var placed = ModelsCard.Place(profile, room, tokens, systemFreeGiB: room.SystemFreeGiB); var want = one.GetProperty("placed"); var cache = placed.Setup.Cache!;
            bool gpu = want.GetProperty("gpu").GetBoolean(), ahead = want.GetProperty("predicts").GetBoolean(); int layers = want.GetProperty("layers").GetInt32(), gone = want.GetProperty("expertsOut").GetInt32();
            check(placed.Setup.Gpu == gpu && cache == new CachePlan("f16", layers) { ExpertsOut = gone, Predicts = ahead }, $"placed: {one.GetProperty("name").GetString()} · {placed.Setup}");
            if (!gpu) continue;
            var view = ModelsCard.View(profile, room, placed.Setup); double moved = ModelsCard.SystemGiB(profile, placed.Setup);
            check(view.NeedGiB <= N("free") / 1024 && Math.Abs(moved - placed.MoveGiB) < 1e-9 && Math.Abs(view.SystemGiB - placed.MoveGiB) < 1e-9 && ModelsCard.Same(placed.Setup, placed.Setup with { Cache = cache with { Predicts = !ahead } }), $"and the card shows what it takes: {view.NeedGiB:0.0} there, {view.SystemGiB:0.0} beside it");
            // A model that fits only without its prediction layers fits.
            check(cache.Split || ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, new(0, true, new())), room, _ => null, systemFreeGiB: room.SystemFreeGiB).First(t => t.Tokens == tokens).OverGiB <= 0, "no size is too big because of them");
        }
        var big = models["experts"]; var small = Room(5600, 12288, 40960, 65536, EngineOptions.Current); var split = ModelsCard.Place(big, small, tokens, systemFreeGiB: 40);
        check(ModelsCard.PlacementLine(split.Setup, "RTX 4070", split.MoveGiB, 41) == ("5.7 GB in system memory, slower replies", SizeTone.Warn), "the card says it as before: " + ModelsCard.PlacementLine(split.Setup, "RTX 4070", split.MoveGiB, 41));
        check(ModelsCard.SystemShare(big, split.Setup, small) is { } share && Math.Abs(share - split.MoveGiB - 11315 / 1024d) < 1e-9, "what goes to system memory is not free for the saved prompts");
        string Args(CachePlan plan, bool gpu = true) => string.Join(' ', new ModelLaunchOptions(tokens) { Device = "CUDA0", Cache = plan }.Placed(gpu));
        check(Args(split.Setup.Cache!) == "--device CUDA0 --split-mode none -ngl 999 --n-cpu-moe 34" && Args(new("f16", 6)) == "--device CUDA0 --split-mode none -ngl 6" && !Args(new(), false).Contains("moe"), "all layers go to the card and the experts of 34 don't: " + Args(split.Setup.Cache!));
        var hand = ModelsCard.Predicting(big, new LaunchPreset(tokens, true, new CachePlan("q8_0", 10)) { ByHand = true }, small); check(hand is { ByHand: true, Cache: { Kv: "q8_0", Layers: 10, ExpertsOut: 0, Predicts: true } }, "layers and a format chosen by hand are kept: " + hand);
        check(ModelsCard.Past(null, null, split.Setup, tokens) == null && new CachePlan { ExpertsOut = 3 }.Split && !new CachePlan().Split, "a start in two places says nothing about the whole model");
        bool Refused(CachePlan plan) { try { plan.Validate(41); return false; } catch (ArgumentException) { return true; } }
        check(Refused(new() { ExpertsOut = 42 }) && Refused(new("f16", 10) { ExpertsOut = 3 }) && Refused(new() { ExpertsOut = -1 }) && !Refused(new() { ExpertsOut = 41 }), "a plan that can't be is refused");
        check(new CachePlan { ExpertsOut = 34 }.Explain(big).Contains("the experts of 34 in RAM, about 5.7 GiB"), "the terminal's detail line: " + new CachePlan { ExpertsOut = 34 }.Explain(big));
    }

    static async Task Asked(string root, Action<bool, string> check)
    {
        // Windows runs a .cmd like a program, so a script stands in for an engine.
        var server = Path.Combine(root, "llama-server.cmd"); File.WriteAllText(server, "@echo --spec-type none,draft-mtp,ngram-mod\r\n@echo -ncmoe, --n-cpu-moe N\r\n");
        check(EngineOptions.Of(server) == EngineOptions.Current, "a build that wasn't asked yet counts as a current one");
        check(await EngineOptions.Ask(server, default) == new EngineOptions(false, true, true, true) && EngineOptions.Of(server) == new EngineOptions(false, true, true, true), "it is told only what its help lists: " + EngineOptions.Of(server));
        Environment.SetEnvironmentVariable(Kinds, "none"); check(EngineOptions.Of(server) == new EngineOptions(false, false, false, true), "someone who chose the kinds for the engine gets those"); Environment.SetEnvironmentVariable(Kinds, null);
        Environment.SetEnvironmentVariable(Experts, "3"); check(EngineOptions.Of(server) == new EngineOptions(false, true, true, false), "and the same for the experts"); Environment.SetEnvironmentVariable(Experts, null);
        check(await EngineOptions.Ask(Path.Combine(root, "gone.exe"), default) == EngineOptions.None, "no build, nothing to tell it");
    }

    /// <summary>With a data folder of its own: what an earlier run on this computer recorded would count along.</summary>
    static async Task StartedAfresh(string root, Action<bool, string> check)
    {
        var home = Environment.GetEnvironmentVariable("MASON_DATA_HOME");
        Environment.SetEnvironmentVariable("MASON_DATA_HOME", Directory.CreateDirectory(Path.Combine(root, "home-" + Guid.NewGuid().ToString("N"))).FullName);
        try { await Started(root, check); } finally { Environment.SetEnvironmentVariable("MASON_DATA_HOME", home); }
    }

    static async Task Started(string root, Action<bool, string> check)
    {
        var engine = Path.Combine(AppContext.BaseDirectory, "llama-server.exe"); if (!File.Exists(engine)) File.Copy(Environment.ProcessPath!, engine);
        using var serving = new ModelServing(); using var shared = JsonDocument.Parse(Ahead);
        LocalModel Save(string name, bool ahead = true)
        {
            using var one = JsonDocument.Parse(ahead ? Ahead : Ahead.Replace(".nextn.", ".other.")); var file = Path.Combine(root, name + ".gguf"); File.WriteAllBytes(file, Bytes(one.RootElement));
            foreach (var old in new[] { ".args", ".tries" }) File.Delete(file + old); return new LocalModel(name, file, "", "GGUF", "Chat", new FileInfo(file).Length, "");
        }
        async Task<(string[] Tries, ModelLaunchOptions? Options)> Start(LocalModel model, bool gpu = false)
        {
            File.Delete(model.Path + ".tries");
            var live = await serving.Start(model, new([], engine, "") { EmbedGguf = false }, gpu, root, default, options: new(4096)); serving.Stop(live);
            return (File.ReadAllLines(model.Path + ".tries").Select(t => t.Split(' ')).Select(a => Array.IndexOf(a, "--spec-type") is >= 0 and var at ? a[at + 1] : "none").ToArray(), live.Options);
        }
        string Said((string[] Tries, ModelLaunchOptions?) start) => string.Join(" then ", start.Tries);
        string both = "ngram-mod,draft-mtp";
        var ahead = Save("Nova-ahead"); var plain = Save("Nova-plain", false);
        var onProcessor = await Start(ahead); check(Said(onProcessor) == both && onProcessor.Options is { GuessAhead: true, Cache.Predicts: true }, "a model with prediction layers starts with both ways of guessing: " + Said(onProcessor));
        var onChip = await Start(ahead, true); check(Said(onChip) == both, "also on a graphics chip: " + Said(onChip));
        var without = await Start(plain); check(Said(without) == "ngram-mod" && without.Options is { Cache.Predicts: false }, "one without them guesses from the conversation: " + Said(without));
        var refuses = Save("Nova-refuses-layers"); string key = ModelRecords.Key(refuses.Path, "", "");
        var first = await Start(refuses); check(Said(first) == both + " then ngram-mod" && ModelRecords.Find(Store.Root, key)?.At(4096) is { Starts: 1, StartFailures: 0 }, "a build that can't use them starts without them, and the model isn't blamed: " + Said(first));
        var again = await Start(refuses); check(Said(again) == "ngram-mod" && LlamaRuntime.Unpredicted(Store.Root, engine, refuses.Path) && !LlamaRuntime.Unpredicted(Store.Root, engine, ahead.Path), "which is remembered for that model and build: " + Said(again));
        var memory = Save("Nova-memory-layers"); await Start(memory, true); var later = await Start(memory, true); check(Said(later) == both + " then ngram-mod" && !LlamaRuntime.Unpredicted(Store.Root, engine, memory.Path), "no memory for them is not: " + Said(later));
        var never = Save("Nova-refuses-guess"); var last = await Start(never); check(Said(last) == both + " then ngram-mod then none", "and a build that can't guess at all starts without: " + Said(last));
        var broken = Save("Nova-refuses-start"); string? why = null; try { await Start(broken); } catch (ModelLoadException e) { why = e.Message; }
        check(why?.Length > 0 && File.ReadAllLines(broken.Path + ".tries").Length == 3 && !LlamaRuntime.Unpredicted(Store.Root, engine, broken.Path) && ModelRecords.Find(Store.Root, ModelRecords.Key(broken.Path, "", ""))?.At(4096) is { Starts: 1, StartFailures: 1 }, $"one that can't start at all says why, once, and nothing is held against its layers: {why}");
        Environment.SetEnvironmentVariable(Kinds, "ngram-simple"); var own = await Start(ahead); Environment.SetEnvironmentVariable(Kinds, null);
        check(Said(own) == "none" && own.Options is { GuessAhead: false, Cache.Predicts: false }, "someone's own choice for the engine is left alone");
    }

    const string Ahead = """
        {"values":{"general.architecture":"llama","llama.block_count":3,"llama.context_length":65536,"llama.embedding_length":64,"llama.attention.head_count":4,"llama.nextn_predict_layers":1},
         "tensors":[["token_embd.weight",800,0,0],["output.weight",800,0,3200],["blk.0.attn_q.weight",80,0,6400],["blk.1.attn_q.weight",80,0,6720],["blk.2.attn_q.weight",80,0,7040],["blk.2.nextn.eh_proj.weight",40,0,7360]]}
        """;

    /// <summary>The bytes of a file with these header values and tensors.</summary>
    static byte[] Bytes(JsonElement one)
    {
        using var stream = new MemoryStream(); using var w = new BinaryWriter(stream, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        var values = one.GetProperty("values").EnumerateObject().ToArray(); var tensors = one.GetProperty("tensors").EnumerateArray().ToArray();
        w.Write(0x46554747u); w.Write(3u); w.Write((ulong)tensors.Length); w.Write((ulong)values.Length);
        foreach (var v in values) { Str(v.Name); if (v.Value.ValueKind == JsonValueKind.String) { w.Write(8u); Str(v.Value.GetString()!); } else { w.Write(4u); w.Write(v.Value.GetUInt32()); } }
        foreach (var t in tensors) { Str(t[0].GetString()!); w.Write(1u); w.Write(t[1].GetUInt64()); w.Write(t[2].GetUInt32()); w.Write(t[3].GetUInt64()); }
        while (stream.Position % 32 != 0) w.Write((byte)0);
        w.Write(new byte[tensors.Max(t => t[3].GetInt64() + t[1].GetInt64() * 4)]); return stream.ToArray();
    }
}
