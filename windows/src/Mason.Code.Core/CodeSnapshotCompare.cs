using System.Collections.Concurrent;

namespace Mason.Code;

/// <summary>Paths, where one that ends in "/" is a folder and stands for all it holds.</summary>
sealed class PathSet(IEnumerable<string> paths)
{
    readonly HashSet<string> all = new(paths, StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<string> All => all;
    public void Add(string path) => all.Add(path);
    public bool Covers(string path)
    {
        if (all.Count == 0) return false;
        if (all.Contains(path)) return true;
        for (int at = path.LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1)) if (all.Contains(path[..(at + 1)])) return true;
        return false;
    }
}

/// <summary>A snapshot, ready to be asked about one path.</summary>
sealed class SnapshotView
{
    readonly Dictionary<string, SnapshotFile> files;
    readonly PathSet leftOut, lost;
    public WorkspaceSnapshot Snapshot { get; }
    public SnapshotView(WorkspaceSnapshot snapshot)
    {
        Snapshot = snapshot;
        files = new(snapshot.Files.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var file in snapshot.Files) files[file.Path] = file;
        leftOut = new(snapshot.LeftOut ?? []); lost = new(snapshot.Lost ?? []);
    }
    public IEnumerable<string> Paths => files.Keys.Concat(lost.All.Where(p => !p.EndsWith('/')));
    public SnapshotFile? Find(string path) => files.GetValueOrDefault(path);
    public bool LeftOut(string path) => leftOut.Covers(path);
    public bool Lost(string path) => lost.Covers(path);

    /// <summary>What the files a snapshot does not list are like: as this commit has them, or not there at all.</summary>
    public static string Commit(WorkspaceSnapshot snapshot) => !snapshot.Git ? "folder" : snapshot.Head ?? "no commit";
    /// <summary>Whether the two lists can be compared as they are: the same commit, or completed for each other.</summary>
    public static bool Comparable(WorkspaceSnapshot a, WorkspaceSnapshot b) =>
        Commit(a) == Commit(b) || a.Head == null && b.Head == null || a.Compared?.Contains(Commit(b)) == true && b.Compared?.Contains(Commit(a)) == true;

    /// <summary>A file on one side of a comparison: its content, no file (no hash), or a version nobody can read any more.
    /// One that came from a commit may have other line endings than the folder had.</summary>
    public readonly record struct Version(string? Hash, bool Lost = false, bool FromCommit = false);

    /// <summary>What this side has at a path, or null when it can't say; the file then counts as unchanged
    /// (docs/design/review-fixes.md §2). <paramref name="made"/> gives the time a file in the folder was created.</summary>
    public Version? At(string path, SnapshotView other, bool comparable, Func<string, DateTime?>? made)
    {
        if (Find(path) is { } mine) return new(mine.Missing ? null : mine.Hash, false, !mine.Missing && mine.Written < 0);
        if (Lost(path)) return new(null, true);
        if (LeftOut(path)) return null;
        if (Snapshot.Head != null)
        {
            // Not listed: as this side's commit has it. The other side's record of its own commit says what that is when
            // the two agree. When one of them has no commit to ask, the file is taken as unchanged.
            if (!comparable) return other.Snapshot.Git ? new(null, true) : null;
            if (other.Find(path) is not { } theirs || theirs.BaseLost) return new(null, true);
            if (theirs.Base != null) return new(theirs.Base, false, true);
        }
        // There was no such file, unless this list could not know: it was cut off at the file limit, or an earlier version
        // took it and did not note what it skipped. Then only a file made since then is new.
        bool noted = Snapshot.LeftOut != null;
        if (noted && !Snapshot.Stopped) return new(null);
        if (Snapshot.Stopped && Snapshot.At > other.Snapshot.At) return null;
        var since = noted ? Snapshot.Began ?? Snapshot.At : Snapshot.At;
        return made?.Invoke(path) is { } born && born < since.UtcDateTime ? null : new(null);
    }
}

/// <summary>Reads the versions two snapshots name: from Mason's store, from the repository's own Git LFS store, or, for
/// one only the repository keeps, from Git. Null when it can't be read any more.</summary>
sealed class SnapshotVersions
{
    readonly string settingsRoot, workspace, root, folder;
    readonly Dictionary<string, SnapshotFile> inGit = new(StringComparer.Ordinal);
    readonly Dictionary<string, byte[]?> fetched = new(StringComparer.Ordinal);
    /// <summary>The snapshot these versions lead to.</summary>
    public WorkspaceSnapshot To { get; }

