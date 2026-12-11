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

        var odd = Write(Path.Combine(folder, "ladder-inkling.gguf"), "inkling2_loop", ("block_count", 40u), ("context_length", 131072u));
        var unknown = ModelMemory.Read(Gguf(odd));
        check(unknown.Unknown != null && unknown.WeightBytes == new FileInfo(odd).Length && unknown.MaxContext == 131072 && unknown.ContextDeclared,
            "an architecture without an estimate keeps its weights as a lower bound and its declared capacity");

        // 12 GiB card with 8.2 GiB free; 0.6 GiB kept spare.
        var sample = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 4070", 10, 12288, 12288 - 8.2 * 1024, 8.2 * 1024)], [], null, null);
        var seven = new ModelMemoryProfile(4.36 * GiB, 57344, .75 * GiB, 32768, "test");
        check(ModelMemory.Assess(seven, sample, 16384).State == ModelFit.Fits && ModelMemory.Assess(seven, sample, 32768).State == ModelFit.Tight,
            "16K likely fits and 32K is a tight fit for a 7B Q4 model with 8.2 GiB free");
        var suggested = ModelMemory.Recommend(seven, sample);
        check(suggested is (true, 16384, "Suggested: 16K on GPU · largest likely fit"), "the suggestion is the largest ladder step that likely fits: " + suggested.Text);
        var fit = ModelMemory.Assess(seven, sample, 16384);
        check(ModelLadder.Memory(fit) == "6.0 GiB" && ModelLadder.Detail(fit, 16384, "qwen2", false) == "6.0–7.0 GiB at 16K · 0.6 GiB kept spare. An estimate, not a guarantee." && ModelLadder.Device(sample) == "RTX 4070 · 8.2 GiB free",
            "the ladder cell, fit card and device label read the same numbers");

        var big = new ModelMemoryProfile(16.4 * GiB, 0, 0, 32768, "", "This GGUF architecture needs a runtime-specific memory estimate.");
        var bound = ModelMemory.Assess(big, sample, 2048);
        check(bound.State == ModelFit.TooLarge && !bound.Estimated && ModelLadder.Memory(bound) == "16.4+ GiB" && ModelMemory.Recommend(big, sample) is (false, 16384, "Suggested: CPU · weights exceed free memory"),
            "weights larger than free memory are too large even without a context estimate, and the suggestion is the CPU");
        var small = big with { WeightBytes = 3 * GiB };
        check(ModelMemory.Assess(small, sample, 2048).State == ModelFit.Unverified && ModelMemory.Recommend(small, sample) is (true, 32768, "Suggested starting point: GPU · 32K · memory measured when started"),
            "weights that fit without a context estimate are unverified, not a promise; the largest offered size is suggested and measured when started (run-fixes §3)");
        check(ModelLadder.Detail(ModelMemory.Assess(small, sample, 2048), 2048, "lfm3", true).StartsWith("Runs from system RAM."), "the CPU choice explains that system RAM is not checked");

        int[] Steps(int max, bool declared = true) => ModelLadder.Steps(new ModelMemoryProfile(1, 1, 1, max, "", ContextDeclared: declared));
        check(Steps(4096, false).SequenceEqual([2048, 4096, 8192, 16384, 32768]) && Steps(40960).SequenceEqual([2048, 4096, 8192, 16384, 32768, 40960]) &&
              Steps(128000).SequenceEqual([4096, 8192, 16384, 32768, 65536, 128000]) && Steps(262144).SequenceEqual([8192, 16384, 32768, 65536, 131072, 262144]) && Steps(1000).SequenceEqual([1000]),
            "the ladder offers up to six sizes: powers of two up to the capacity, the capacity itself, 32K when none is declared");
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

        // harness-speed §4: the default is the largest step that fits, up to the declared maximum, at most 128K.
        var roomy = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 5090", 5, 32768, 1024, 31 * 1024)], [], null, null);
        var long7 = new ModelMemoryProfile(4.36 * GiB, 57344 / 4, .75 * GiB, 262144, "test");
        check(ModelLadder.SuggestedMax == 131072 && ModelMemory.Recommend(long7, roomy) is (true, 131072, "Suggested: 128K on GPU · largest likely fit"),
            "a model that fits at 256K is suggested 128K, the cap: " + ModelMemory.Recommend(long7, roomy).Text);
        check(ModelMemory.Recommend(long7 with { MaxContext = 65536 }, roomy).Context == 65536 && ModelMemory.Recommend(long7 with { MaxContext = 40960 }, roomy).Context == 40960,
            "the declared maximum bounds the suggestion (64K, or an odd 40K capacity)");
        check(ModelMemory.Recommend(long7, sample).Context == 65536 && ModelLadder.Suggest([16384, 32768, 65536, 131072], t => t <= 65536) == (65536, true),
            "with less free memory the largest step that still fits is suggested: " + ModelMemory.Recommend(long7, sample).Text);
        check(ModelLadder.Suggest([16384, 32768, 131072, 262144], _ => null) == (16384, false) && ModelLadder.Suggest([4096, 8192], t => true) == (null, false),
            "with no memory reading the agent minimum is suggested; sizes below 16K are never suggested by fit alone");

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
        output.Write(0x46554747u); output.Write(3u); output.Write(1ul); output.Write((ulong)(keys.Length + 1));
        Text("general.architecture"); output.Write(8u); Text(architecture);
        foreach (var (key, value) in keys) { Text(architecture + "." + key); output.Write(4u); output.Write(value); }
        output.Write(new byte[4096]);
        return path;
    }
}
