using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>One sidebar row: what the session list needs without reading the session itself (harness-speed §9).</summary>
public sealed record CodeSessionSummary(Guid Id, string Title, string State, DateTimeOffset Updated, string Workspace)
{
    /// <summary>The folder the session is listed under (<see cref="CodeStore.Home"/>). Null in an index written before
    /// it was kept; such an index is not used to open the store lazily.</summary>
    public string? Home { get; init; }
    /// <summary>The model the session last used.</summary>
    public Guid? Model { get; init; }
    /// <summary>The session has at least one message (the CLI's /resume lists only these).</summary>
    public bool Talked { get; init; }
    /// <summary>The open question or access request (asks.md): <see cref="CodeAsk.QuestionKind"/>, <see cref="CodeAsk.AccessKind"/> or null.</summary>
    public string? Ask { get; init; }
    /// <summary>The run left changes nobody kept or undid yet, in a session whose changes are reviewed (the sidebar dot).</summary>
    public bool Review { get; init; }
    public Guid? BackgroundTask { get; init; }
    public bool BackgroundSettled { get; init; }
    /// <summary>The run is working here or in the background.</summary>
    [JsonIgnore] public bool Running => State is "Running" or "Awaiting review" || BackgroundTask != null && !BackgroundSettled;
    /// <summary>The folder it is listed under, for an index row from before <see cref="Home"/> was kept too.</summary>
    [JsonIgnore] public string ListedUnder => Home is { Length: > 0 } home ? home : Workspace;
}

[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(List<CodeSessionSummary>))]
internal sealed partial class CodeSessionIndexJson : JsonSerializerContext;

/// <summary>The session index: a small file next to the sessions folder with one summary per session, kept by the
/// store as sessions are saved and deleted. A sidebar or the CLI lists sessions from it and loads a full session only
/// when it is opened (<see cref="CodeStore.Find"/>); a store opened lazily reads nothing else at start.</summary>
public sealed partial class CodeStore
{
    public const string IndexFile = "code-sessions.index.json";
    readonly Dictionary<Guid, CodeSessionSummary> index = [];
    readonly object indexLock = new();

    CodeSessionSummary Summary(CodeSession session)
    {
        // CodeChangesSettings.ModeOf, with the computer default read at most once a second for a whole list.
        bool review = CodeChangeDecisions.ToGo(session) > 0 && (session.Permission == CodePermission.ReviewEdits ||
            (session.ChangesMode is CodeChangesSettings.Review or CodeChangesSettings.Keep ? session.ChangesMode : DefaultChangesMode()) != CodeChangesSettings.Keep);
        return new(session.Id, session.Title, session.State, session.Updated, session.Workspace)
        {
            Home = Home(session), Model = session.Model, Talked = session.Turns.Count > 0, Ask = session.Ask?.Kind, Review = review,
            BackgroundTask = session.BackgroundTask, BackgroundSettled = session.BackgroundSettled,
        };
    }

    (long At, string Mode) changesDefault = (long.MinValue, "");
    string DefaultChangesMode()
    {
        long now = Environment.TickCount64;
        var cached = changesDefault;
        if (now - cached.At < 1000) return cached.Mode;
        string mode;
        try { mode = CodeChangesSettings.Read(SettingsRoot).Mode; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { mode = CodeChangesSettings.Review; }
        changesDefault = (now, mode);
        return mode;
    }

    /// <summary>Every session's row, newest first, without loading any session that is not open yet. Loaded sessions are
    /// summarised as they are now.</summary>
    public IReadOnlyList<CodeSessionSummary> Summaries
    {
        get
        {
            Dictionary<Guid, CodeSessionSummary> rows;
            lock (indexLock) rows = new(index);
            foreach (var session in LoadedSessions()) rows[session.Id] = Summary(session);
            return rows.Values.OrderByDescending(r => r.Updated).ToArray();
        }
    }
    /// <summary>One session's row, or null when there is no such session.</summary>
    public CodeSessionSummary? SummaryOf(Guid id)
    {
        if (Loaded(id) is { } session) return Summary(session);
        lock (indexLock) return index.GetValueOrDefault(id);
    }
    /// <summary>The row the index holds for a session, as last saved; safe to read from any thread.</summary>
    public CodeSessionSummary? IndexRow(Guid id) { lock (indexLock) return index.GetValueOrDefault(id); }
    /// <summary>The rows of one project's sessions, newest first.</summary>
    public IReadOnlyList<CodeSessionSummary> SummariesFor(Guid projectId)
    {
        var project = RequireProject(projectId);
        return Summaries.Where(r => SameProject(r.ListedUnder, project.Workspace)).ToArray();
    }

    /// <summary>The rows mason lists for a folder, and finds by their number: its sessions with a request and the one in use,
    /// newest first, and the runs it started in the background, wherever they work.</summary>
    public IReadOnlyList<CodeSessionSummary> Numbered(string folder, Guid current) =>
        Summaries.Where(r => SameProject(r.ListedUnder, folder) && (r.Talked || r.Id == current)).Take(20).ToArray();

    /// <summary>The summaries, newest first, or null when there is no index or it no longer matches the sessions on
    /// disk (a session added or removed by an older Mason, or one that can't be read); the caller then opens the store.
    /// Without <paramref name="whole"/>, the summaries there are.</summary>
    public static IReadOnlyList<CodeSessionSummary>? ReadIndex(string root, bool whole = true)
    {
        var full = Path.GetFullPath(root);
        var file = Path.Combine(full, IndexFile);
        try
        {
            // It may be another terminal's, which saves it as it works.
            if (CodeSavedFile.Text(file) is not { } text) return null;
            var rows = JsonSerializer.Deserialize(text, CodeSessionIndexJson.Default.ListCodeSessionSummary);
            if (rows == null || rows.Any(row => row?.Title == null)) return null;
            if (!whole) return rows.OrderByDescending(r => r.Updated).ToArray();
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
            if (!force && index.TryGetValue(session.Id, out var known) && known with { Updated = row.Updated } == row && (row.Updated - known.Updated).TotalSeconds < 30) return;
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
    void IndexAll() { var rows = LoadedSessions().Select(Summary).ToArray(); lock (indexLock) { index.Clear(); foreach (var row in rows) index[row.Id] = row; WriteIndex(); } }
    /// <summary>Writes every loaded session's current row, so the next lazy open finds an index newer than the sessions.</summary>
    void RefreshIndex() { var rows = LoadedSessions().Select(Summary).ToArray(); lock (indexLock) { foreach (var row in rows) index[row.Id] = row; WriteIndex(); } }
}
