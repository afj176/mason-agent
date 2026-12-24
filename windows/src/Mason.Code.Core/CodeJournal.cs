using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

// Serialize on the owning thread. Large immutable strings are encoded once, shared across
// pending revisions, and spliced back into the original JSON format when writing to disk.
internal sealed class CodeJournal
{
    /// <summary>The most a session's file holds. Every Mason refuses to read a larger one.</summary>
    public const int Limit = 24 * 1024 * 1024;
    readonly record struct Slice(int Offset, byte[] Content);
    readonly List<Slice> slices = [];
    // Serializer metadata is expensive. Each worker owns its converter, never a live session.
    [ThreadStatic] static JsonSerializerOptions? cached;
    [ThreadStatic] static List<Slice>? active;
    readonly byte[] skeleton;

    sealed class Strings : JsonConverter<string>
    {
        static readonly ConditionalWeakTable<string, byte[]> encoded = new();
        public static byte[] Literal(string value) => encoded.GetValue(value, static text => JsonSerializer.SerializeToUtf8Bytes(text));
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (value.Length < 4096) { writer.WriteStringValue(value); return; }
            var literal = Literal(value);
            writer.WriteStringValue("");
            // Offset just inside the quotes, including any separator and indentation.
            active!.Add(new(checked((int)(writer.BytesCommitted + writer.BytesPending - 1)), literal));
        }
        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WritePropertyName(value);
    }

    /// <summary>The session as its file will hold it: whole, or without its oldest pictures when it is too large.</summary>
    public static CodeJournal Of(CodeSession session, JsonSerializerOptions json)
    {
        var data = new CodeJournal(session, json);
        if (data.Size <= Limit) { CodeSavedPictures.Forget(session); return data; }
        if (Smaller(session, data.Size) is { } smaller) data = new CodeJournal(smaller, json);
        if (data.Size > Limit) throw new InvalidDataException("This session has grown past 24 MB, so the latest part of it is not saved. Start a new session.");
        return data;
    }
    /// <summary>The session itself, or without its oldest pictures when its file would be too large.</summary>
    public static CodeSession Fitting(CodeSession session, JsonSerializerOptions json) =>
        new CodeJournal(session, json).Size is var size && size > Limit && Smaller(session, size) is { } smaller ? smaller : session;
    static CodeSession? Smaller(CodeSession session, long size) => CodeSavedPictures.Without(session, size - Limit, static picture => Strings.Literal(picture).Length);
    long Size => skeleton.Length + slices.Sum(s => (long)s.Content.Length - 2);

    CodeJournal(CodeSession session, JsonSerializerOptions json)
    {
        cached ??= new JsonSerializerOptions(json) { Converters = { new Strings() } };
        var prior = active;
        active = slices;
        try { skeleton = JsonSerializer.SerializeToUtf8Bytes(session, cached); }
        finally { active = prior; }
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
