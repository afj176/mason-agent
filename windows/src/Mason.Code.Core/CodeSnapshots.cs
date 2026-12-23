using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

public sealed record SnapshotFile(string Path, long Size, long Written, string Hash)
{
    /// <summary>In a Git snapshot: HEAD's version of this file (its hash in the snapshot store), null when HEAD has none.</summary>
    public string? Base { get; init; }
    /// <summary>In a Git snapshot: the file is gone from the work tree.</summary>
    public bool Missing { get; init; }
}
/// <summary>A snapshot of the workspace. A Git snapshot (agent-loop.md §9) lists only the files that differ from HEAD; any
/// other file is as HEAD has it. Otherwise every file is listed.</summary>
public sealed record WorkspaceSnapshot(Guid Id, DateTimeOffset At, SnapshotFile[] Files, bool Truncated)
{
    public bool Git { get; init; }
    public string? Head { get; init; }
}
public sealed record SnapshotChange(string Path, string? From, string? To, bool Conflict);
public sealed record SnapshotRestore(int Restored, int Created, int Deleted, string[] Conflicts);

/// <summary>
/// Content-addressed workspace snapshots kept in the Mason profile, never in the project. A turn records one before it
/// starts and one when it ends, so undo covers files changed by commands and workflows as well as edit tools. Restoring
/// only touches a file whose current content still matches the snapshot it is leaving; anything changed since is a
/// conflict and is left alone.
/// </summary>
public static class CodeSnapshots
{
    public const int MaxFiles = 20_000;
    public const long MaxFileBytes = 16L << 20;
    const int KeepPerWorkspace = 200;

