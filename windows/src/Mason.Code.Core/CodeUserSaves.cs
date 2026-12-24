using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace Mason.Code;

/// <summary>
/// What the user saves while a request works (docs/design/review-fixes.md §2). Mason looks at the size and time of the project's
/// files right before and right after each step that can change them without an edit tool, and around a question. What differs
/// between two steps is the user's, what a step leaves is Mason's. When the request ends, its first snapshot takes over the user's
/// version of each such file (<see cref="CodeSnapshots.Finish"/>), so whatever goes back by it doesn't go past that version.
/// </summary>
sealed class CodeUserSaves
{
    /// <summary>A file as the user saved it, without a hash when it could not be read. <see cref="AfterMason"/>: the request had
    /// changed it before. <see cref="Unsure"/>: a job or a terminal of Mason's was running, so it can be its work as well.</summary>
    public sealed record Save(string Path, (long Size, long Written) At, string? Hash, byte[]? Bytes, bool AfterMason, bool Unsure)
    {
        public bool Gone => At == None;
    }

    /// <summary>In place of the size and time of a file that isn't there.</summary>
    internal static readonly (long, long) None = (-1, 0);
    const int MostFiles = 200_000, MostRead = 200;
    const long MostKept = 64L << 20, SmallFile = 1L << 20;
    /// <summary>What Mason keeps in the project on its own (design versions, pictures) is never the user's.</summary>
    static readonly HashSet<string> Masons = new(StringComparer.OrdinalIgnoreCase) { ".mason/out", ".mason/design-versions" };

    readonly string root, settingsRoot; readonly int prefix;
    Guid? began;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly ConcurrentDictionary<string, Save> saves = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>What the request's own steps changed, with the hash they left ("" for no file), null when it isn't known.</summary>
    readonly Dictionary<string, string?> own = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, bool> under = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, (long, long)> last = new(StringComparer.OrdinalIgnoreCase);
    List<(string, (long, long))>? rules;
    CodeIgnore ignore;
    long kept; int working; bool off, busy;

    /// <summary>Whether jobs or terminals of the request are running. Asked before a look, where the request itself runs.</summary>
    public List<Func<bool>> Jobs { get; } = [];

    CodeUserSaves(string settingsRoot, string workspace)
    {
        this.settingsRoot = settingsRoot; root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root.Length : root.Length + 1;
        ignore = new(root);
    }

    /// <summary>The first look, and right after it the request's first snapshot.</summary>
    public static (CodeUserSaves Saves, Guid? Snapshot) Start(string settingsRoot, string workspace, Func<Guid?> snapshot)
    {
        var saves = new CodeUserSaves(settingsRoot, workspace);
        try { saves.last = saves.List(); } catch (Exception e) when (Failed(e)) { saves.off = true; }
        return (saves, saves.began = snapshot());
    }

