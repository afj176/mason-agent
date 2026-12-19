using Mason.Code;
using System.Text;
using Mason;

/// <summary>The Library ladder and CLI picker: GGUF memory metadata, fit verdicts, suggested size and the offered sizes. No GPU.</summary>
internal static class ModelLadderChecks
{
    const double GiB = 1073741824;

    public static void Run(string folder, Action<bool, string> check)
    {
        static LocalModel Gguf(string path) => new(Path.GetFileNameWithoutExtension(path), path, "", "GGUF", "Chat", new FileInfo(path).Length, "");
        var qwen = Write(Path.Combine(folder, "ladder-qwen2.gguf"), "qwen2", ("block_count", 28u), ("attention.head_count", 28u), ("attention.head_count_kv", 4u), ("embedding_length", 3584u), ("context_length", 32768u));
        var profile = ModelMemory.Read(Gguf(qwen));
        check(profile.Unknown == null && profile.KvBytesPerToken == 28 * 4 * (128 + 128) * 2 && profile.MaxContext == 32768 && profile.ContextDeclared,
            "a GGUF header gives the context cache per token (layers × KV heads × key+value length × 2 bytes) and the declared capacity");

        var loop = Write(Path.Combine(folder, "loop.gguf"), "inkling2_loop", ("block_count", 24u), ("loop.start", 6u),
            ("loop.end", 18u), ("loop.count", 3u), ("attention.sliding_window", 1024u), ("attention.key_length", 128u));
        var loopProfile = ModelMemory.Read(Gguf(loop));
        check(loopProfile.KvBytesPerToken == 32768 && loopProfile.WorkspaceBytes >= 320 * 1048576,
            "Inkling retains eight full caches plus forty bounded sliding-window caches");
        var alternate = Write(Path.Combine(folder, "alternate.gguf"), "alternating", ("block_count", 24u),
            ("attention.sliding_window", 1024u), ("attention.key_length", 128u), ("expert_count", 32u));
        var mixed = ModelMemory.Read(Gguf(alternate));
        check(mixed.KvBytesPerToken == 16384 && mixed.WindowBytes == 160 * 1048576 && mixed.Experts,
            "Non-looped sliding attention uses four global layers, twenty bounded layers and all expert weights");
        var quant = new CachePlan("q8_0", 12).Apply(mixed);
        check(quant.WeightBytes == mixed.WeightBytes / 2 && quant.KvBytesPerToken == 4352 &&
              mixed.WorkspaceBytes - quant.WorkspaceBytes == 160 * 1048576 * (1 - 17d/64),
              "Partial offload and Q8 KV include block scales and leave fixed runtime memory intact");
        var shared = Write(Path.Combine(folder, "shared.gguf"), "shared", ("block_count", 8u), ("attention.shared_kv_layers", 3u),
            ("attention.head_count_kv", 1u), ("attention.key_length", 128u));
        check(ModelMemory.Read(Gguf(shared)).KvBytesPerToken == 2560, "Shared MQA layers reuse the preceding cache");
        var history = FitHistory.Open(folder, Gguf(qwen), alternate, "GPU A", new())!;
        history.Save(16384, 6);
        check(history.Range(16384, 6, 8) == null && history.Evidence(16384).Contains("Verified"), "One start verifies without changing estimates");
        history.Save(16384, 6.1);
        var again = FitHistory.Open(folder, Gguf(qwen), alternate, "GPU A", new())!;
        check(again.Range(16384, 6, 8) is { Item2: < 7 } && again.Range(32768, 6, 8) == null &&
            FitHistory.Open(folder, Gguf(qwen), alternate, "GPU B", new())!.Evidence(16384) == "" &&
            FitHistory.Open(folder, Gguf(qwen), alternate, "GPU A", new("q8_0"))!.Evidence(16384) == "",
            "Stable samples calibrate only this context, device, runtime and cache format");
        again.Save(16384, 8);
        check(again.Range(16384, 6, 8) == null, "Disagreeing samples fall back to metadata");
        var odd = Write(Path.Combine(folder, "ladder-inkling.gguf"), "inkling2_loop", ("block_count", 40u), ("context_length", 131072u));
        var unknown = ModelMemory.Read(Gguf(odd));
        check(unknown.Unknown != null && unknown.WeightBytes == new FileInfo(odd).Length && unknown.MaxContext == 131072 && unknown.ContextDeclared,
            "an architecture without an estimate keeps its weights as a lower bound and its declared capacity");

        // 12 GiB card with 8.2 GiB free; 0.6 GiB kept spare.
        var sample = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 4070", 10, 12288, 12288 - 8.2 * 1024, 8.2 * 1024)], [], null, null);
        var seven = new ModelMemoryProfile(4.36 * GiB, 57344, .75 * GiB, 32768, "test");
        check(ModelMemory.Assess(seven, sample, 16384).State == ModelFit.Fits && ModelMemory.Assess(seven, sample, 32768).State == ModelFit.Tight,
            "16K likely fits and 32K is a tight fit for a 7B Q4 model with 8.2 GiB free");
        var nearLimit = new ModelMemoryProfile(8 * GiB, 0, 0, 32768, "test");
        check(ModelMemory.Assess(nearLimit, sample, 16384).State == ModelFit.Tight, "a model that only the suggested reserve keeps from fitting is tight");
        LaunchPreset.Save(folder, qwen, 16384, false);
        check(LaunchPreset.Read(folder, qwen) == new LaunchPreset(16384, false) && LaunchPreset.Read(folder, odd) == null,
              "Remembered setup restores compute and context only for the selected model");
        (int Tokens, BestFitKind Kind) BestOf(ModelMemoryProfile p, GpuSample s, ModelRecord? r = null) { var whole = new LaunchPreset(0, true, new()); return ModelsCard.Best(ModelsCard.Tiles(p, p, s, t => ModelsCard.Past(r, null, whole, t)), r); }
        var suggested = BestOf(seven, sample);
        check(suggested.Tokens == 16384, "the best fit is the largest size that likely fits: " + suggested);
        var fit = ModelMemory.Assess(seven, sample, 16384);
        check(ModelLadder.Memory(fit) == "6.0 GiB" && ModelLadder.Detail(fit, 16384, "qwen2", false) == "6.0–7.0 GiB at 16K · 0.6 GiB kept spare. An estimate, not a guarantee." && ModelLadder.Device(sample) == "RTX 4070 · 8.2 GiB free",
            "the ladder cell, fit card and device label read the same numbers");

        var big = new ModelMemoryProfile(16.4 * GiB, 0, 0, 32768, "", "This GGUF architecture needs a runtime-specific memory estimate.");
        var bound = ModelMemory.Assess(big, sample, 2048);
        check(bound.State == ModelFit.TooLarge && !bound.Estimated && ModelLadder.Memory(bound) == "16.4+ GiB" && BestOf(big, sample).Kind == BestFitKind.Overflows && ModelsCard.Place(big, sample, 16384) is { Asks: true },
            "weights larger than free memory are too large even without a context estimate, and the best fit overflows into system memory");
        var small = big with { WeightBytes = 3 * GiB };
        check(ModelMemory.Assess(small, sample, 2048).State == ModelFit.Unverified && BestOf(small, sample) == (32768, BestFitKind.Coding) && ModelsCard.Place(small, sample, 32768) is { Asks: false, Setup.Gpu: true } && BestOf(small, null) == (Math.Min(ContextSizes.CodingFloor(), 32768), BestFitKind.Overflows),
            "weights that fit without a context estimate are judged by the rough estimate from the file's size; with no memory reading nothing is said to fit and the best fit is the coding floor");
        check(ModelLadder.Detail(ModelMemory.Assess(small, sample, 2048), 2048, "lfm3", true).StartsWith("Runs from system RAM."), "the CPU choice explains that system RAM is not checked");

        int[] Steps(int max, bool declared = true) => ModelLadder.Steps(new ModelMemoryProfile(1, 1, 1, max, "", ContextDeclared: declared));
        check(Steps(4096, false).SequenceEqual([2048, 4096, 8192, 16384, 32768]) && Steps(40960).SequenceEqual([2048, 4096, 8192, 16384, 32768, 40960]) &&
              Steps(128000).SequenceEqual([2048, 4096, 8192, 16384, 32768, 65536, 128000]) && Steps(262144).SequenceEqual([2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144]) && Steps(1000).SequenceEqual([1000]) && Steps(1048576).Length == 10,
            "the ladder offers every size: doubling from 2K up to the capacity, the capacity itself, 32K when none is declared");
        check(ModelLadder.Label(16384) == "16K" && ModelLadder.Label(40960) == "40K" && ModelLadder.Label(128000) == "128K" && ModelLadder.Label(131072) == "128K",
            "ladder labels read 16K, 40K and 128K");
        check(ModelLadder.Parse("16k") == 16384 && ModelLadder.Parse("16K") == 16384 && ModelLadder.Parse("16384") == 16384 && ModelLadder.Parse("cpu") == null,
            "a typed size accepts 16384, 16k or 16K");

        // harness-speed §4: the larger prompt batch's compute buffer is in the estimate, from the listed vocabulary.
        check(profile.WorkspaceBytes == .75 * GiB + ModelMemory.ComputeBufferBytes(152064, 3584) && profile.Basis.Contains("2048/1024"),
            "without a token list the compute buffer of the 2048/1024 batch assumes a large vocabulary");
        var listed = WriteFull(Path.Combine(folder, "ladder-vocab.gguf"), "qwen2", null, null, 32000, ("block_count", 28u), ("attention.head_count", 28u), ("attention.head_count_kv", 4u), ("embedding_length", 3584u), ("context_length", 32768u));
        check(ModelMemory.Read(Gguf(listed)).WorkspaceBytes == .75 * GiB + ModelMemory.ComputeBufferBytes(32000, 3584) && ModelMemory.ComputeBufferBytes(32000, 3584) > .1 * GiB,
            "the token list's length is the vocabulary in the compute buffer, and a 1024-token micro-batch adds real memory");

        // The default is the largest size that fits, up to the declared maximum. There is no ceiling of its own.
        var roomy = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 5090", 5, 32768, 1024, 31 * 1024)], [], null, null);
        var long7 = new ModelMemoryProfile(4.36 * GiB, 57344 / 4, .75 * GiB, 262144, "test");
        check(BestOf(long7, roomy) == (262144, BestFitKind.Coding) && BestOf(long7 with { MaxContext = 1048576 }, roomy).Tokens == 1048576,
            "a model that fits at 256K, or at 1M, is offered that: " + BestOf(long7, roomy));
        check(BestOf(long7 with { MaxContext = 65536 }, roomy).Tokens == 65536 && BestOf(long7 with { MaxContext = 40960 }, roomy).Tokens == 40960,
            "the declared maximum bounds the best fit (64K, or an odd 40K capacity)");
        check(BestOf(long7, sample).Tokens == 65536 && ContextSizes.BestFit([16384, 32768, 65536, 131072], t => t <= 65536, t => t >= 16384, 16384) == (65536, BestFitKind.Coding),
            "with less free memory the largest size that still fits is the best fit: " + BestOf(long7, sample));
        check(ContextSizes.BestFit([16384, 32768, 131072, 262144], _ => false, t => t >= 16384, 16384) == (16384, BestFitKind.Overflows) && ContextSizes.BestFit([4096, 8192], _ => true, t => t >= 16384, 16384) == (8192, BestFitKind.Fits),
            "with nothing known to fit the best fit is the coding floor; with no size that is enough for coding, the largest that fits");

        // harness-speed §4: llama-server batch flags and --cache-reuse.
        var gpuArgs = ModelMemory.ChatBatchArguments(true);
        var cpuArgs = ModelMemory.ChatBatchArguments(false);
        string? After(string[] argv, string flag) => Array.IndexOf(argv, flag) is var i and >= 0 && i + 1 < argv.Length ? argv[i + 1] : null;
        check(After(gpuArgs, "-b") == "2048" && After(gpuArgs, "-ub") == "1024" && After(gpuArgs, "--cache-reuse") == "256" && After(cpuArgs, "-b") == "2048" && After(cpuArgs, "-ub") == "512" && After(cpuArgs, "--cache-reuse") == "256",
            "chat models start with -b 2048 -ub 1024 on the GPU, -ub 512 on the CPU, and --cache-reuse 256: " + string.Join(' ', gpuArgs));

        // harness-speed §7: general.file_type and bits per weight from the header, no names.
        var lowPath = WriteFull(Path.Combine(folder, "ladder-low.gguf"), "qwen2", 24u, 0, null, ("block_count", 28u));
        long lowBytes = new FileInfo(lowPath).Length;
        lowPath = WriteFull(lowPath, "qwen2", 24u, (ulong)Math.Round(lowBytes * 8 / 1.6), null, ("block_count", 28u));
        var low = Gguf(lowPath);
        check(GgufHeader.TryRead(lowPath) is { FileType: "IQ1_S" } header && header.Parameters == (long)Math.Round(lowBytes * 8 / 1.6),
            "the header gives general.file_type in llama.cpp's words (24 → IQ1_S) and general.parameter_count");
        check(ModelLadder.QuantLabel(low) == "IQ1_S · 1.6 bits/weight" && ModelLadder.PrecisionWarning(low) == "Very low precision: coding tool calls are often unreliable.",
            "below 3 bits per weight the label reads \"IQ1_S · 1.6 bits/weight\" with the low precision line: " + ModelLadder.QuantLabel(low));
        var fourPath = WriteFull(Path.Combine(folder, "ladder-Q4_K_M.gguf"), "qwen2", 15u, (ulong)Math.Round(lowBytes * 8 / 4.8), null, ("block_count", 28u));
        var four = Gguf(fourPath) with { FileType = "Q4_K_M", Parameters = (long)Math.Round(new FileInfo(fourPath).Length * 8 / 4.8) };
        check(ModelLadder.QuantLabel(four) == "Q4_K_M · 4.8 bits/weight" && ModelLadder.PrecisionWarning(four) == null && GgufHeader.FileTypeName(15) == "Q4_K_M" && GgufHeader.FileTypeName(99) == null,
            "a 4.8 bits/weight file has no warning; the file name's quant label comes first");
        var ternaryPath = WriteFull(Path.Combine(folder, "ladder-ternary.gguf"), "qwen2", 150u, (ulong)Math.Round(lowBytes * 8 / 2.5), null, ("block_count", 28u));
        var ternary = Gguf(ternaryPath);
        check(ModelLadder.QuantLabel(ternary) == "TQ1_S · 2.5 bits/weight" && ModelLadder.PrecisionWarning(ternary) == null &&
              ModelLadder.PrecisionWarning(ternary with { FileType = "TQ2_0", Parameters = (long)Math.Round(lowBytes * 8 / 2.5) }) == null && ModelLadder.PrecisionWarning(ternary with { FileType = "Q2_K", Parameters = (long)Math.Round(lowBytes * 8 / 2.5) }) != null && ModelLadder.PrecisionWarning(low) != null,
            "ternary weights (TQ1_0, TQ2_0, TQ1_S) were trained at that precision, so they get no low precision line: " + ModelLadder.QuantLabel(ternary));
        check(ModelLadder.Quant(ternary with { Path = Path.Combine(folder, "Pack-of-Pups-TQ1_S.gguf") }) == "TQ1_S" && ModelLadder.Quant(ternary with { Path = Path.Combine(folder, "bonsai-tq2_0.gguf") }) == "TQ2_0" &&
              QuickSetup.Quant("Pack-of-Pups-TQ1_S.gguf") == "TQ1_S", "a ternary file's name gives its quantisation (TQ1_S, TQ2_0)");
        check(GgufHeader.FileTypeName(143) == "PTQ1_0" && GgufHeader.FileTypeName(41) == "Q2_0" && QuickSetup.Quant("Ternary-Bonsai-2.5-27B-PTQ1_0.gguf") == "PTQ1_0" &&
              QuickSetup.Quant("Ternary-Bonsai-2.5-27B-PQ2_0.gguf") == "PQ2_0" && ModelLadder.Quant(ternary with { Path = Path.Combine(folder, "Ternary-Bonsai-2.5-27B-PTQ1_0.gguf") }) == "PTQ1_0" &&
              ModelLadder.PrecisionWarning(ternary with { Path = Path.Combine(folder, "Ternary-Bonsai-PTQ1_0.gguf"), FileType = "PTQ1_0" }) == null,
            "PrismML's ternary types (PTQ1_0, file type 143; PQ2_0) are named and get no low precision line");
        var bare = Gguf(WriteFull(Path.Combine(folder, "ladder-bare.gguf"), "qwen2", null, null, null, ("block_count", 28u)));
        check(ModelLadder.QuantLabel(bare) == null && ModelLadder.PrecisionWarning(bare) == null && GgufHeader.BitsPerWeight(100, null) == null,
            "without a file type or parameter count nothing is claimed");
    }

