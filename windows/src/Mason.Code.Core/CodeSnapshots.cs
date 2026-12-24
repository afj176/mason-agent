using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

public sealed record SnapshotFile(string Path, long Size, long Written, string Hash)
{
    /// <summary>In a Git snapshot: HEAD's version of this file (its hash in the snapshot store), null when HEAD has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Base { get; init; }
    /// <summary>In a Git snapshot: the file is gone from the work tree.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Missing { get; init; }
    /// <summary>HEAD has this file, but its version there can't be read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool BaseLost { get; init; }
    /// <summary>Git's name for this version, when the store leaves the content to the repository.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Blob { get; init; }
}
/// <summary>A snapshot of the workspace. A Git snapshot (agent-loop.md §9) lists only the files that differ from HEAD; any
/// other file is as HEAD has it. Otherwise every file is listed.</summary>
public sealed record WorkspaceSnapshot(Guid Id, DateTimeOffset At, SnapshotFile[] Files, bool Truncated)
{
    public bool Git { get; init; }
    public string? Head { get; init; }
    /// <summary>What was on disk and is not listed (docs/design/review-fixes.md §2): what the ignore rules hide, files over
    /// the size limit, links, nested repositories and files that could not be read. A folder ends in "/" and stands for
    /// all it holds. Null in a snapshot an earlier version took: it noted nothing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? LeftOut { get; init; }
    /// <summary>In the saved list only: where the store keeps <see cref="LeftOut"/> when it is long.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LeftOutIn { get; init; }
    /// <summary>The list was cut off at the file limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Stopped { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? Began { get; init; }
    /// <summary>The commits this list was completed for (§3): every file that differs between its own commit and one of
    /// these is listed, or named in <see cref="Lost"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Compared { get; init; }
    /// <summary>Files whose version at this snapshot can't be read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Lost { get; init; }
    /// <summary>In the first snapshot of a request that has ended (<see cref="CodeUserSaves"/>): files that are listed as the user saved
    /// them while it worked.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Saved { get; init; }
    /// <summary>In the same: files the user changed after the request had, so what it did to them stays and is named.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Stays { get; init; }
}
public sealed record SnapshotChange(string Path, string? From, string? To, bool Conflict)
{
    /// <summary>The version on this side can't be read any more, so the file is left alone and named.</summary>
    public bool FromLost { get; init; }
    public bool ToLost { get; init; }
    /// <summary>The version on this side came from a commit, so its line endings may not be the folder's.</summary>
    internal bool FromCommit { get; init; }
    internal bool ToCommit { get; init; }
    /// <summary>The folder already has the version this change leads to.</summary>
    internal bool There { get; init; }
    /// <summary>The file is written, or removed. After several steps that can be true of one that is named as well: a later request's
    /// change in it goes back, to the version the user made before that.</summary>
    internal bool Moves { get; init; }
    /// <summary>The version it leads to is the one the user saved during the run.</summary>
    internal bool Saved { get; init; }
    public bool Lost => (FromLost || ToLost) && !There;
}
public sealed record SnapshotRestore(int Restored, int Created, int Deleted, string[] Conflicts)
{
    /// <summary>Files that could not be put back, each with the reason in words.</summary>
    public (string Path, string Why)[] NotPutBack { get; init; } = [];
    /// <summary>Every file that was written or removed.</summary>
    internal string[] Moved { get; init; } = [];
    /// <summary>The ones that went back to the version the user saved during the run (docs/design/review-fixes.md §2).</summary>
    public string[] Saved { get; init; } = [];
    /// <summary>"a.txt went back to the version you saved during the run.", or nothing.</summary>
    public string SavedWords => SavedIn(Saved);
    /// <summary>"Left as they are because they changed since: a.txt.", or nothing.</summary>
    public string LeftWords => Conflicts.Length == 0 ? "" : "Left as they are because they changed since: " + CodeTurnRewind.Names(Conflicts) + ".";
    internal static string SavedIn(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return "";
        if (files.Count == 1) return files[0] + " went back to the version you saved during the run.";
        int named = files.Count > 3 ? 3 : files.Count - 1;
        return string.Join(", ", files.Take(named)) + " and " + (files.Count > 3 ? files.Count - 3 + " more" : files[^1]) + " went back to the versions you saved during the run.";
    }
    public const string VersionGone = "its version can't be read from Git";
    /// <summary>"a.txt (its version can't be read from Git), b.txt (…)", or nothing.</summary>
    public string NotPutBackWords => string.Join(", ", NotPutBack.Take(5).Select(f => f.Path + " (" + f.Why + ")")) + (NotPutBack.Length > 5 ? " and " + (NotPutBack.Length - 5) + " more" : "");
}

