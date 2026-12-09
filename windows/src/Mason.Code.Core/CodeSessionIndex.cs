using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>One sidebar row: what the session list needs without reading the session itself (harness-speed §9).</summary>
public sealed record CodeSessionSummary(Guid Id, string Title, string State, DateTimeOffset Updated, string Workspace);

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(List<CodeSessionSummary>))]
internal sealed partial class CodeSessionIndexJson : JsonSerializerContext;

/// <summary>The session index: a small file next to the sessions folder with one summary per session, kept by the
/// store as sessions are saved and deleted. A sidebar or the CLI lists sessions from it and loads a full session only
/// when it is opened; the store itself still loads every session when it opens.</summary>
public sealed partial class CodeStore
{
    public const string IndexFile = "code-sessions.index.json";
    readonly Dictionary<Guid, CodeSessionSummary> index = [];
    readonly object indexLock = new();

    static CodeSessionSummary Summary(CodeSession session) => new(session.Id, session.Title, session.State, session.Updated, session.Workspace);

    /// <summary>The summaries, newest first, or null when there is no index or it no longer matches the sessions on
    /// disk (a session added or removed by an older Mason); the caller then lists sessions the slow way.</summary>
    public static IReadOnlyList<CodeSessionSummary>? ReadIndex(string root)
    {
        var full = Path.GetFullPath(root);
        var file = Path.Combine(full, IndexFile);
        try
        {
            if (!File.Exists(file)) return null;
            var rows = JsonSerializer.Deserialize(File.ReadAllBytes(file), CodeSessionIndexJson.Default.ListCodeSessionSummary);
            if (rows == null) return null;
            var folder = Path.Combine(full, "code-sessions");
            int onDisk = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json").Count() : 0;
            return onDisk == rows.Count ? rows.OrderByDescending(r => r.Updated).ToArray() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Records a session's summary; written when its title, state or folder changed, or it is 30 s newer.</summary>
    void Index(CodeSession session, bool force = false)
    {
        var row = Summary(session);
        lock (indexLock)
        {
            if (!force && index.TryGetValue(session.Id, out var known) && known.Title == row.Title && known.State == row.State &&
                known.Workspace == row.Workspace && (row.Updated - known.Updated).TotalSeconds < 30) return;
            index[session.Id] = row;
            WriteIndex();
        }
    }
    void Unindex(Guid id) { lock (indexLock) { if (index.Remove(id)) WriteIndex(); } }
    void WriteIndex()
    {
        try { WriteSnapshot(Path.Combine(Root, IndexFile), JsonSerializer.SerializeToUtf8Bytes(index.Values.ToList(), CodeSessionIndexJson.Default.ListCodeSessionSummary), durable: false); }
        // The index is a convenience: a failed write leaves readers on the full load.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    void IndexAll() { lock (indexLock) { index.Clear(); foreach (var s in Sessions) index[s.Id] = Summary(s); WriteIndex(); } }
}