    /// <summary>A GGUF v3 header like <see cref="Write"/>, plus optional general.file_type, general.parameter_count and a
    /// tokenizer.ggml.tokens list of <paramref name="tokens"/> strings.</summary>
    static string WriteFull(string path, string architecture, uint? fileType, ulong? parameters, int? tokens, params (string Key, uint Value)[] keys)
    {
        using var output = new BinaryWriter(File.Create(path), Encoding.UTF8);
        void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); output.Write((ulong)bytes.Length); output.Write(bytes); }
        output.Write(0x46554747u); output.Write(3u); output.Write(1ul);
        output.Write((ulong)(keys.Length + 1 + (fileType != null ? 1 : 0) + (parameters != null ? 1 : 0) + (tokens != null ? 1 : 0)));
        Text("general.architecture"); output.Write(8u); Text(architecture);
        if (fileType is { } type) { Text("general.file_type"); output.Write(4u); output.Write(type); }
        if (parameters is { } count) { Text("general.parameter_count"); output.Write(10u); output.Write(count); }
        foreach (var (key, value) in keys) { Text(architecture + "." + key); output.Write(4u); output.Write(value); }
        if (tokens is { } n) { Text("tokenizer.ggml.tokens"); output.Write(9u); output.Write(8u); output.Write((ulong)n); for (int i = 0; i < n; i++) Text("t" + i); }
        output.Write(new byte[4096]);
        return path;
    }

    /// <summary>A GGUF v3 header with general.architecture and ARCH.* uint32 keys, followed by 4 KiB of padding.</summary>
    static string Write(string path, string architecture, params (string Key, uint Value)[] keys)
    {
        using var output = new BinaryWriter(File.Create(path), Encoding.UTF8);
        void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); output.Write((ulong)bytes.Length); output.Write(bytes); }
        output.Write(0x46554747u); output.Write(3u); output.Write(1ul); bool loop = keys.Any(k => k.Key == "attention.sliding_window");
        output.Write((ulong)(keys.Length + (loop ? 3 : 1)));
        Text("general.architecture"); output.Write(8u); Text(architecture);
        foreach (var (key, value) in keys) { Text(architecture + "." + key); output.Write(4u); output.Write(value); }
        if (loop)
        {
            Text(architecture + ".attention.head_count_kv"); output.Write(9u); output.Write(4u); output.Write(24ul);
            for (int i = 0; i < 24; i++) output.Write(8u);
            Text(architecture + ".attention.sliding_window_pattern"); output.Write(9u); output.Write(7u); output.Write(24ul);
            for (int i = 1; i <= 24; i++) output.Write(i % 6 != 0);
        }
        output.Write(new byte[4096]);
        return path;
    }
}
