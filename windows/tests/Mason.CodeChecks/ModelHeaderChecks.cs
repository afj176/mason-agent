using System.Net;
using System.Text;
using Mason;
using Mason.Code;

/// <summary>docs/design/model-fit.md, sections 3 (the estimate), 6 (the one reader), 8 (recommended settings) and 9 (models that aren't downloaded).</summary>
static class ModelHeaderChecks
{
    const double MiB = 1048576;
    internal sealed record Tensor(string Name, uint Type, params ulong[] Shape);
    /// <summary>A real, small GGUF: metadata, the list of tensors and their (empty) data.</summary>
    internal static byte[] Gguf((string Key, object Value)[] entries, Tensor[] tensors, Func<Tensor, long> size)
    {
        using var stream = new MemoryStream(); using var w = new BinaryWriter(stream, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        w.Write(0x46554747u); w.Write(3u); w.Write((ulong)tensors.Length); w.Write((ulong)entries.Length);
        foreach (var (key, value) in entries)
        {
            Str(key);
            switch (value) { case string s: w.Write(8u); Str(s); break; case float f: w.Write(6u); w.Write(f); break; case int i: w.Write(5u); w.Write(i); break; case float[] list: w.Write(9u); w.Write(6u); w.Write((ulong)list.Length); w.Write(new byte[list.Length * 4]); break; case ushort u: w.Write(2u); w.Write(u); break; default: w.Write(4u); w.Write(Convert.ToUInt32(value)); break; }
        }
        ulong at = 0;
        foreach (var t in tensors) { Str(t.Name); w.Write((uint)t.Shape.Length); foreach (var d in t.Shape) w.Write(d); w.Write(t.Type); w.Write(at); at += (ulong)((size(t) + 31) / 32 * 32); }
        while (stream.Length % 32 != 0) w.Write((byte)0);
        w.Write(new byte[at]); return stream.ToArray();
    }
    sealed class Fake(byte[] file) : HttpMessageHandler
    {
        public long Served; public string? Range, HubToken, CdnToken = "none";
        sealed class Counted(byte[] data, Action<int> read) : MemoryStream(data) { public override int Read(byte[] b, int o, int c) { int n = base.Read(b, o, c); read(n); return n; } public override int Read(Span<byte> b) { int n = base.Read(b); read(n); return n; } }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "huggingface.co")
            {
                HubToken = request.Headers.Authorization?.Parameter; var moved = new HttpResponseMessage(HttpStatusCode.Redirect); moved.Headers.Location = new("https://cdn-lfs.hf.co/file"); return Task.FromResult(moved);
            }
            CdnToken = request.Headers.Authorization?.Parameter; Range = request.Headers.Range?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new Counted(file, n => Interlocked.Add(ref Served, n)), 1 << 16) });
        }
    }

    public static void Run(string root, Action<bool, string> check)
    {
        root = Directory.CreateDirectory(Path.Combine(root, "headers-" + Guid.NewGuid().ToString("N"))).FullName;
        // Q8_0 rows: 32 values in 34 bytes. Block 0 is three times the size of the others.
        long Size(Tensor t) { double n = t.Shape.Aggregate(1d, (a, b) => a * b); return (long)(t.Type == 8 ? n / 32 * 34 : n * 4); }
        (string, object)[] Facts(params (string, object)[] more) => [("general.architecture", "llama"), ("llama.context_length", 65536u), ("llama.block_count", 3u), ("llama.embedding_length", 256u), ("llama.attention.head_count", 4u), .. more];
        Tensor[] Weights(bool output) => [new("token_embd.weight", 8, 256, 4096), new("per_layer_token_embd.weight", 8, 256, 8192), new("blk.0.ffn_up.weight", 8, 256, 12288), new("blk.1.ffn_up.weight", 8, 256, 4096), new("blk.2.ffn_up.weight", 8, 256, 4096),
            .. output ? new[] { new Tensor("output.weight", 8, 256, 4096) } : [], new("output_norm.weight", 0, 256)];
        double unit = 256 * 4096 / 32 * 34;   // one table of 4,096 rows
        string Save(string name, byte[] bytes) { var path = Path.Combine(root, name); File.WriteAllBytes(path, bytes); return path; }
        LocalModel Model(string path) => new("m", path, "", "GGUF", "Chat", new FileInfo(path).Length, "");
        LocalModel Scanned(string path) => ModelDiscovery.Scan([new("Checks", root)], default).Models.Single(m => m.Path == path);

        // ---- the list that is kept ------------------------------------------------------------------------------------
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "kept-home")).FullName; var folder = Directory.CreateDirectory(Path.Combine(root, "kept")).FullName; ModelLocation[] places = [new("Kept", folder)];
            string nova = Path.Combine(folder, "Nova-1B-Q4_K_M.gguf"), other = Path.Combine(folder, "Tiny-1B-Q8_0.gguf"); File.WriteAllBytes(nova, Gguf(Facts(), Weights(true), Size)); File.WriteAllBytes(other, Gguf(Facts(), Weights(false), Size));
            var found = ModelDiscovery.Scan(places, default); var needs = found.Models.ToDictionary(m => m.Path, m => ModelMemory.Read(m));
            check(ModelList.Read(home) is { At: null, Models.Length: 0 } && found.Models.Length == 2, "no list is kept before the first check");
            new ModelList().Save(home, found.Models, found.At, needs); var kept = ModelList.Read(home);
            check(kept.At == found.At && kept.Models.SequenceEqual(found.Models) && kept.Memory[nova].WeightBytes == needs[nova].WeightBytes && kept.Memory[nova].LayerBytes.SequenceEqual(needs[nova].LayerBytes), "the list comes back as it was");
            // The same size and time with other bytes: only a file that is opened would show it.
            var time = File.GetLastWriteTimeUtc(nova); File.WriteAllBytes(nova, new byte[new FileInfo(nova).Length]); File.SetLastWriteTimeUtc(nova, time);
            check(ModelDiscovery.Scan(places, default, last: kept).Models.SequenceEqual(found.Models) && kept.MemoryOf(found.Models.First(m => m.Path == nova), default).WeightBytes == needs[nova].WeightBytes, "an unchanged file isn't opened again");
            File.SetLastWriteTimeUtc(nova, time.AddMinutes(1)); check(kept.Same(nova) == null && ModelDiscovery.Scan(places, default, last: kept).Models.Single(m => m.Path == nova).Task == "Inventory only", "a changed file is");
            File.WriteAllBytes(Path.Combine(folder, "mmproj-F16.gguf"), Gguf([("general.architecture", "clip"), ("clip.has_vision_encoder", true)], [], Size));
            check(kept.Same(other) == null && ModelDiscovery.Scan(places, default, last: kept).Models.Single(m => m.Path == other).Role == AgentRole.Vision, "an image reader beside a model is a change");
            // What it takes on the disk: the file and the reader, which two builds share.
            string reader = Path.Combine(folder, "mmproj-F16.gguf"), twin = Path.Combine(folder, "Tiny-1B-Q4_K_M.gguf"); File.Copy(other, twin); long weights = new FileInfo(other).Length, extra = new FileInfo(reader).Length;
            LocalModel[] Now(ModelList? last = null) => ModelDiscovery.Scan(places, default, last: last).Models; var sharing = Now().Where(m => m.Path == other || m.Path == twin).ToArray();
            check(sharing.Length == 2 && sharing.All(m => m.Bytes == weights && m.ImageReader == reader && m.OnDisk == weights + extra) && LocalModel.Together(sharing) == 2 * weights + extra, "a model's size on the disk has its image reader, counted once for two builds");
            check(Now().Single(m => m.Path == reader) is { ImageReaderBytes: 0 } itself && itself.OnDisk == extra, "the reader itself is only its own size");
            new ModelList().Save(home, Now(), found.At, needs); check(ModelList.Read(home).Models.Single(m => m.Path == other).OnDisk == weights + extra, "the kept list has the size on the disk");
            var held = ModelList.Read(home); File.Delete(reader); File.Delete(twin); check(Now(held).Single(m => m.Path == other) is { ImageReader: "" } onlyFile && onlyFile.OnDisk == weights, "without the reader it is the file alone");
            File.WriteAllBytes(reader, Gguf([("general.architecture", "clip"), ("clip.has_vision_encoder", true)], [], Size));
            kept.Save(home, kept.Models.Where(m => m.Path == other), found.At); check(ModelList.Read(home).Models.Single().Path == other && ModelList.Read(home).Memory.Count == 0, "what is gone leaves the list, and numbers of a file that changed aren't kept");
            File.WriteAllText(Path.Combine(home, ModelList.FileName), "{ broken"); check(ModelList.Read(home).Models.Length == 0, "a list that can't be read is no list");
            Directory.Delete(folder, true);
        }

        // ---- what goes where ------------------------------------------------------------------------------------------
        var whole = Save("whole.gguf", Gguf(Facts(("general.sampling.temp", 1f), ("general.sampling.min_p", .005f), ("general.sampling.top_k", 20)), Weights(true), Size));
        var list = GgufHeader.AllTensors(whole)!; var p = ModelMemory.Read(Model(whole));
        check(list.Host == 3 * unit && list.Tied == 0 && list.Layers.SequenceEqual([3 * unit, unit, unit]) && Math.Abs(list.Card - 6 * unit - 1024) < 1 && list.ExpectedBytes == new FileInfo(whole).Length,
            "the file's own list says what each layer weighs, which tables stay in system memory, and how long the file is");
        check(p is { Unknown: null } && p.WeightBytes == list.Card && p.HostWeightBytes == 3 * unit && ModelMemory.WeightsAt(p, false) == list.Card && ModelMemory.WeightsAt(p, true) == list.Card + 3 * unit && ModelMemory.WeightsAt(p with { OnProcessor = true }, false) == list.Card + 3 * unit,
            "tables kept in system memory count on a shared chip and on the processor, not on a card with its own memory");
        var tied = ModelMemory.Read(Model(Save("tied.gguf", Gguf(Facts(), Weights(false), Size))));
        check(tied.TiedBytes == unit && Math.Abs(tied.WeightBytes - 6 * unit - 1024) < 1 && Math.Abs(ModelMemory.WeightsAt(tied with { OnProcessor = true }, false) - 8 * unit - 1024) < 1, "a file without an output table puts a copy of its token table on the chip, and the processor needs no copy");
        check(Math.Abs(p.ShareOf(1) - (unit + 1024) / list.Card) < 1e-9 && Math.Abs(p.ShareOf(3) - (3 * unit + 1024) / list.Card) < 1e-9 && p.ShareOf(-1) == 1 && new ModelMemoryProfile(1, 1, 1, 1, "") { Blocks = 4 }.ShareOf(2) == .5,
            "-ngl N puts the output and the last N-1 layers on the chip, each with its own weight");
        var part = new CachePlan("f16", 3).Apply(p); var measured = p with { Exact = new(new Dictionary<string, ModelNeed> { ["f16|16384"] = new(100, 30, 10) }) };
        check(Math.Abs(part.WeightBytes - 3 * unit - 1024) < 1 && Math.Abs(ModelMemory.Assess(new CachePlan("f16", 3).Apply(measured), null, 16384).LowGiB!.Value - (100 * p.ShareOf(3) + 30 + 10) / 1024) < 1e-6, "and llama.cpp's figure is divided the same way");
        var rough = ModelMemory.Assess(p with { LayerBytes = [], KvBytesPerToken = 0, WorkspaceBytes = 0 }, null, 1); var sure = ModelMemory.Assess(p with { KvBytesPerToken = 0, WorkspaceBytes = 0 }, null, 1);
        check(Math.Abs(rough.HighGiB!.Value / rough.LowGiB!.Value - 1.12) < 1e-6 && Math.Abs(sure.HighGiB!.Value / sure.LowGiB!.Value - 1.02) < 1e-6, "weights that are known carry a smaller margin than a size taken for all of them");

        var loops = Save("loops.gguf", Gguf(Facts(("llama.nextn_predict_layers", 1u), ("llama.attention.recurrent", 0u)), Weights(true), Size)); var ahead = ModelMemory.Read(Model(loops));
        check(ahead.LayerBytes.SequenceEqual([3 * unit, unit, 0]) && Math.Abs(ahead.WeightBytes - 5 * unit - 1024) < 1 && Math.Abs(ahead.ShareOf(2) - (unit + 1024) / ahead.WeightBytes) < 1e-9, "prediction layers are counted by -ngl and weigh nothing");
        var bare = ModelMemory.Read(Model(Save("stripped.gguf", Gguf(Facts(("llama.nextn_predict_layers", 1u)), [.. Weights(true).Where(t => !t.Name.StartsWith("blk.2"))], Size))));
        check(bare.LayerBytes.SequenceEqual([3 * unit, unit, 0]), "and a file without them loses no other layer");
        const double GiB = 1073741824; var large = new ModelMemoryProfile(20 * GiB, 1, GiB, 65536, "") { Blocks = 40 };
        var card = new GpuSample(DateTimeOffset.Now, [new("GPU-1", "Card", 0, 16384, 1000, 15384) { Device = "CUDA0" }], [], null, null) { SystemTotalGiB = 64, SystemFreeGiB = 50 };
        check(ModelsCard.Place(large, card, 32768).Setup is { Gpu: true, Cache.Layers: > 0 } && !ModelsCard.Place(large with { Splits = false }, card, 32768).Setup.Gpu, "a looped model is not split: it goes to the processor when the card can't take it");
        var tables = large with { Splits = false, HostWeightBytes = 11 * GiB }; var moved = ModelsCard.Place(tables, card, 32768, systemFreeGiB: 25);
        check(moved is { TooBig: true, MoveGiB: > 31 } && !ModelsCard.Place(tables, card, 32768, systemFreeGiB: 40).TooBig && ModelsCard.Place(large with { HostWeightBytes = 45 * GiB }, card, 32768, systemFreeGiB: 50).TooBig, $"system memory is checked with the tables that live there ({moved.MoveGiB:0.0} GB on the processor)");
        var shared = new GpuSample(DateTimeOffset.Now, [new("GPU-1", "Chip", 0, 65536, 6144, 59392) { Device = "Vulkan0", Shared = true, SetAsideMiB = 8192 }], [], null, null) { SystemTotalGiB = 64, SystemFreeGiB = 40 };
        check(ModelsCard.Room(shared, [], [])!.Adapters[0].SetAsideMiB == 2048, "memory set aside for the chip that other apps hold is not free");

        // ---- files that were cut off ----------------------------------------------------------------------------------
        var bytes = File.ReadAllBytes(whole);
        check(GgufHeader.Incomplete(whole) == null && Scanned(whole).Launchable, "a whole file is not called incomplete");
        var cut = Save("cut.gguf", bytes[..(bytes.Length / 2)]);
        check(GgufHeader.Incomplete(cut) is { } said && said.StartsWith("This file is incomplete") && !Scanned(cut).Launchable && Scanned(cut).Support == said, "a file that was cut off says so and can't be loaded: " + GgufHeader.Incomplete(cut));
        var last = Save("cut-last.gguf", bytes[..^1]); check(GgufHeader.Incomplete(last) != null, "even one missing byte of the last tensor is noticed");
        var early = Save("cut-early.gguf", bytes[..400]); check(GgufHeader.TryRead(early) is { CutOff: true, Architecture: "llama" } && GgufHeader.Incomplete(early) == "This file is incomplete. Download it again." && !Scanned(early).Launchable, "a file that ends inside its header is incomplete too");
        var first = Save("cut-first.gguf", bytes[..40]); check(GgufHeader.Incomplete(first) == "This file is incomplete. Download it again." && !Scanned(first).Launchable, "also when it ends before it says what model it is");
        var strange = Save("new-type.gguf", Gguf(Facts(), [new("token_embd.weight", 8, 256, 4096), new("blk.0.x.weight", 999, 256, 4096)], t => t.Type == 999 ? 64 : Size(t)));
        check(GgufHeader.Incomplete(strange) == null && Scanned(strange).Launchable, "a type Mason doesn't know is never called incomplete");
        var one = Save("two-00001-of-00002.gguf", Gguf(Facts(("split.count", (ushort)2)), [new("token_embd.weight", 8, 256, 4096), new("blk.0.x.weight", 8, 256, 4096), new("blk.1.x.weight", 8, 256, 4096), new("output.weight", 8, 256, 4096)], Size));
        var second = Gguf([("split.no", (ushort)1)], [new("per_layer_token_embd.weight", 8, 256, 8192), new("blk.1.y.weight", 8, 256, 4096), new("blk.2.x.weight", 8, 256, 4096)], Size); var two = Save("two-00002-of-00002.gguf", second);
        var both = GgufHeader.AllTensors(one)!; check(both.Host == 3 * unit && both.Layers.SequenceEqual([unit, 2 * unit, unit]) && GgufHeader.Incomplete(one) == null, "the parts of a split file are added up");
        File.WriteAllBytes(two, second[..^100]); File.SetLastWriteTimeUtc(two, DateTime.UtcNow.AddSeconds(5)); check(GgufHeader.Incomplete(one) != null && !Scanned(one).Launchable, "and one short part makes the model incomplete");
        check(ReferenceEquals(GgufHeader.TryRead(whole), GgufHeader.TryRead(whole)), "a file is read once for each version of it");

        var many = Save("many.gguf", Gguf(Facts([.. Enumerable.Range(0, 300).Select(i => ("llama.list" + i, (object)new float[4096])), .. Enumerable.Range(0, 10).Select(i => ("tokenizer.chat_template.t" + i, (object)new string('x', 1 << 20)))]), Weights(true), Size)); var bounded = GgufHeader.TryRead(many)!;
        check(bounded.Values.Values.OfType<double[]>().Sum(v => v.Length) is > 900_000 and <= GgufHeader.NumbersLimit && bounded.AllTemplates.Length is > 7 << 20 and <= (8 << 20) + 10 && bounded.Tensors != null && bounded.ContextLength == 65536, "a header made to fill memory is kept to a bound, and the rest of it is still read");

        // ---- calling tools --------------------------------------------------------------------------------------------
        foreach (var (template, calls, why) in new[]
        {
            ("{% for m in messages %}{% if m.tool_calls %}{% for c in m.tool_calls %}{{ c | tojson }}{% endfor %}{% endif %}{% endfor %}", true, "writes them out"),
            ("{%- for m in messages %}{{ m['tool_calls'] | tojson }}{%- endfor %}", true, "writes them out by name"),
            ("{% set calls = messages[loop.index0 - 1].get('tool_calls', []) %}{{ calls }}", true, "looks them up"),
            ("{% if tools %}{{ raise_exception('This model has no tools or tool_calls') }}{% endif %}{% for m in messages %}{% if m.tool_calls is defined %}{{ raise_exception(\"tool_calls\") }}{% endif %}{% endfor %}", false, "refuses them"),
            ("{# tool_calls: {{ m.tool_calls }} #}{{ content }}", false, "a comment"), ("Never write tool_calls. {{ content }}", false, "plain text"), ("{{ 'no tool_calls and no tools }} here' }}", false, "quoted text"),
            ("{% if m.tool_calls %}x{% elif not m['tool_calls'] %}y{% endif %}{{ 'x' if m.tool_calls else 'y' }}{% set no = not (m.tool_calls) %}{% set tool_calls = false %}{% set has = m.tool_calls is defined and m.tool_calls %}", false, "only asks about them"),
            ("{% for t in tools %}{{ t }}{% endfor %}", true, "writes out the tools"), ("{% set list = tools %}{{ list }}", true, "passes the tools on"), ("{% if tools %}{% endif %}{% macro show(tools) %}{% endmacro %}{% set tools = none %}", false, "never writes the tools"),
            ("{{ tojson(tools, ensure_ascii=False) }}", true, "passes the tools with another argument"), ("{{ r(m.tool_calls, first=true) }}", true, "passes the calls with another argument"),
            ("{% if tools and (m.get('tool_calls', [])) is defined %}{% endif %}{% set x = m.get('tool_calls', []) is defined %}", false, "asks through get"), ("{{ {'a': {'b': m.tool_calls}} }}", true, "writes them inside a map"), ("{% for m in", false, "a broken tag"), ("{{ 'unclosed", false, "a broken quote"),
        }) check(ModelDeclaration.FromTemplate(template).Tools == (calls ? true : null), "the tool rule: a template that " + why);

        var clock = System.Diagnostics.Stopwatch.StartNew(); const int Long = 1_000_000;
        foreach (var hostile in new[] { "{{ not" + new string(' ', Long) + "tools }}", "{{ " + string.Concat(Enumerable.Repeat("'' ", Long / 3)) + "}}", "{{ not x" + string.Concat(Enumerable.Repeat(".tools", Long / 6)) + " is defined }}", "{{ not x" + string.Concat(Enumerable.Repeat("[tools]", Long / 7)), "{{ " + new string(')', Long) + "tools is defined }}", string.Concat(Enumerable.Repeat("{{ 'x", Long / 5)) }) ModelDeclaration.FromTemplate(hostile);
        check(clock.Elapsed.TotalSeconds < 6, $"a template made to be slow is read all the same ({clock.Elapsed.TotalSeconds:0.0} s for six of 1 MB)");

        // ---- recommended settings -------------------------------------------------------------------------------------
        var author = GgufHeader.TryRead(whole)!.Sampling!; using var props = System.Text.Json.JsonDocument.Parse("""{"default_generation_settings":{"n_ctx":4096,"params":{"temperature":0.800000011920929,"top_k":20,"top_p":0.949999988079071,"min_p":0.004999999888241291,"repeat_penalty":1.0}}}""");
        var server = CodeSampling.FromProps(props.RootElement);
        check(author is { Temperature: 1, TopK: 20, TopP: null, RepeatPenalty: null } && CodeSampling.InForce("min_p", null, author) == "0.005 · set by the model" && CodeSampling.InForce("min_p", server, author) == "0.005 · set by the model" && CodeSampling.InForce("top_p", server, author) == "0.95 · server default"
            && CodeSampling.InForce("temperature", server, author) == "0.8 · server default" && CodeSampling.InForce("top_p", null, author) == null && CodeSampling.InForce("seed", server, author) == null, "an empty setting shows what the model's author recommends, or what the server uses");
        var odd = GgufHeader.TryRead(Save("odd.gguf", Gguf(Facts(("general.sampling.temp", float.PositiveInfinity), ("general.sampling.min_p", -1f), ("general.sampling.penalty_repeat", 1e30f), ("general.sampling.top_k", 0)), Weights(true), Size)))!.Sampling;
        check(odd is { TopK: 0, Temperature: null, MinP: null, RepeatPenalty: null }, "a recommendation that makes no sense is left out, and zero is kept");
        var shown = CodeSampling.Command("", new AiEndpointProfile { Model = "m", Endpoint = "http://127.0.0.1:1/", Sampling = new(TopK: 5) }, _ => { }, server, author);
        check(shown.Contains("min_p  ·  0.005 · set by the model") && shown.Contains("top_k  ·  5") && shown.Contains("seed  ·  Model default"), "/generation says the same: " + shown.Replace("\n", " | "));

        CodeSampling? changed = null; CodeSampling.Command("top_k 0", new AiEndpointProfile { Model = "m", Endpoint = "http://127.0.0.1:1/" }, x => changed = x);
        check(changed?.TopK == 0, "0, which turns Top K off, can be set as the author recommends it");

        // ---- a model that isn't downloaded -----------------------------------------------------------------------------
        const string commit = "0123456789abcdef0123456789abcdef01234567"; var handler = new Fake(bytes); using var hub = new HubClient(() => "secret", handler);
        var build = new HubVariant("Q8_0", "GGUF", [new("m-Q8_0.gguf", bytes.Length, "", true), new("mmproj-F16.gguf", (long)(64 * MiB), "", true)], "");
        var remote = hub.Header("owner/m", commit, build, default).GetAwaiter().GetResult(); var away = remote.Profile(build);
        check(away.WeightBytes == p.WeightBytes && away.HostWeightBytes == p.HostWeightBytes && away.KvBytesPerToken == p.KvBytesPerToken && away.MaxContext == p.MaxContext && away is { ReaderSees: true, ProjectorBytes: 64 * MiB } && remote.File.Sampling == author, "a model on Hugging Face gives the same estimate as its file on this PC");
        check(handler.HubToken == "secret" && handler.CdnToken == null && handler.Range == $"bytes=0-{bytes.Length - 1}", "the token goes to huggingface.co only: " + handler.Range);
        long served = handler.Served; check(served < bytes.Length / 4 && ReferenceEquals(remote, hub.Header("owner/m", commit, build, default).GetAwaiter().GetResult()) && handler.Served == served, $"reading stops when the list ends ({served:N0} of {bytes.Length:N0} bytes) and happens once");
        var twice = remote.Profile(build with { Files = [new("m-F16.gguf", bytes.Length * 2L, "", true)] }); check(twice.HostWeightBytes == p.HostWeightBytes && twice.WeightBytes > 2 * p.WeightBytes && Math.Abs(twice.WeightBytes / p.WeightBytes - (2d * bytes.Length - 3 * unit) / (bytes.Length - 3 * unit)) < 1e-9 && twice.KvBytesPerToken == p.KvBytesPerToken && twice.ProjectorBytes == 0, "another build of it has the same context cost and tables, and its own weights");
        var huge = new Fake(bytes); using var wide = new HubClient(null, huge); wide.Header("owner/m", commit, build with { Files = [new("m.gguf", 20L << 30, "", true)] }, default).GetAwaiter().GetResult();
        check(huge.Range == $"bytes=0-{HubClient.HeaderLimit - 1}" && huge.HubToken == null, "no more than 64 MiB is asked for");
        bool Fails<T>(Func<Task> run) where T : Exception { try { run().GetAwaiter().GetResult(); return false; } catch (T) { return true; } }
        check(Fails<InvalidDataException>(() => hub.Header("owner/empty", commit, build with { Files = [new("m.gguf", 0, "", true)] }, default)), "an empty file on Hugging Face is refused, not asked for");
        check(Fails<OperationCanceledException>(() => hub.Header("owner/late", commit, build, new CancellationToken(true))), "a header read that was stopped says so");
        bool refused = false; try { using var bad = new HubClient(null, new Fake(new byte[200])); bad.Header("owner/m", commit, build, default).GetAwaiter().GetResult(); } catch (InvalidDataException) { refused = true; }
        check(refused, "a file that isn't a GGUF is refused");
    }
}
