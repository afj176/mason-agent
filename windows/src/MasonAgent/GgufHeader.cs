using System.Text;

namespace Mason;

/// <summary>Bounded GGUF metadata read: architecture, file type and role hints. Never reads tensor data.</summary>
public sealed record GgufHeader(string Architecture, string Type, string Name, int? Pooling, long? ContextLength, string AdapterType)
{
    /// <summary>general.parameter_count when the converter wrote it; null otherwise (never estimated).</summary>
    public long? Parameters { get; init; }
    /// <summary>tokenizer.chat_template, read only when asked for (it follows the tokenizer arrays); empty otherwise.</summary>
    public string ChatTemplate { get; init; } = "";
    const long HeaderLimit = 16 * 1024 * 1024;
    const int TemplateLimit = 256 * 1024;
    public static GgufHeader? TryRead(string path, bool template = false)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return Read(input, template);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) { return null; }
    }
    /// <param name="template">Also read tokenizer.chat_template: the read continues past the tokenizer arrays, still within
    /// the 16 MiB metadata bound; if that bound is reached first, the facts already read are returned without a template.</param>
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
            if (type == 9) { var element = reader.ReadUInt32(); var length = reader.ReadUInt64(); if (element == 9 || length > 1_000_000) throw new InvalidDataException("Invalid GGUF array."); if (element == 8) { for (ulong j = 0; j < length; j++) Text(false); return null; } var width = element switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => throw new InvalidDataException("Invalid GGUF array type.") }; input.Seek((long)length * width, SeekOrigin.Current); Bound(); return null; }
            object v = type switch { 0 => reader.ReadByte(), 1 => reader.ReadSByte(), 2 => reader.ReadUInt16(), 3 => reader.ReadInt16(), 4 => reader.ReadUInt32(), 5 => reader.ReadInt32(), 6 => reader.ReadSingle(), 7 => reader.ReadBoolean(), 10 => reader.ReadUInt64(), 11 => reader.ReadInt64(), 12 => reader.ReadDouble(), _ => throw new InvalidDataException("Invalid GGUF value type.") };
            Bound(); return v;
        }
        string chatTemplate = "";
        for (ulong i = 0; i < count; i++)
        {
            try
            {
                var key = Text(true); var type = reader.ReadUInt32();
                if (template && key == "tokenizer.chat_template" && type == 8) { chatTemplate = Text(true, TemplateLimit); break; }
                bool keep = key is "general.architecture" or "general.type" or "general.name" or "adapter.type" or "general.parameter_count" || key.EndsWith(".pooling_type", StringComparison.Ordinal) || key.EndsWith(".context_length", StringComparison.Ordinal);
                var value = Value(type, keep); if (keep && value != null) values[key] = value;
                // Everything the classifier needs precedes the tokenizer arrays in practice; stop once it is known.
                if (!template && values.ContainsKey("general.architecture") && key.StartsWith("tokenizer.", StringComparison.Ordinal)) break;
            }
            catch (Exception e) when (template && values.ContainsKey("general.architecture") && e is InvalidDataException or EndOfStreamException) { break; }
        }
        var architecture = values.GetValueOrDefault("general.architecture") as string ?? "";
        long? Number(string key) => values.GetValueOrDefault(key) is { } v and not string and not bool ? Convert.ToInt64(v) : null;
        var pooling = Number(architecture + ".pooling_type");
        return new(architecture, values.GetValueOrDefault("general.type") as string ?? "", values.GetValueOrDefault("general.name") as string ?? "",
            pooling is { } p ? (int)p : null, Number(architecture + ".context_length"), values.GetValueOrDefault("adapter.type") as string ?? "") { Parameters = Number("general.parameter_count") is > 0 and var n ? n : null, ChatTemplate = chatTemplate };
    }
}
