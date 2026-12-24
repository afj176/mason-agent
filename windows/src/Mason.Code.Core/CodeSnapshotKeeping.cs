using System.Collections.Concurrent;
using System.Text;

namespace Mason.Code;

/// <summary>
/// What stays in a project's snapshot store (docs/design/review-fixes.md §2). The two snapshots of a request are its undo
/// point, and the newest of those are kept. One taken around a command is compared at once and never saved, so a run with
/// many commands pushes no undo point out.
/// </summary>
public static partial class CodeSnapshots
{
    const int KeepPerWorkspace = 200;
    /// <summary>How many more there may be before the oldest go: finding out which contents are still needed means reading them all.</summary>
    const int BeforeCleaning = 20;
    /// <summary>A longer list of files that were left out is stored once, for all the snapshots it is the same in.</summary>
    const int LongList = 50;
    /// <summary>Content this young may belong to a snapshot or a commit that is still being made.</summary>
    static readonly TimeSpan Young = TimeSpan.FromDays(1);

    static readonly ConcurrentDictionary<Guid, bool> held = new();
    static readonly ConcurrentDictionary<string, bool> cleaning = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The last clean-up that was started.</summary>
    internal static Task Cleaning { get; private set; } = Task.CompletedTask;

    /// <summary>While a request runs, its undo point stays however many others follow it.</summary>
    internal static void Hold(Guid id) => held[id] = true;
    /// <summary>The request has ended, and its undo point counts as taken now.</summary>
    internal static void LetGo(string settingsRoot, string workspace, Guid id)
    {
        held.TryRemove(id, out _);
        var path = Manifest(Folder(settingsRoot, workspace), id);
        try { if (File.Exists(path)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Saves a snapshot for later.</summary>
    internal static void Keep(string settingsRoot, string workspace, WorkspaceSnapshot snapshot) => Keep(Folder(settingsRoot, workspace), snapshot);
    static void Keep(string folder, WorkspaceSnapshot snapshot) { WriteManifest(folder, snapshot); Prune(folder); }

    static void WriteManifest(string folder, WorkspaceSnapshot snapshot)
    {
        if (snapshot.LeftOut is { Length: > LongList } names)
        {
            var bytes = Encoding.UTF8.GetBytes(string.Join('\0', names)); var hash = CodeProtocol.Hash(bytes);
            Store(folder, hash, bytes);
            snapshot = snapshot with { LeftOut = null, LeftOutIn = hash };
        }
        WriteJson(Manifest(folder, snapshot.Id), snapshot);
    }

    public static WorkspaceSnapshot? Read(string settingsRoot, string workspace, Guid id)
    {
        var folder = Folder(settingsRoot, workspace);
        var snapshot = ReadJson<WorkspaceSnapshot>(Manifest(folder, id));
        if (snapshot?.LeftOutIn is not { } list) return snapshot;
        // Without its list a snapshot is like one that noted nothing.
        string[]? names = null;
        try { names = Encoding.UTF8.GetString(Load(folder, list)).Split('\0'); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        return snapshot with { LeftOut = names, LeftOutIn = null };
    }

    /// <summary>Keeps the newest snapshots. Content none of them refers to goes when some of them went, or once a day, and
    /// nobody waits for that.</summary>
    static void Prune(string folder)
    {
        var manifests = new DirectoryInfo(Path.Combine(folder, "manifests")).GetFiles("*.json");
        var cleaned = new FileInfo(Path.Combine(folder, "cleaned"));
        if (manifests.Length > KeepPerWorkspace + BeforeCleaning)
        {
            foreach (var old in manifests.OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepPerWorkspace))
                if (!Guid.TryParse(Path.GetFileNameWithoutExtension(old.Name), out var id) || !held.ContainsKey(id))
                    try { old.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        else if (!cleaned.Exists) { File.WriteAllText(cleaned.FullName, ""); return; }
        else if (cleaned.LastWriteTimeUtc > DateTime.UtcNow - Young) return;
        if (!cleaning.TryAdd(folder, true)) return;
        Cleaning = Task.Run(() =>
        {
            try { Clean(folder); File.WriteAllText(cleaned.FullName, ""); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* The next time. */ }
            finally { cleaning.TryRemove(folder, out _); }
        });
    }

    static void Clean(string folder)
    {
        var objects = new DirectoryInfo(Path.Combine(folder, "objects"));
        if (!objects.Exists) return;
        var live = new HashSet<string>(StringComparer.Ordinal);
        void Needs(IEnumerable<SnapshotFile>? files) { foreach (var file in files ?? []) { live.Add(file.Hash); if (file.Base != null) live.Add(file.Base); } }
        foreach (var manifest in Directory.GetFiles(Path.Combine(folder, "manifests"), "*.json"))
        {
            var snapshot = ReadJson<WorkspaceSnapshot>(manifest);
            Needs(snapshot?.Files); if (snapshot?.LeftOutIn is { } list) live.Add(list);
        }
        // What the last snapshot read is not read again by the next one.
        Needs(ReadJson<Dictionary<string, SnapshotFile>>(Path.Combine(folder, "index.json"))?.Values); Needs(CodeSnapshotGit.Remembered(folder));
        var limit = DateTime.UtcNow - Young;
        foreach (var blob in objects.EnumerateFiles("*.gz", SearchOption.AllDirectories))
        {
            if (live.Contains(Path.GetFileNameWithoutExtension(blob.Name)) || blob.LastWriteTimeUtc > limit) continue;
            // A snapshot taken meanwhile may need it again.
            blob.Refresh();
            if (blob.Exists && blob.LastWriteTimeUtc <= limit) try { blob.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