    /// <summary>A step of Mason's begins. What changed since the last one ended is the user's.</summary>
    public async Task Enter()
    {
        bool running = Running();
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (working++ == 0) await Task.Run(() => Look(false, running)).ConfigureAwait(false); } finally { gate.Release(); }
    }

    /// <summary>The step has ended. What changed since it began is Mason's.</summary>
    public async Task Leave()
    {
        bool running = Running();
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (--working == 0) await Task.Run(() => Look(true, running)).ConfigureAwait(false); } finally { gate.Release(); }
    }

    /// <summary>The request has ended: the last look, right before its last snapshot.</summary>
    public void Last()
    {
        gate.Wait();
        try { Look(false, Running()); } finally { gate.Release(); }
    }

    /// <summary>What the user saved in the request.</summary>
    public ICollection<Save> All => saves.Values;

    /// <summary>The files the user saved, or deleted, in the request that a later step of it changed: Mason's version of them holds what the
    /// user did.</summary>
    public IReadOnlyCollection<string> Under() => under.Keys.ToArray();

    /// <summary>Whether a step of the request changed the file.</summary>
    public bool Touched(string path) => own.ContainsKey(path);

    /// <summary>What changed since the last look.</summary>
    public string[] Since()
    {
        if (off) return [];
        try { return Differ(List()); }
        catch (Exception e) when (Failed(e)) { return []; }
    }

    /// <summary>The size and time the last look found.</summary>
    public (long Size, long Written) At(string path) => last.GetValueOrDefault(path, None);

    /// <summary>Whether the user saved the file with this text during the request, or deleted it (null).</summary>
    public bool Saved(string path, string? text, bool bom) => saves.TryGetValue(path.Replace('\\', '/'), out var save) &&
        (text == null ? save.Gone : save.Hash == CodeProtocol.Hash(CodeWorkspace.TextBytes(text, bom)));

    /// <summary>An edit tool is about to write. Nobody looks until it is done, so its files need no look at all the others.</summary>
    public async Task<Writing> Write()
    {
        bool running = Running();
        await gate.WaitAsync().ConfigureAwait(false);
        return new(this, running);
    }

    public sealed class Writing(CodeUserSaves saves, bool running) : IDisposable
    {
        bool done;
        /// <summary>Right before the file is written: whether what is there is the user's.</summary>
        public void Found(string path)
        {
            path = path.Replace('\\', '/');
            if (saves.off || saves.working > 0) return;
            var now = saves.Stamp(path);
            if (now == saves.At(path) || saves.ignore.Ignored(path, false)) return;
            if (!saves.Unchanged([(path, now)]).Contains(path)) saves.Note(path, now, saves.busy || running, true);
            saves.Is(path, now);
        }
        /// <summary>The file is written, or removed (null). Without <paramref name="known"/> only in part.</summary>
        public void Wrote(string path, string? hash, bool known = true)
        {
            if (done) return;
            path = path.Replace('\\', '/');
            saves.Left(path, known ? hash ?? "" : null);
            saves.Is(path, saves.Stamp(path));
        }
        public void Dispose() { if (!done) { done = true; saves.gate.Release(); } }
    }

    void Is(string path, (long, long) now) { if (now == None) last.Remove(path); else last[path] = now; }
    static bool Failed(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException;

    bool Running()
    {
        try { return Jobs.Any(job => job()); } catch (Exception e) when (Failed(e)) { return true; }
    }

    void Look(bool masons, bool running)
    {
        if (off) return;
        try
        {
            var now = List(); int read = 0; var changed = Differ(now);
            var same = masons ? [] : Unchanged(changed.Select(path => (path, now.GetValueOrDefault(path, None))));
            foreach (var path in changed.Where(path => !same.Contains(path)))
            {
                var at = now.GetValueOrDefault(path, None);
                if (!masons) { if (!ignore.Ignored(path, false)) Note(path, at, busy || running, ++read <= MostRead); }
                // Written again just as Mason left it, a file is still Mason's; for that the small ones are read.
                else Left(path, at == None ? "" : at.Item1 <= SmallFile && ++read <= MostRead && Read(path, ref at) is { } bytes ? CodeProtocol.Hash(bytes) : null);
            }
            (last, busy) = (now, running);
        }
        // Without a look nothing more is told apart, and what is known stays.
        catch (Exception e) when (Failed(e)) { off = true; }
    }

    /// <summary>The files that are not as the last look found them. One that is not listed any more is there all the same when a new
    /// ignore rule hides its folder.</summary>
    string[] Differ(Dictionary<string, (long, long)> now) =>
        now.Where(f => At(f.Key) != f.Value).Select(f => f.Key).Concat(last.Keys.Where(path => !now.ContainsKey(path) && Stamp(path) == None)).ToArray();

    /// <summary>A step of Mason's changed the file and left this hash.</summary>
    void Left(string path, string? hash)
    {
        own[path] = hash;
        if (saves.TryGetValue(path, out var save) && (hash == null || hash != (save.Gone ? "" : save.Hash))) under[path] = true;
    }

    /// <summary>Which of these files the user saved without a change: the run hasn't touched them, and they are as they were when it began.</summary>
    HashSet<string> Unchanged(IEnumerable<(string Path, (long Size, long) At)> files)
    {
        var same = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var asked = files.Where(f => f.At.Size >= 0 && f.At.Size == At(f.Path).Size && f.At.Size <= SmallFile && !own.ContainsKey(f.Path) && !saves.ContainsKey(f.Path)).Take(MostRead).ToArray();
        if (asked.Length == 0 || began is not { } id) return same;
        try
        {
            if (CodeSnapshots.Read(settingsRoot, root, id) is not { } snapshot) return same;
            var first = new SnapshotView(snapshot); var clean = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var (path, stamp) in asked)
            {
                var at = stamp;
                if (Read(path, ref at) is not { } bytes) continue;
                if (first.Find(path) is not { } was) clean[path] = bytes;
                else if (!was.Missing && was.Hash == CodeProtocol.Hash(bytes)) same.Add(path);
            }
            // What the snapshot of a repository doesn't list was as the commit has it.
            if (snapshot is { Git: true, Head: not null } && clean.Count > 0)
                foreach (var (path, bytes) in CodeOwnGit.AtHead(root, clean.Keys.ToArray(), default)) if (bytes.AsSpan().SequenceEqual(clean[path])) same.Add(path);
        }
        catch (Exception e) when (Failed(e) || CodeSnapshotGit.Failed(e)) { }
        return same;
    }

    void Note(string path, (long Size, long) at, bool unsure, bool read)
    {
        var bytes = read && at.Size is >= 0 and <= CodeSnapshots.MaxFileBytes ? Read(path, ref at) : null;
        var hash = bytes == null ? null : CodeProtocol.Hash(bytes);
        bool after = own.TryGetValue(path, out var left);
        if (after && left != null && left == (at == None ? "" : hash)) return;
        if (saves.TryGetValue(path, out var earlier)) kept -= earlier.Bytes?.Length ?? 0;
        if (bytes != null && kept + bytes.Length > MostKept) bytes = null;
        kept += bytes?.Length ?? 0;
        saves[path] = new(path, at, hash, bytes, after, unsure);
    }

    /// <summary>The file's content, once nobody is writing to it. Null when it stays out of reach.</summary>
    byte[]? Read(string path, ref (long, long) at)
    {
        for (int times = 0; times < 4; times++)
        {
            if (times > 0) Thread.Sleep(50);
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(root, path));
                var now = Stamp(path);
                if (now == at) return bytes;
                at = now;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    (long, long) Stamp(string path)
    {
        try { var info = new FileInfo(Path.Combine(root, path)); return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : None; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return None; }
    }

    /// <summary>The files a snapshot of the folder would list, with their size and time.</summary>
    Dictionary<string, (long, long)> List()
    {
        for (int times = 0; ; times++)
        {
            var found = new Dictionary<string, (long, long)>(last.Count + 16, StringComparer.OrdinalIgnoreCase);
            var read = new List<(string, (long, long))>();
            var entries = new FileSystemEnumerable<(string Path, (long, long) At)>(root, (ref FileSystemEntry e) => (Name(ref e), (e.Length, e.LastWriteTimeUtc.UtcTicks)),
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && !CodeWorkspace.Forbidden(e.FileName.ToString()),
                ShouldRecursePredicate = (ref FileSystemEntry e) => !CodeWorkspace.Forbidden(e.FileName.ToString()) && Name(ref e) is var folder && !Masons.Contains(folder) && !ignore.IgnoredHere(folder, true)
            };
            foreach (var (path, at) in entries)
            {
                if (found.Count >= MostFiles) throw new InvalidOperationException("Too many files to look at.");
                found[path] = at;
                if (path.EndsWith(".gitignore", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".masonignore", StringComparison.OrdinalIgnoreCase)) read.Add((path, at));
            }
            bool same = rules == null || times > 2 || rules.SequenceEqual(read);
            rules = read;
            if (same) return found;
            ignore = new(root);
        }
        string Name(ref FileSystemEntry e) => e.ToFullPath()[prefix..].Replace('\\', '/');
    }
}

