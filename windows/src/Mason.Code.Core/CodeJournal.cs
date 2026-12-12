using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

// Serialize on the owning thread. Large immutable strings are encoded once, shared across
// pending revisions, and spliced back into the original JSON format when writing to disk.
internal sealed class CodeJournal
{
    readonly record struct Slice(int Offset, byte[] Content);
    readonly List<Slice> slices = [];
    // Serializer metadata is expensive. Each worker owns its converter, never a live session.
    [ThreadStatic] static JsonSerializerOptions? cached;
    [ThreadStatic] static List<Slice>? active;
    readonly byte[] skeleton;

    sealed class Strings : JsonConverter<string>
    {
        static readonly ConditionalWeakTable<string, byte[]> encoded = new();
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (value.Length < 4096) { writer.WriteStringValue(value); return; }
            var literal = encoded.GetValue(value, static text => JsonSerializer.SerializeToUtf8Bytes(text));
            writer.WriteStringValue("");
            // Offset just inside the quotes, including any separator and indentation.
            active!.Add(new(checked((int)(writer.BytesCommitted + writer.BytesPending - 1)), literal));
        }
        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WritePropertyName(value);
    }

    public CodeJournal(CodeSession session, JsonSerializerOptions json)
    {
        cached ??= new JsonSerializerOptions(json) { Converters = { new Strings() } };
        var prior = active;
        active = slices;
        try { skeleton = JsonSerializer.SerializeToUtf8Bytes(session, cached); }
        finally { active = prior; }
        if (skeleton.Length + slices.Sum(s => (long)s.Content.Length - 2) > 24 * 1024 * 1024)
            throw new InvalidDataException("Session storage exceeds 24 MiB. Start a new session. The previous snapshot is retained.");
    }

    public void Write(Stream file)
    {
        int start = 0;
        foreach (var slice in slices)
        {
            file.Write(skeleton.AsSpan(start, slice.Offset - start));
            file.Write(slice.Content.AsSpan(1, slice.Content.Length - 2));
            start = slice.Offset;
        }
        file.Write(skeleton.AsSpan(start));
    }
}
