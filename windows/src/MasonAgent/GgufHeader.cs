using System.Text;

namespace Mason;

/// <summary>The one GGUF reader (docs/design/model-fit.md, section 6): the whole header, with the list of tensors that
/// follows the metadata. Never reads tensor data.</summary>
public sealed record GgufHeader(string Architecture, string Type, string Name, int? Pooling, long? ContextLength, string AdapterType)
{
    /// <summary>general.parameter_count when the converter wrote it; null otherwise (never estimated).</summary>
    public long? Parameters { get; init; }
    /// <summary>general.file_type in llama.cpp's words ("IQ1_S", "Q4_K_M", "BF16"); null when absent or unknown.</summary>
    public string? FileType { get; init; }
    /// <summary>llama.cpp's llama_ftype numbers (general.file_type) and their names. Retired numbers are left out.</summary>
    public static string? FileTypeName(long value) => value switch
    {
        0 => "F32", 1 => "F16", 2 => "Q4_0", 3 => "Q4_1", 7 => "Q8_0", 8 => "Q5_0", 9 => "Q5_1", 10 => "Q2_K", 11 => "Q3_K_S", 12 => "Q3_K_M",
        13 => "Q3_K_L", 14 => "Q4_K_S", 15 => "Q4_K_M", 16 => "Q5_K_S", 17 => "Q5_K_M", 18 => "Q6_K", 19 => "IQ2_XXS", 20 => "IQ2_XS", 21 => "Q2_K_S",
        22 => "IQ3_XS", 23 => "IQ3_XXS", 24 => "IQ1_S", 25 => "IQ4_NL", 26 => "IQ3_S", 27 => "IQ3_M", 28 => "IQ2_S", 29 => "IQ2_M", 30 => "IQ4_XS",
        31 => "IQ1_M", 32 => "BF16", 36 => "TQ1_0", 37 => "TQ2_0", 38 => "MXFP4_MOE",
        _ => null
    };
    /// <summary>Bits per weight: the bytes of every shard × 8 / general.parameter_count. Null without a parameter count.</summary>
    public static double? BitsPerWeight(long bytes, long? parameters) => parameters is > 0 && bytes > 0 ? bytes * 8d / parameters.Value : null;
    /// <summary>tokenizer.chat_template; empty when the file has none.</summary>
    public string ChatTemplate { get; init; } = "";
    /// <summary>Every chat template in the file, the named ones ("tokenizer.chat_template.tool_use") after the default: what
    /// any of them can do, the model can.</summary>
    public string AllTemplates { get; init; } = "";
    /// <summary>What a companion file (mmproj) reads: clip.has_vision_encoder and clip.has_audio_encoder; null when absent.</summary>
    public bool? SeesImages { get; init; }
    public bool? HearsAudio { get; init; }
    /// <summary>Every number, flag, short text and short list of numbers in the header, but the tokenizer's.</summary>
    public IReadOnlyDictionary<string, object> Values { get; init; } = new Dictionary<string, object>();
    /// <summary>How many tokens the file's vocabulary lists; null when it lists none.</summary>
    public long? Vocabulary { get; init; }
    /// <summary>The file's list of tensors; null when it can't be read.</summary>
    public GgufTensors? Tensors { get; init; }
    /// <summary>Where that list stands in the file; null when there is none.</summary>
    public GgufPlace? Place { get; init; }
    /// <summary>The file ends inside its header.</summary>
    public bool CutOff { get; init; }
    /// <summary>The settings the author recommends (general.sampling.*); null when the file has none.</summary>
    public CodeSampling? Sampling
    {
        get
        {
            double? N(string key) => Values.GetValueOrDefault("general.sampling." + key) is { } v and not string and not bool and not double[] && Convert.ToDouble(v) is var d && CodeSampling.Plausible(d) ? d : null;
            var read = new CodeSampling(N("temp"), N("top_p"), N("top_k") is { } k ? (int)k : null, N("min_p"), N("penalty_repeat"));
            return read.Empty ? null : read;
        }
    }
    // Tokenizer lists alone can take tens of megabytes (NemoChonk's header is 19 MB), so the bounds only stop a broken file.
    internal const long HeaderLimit = 256 * 1024 * 1024;
    internal const ulong ArrayLimit = 16_777_216;
    const int TemplateLimit = 1024 * 1024, TensorLimit = 200_000;
    /// <summary>The most numbers and template text kept from one header. A real one stays far below; past it a value is skipped.</summary>
    internal const int NumbersLimit = 1_000_000, TemplatesLimit = 8 * 1024 * 1024;
    /// <summary>What stands in <see cref="Values"/> for a list that isn't kept.</summary>
    const string NotKept = "unsupported array";

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Version, GgufHeader? Header)> read = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A file's header, read once for each version of the file; null when it isn't one Mason can read.</summary>
    public static GgufHeader? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path); if (info.LinkTarget != null && info.ResolveLinkTarget(true) is FileInfo { Exists: true } target) info = target;
            var version = info.Length + "|" + info.LastWriteTimeUtc.Ticks;
            if (read.TryGetValue(path, out var known) && known.Version == version) return known.Header;
            GgufHeader? header;
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                header = Read(input);
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) { header = null; }
            if (read.Count > 512) read.Clear();
            read[path] = (version, header); return header;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
    /// <summary>Reads a header from a stream that says how long the whole file is and moves forward only. When something in it
    /// can't be read, the facts found before it are returned.</summary>
    public static GgufHeader Read(Stream input)
    {
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        // The length is read once: asking a FileStream for it is a system call, and the tokenizer arrays hold 100,000s of strings.
        long length = input.Length;
        if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() is not (2 or 3)) throw new InvalidDataException("Not a GGUF v2/v3 file.");
        ulong tensors = reader.ReadUInt64(), count = reader.ReadUInt64();
        if (count > 100_000 || tensors > TensorLimit) throw new InvalidDataException("Too many GGUF metadata entries.");
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        void Bound() { long at = input.Position; if (at > length) throw new EndOfStreamException(); if (at > HeaderLimit) throw new InvalidDataException("GGUF metadata exceeds the supported size."); }
        string Text(bool keep, int limit = 1024)
        {
            Bound(); var size = reader.ReadUInt64();
            if (size > HeaderLimit) throw new InvalidDataException("Invalid GGUF string.");
            if (size > (ulong)(length - input.Position)) throw new EndOfStreamException();
            if (keep && size <= (ulong)limit) return Encoding.UTF8.GetString(reader.ReadBytes((int)size));
            input.Seek((long)size, SeekOrigin.Current); return "";
        }
        object Number(uint type) => type switch
        {
            0 => reader.ReadByte(), 1 => reader.ReadSByte(), 2 => reader.ReadUInt16(), 3 => reader.ReadInt16(), 4 => reader.ReadUInt32(), 5 => reader.ReadInt32(),
            6 => reader.ReadSingle(), 7 => reader.ReadBoolean(), 10 => reader.ReadUInt64(), 11 => reader.ReadInt64(), 12 => reader.ReadDouble(),
            _ => throw new InvalidDataException("Invalid GGUF value.")
        };
        long? vocabulary = null; int numbers = 0, templates = 0;
        string Template() { var text = Text(true, Math.Min(TemplateLimit, TemplatesLimit - templates)); templates += text.Length; return text; }
        object Value(string key, uint type, bool keep)
        {
            Bound(); if (type == 8) return Text(keep);
            if (type != 9) return Number(type);
            var element = reader.ReadUInt32(); var items = reader.ReadUInt64();
            if (element == 9 || items > ArrayLimit) throw new InvalidDataException("Invalid GGUF array.");
            // The token list is skipped, but its length is the vocabulary (the logits part of the compute buffer).
            if (key == "tokenizer.ggml.tokens" && items is > 0 and <= 10_000_000) vocabulary = (long)items;
            if (element == 8) { for (ulong j = 0; j < items; j++) Text(false); return NotKept; }
            // A short list of numbers or flags (the KV heads of each layer, which layers are recurrent) is kept as numbers.
            if (keep && items <= 4096 && (int)items <= NumbersLimit - numbers)
            {
                var kept = new double[items]; numbers += kept.Length;
                for (int j = 0; j < kept.Length; j++) kept[j] = Number(element) is var item && item is bool flag ? flag ? 1 : 0 : Convert.ToDouble(item, System.Globalization.CultureInfo.InvariantCulture);
                return kept;
            }
            long size = element switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => throw new InvalidDataException("Invalid GGUF array.") } * (long)items;
            if (size > length - input.Position) throw new EndOfStreamException();
            input.Seek(size, SeekOrigin.Current); return NotKept;
        }
        string chatTemplate = ""; var named = new List<string>(); bool whole = false, cut = false; GgufTensors? list = null; GgufPlace? place = null;
        try
        {
            for (ulong i = 0; i < count; i++)
            {
                var key = Text(true); var type = reader.ReadUInt32();
                if (type == 8 && key == "tokenizer.chat_template") { chatTemplate = Template(); continue; }
                if (type == 8 && key.StartsWith("tokenizer.chat_template.", StringComparison.Ordinal)) { named.Add(Template()); continue; }
                bool keep = !key.StartsWith("tokenizer.", StringComparison.Ordinal);
                var value = Value(key, type, keep); if (keep) values[key] = value;
            }
            whole = true;
            long start = input.Position; var infos = new GgufTensor[tensors];
            for (int i = 0; i < infos.Length; i++)
            {
                var name = Text(true); var dimensions = reader.ReadUInt32(); if (dimensions > 8) throw new InvalidDataException("Invalid GGUF tensor.");
                double elements = 1; for (uint d = 0; d < dimensions; d++) elements *= reader.ReadUInt64();
                infos[i] = new(name, elements, reader.ReadUInt32(), reader.ReadUInt64());
            }
            Bound();
            long alignment = values.GetValueOrDefault("general.alignment") is uint and > 0 and var a ? a : 32;
            list = GgufTensors.From(infos, (input.Position + alignment - 1) / alignment * alignment, length);
            if (list != null) place = new(start, input.Position, infos.Length > 0 ? infos[0].Name : "", alignment);
        }
        catch (EndOfStreamException) { cut = true; }
        catch (Exception e) when ((whole || values.ContainsKey("general.architecture")) && e is InvalidDataException or OverflowException) { }
        var architecture = values.GetValueOrDefault("general.architecture") as string ?? "";
        long? Whole(string key) => values.GetValueOrDefault(key) is { } v and not string and not bool and not double[] && Convert.ToDouble(v) is var d && Math.Abs(d) < 9e18 ? Convert.ToInt64(v) : null;
        var pooling = Whole(architecture + ".pooling_type");
        return new(architecture, values.GetValueOrDefault("general.type") as string ?? "", values.GetValueOrDefault("general.name") as string ?? "",
            pooling is { } p ? (int)p : null, Whole(architecture + ".context_length"), values.GetValueOrDefault("adapter.type") as string ?? "")
        {
            Parameters = Whole("general.parameter_count") is > 0 and var n ? n : null, FileType = Whole("general.file_type") is { } kind ? FileTypeName(kind) : null,
            ChatTemplate = chatTemplate, AllTemplates = string.Join("\n", named.Prepend(chatTemplate).Where(t => t.Length > 0)),
            SeesImages = values.GetValueOrDefault("clip.has_vision_encoder") as bool?, HearsAudio = values.GetValueOrDefault("clip.has_audio_encoder") as bool?,
            Values = values, Vocabulary = vocabulary, Tensors = list, Place = place, CutOff = cut
        };
    }
    /// <summary>The list of tensors of another build of a model, from the part of its file around where <paramref name="like"/> has its
    /// own (docs/design/model-pages.md §4). The builds of one model name the same tensors, so the first name finds it, and it is
    /// whole when its last tensor ends where the file does. Null when it isn't there.</summary>
    /// <param name="length">How long the whole file is.</param>
    public static GgufTensors? ListIn(byte[] part, long at, GgufPlace like, long length)
    {
        if (like.First.Length == 0) return null;
        var name = Encoding.UTF8.GetBytes(like.First); var mark = new byte[8 + name.Length]; BitConverter.TryWriteBytes(mark, (ulong)name.Length); name.CopyTo(mark, 8);
        for (int from = 0; part.AsSpan(from).IndexOf(mark) is >= 0 and var found; from += found + 1)
        {
            var infos = new List<GgufTensor>(); int here = from + found; bool Room(int bytes) => here + bytes <= part.Length;
            while (infos.Count < TensorLimit && Room(8))
            {
                ulong size = BitConverter.ToUInt64(part, here); if (size is 0 or > 256 || !Room(12 + (int)size)) break;
                var text = Encoding.UTF8.GetString(part, here + 8, (int)size); here += 8 + (int)size; uint dimensions = BitConverter.ToUInt32(part, here); here += 4;
                if (dimensions > 8 || !Room((int)dimensions * 8 + 12)) break;
                double elements = 1; for (int d = 0; d < dimensions; d++, here += 8) elements *= BitConverter.ToUInt64(part, here);
                infos.Add(new(text, elements, BitConverter.ToUInt32(part, here), BitConverter.ToUInt64(part, here + 4))); here += 12;
                // Only the last tensor ends with the file, so the count, which stands at the file's start, isn't needed.
                long data = (at + here + like.Alignment - 1) / like.Alignment * like.Alignment;
                if (GgufTensors.End(infos[^1], data) is { } end && end <= length && length - end < like.Alignment) return infos[0].Offset == 0 ? GgufTensors.From([.. infos], data, length) : null;
            }
        }
        return null;
    }
    /// <summary>The files of a model: its own, or every part of a split one ("-00001-of-00003"). Null when a part is missing.</summary>
    public static string[]? Parts(string path)
    {
        var split = System.Text.RegularExpressions.Regex.Match(path, @"-00001-of-(\d{5})\.gguf$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!split.Success) return [path];
        var parts = Enumerable.Range(1, Math.Clamp(int.Parse(split.Groups[1].Value), 1, 99999)).Select(i => i == 1 ? path : $"{path[..split.Index]}-{i:00000}-of-{split.Groups[1].Value}.gguf").ToArray();
        return parts.All(File.Exists) ? parts : null;
    }
    /// <summary>The tensors of a model, from every part; null when a list can't be read.</summary>
    public static GgufTensors? AllTensors(string path) => Parts(path) is { } parts ? GgufTensors.Sum(parts.Select(p => TryRead(p)?.Tensors)) : null;
    /// <summary>What a file that was cut off says instead of what it can do; null when it is whole, or when nothing tells.</summary>
    public static string? Incomplete(string path)
    {
        if (Parts(path) is not { } parts) return null;
        var headers = parts.Select(TryRead).ToArray();
        if (headers.Any(h => h?.CutOff == true)) return "This file is incomplete. Download it again.";
        var lists = headers.Select(h => h?.Tensors).ToArray();
        if (!lists.Any(t => t is { } list && list.FileBytes < list.ExpectedBytes)) return null;
        var sizes = parts.Select((p, i) => (Here: lists[i]?.FileBytes ?? ModelMemory.FileBytes(p), Whole: Math.Max(lists[i]?.FileBytes ?? 0, lists[i]?.ExpectedBytes ?? ModelMemory.FileBytes(p)))).ToArray();
        string here = ModelsPage.Gb(sizes.Sum(s => (double)s.Here) / ModelsPage.GiB), full = ModelsPage.Gb(sizes.Sum(s => (double)s.Whole) / ModelsPage.GiB);
        // A few missing megabytes would read "17.6 of 17.6 GB".
        return here == full ? "This file is incomplete. Download it again." : $"This file is incomplete: {here[..^3]} of {full} is here. Download it again.";
    }
}