    public SnapshotVersions(string settingsRoot, string workspace, Guid from, Guid to)
    {
        (this.settingsRoot, this.workspace) = (settingsRoot, workspace);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)); folder = CodeSnapshots.Folder(settingsRoot, workspace);
        (var a, To) = CodeSnapshots.Both(settingsRoot, workspace, from, to);
        foreach (var file in a.Files.Concat(To.Files)) if (file.Blob != null) inGit[file.Hash] = file;
    }

    public byte[]? Read(string hash)
    {
        if (fetched.TryGetValue(hash, out var known)) return known;
        try
        {
            if (CodeSnapshots.Has(folder, hash)) return CodeSnapshots.Content(settingsRoot, workspace, hash);
            var original = CodeOwnGit.LfsOriginal(root, hash);
            if (File.Exists(original) && File.ReadAllBytes(original) is { } bytes && CodeProtocol.Hash(bytes) == hash) return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        Fetch([hash]);
        return fetched.GetValueOrDefault(hash);
    }

    /// <summary>The same items, the ones whose version only Git has last: those are read several in one call, a few megabytes at a time.</summary>
    public IEnumerable<T> InOrder<T>(IEnumerable<T> items, Func<T, string> hash)
    {
        var fromGit = new List<T>();
        foreach (var item in items) if (inGit.ContainsKey(hash(item)) && !CodeSnapshots.Has(folder, hash(item))) fromGit.Add(item); else yield return item;
        for (int at = 0; at < fromGit.Count;)
        {
            int end = at; long size = 0;
            while (end < fromGit.Count && size < 32L << 20) size += inGit[hash(fromGit[end++])].Size;
            Fetch(fromGit.Skip(at).Take(end - at).Select(hash));
            for (; at < end; at++) yield return fromGit[at];
            fetched.Clear();
        }
    }

    void Fetch(IEnumerable<string> hashes)
    {
        var wanted = hashes.Distinct(StringComparer.Ordinal).Where(inGit.ContainsKey).Select(h => inGit[h]).ToArray();
        foreach (var file in wanted) fetched[file.Hash] = null;
        if (wanted.Length == 0) return;
        try
        {
            CodeOwnGit.Versions(root, CodeOwnGit.Programs(root), wanted.Select(f => (f.Blob!, f.Path)).ToArray(), CodeSnapshots.MaxFileBytes, null, (i, version) =>
            {
                if (version.Bytes is not { } bytes) return;
                // The folder may have had the same text with other line endings than Git checks it out with.
                var lf = CodeOwnGit.WithoutCr(bytes);
                fetched[wanted[i].Hash] = new[] { bytes, lf, CodeOwnGit.WithCr(lf) }.FirstOrDefault(b => CodeProtocol.Hash(b) == wanted[i].Hash);
            }, CancellationToken.None);
        }
        catch (Exception e) when (CodeSnapshotGit.Failed(e)) { }
    }
}

public static partial class CodeSnapshots
{
    /// <summary>What differs between two snapshots, by content hash (null: no file). Compares the lists only; when they were
    /// taken at different commits, <see cref="Compare"/> asks Git first.</summary>
    public static SnapshotChange[] Diff(WorkspaceSnapshot a, WorkspaceSnapshot b) => Diff(a, b, null);

    static SnapshotChange[] Diff(WorkspaceSnapshot a, WorkspaceSnapshot b, Func<string, DateTime?>? made)
    {
        var left = new SnapshotView(a); var right = new SnapshotView(b);
        bool comparable = SnapshotView.Comparable(a, b);
        var changes = new List<SnapshotChange>();
        foreach (var path in left.Paths.Union(right.Paths, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (left.At(path, right, comparable, made) is not { } from || right.At(path, left, comparable, made) is not { } to) continue;
            if (from.Lost && to.Lost || from.Lost == to.Lost && from.Hash == to.Hash) continue;
            changes.Add(new(path, from.Hash, to.Hash, false) { FromLost = from.Lost, ToLost = to.Lost, FromCommit = from.FromCommit, ToCommit = to.FromCommit });
        }
        return changes.ToArray();
    }

    /// <summary>What differs between two snapshots of a workspace. Taken at different commits, each list is first
    /// completed from its own commit, and what was read is kept with the snapshots, so the next comparison only reads
    /// their lists (docs/design/review-fixes.md §3).</summary>
    public static SnapshotChange[] Compare(string settingsRoot, string workspace, WorkspaceSnapshot a, WorkspaceSnapshot b, bool fresh = false)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (!SnapshotView.Comparable(a, b) && !gone.ContainsKey((a.Id, b.Id)))
        {
            var folder = Folder(settingsRoot, root); bool inOrder = a.At <= b.At;
            if (CodeSnapshotGit.Complete(root, inOrder ? a : b, inOrder ? b : a, fresh, bytes => { var hash = CodeProtocol.Hash(bytes); Store(folder, hash, bytes); return hash; }, CancellationToken.None) is var (earlier, later))
            {
                Rewrite(folder, earlier); Rewrite(folder, later);
                (a, b) = inOrder ? (earlier, later) : (later, earlier);
            }
            // Asked once: the changes list compares the same pair at every refresh.
            else gone[(a.Id, b.Id)] = true;
        }
        return Diff(a, b, path => { var full = Path.Combine(root, path); return File.Exists(full) ? File.GetCreationTimeUtc(full) : null; });
    }
    static readonly ConcurrentDictionary<(Guid, Guid), bool> gone = new();