/// <summary>
/// Content-addressed workspace snapshots kept in the Mason profile, never in the project. A turn records one before it
/// starts and one when it ends, so undo covers files changed by commands and workflows as well as edit tools. Restoring
/// only touches a file whose current content still matches the snapshot it is leaving; anything changed since is a
/// conflict and is left alone.
/// </summary>
public static partial class CodeSnapshots
{
    public const int MaxFiles = 20_000;
    public const long MaxFileBytes = 16L << 20;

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
    /// it) are not re-read. Without <paramref name="keep"/> it is for this moment only: the contents are stored, the list is not.</summary>
    public static WorkspaceSnapshot Capture(string settingsRoot, string workspace, CancellationToken ct = default, bool keep = true)
    {
        var began = DateTimeOffset.UtcNow;
        long started = began.UtcTicks;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var folder = Folder(settingsRoot, root);
        Directory.CreateDirectory(Path.Combine(folder, "manifests"));
        if (CodeSnapshotGit.Capture(root, folder, bytes => { var hash = CodeProtocol.Hash(bytes); Store(folder, hash, bytes); return hash; }, hash => Has(folder, hash), ct) is { } fromGit)
        {
            if (keep) Keep(folder, fromGit);
            return fromGit;
        }
        var indexPath = Path.Combine(folder, "index.json");
        var index = ReadJson<Dictionary<string, SnapshotFile>>(indexPath) ?? new(StringComparer.OrdinalIgnoreCase);
        var files = new List<SnapshotFile>(); var leftOut = new List<string>(); bool truncated = false, stopped = false;
        var pending = new Stack<string>(); pending.Push(root);
        // What the project's ignore files hide (build output, dependencies) is not snapshotted (harness-parity §1).
        var ignore = new CodeIgnore(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Leave(directory, true); continue; }
            foreach (var path in entries)
            {
                var name = Path.GetFileName(path);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (CodeWorkspace.Forbidden(name)) continue;
                bool isFolder = (attributes & FileAttributes.Directory) != 0;
                if ((attributes & FileAttributes.ReparsePoint) != 0) { Leave(path, isFolder); continue; }
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (ignore.IgnoredHere(relative, isFolder)) { leftOut.Add(isFolder ? relative + "/" : relative); continue; }
                if (isFolder) { pending.Push(path); continue; }
                if (files.Count >= MaxFiles) { truncated = stopped = true; continue; }
                var info = new FileInfo(path);
                if (info.Length > MaxFileBytes) { truncated = true; leftOut.Add(relative); continue; }
                long written = info.LastWriteTimeUtc.Ticks;
                if (index.TryGetValue(relative, out var known) && known.Size == info.Length && known.Written == written && File.Exists(Blob(folder, known.Hash)))
                { files.Add(known); continue; }
                byte[] bytes;
                try { bytes = File.ReadAllBytes(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { leftOut.Add(relative); continue; }
                var hash = CodeProtocol.Hash(bytes);
                Store(folder, hash, bytes);
                files.Add(new(relative, bytes.Length, written, hash));
            }
        }
        var snapshot = new WorkspaceSnapshot(Guid.NewGuid(), DateTimeOffset.UtcNow, Listed(files), truncated) { Began = began, LeftOut = leftOut.ToArray(), Stopped = stopped };
        // A file written within the settle window is marked so the next capture reads it again.
        WriteJson(indexPath, snapshot.Files.ToDictionary(f => f.Path, f => f.Written >= started - Settle ? f with { Written = -1 } : f, StringComparer.OrdinalIgnoreCase));
        if (keep) Keep(folder, snapshot);
        return snapshot;

        void Leave(string path, bool isFolder) { if (path != root) leftOut.Add(Path.GetRelativePath(root, path).Replace('\\', '/') + (isFolder ? "/" : "")); }
    }

    /// <summary>The list as a snapshot keeps it: in path order and each file once. Git has two records for a file whose
    /// name only changed its letter case, and here that is one file.</summary>
    internal static SnapshotFile[] Listed(IEnumerable<SnapshotFile> files)
    {
        var sorted = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = sorted.Count - 1; i > 0; i--)
        {
            var (first, second) = (sorted[i - 1], sorted[i]);
            if (!first.Path.Equals(second.Path, StringComparison.OrdinalIgnoreCase)) continue;
            sorted[i - 1] = (second.Missing || first.Base == null && !first.Missing ? first : second) with { Base = first.Base ?? second.Base, BaseLost = first.BaseLost || second.BaseLost };
            sorted.RemoveAt(i);
        }
        return sorted.ToArray();
    }

