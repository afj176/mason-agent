using System.Text;

namespace Mason;

/// <summary>Bounded GGUF metadata read: architecture, file type and role hints. Never reads tensor data.</summary>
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
    /// <summary>tokenizer.chat_template, read only when asked for (it follows the tokenizer arrays); empty otherwise.</summary>
    public string ChatTemplate { get; init; } = "";
    /// <summary>Every chat template in the file, the named ones ("tokenizer.chat_template.tool_use") after the default: what
    /// any of them can do, the model can.</summary>
    public string AllTemplates { get; init; } = "";
    /// <summary>What a companion file (mmproj) reads: clip.has_vision_encoder and clip.has_audio_encoder; null when absent.</summary>
    public bool? SeesImages { get; init; }
    public bool? HearsAudio { get; init; }
    // Tokenizer lists alone can take tens of megabytes (NemoChonk's header is 19 MB), so the bounds only stop a broken file.
    internal const long HeaderLimit = 256 * 1024 * 1024;
    internal const ulong ArrayLimit = 16_777_216;
    const int TemplateLimit = 1024 * 1024;
    public static GgufHeader? TryRead(string path, bool template = false)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return Read(input, template);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) { return null; }
    }
    /// <param name="template">Also read the chat templates: the read continues past the tokenizer arrays. When something later
    /// in the header can't be read, the facts found before it are returned.</param>
    public static GgufHeader Read(Stream input, bool template = false)
    {
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        // The length is read once: asking a FileStream for it is a system call, and the tokenizer arrays hold 100,000s of strings.
        long length = input.Length;
        if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() is not (2 or 3)) throw new InvalidDataException("Not a GGUF v2/v3 file.");
        reader.ReadUInt64(); var count = reader.ReadUInt64();
        if (count > 100_000) throw new InvalidDataException("Too many GGUF metadata entries.");
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        void Bound() { if (input.Position > HeaderLimit || input.Position > length) throw new InvalidDataException("GGUF metadata exceeds the supported size."); }
        string Text(bool keep, int limit = 1024)
        {
            Bound(); var size = reader.ReadUInt64();
            if (size > (ulong)Math.Min(HeaderLimit, length - input.Position)) throw new InvalidDataException("Invalid GGUF string.");
            if (keep && size <= (ulong)limit) return Encoding.UTF8.GetString(reader.ReadBytes((int)size));
            input.Seek((long)size, SeekOrigin.Current); Bound(); return "";
        }
        object? Value(uint type, bool keep)
        {
            Bound(); if (type == 8) return Text(keep);
            if (type == 9) { var element = reader.ReadUInt32(); var length = reader.ReadUInt64(); if (element == 9 || length > ArrayLimit) throw new InvalidDataException("Invalid GGUF array."); if (element == 8) { for (ulong j = 0; j < length; j++) Text(false); return null; } var width = element switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => throw new InvalidDataException("Invalid GGUF array type.") }; input.Seek((long)length * width, SeekOrigin.Current); Bound(); return null; }
            object v = type switch { 0 => reader.ReadByte(), 1 => reader.ReadSByte(), 2 => reader.ReadUInt16(), 3 => reader.ReadInt16(), 4 => reader.ReadUInt32(), 5 => reader.ReadInt32(), 6 => reader.ReadSingle(), 7 => reader.ReadBoolean(), 10 => reader.ReadUInt64(), 11 => reader.ReadInt64(), 12 => reader.ReadDouble(), _ => throw new InvalidDataException("Invalid GGUF value type.") };
            Bound(); return v;
        }
        string chatTemplate = ""; var named = new List<string>();
        for (ulong i = 0; i < count; i++)
        {
            try
            {
                var key = Text(true); var type = reader.ReadUInt32();
                if (template && type == 8 && key == "tokenizer.chat_template") { chatTemplate = Text(true, TemplateLimit); continue; }
                if (template && type == 8 && key.StartsWith("tokenizer.chat_template.", StringComparison.Ordinal)) { named.Add(Text(true, TemplateLimit)); continue; }
                bool keep = key is "clip.has_vision_encoder" or "clip.has_audio_encoder" or "general.architecture" or "general.type" or "general.name" or "adapter.type" or "general.parameter_count" or "general.file_type" || key.EndsWith(".pooling_type", StringComparison.Ordinal) || key.EndsWith(".context_length", StringComparison.Ordinal);
                var value = Value(type, keep); if (keep && value != null) values[key] = value;
                // Everything the classifier needs precedes the tokenizer arrays in practice; stop once it is known.
                if (!template && values.ContainsKey("general.architecture") && key.StartsWith("tokenizer.", StringComparison.Ordinal)) break;
            }
            catch (Exception e) when (values.ContainsKey("general.architecture") && e is InvalidDataException or EndOfStreamException) { break; }
        }
        var architecture = values.GetValueOrDefault("general.architecture") as string ?? "";
        long? Number(string key) => values.GetValueOrDefault(key) is { } v and not string and not bool ? Convert.ToInt64(v) : null;
        var pooling = Number(architecture + ".pooling_type");
        return new(architecture, values.GetValueOrDefault("general.type") as string ?? "", values.GetValueOrDefault("general.name") as string ?? "",
            pooling is { } p ? (int)p : null, Number(architecture + ".context_length"), values.GetValueOrDefault("adapter.type") as string ?? "") { Parameters = Number("general.parameter_count") is > 0 and var n ? n : null, FileType = Number("general.file_type") is { } ft ? FileTypeName(ft) : null, ChatTemplate = chatTemplate,
            AllTemplates = string.Join("\n", named.Prepend(chatTemplate).Where(t => t.Length > 0)), SeesImages = values.GetValueOrDefault("clip.has_vision_encoder") as bool?, HearsAudio = values.GetValueOrDefault("clip.has_audio_encoder") as bool? };
    }
}