public readonly record struct GgufTensor(string Name, double Elements, uint Type, ulong Offset);
/// <summary>Where a file has its list of tensors, and what the first one is called.</summary>
public sealed record GgufPlace(long Start, long End, string First, long Alignment);

/// <summary>A model's tensors by where llama.cpp puts them: the tables that always stay in system memory, the layers, and
/// everything that goes with the output.</summary>
/// <param name="Host">token_embd, per_layer_token_embd, position_embd and token_types: read row by row on the processor.</param>
/// <param name="Tied">token_embd, when the file has no output table of its own: llama.cpp puts a copy on the chip.</param>
/// <param name="Layers">The bytes of each block.</param>
/// <param name="ExpectedBytes">Where the last tensor ends: a shorter file was cut off.</param>
public sealed record GgufTensors(double Host, double Embedding, bool HasOutput, double Rest, double[] Layers, long ExpectedBytes, long FileBytes)
{
    public double Tied => HasOutput ? 0 : Embedding;
    /// <summary>What goes on the graphics chip with every layer there.</summary>
    public double Card => Layers.Sum() + Rest + Tied;
    /// <summary>How many numbers all tensors hold together.</summary>
    public double Numbers { get; init; }
    /// <summary>The numbers in the layers that were squeezed after training, and the bytes they take.</summary>
    public double SqueezedNumbers { get; init; }
    public double SqueezedBytes { get; init; }
    /// <summary>The bytes of the experts in each block, the part of a layer that may stay in system memory by itself
    /// (docs/design/faster-replies.md §3); shorter than <see cref="Layers"/> when the last ones have none.</summary>
    public double[] Experts { get; init; } = [];
    /// <summary>The file holds prediction layers (".nextn." tensors), not only their number in the header.</summary>
    public bool Predicts { get; init; }
    /// <summary>The bits for each number in the layers; 0 when nothing tells (docs/design/repeating-replies.md §2).</summary>
    public double LayerBits => SqueezedNumbers > 0 ? SqueezedBytes * 8 / SqueezedNumbers : 0;