    static string Key(string workspace) => CodeProtocol.Hash(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)).ToLowerInvariant()))[..24];
    public static string Folder(string settingsRoot, string workspace) => Path.Combine(settingsRoot, "snapshots", Key(workspace));
    static string Manifest(string folder, Guid id) => Path.Combine(folder, "manifests", id.ToString("N") + ".json");
    static string Blob(string folder, string hash) => Path.Combine(folder, "objects", hash[..2], hash + ".gz");

    /// <summary>
    /// A file written this close to a capture can be written again without its write time changing (file times move
    /// in clock ticks), so a later capture must read it again rather than trust size and write time.
    /// </summary>
    internal static readonly long SettleTicks = TimeSpan.FromSeconds(2).Ticks;
    static long Settle => SettleTicks;

    /// <summary>Records the workspace. In a Git repository only the files git status lists are read (agent-loop.md §9);
    /// otherwise the folder is walked. Unchanged files (same size and write time as the last capture, written well before
    /// it) are not re-read.</summary>
    public static WorkspaceSnapshot Capture(string settingsRoot, string workspace, CancellationToken ct = default)
    {
        long started = DateTime.UtcNow.Ticks;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var folder = Folder(settingsRoot, root);
        Directory.CreateDirectory(Path.Combine(folder, "manifests"));
        if (CodeSnapshotGit.Capture(root, folder, (hash, bytes) => { Store(folder, hash, bytes); return hash; }, hash => hash.Length == 64 && File.Exists(Blob(folder, hash)), ct) is { } fromGit)
        {
            WriteJson(Manifest(folder, fromGit.Id), fromGit);
            Prune(folder);
            return fromGit;
        }
        var indexPath = Path.Combine(folder, "index.json");
        var index = ReadJson<Dictionary<string, SnapshotFile>>(indexPath) ?? new(StringComparer.OrdinalIgnoreCase);
        var files = new List<SnapshotFile>(); bool truncated = false;
        var pending = new Stack<string>(); pending.Push(root);
        // What the project's ignore files hide (build output, dependencies) is not snapshotted (harness-parity §1).
        var ignore = new CodeIgnore(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { continue; }
            foreach (var path in entries)
            {
                var name = Path.GetFileName(path);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (CodeWorkspace.Forbidden(name) || (attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (ignore.IgnoredHere(Path.GetRelativePath(root, path), (attributes & FileAttributes.Directory) != 0)) continue;
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                if (files.Count >= MaxFiles) { truncated = true; continue; }
                var info = new FileInfo(path);
                if (info.Length > MaxFileBytes) { truncated = true; continue; }
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                long written = info.LastWriteTimeUtc.Ticks;
                if (index.TryGetValue(relative, out var known) && known.Size == info.Length && known.Written == written && File.Exists(Blob(folder, known.Hash)))
                { files.Add(known); continue; }
                byte[] bytes;
                try { bytes = File.ReadAllBytes(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                var hash = CodeProtocol.Hash(bytes);
                Store(folder, hash, bytes);
                files.Add(new(relative, bytes.Length, written, hash));
            }
        }
        var snapshot = new WorkspaceSnapshot(Guid.NewGuid(), DateTimeOffset.UtcNow, files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray(), truncated);
        WriteJson(Manifest(folder, snapshot.Id), snapshot);
        // A file written within the settle window is marked so the next capture reads it again.
        WriteJson(indexPath, snapshot.Files.ToDictionary(f => f.Path, f => f.Written >= started - Settle ? f with { Written = -1 } : f, StringComparer.OrdinalIgnoreCase));
        Prune(folder);
        return snapshot;
    }

    public static WorkspaceSnapshot? Read(string settingsRoot, string workspace, Guid id) => ReadJson<WorkspaceSnapshot>(Manifest(Folder(settingsRoot, workspace), id));

    /// <summary>A file's content as a snapshot recorded it, by its hash.</summary>
    public static byte[] Content(string settingsRoot, string workspace, string hash) => Load(Folder(settingsRoot, workspace), hash);

    /// <summary>Files that differ between two snapshots, marked as conflicts when the file no longer matches <paramref name="from"/>.</summary>
    public static SnapshotChange[] Plan(string settingsRoot, string workspace, Guid from, Guid to)
    {
        var a = Read(settingsRoot, workspace, from) ?? throw new FileNotFoundException("The earlier workspace snapshot is no longer available.");
        var b = Read(settingsRoot, workspace, to) ?? throw new FileNotFoundException("The later workspace snapshot is no longer available.");
        var root = Path.GetFullPath(workspace);
        return Diff(a, b).Select(change =>
        {
            var full = Path.Combine(root, change.Path);
            string? current = File.Exists(full) ? CurrentHash(full) : null;
            return change with { Conflict = current != change.From && current != change.To };
        }).ToArray();
    }

    /// <summary>What differs between two snapshots, by content hash (null: no file). A Git snapshot leaves out files as HEAD has
    /// them, so a file only the other side lists takes that side's base. When the kinds differ (git init, or .git removed,
    /// between the two), a file only one side can speak for is taken as unchanged; the same rule as Linux and macOS.</summary>
    public static SnapshotChange[] Diff(WorkspaceSnapshot a, WorkspaceSnapshot b)
    {
        var left = a.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var right = b.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<SnapshotChange>();
        foreach (var path in left.Keys.Union(right.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            left.TryGetValue(path, out var x); right.TryGetValue(path, out var y);
            string? from, to;
            if (x != null) from = x.Missing ? null : x.Hash;
            else if (!a.Git) from = null;
            else if (b.Git) from = y!.Base;
            else continue;
            if (y != null) to = y.Missing ? null : y.Hash;
            else if (!b.Git) to = null;
            else if (a.Git) to = x!.Base;
            else continue;
            if (from == to) continue;
            changes.Add(new(path, from, to, false));
        }
        return changes.ToArray();
    }

    /// <summary>Moves the workspace from snapshot <paramref name="from"/> to snapshot <paramref name="to"/>, skipping conflicts.</summary>
    public static SnapshotRestore Restore(string settingsRoot, string workspace, Guid from, Guid to)
    {
        var folder = Folder(settingsRoot, workspace);
        var scope = new CodeWorkspace(workspace);
        int restored = 0, created = 0, deleted = 0; var conflicts = new List<string>();
        var ignore = new CodeIgnore(scope.Root);
        foreach (var change in Plan(settingsRoot, workspace, from, to))
        {
            if (change.Conflict) { conflicts.Add(change.Path); continue; }
            var full = scope.Resolve(change.Path);
            // A file the ignore rules now hide was never in the later snapshot because of them, not because it was removed.
            if (change.To == null && ignore.Ignored(change.Path, false)) continue;
            if (change.To == null) { if (File.Exists(full)) { File.Delete(full); deleted++; } continue; }
            var target = Load(folder, change.To);
            bool existed = File.Exists(full);
            if (existed && CurrentHash(full) == change.To) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var temp = full + ".mason-restore-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllBytes(temp, target);
            File.Move(temp, full, true);
            if (existed) restored++; else created++;
        }
        return new(restored, created, deleted, conflicts.ToArray());
    }

    static string CurrentHash(string path)
    {
        try { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    static void Store(string folder, string hash, byte[] bytes)
    {
        var path = Blob(folder, hash);
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var output = File.Create(temp))
        using (var zip = new GZipStream(output, CompressionLevel.Fastest)) zip.Write(bytes);
        try { File.Move(temp, path, false); } catch (IOException) when (File.Exists(path)) { File.Delete(temp); }
    }

    static byte[] Load(string folder, string hash)
    {
        var path = Blob(folder, hash);
        if (!File.Exists(path)) throw new FileNotFoundException("Snapshot content is missing for " + hash[..12] + ".");
        using var input = File.OpenRead(path); using var zip = new GZipStream(input, CompressionMode.Decompress); using var buffer = new MemoryStream();
        zip.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (CodeProtocol.Hash(bytes) != hash) throw new InvalidDataException("Snapshot content failed its hash check.");
        return bytes;
    }

    /// <summary>Keeps the newest manifests and removes content no remaining manifest refers to.</summary>
    static void Prune(string folder)
    {
        var manifests = new DirectoryInfo(Path.Combine(folder, "manifests")).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        if (manifests.Length <= KeepPerWorkspace) return;
        foreach (var old in manifests.Skip(KeepPerWorkspace)) old.Delete();
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kept in manifests.Take(KeepPerWorkspace))
            foreach (var file in ReadJson<WorkspaceSnapshot>(kept.FullName)?.Files ?? []) { live.Add(file.Hash); if (file.Base != null) live.Add(file.Base); }
        var objects = Path.Combine(folder, "objects");
        if (!Directory.Exists(objects)) return;
        foreach (var blob in Directory.EnumerateFiles(objects, "*.gz", SearchOption.AllDirectories))
            if (!live.Contains(Path.GetFileNameWithoutExtension(blob))) File.Delete(blob);
    }

    /// <summary>Removes every snapshot of a workspace that Mason itself removed (a discarded background run's worktree):
    /// nothing can be put back into a folder that is gone. Only that workspace's own store in the profile is touched.</summary>
    public static void Forget(string settingsRoot, string workspace)
    {
        try { var folder = Folder(settingsRoot, workspace); if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    sealed record Swap(Guid After, Guid From);
    /// <summary>Mason 2.x could run a project's tests on the code before a change by putting that code back in the
    /// project folder for the length of the run, noting the swap in a journal. If Mason stopped in the middle, the
    /// journal is still there: this puts the change back and removes the journal. Nothing writes one any more.</summary>
    public static void RecoverSwap(string settingsRoot, string workspace)
    {
        var path = Path.Combine(settingsRoot, "test-proof", Key(workspace) + ".json");
        if (!File.Exists(path)) return;
        Swap? swap = null;
        try { swap = JsonSerializer.Deserialize<Swap>(File.ReadAllText(path)); } catch (JsonException) { }
        if (swap != null) Restore(settingsRoot, workspace, swap.From, swap.After);
        File.Delete(path);
    }

    internal static T? ReadJsonFile<T>(string path) => ReadJson<T>(path);
    internal static void WriteJsonFile<T>(string path, T value) => WriteJson(path, value);
    static T? ReadJson<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default; }
        catch (JsonException) { return default; }
    }
    static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value));
        File.Move(temp, path, true);
    }
}