    /// <summary>Called when a run has ended, with its two snapshots: what they need from each other, or from the file system,
    /// to be compared is found now, while it is all still there.</summary>
    public static void Finish(string settingsRoot, string workspace, Guid before, WorkspaceSnapshot after)
    {
        if (Read(settingsRoot, workspace, before) is not { } earlier) return;
        if (!SnapshotView.Comparable(earlier, after)) { Compare(settingsRoot, workspace, earlier, after, fresh: true); return; }
        if (!earlier.Stopped || earlier.LeftOut == null) return;
        // The list was cut off, so a file only the later one has may have been there all along; its creation time says so.
        var root = Path.GetFullPath(workspace); var listed = new SnapshotView(earlier); var began = (earlier.Began ?? earlier.At).UtcDateTime;
        var older = after.Files.Where(f => listed.Find(f.Path) == null && !listed.LeftOut(f.Path) && File.GetCreationTimeUtc(Path.Combine(root, f.Path)) < began).Select(f => f.Path).ToArray();
        if (older.Length > 0) Rewrite(Folder(settingsRoot, workspace), earlier with { LeftOut = [.. earlier.LeftOut, .. older] });
    }

    /// <summary>Saves a snapshot that learned more, without making it look newer than it is.</summary>
    static void Rewrite(string folder, WorkspaceSnapshot snapshot)
    {
        var path = Manifest(folder, snapshot.Id);
        if (!File.Exists(path)) return;
        var written = File.GetLastWriteTimeUtc(path);
        WriteJson(path, snapshot);
        File.SetLastWriteTimeUtc(path, written);
    }

    static readonly ConcurrentDictionary<(string, Guid, Guid), string[]> changed = new();
    /// <summary>The files that differ between two snapshots, remembered: the changes list asks again at every refresh.</summary>
    public static string[] Changed(string settingsRoot, string workspace, Guid before, Guid after)
    {
        var key = (Folder(settingsRoot, workspace), before, after);
        if (changed.TryGetValue(key, out var known)) return known;
        var (a, b) = Both(settingsRoot, workspace, before, after);
        if (changed.Count > 4000) changed.Clear();
        return changed[key] = Compare(settingsRoot, workspace, a, b).Select(c => c.Path).ToArray();
    }

    internal static (WorkspaceSnapshot From, WorkspaceSnapshot To) Both(string settingsRoot, string workspace, Guid from, Guid to) =>
        (Read(settingsRoot, workspace, from) ?? throw new FileNotFoundException("The earlier workspace snapshot is no longer available."),
         Read(settingsRoot, workspace, to) ?? throw new FileNotFoundException("The later workspace snapshot is no longer available."));

    /// <summary>Files that differ between two snapshots, marked as conflicts when the file no longer matches <paramref name="from"/>.</summary>
    public static SnapshotChange[] Plan(string settingsRoot, string workspace, Guid from, Guid to)
    {
        var (a, b) = Both(settingsRoot, workspace, from, to);
        var root = Path.GetFullPath(workspace);
        return Compare(settingsRoot, workspace, a, b).Select(change =>
        {
            var full = Path.Combine(root, change.Path);
            var current = File.Exists(full) ? CurrentHash(full) : null;
            if (!change.ToLost && (current == change.To || change.ToCommit && SameText(full, current, change.To))) return change with { There = true };
            if (change.FromLost) return change;
            return change with { Conflict = current != change.From && !(change.FromCommit && SameText(full, current, change.From)) };
        }).ToArray();
    }

    /// <summary>Whether a file in the folder holds the text of a version that came from a commit: only the line endings differ.</summary>
    static bool SameText(string full, string? current, string? hash)
    {
        if (current is null or "" || hash == null || new FileInfo(full).Length > MaxFileBytes) return false;
        try
        {
            var bytes = File.ReadAllBytes(full);
            if (Array.IndexOf(bytes, (byte)0) >= 0) return false;
            var lf = CodeOwnGit.WithoutCr(bytes);
            return CodeProtocol.Hash(lf) == hash || CodeProtocol.Hash(CodeOwnGit.WithCr(lf)) == hash;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