    /// <summary>The experts as the engine's own --n-cpu-moe picks them.</summary>
    static bool Expert(string name, int dot) => name.AsSpan(dot + 1) is var part && part.StartsWith("ffn_") && ExpertName.IsMatch(part);
    static readonly System.Text.RegularExpressions.Regex ExpertName = new("^ffn_(up|down|gate|gate_up)_(ch|)exps", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>ggml's types: values in a block and bytes for it. Only the last tensor of a file needs them.</summary>
    static (int Values, int Bytes)? Size(uint type) => type switch
    {
        0 => (1, 4), 1 => (1, 2), 2 => (32, 18), 3 => (32, 20), 6 => (32, 22), 7 => (32, 24), 8 => (32, 34), 9 => (32, 36), 10 => (256, 84), 11 => (256, 110), 12 => (256, 144),
        13 => (256, 176), 14 => (256, 210), 15 => (256, 292), 16 => (256, 66), 17 => (256, 74), 18 => (256, 98), 19 => (256, 50), 20 => (32, 18), 21 => (256, 110), 22 => (256, 82),
        23 => (256, 136), 24 => (1, 1), 25 => (1, 2), 26 => (1, 4), 27 => (1, 8), 28 => (1, 8), 29 => (256, 56), 30 => (1, 2), 34 => (256, 54), 35 => (256, 66), 39 => (32, 17),
        40 => (64, 36), 41 => (128, 18), 42 => (64, 18), 43 => (1, 1), _ => null
    };
    /// <summary>Where a tensor ends in the file; null for a type that isn't known.</summary>
    internal static long? End(GgufTensor t, long data) => t.Offset < long.MaxValue / 4 && Size(t.Type) is { } unit && t.Elements / unit.Values * unit.Bytes is var bytes && bytes < long.MaxValue / 4 ? data + (long)t.Offset + (long)bytes : null;
    /// <summary>A type weights are squeezed to. In a ternary or one-bit type a model is stored the way it was trained, and a
    /// type that isn't known says nothing.</summary>
    static bool Squeezes(uint type) => type is not (34 or 35 or 41 or 42) && Size(type) != null;
    /// <summary>Null when the offsets don't follow each other, which llama.cpp refuses too.</summary>
    internal static GgufTensors? From(GgufTensor[] tensors, long data, long file)
    {
        // The first part of a split model may hold only the metadata.
        if (tensors.Length == 0) return new(0, 0, false, 0, [], 0, file);
        double host = 0, embedding = 0, rest = 0, numbers = 0, squeezed = 0, squeezedBytes = 0; bool output = false, predicts = false; var layers = new List<double>(); var experts = new List<double>(); long expected = 0;
        for (int i = 0; i < tensors.Length; i++)
        {
            var (name, elements, type, offset) = tensors[i]; double bytes;
            if (i + 1 < tensors.Length) { if (tensors[i + 1].Offset < offset) return null; bytes = tensors[i + 1].Offset - offset; }
            else
            {
                if (offset > long.MaxValue / 4 || Size(type) is { } unit && !(elements * unit.Bytes / unit.Values < long.MaxValue / 4)) return null;
                bytes = Size(type) is { } known ? elements / known.Values * known.Bytes : Math.Max(0, file - data - (double)offset);
                expected = data + (long)offset + (Size(type) == null ? 1 : (long)bytes);
            }
            numbers += elements;
            if (name is "token_embd.weight" or "per_layer_token_embd.weight" or "position_embd.weight" or "token_types.weight") { host += bytes; if (name == "token_embd.weight") embedding = bytes; continue; }
            if (name.StartsWith("blk.", StringComparison.Ordinal) && name.IndexOf('.', 4) is > 4 and var dot && int.TryParse(name.AsSpan(4, dot - 4), out int layer) && layer is >= 0 and < 1000)
            {
                while (layers.Count <= layer) layers.Add(0);
                layers[layer] += bytes; predicts |= name.Contains(".nextn.", StringComparison.Ordinal);
                if (Expert(name, dot)) { while (experts.Count <= layer) experts.Add(0); experts[layer] += bytes; }
                if (Squeezes(type)) { squeezed += elements; squeezedBytes += bytes; }
                continue;
            }
            output |= name == "output.weight"; rest += bytes;
        }
        return new(host, embedding, output, rest, [.. layers], expected, file) { Numbers = numbers, SqueezedNumbers = squeezed, SqueezedBytes = squeezedBytes, Experts = [.. experts], Predicts = predicts };
    }
    /// <summary>The parts of a split model together; null when one of them is not known.</summary>
    public static GgufTensors? Sum(IEnumerable<GgufTensors?> parts)
    {
        GgufTensors? all = null; double[] Together(double[] a, double[] b) => [.. Enumerable.Range(0, Math.Max(a.Length, b.Length)).Select(i => a.ElementAtOrDefault(i) + b.ElementAtOrDefault(i))];
        foreach (var part in parts)
        {
            if (part == null) return null;
            if (all == null) { all = part; continue; }
            all = new(all.Host + part.Host, all.Embedding + part.Embedding, all.HasOutput || part.HasOutput, all.Rest + part.Rest, Together(all.Layers, part.Layers), all.ExpectedBytes + part.ExpectedBytes, all.FileBytes + part.FileBytes)
                { Numbers = all.Numbers + part.Numbers, SqueezedNumbers = all.SqueezedNumbers + part.SqueezedNumbers, SqueezedBytes = all.SqueezedBytes + part.SqueezedBytes,
                    Experts = Together(all.Experts, part.Experts), Predicts = all.Predicts || part.Predicts };
        }
        return all is { Layers.Length: > 0 } ? all : null;
    }
}