public static partial class CodeSnapshots
{
    /// <summary>The first snapshot of a request that has ended, with the user's version of each file the user saved while it worked. One the
    /// request left alone since is no part of it: both snapshots have the same.</summary>
    static void TakeOver(string folder, string root, WorkspaceSnapshot earlier, WorkspaceSnapshot later, CodeUserSaves saves)
    {
        var first = new SnapshotView(earlier); var last = new SnapshotView(later);
        var files = new Dictionary<string, SnapshotFile?>(StringComparer.OrdinalIgnoreCase); var saved = new List<string>(); var stays = new List<string>();
        foreach (var save in saves.All)
        {
            var path = save.Path;
            if (first.LeftOut(path) || first.Lost(path)) continue;
            var was = first.Find(path); var left = last.Find(path); bool seen = left != null || !last.LeftOut(path) && !last.Lost(path);
            // A file the later list doesn't name is as the commit has it, or there is none.
            byte[]? clean = null;
            if (left == null && seen && later is { Git: true, Head: not null })
                try { if (File.Exists(Path.Combine(root, path))) clean = File.ReadAllBytes(Path.Combine(root, path)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { seen = false; }
            string? now = left != null ? left.Missing ? null : left.Hash : clean != null ? CodeProtocol.Hash(clean) : null;
            string? inHead = was != null ? was.Base : left != null ? left.Base : clean != null ? now : null; bool lost = (was ?? left)?.BaseLost == true;
            bool known = was != null || !lost; string? before = was != null ? was.Missing ? null : was.Hash : inHead;
            bool asSaved = save.Gone || save.Hash != null ? seen && now == save.Hash : saves.At(path) == save.At;
            if (asSaved || !save.Gone && save.Bytes == null)
            {
                // Nothing goes past it, so what the request did to it before stays. It is named, unless it is as it was at first.
                files[path] = left;
                if ((save.AfterMason || save.Unsure || !asSaved) && !(seen && known && now == before)) stays.Add(path);
                continue;
            }
            if (!save.AfterMason && known && save.Hash == before) continue;
            if (save.Gone) { files[path] = earlier.Git || earlier.Stopped ? new(path, -1, -1, "") { Missing = true, Base = inHead, BaseLost = lost } : null; continue; }
            Store(folder, save.Hash!, save.Bytes!);
            files[path] = new(path, save.At.Size, save.At.Written, save.Hash!) { Base = inHead, BaseLost = lost };
            // Redo needs what the request left, also when that is the commit's version again.
            if (clean != null) Store(folder, now!, clean);
            saved.Add(path);
        }
        // One the user saved while the later snapshot was taken is the user's in it, unless that has the one before.
        foreach (var path in saves.Since())
        {
            var left = last.Find(path); var at = saves.At(path);
            if (first.LeftOut(path) || first.Lost(path) || (left == null ? later.Git || at == CodeUserSaves.None : left.Missing ? at == CodeUserSaves.None : at == (left.Size, left.Written))) continue;
            files[path] = left;
            foreach (var list in new[] { saved, stays }) list.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (saves.Touched(path)) stays.Add(path);
        }
        if (files.Count == 0) return;
        Rewrite(folder, earlier with
        {
            Files = Listed(earlier.Files.Where(f => !files.ContainsKey(f.Path)).Concat(files.Values.OfType<SnapshotFile>())),
            Saved = saved.Count == 0 ? null : saved.ToArray(), Stays = stays.Count == 0 ? null : stays.ToArray()
        });
    }
}