    /// <summary>A file's content as a snapshot recorded it, by its hash.</summary>
    public static byte[] Content(string settingsRoot, string workspace, string hash) => Load(Folder(settingsRoot, workspace), hash);

    /// <summary>Moves the workspace from snapshot <paramref name="from"/> to snapshot <paramref name="to"/>. A file that changed
    /// since, or whose version can't be read any more, is left alone and named.</summary>
    public static SnapshotRestore Restore(string settingsRoot, string workspace, Guid from, Guid to) => Restore(settingsRoot, workspace, [new SnapshotStep(from, to)]);

    /// <summary>The same over several steps, one after the other. Each file is written once, at the version it ends at.</summary>
    public static SnapshotRestore Restore(string settingsRoot, string workspace, IEnumerable<SnapshotStep> steps)
    {
        var scope = new CodeWorkspace(workspace);
        int restored = 0, created = 0, deleted = 0; var conflicts = new List<string>(); var kept = new List<(string, string)>();
        var (plan, versions, folder) = Plan(settingsRoot, workspace, steps);
        var write = new List<SnapshotChange>(); var moved = new List<string>(); var saved = new List<string>();
        // Files that go come first, so that a folder can take the place of a file and a file that of a folder.
        foreach (var change in plan)
        {
            if (change.Lost) kept.Add((change.Path, SnapshotRestore.VersionGone));
            else if (change.Conflict) conflicts.Add(change.Path);
            if (!change.Moves) continue;
            if (change.To != null) { write.Add(change); continue; }
            Try(change, full => { if (File.Exists(full)) { File.Delete(full); moved.Add(change.Path); if (Counts(change)) deleted++; } });
        }
        foreach (var change in versions.InOrder(write, c => c.To!))
            Try(change, full =>
            {
                if (versions.Read(change.To!) is not { } target) { kept.Add((change.Path, SnapshotRestore.VersionGone)); return; }
                bool existed = File.Exists(full);
                // A folder the files above left empty makes way; one that still holds a file stays.
                if (!existed && Directory.Exists(full) && !Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories).Any()) RemoveEmpty(full);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                var temp = full + ".mason-restore-" + Guid.NewGuid().ToString("N")[..8];
                try { File.WriteAllBytes(temp, target); File.Move(temp, full, true); }
                catch { File.Delete(temp); throw; }
                moved.Add(change.Path); if (change.Saved) saved.Add(change.Path);
                if (Counts(change)) { if (existed) restored++; else created++; }
            });
        return new(restored, created, deleted, conflicts.ToArray()) { NotPutBack = kept.ToArray(), Moved = moved.ToArray(), Saved = saved.Order(StringComparer.OrdinalIgnoreCase).ToArray() };

        // A file one step moves and another leaves alone is counted, and named as well.
        static bool Counts(SnapshotChange change) => !change.Lost;
        // One file that can't be written must not leave the others half way.
        void Try(SnapshotChange change, Action<string> act)
        {
            try
            {
                var full = scope.Resolve(change.Path);
                // Written to while the way was being worked out.
                if (folder.Now(change.Path) != change.From) { if (Counts(change) && !change.Conflict) conflicts.Add(change.Path); return; }
                act(full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { conflicts.Remove(change.Path); kept.Add((change.Path, Directory.Exists(Path.Combine(scope.Root, change.Path)) ? "a folder is in its place" : "it could not be written")); }
        }
        static void RemoveEmpty(string folder)
        {
            foreach (var inner in Directory.GetDirectories(folder)) RemoveEmpty(inner);
            Directory.Delete(folder, false);
        }
    }

    internal static string CurrentHash(string path)
    {
        try { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    static void Store(string folder, string hash, byte[] bytes)
    {
        var path = Blob(folder, hash);
        if (File.Exists(path))
        {
            // Needed again, so it is as good as new, also for a clean-up that is under way.
            try { if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - Young / 2) File.SetLastWriteTimeUtc(path, DateTime.UtcNow); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (File.Exists(path)) return; }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var output = File.Create(temp))
        using (var zip = new GZipStream(output, CompressionLevel.Fastest)) zip.Write(bytes);
        try { File.Move(temp, path, false); } catch (IOException) when (File.Exists(path)) { File.Delete(temp); }
    }

    internal static bool Has(string folder, string hash) => hash.Length == 64 && File.Exists(Blob(folder, hash));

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
    static void WriteJson<T>(string path, T value) => ModelRecords.WriteAtomic(path, JsonSerializer.Serialize(value));
}
