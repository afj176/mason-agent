using System.Text;

namespace Mason.Code;

/// <summary>
/// Undo snapshots in a Git repository (docs/design/agent-loop.md §9), the same way Linux and macOS take them: git status
/// names the files that differ from HEAD, and only those are read. A file a Git snapshot leaves out is as HEAD has it,
/// so each listed file also records HEAD's version of itself (its base), for undo.
/// </summary>
static class CodeSnapshotGit
{
    sealed record Index(string? Head, Dictionary<string, SnapshotFile> Files);

    /// <summary>What the last snapshot of this store read.</summary>
    internal static IEnumerable<SnapshotFile>? Remembered(string folder) => CodeSnapshots.ReadJsonFile<Index>(Path.Combine(folder, "git-index.json"))?.Files.Values;

    internal static bool Failed(Exception e) => e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException;

    /// <summary>The snapshot, or null when the folder is not the top of a Git checkout or Git could not answer (the caller then walks the folder).</summary>
    internal static WorkspaceSnapshot? Capture(string root, string folder, Func<byte[], string> store, Func<string, bool> stored, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return null;
        var began = DateTimeOffset.UtcNow;
        string[] programs;
        string status;
        try
        {
            programs = CodeOwnGit.Programs(root, ct);
            var said = CodeOwnGit.Run(root, programs, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignored=matching", "--ignore-submodules=all", "--no-renames"], ct: ct);
            if (said.Code != 0) return null;
            status = said.Text;
        }
        catch (Exception e) when (Failed(e)) { return null; }

        var indexPath = Path.Combine(folder, "git-index.json");
        var previous = CodeSnapshots.ReadJsonFile<Index>(indexPath);
        var known = previous?.Files ?? new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
        var ignore = new CodeIgnore(root);
        var files = new List<SnapshotFile>(); var leftOut = new List<string>(); bool truncated = false, stopped = false;
        string? head = null; bool sameHead = false;
        // The files whose version in HEAD has to be read, with Git's name for it.
        var needBase = new List<(int At, string Id)>();
        foreach (var record in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();
            if (record.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                var id = record[13..].Trim();
                head = id.Length is 40 or 64 && id.All(char.IsAsciiHexDigitLower) ? id : null;
                sameHead = previous != null && previous.Head == head;
                continue;
            }
            if (Entry(record) is not var (kind, path, headId)) continue;
            // Mason's own scratch space and protected names are never project files, on any side.
            if (Protected(path)) continue;
            // What the ignore rules hide is noted, not read (review-fixes.md §2); so is a nested repository, which shows as its folder.
            // A file Git keeps is one it names here whatever an ignore rule says.
            if (kind == '!' || path.EndsWith('/') || kind != 'T' && ignore.Ignored(path, false)) { leftOut.Add(path); continue; }
            if (files.Count >= CodeSnapshots.MaxFiles) { truncated = stopped = true; break; }
            known.TryGetValue(path, out var before);
            string? baseHash = headId != null && sameHead && before?.Base is { } b && (stored(b) || File.Exists(CodeOwnGit.LfsOriginal(root, b))) ? b : null;
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            SnapshotFile entry;
            var info = new FileInfo(full);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) { leftOut.Add(path); continue; }
            if (!info.Exists) entry = new(path, -1, -1, "") { Missing = true };
            else if (info.Length > CodeSnapshots.MaxFileBytes) { leftOut.Add(path); truncated = true; continue; }
            else
            {
                long written = info.LastWriteTimeUtc.Ticks;
                if (before is { Missing: false } && before.Size == info.Length && before.Written == written && stored(before.Hash)) entry = new(path, before.Size, written, before.Hash);
                else
                {
                    byte[] bytes;
                    try { bytes = File.ReadAllBytes(full); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { leftOut.Add(path); continue; }
                    entry = new(path, bytes.Length, written, store(bytes));
                }
            }
            files.Add(entry with { Base = baseHash });
            if (headId != null && baseHash == null) needBase.Add((files.Count - 1, headId));
        }
        if (needBase.Count > 0)
        {
            var given = new bool[needBase.Count];
            void Found(int i, CodeOwnGit.Version version)
            {
                given[i] = true;
                int at = needBase[i].At;
                // A Git LFS original stays in the repository's own store, under this same hash.
                files[at] = version.Hash == null || version.Size > CodeSnapshots.MaxFileBytes ? files[at] with { BaseLost = true }
                    : files[at] with { Base = version.Bytes == null ? version.Hash : store(version.Bytes) };
            }
            try { CodeOwnGit.Versions(root, programs, needBase.Select(n => (n.Id, files[n.At].Path)).ToArray(), CodeSnapshots.MaxFileBytes, i => OnDisk(root, files[needBase[i].At].Path), Found, ct); }
            catch (Exception e) when (Failed(e)) { }
            for (int i = 0; i < given.Length; i++) if (!given[i]) files[needBase[i].At] = files[needBase[i].At] with { BaseLost = true };
        }
        var snapshot = new WorkspaceSnapshot(Guid.NewGuid(), DateTimeOffset.UtcNow, CodeSnapshots.Listed(files), truncated)
            { Git = true, Head = head, Began = began, LeftOut = leftOut.ToArray(), Stopped = stopped };
        // A file written within the settle window is read again next time rather than trusted by size and write time.
        long settled = began.UtcTicks - CodeSnapshots.SettleTicks;
        CodeSnapshots.WriteJsonFile(indexPath, new Index(head, snapshot.Files.ToDictionary(f => f.Path, f => f.Written >= settled ? f with { Written = -1 } : f, StringComparer.OrdinalIgnoreCase)));
        return snapshot;
    }

    /// <summary>A file that differs from HEAD, by the name Git has for it, from the top of the repository. A mode is null where
    /// HEAD, or the index, does not have the file. The letters are Git's two for it, a dot where nothing changed.</summary>
    internal sealed record Changed(string Name, string? InHead, string? InIndex, string Letters);

    /// <summary>The files of a folder that differ from HEAD now, untracked ones included and ignored ones not, by their path from
    /// that folder. <paramref name="folder"/> is its path from the top of the repository: "" or "apps/web/". Git can have two
    /// names for one path here, when only letter case tells them apart.</summary>
    internal static ILookup<string, Changed> Dirty(string top, string folder, CancellationToken ct) => Dirty(top, folder, out _, ct);
    /// <summary>The same, with the commit that is current (null before the first one).</summary>
    internal static ILookup<string, Changed> Dirty(string top, string folder, out string? head, CancellationToken ct)
    {
        string[] status = ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignore-submodules=all", "--no-renames"];
        // The folder may be written another way here than in Git: Windows does not tell letter case apart.
        var said = CodeOwnGit.Run(top, CodeOwnGit.Programs(top, ct), folder.Length == 0 ? status : ["--no-literal-pathspecs", .. status, "--", ":(literal,icase)" + folder.TrimEnd('/')], ct: ct);
        if (said.Code != 0) throw new InvalidDataException("git failed: " + said.Error.Trim());
        var found = new List<(string Path, Changed File)>(); head = null;
        foreach (var record in said.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record.StartsWith("# branch.oid ", StringComparison.Ordinal) && record[13..].Trim() is var id && id.All(char.IsAsciiHexDigitLower)) head = id;
            if (Entry(record) is not var (kind, name, _) || !name.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
            // "1 XY sub mH mI …"; of an unmerged file, "u XY sub m1 m2 …", the second one is HEAD's.
            var parts = kind == 'T' ? record.Split(' ', 6) : [];
            string? Mode(int at) => parts.Length > at && parts[at] != "000000" ? parts[at] : null;
            string letters = kind == 'T' ? parts[1] : "??";
            found.Add((name[folder.Length..], record[0] == 'u' ? new(name, Mode(4), null, letters) : new(name, Mode(3), Mode(4), letters)));
        }
        return found.ToLookup(f => f.Path, f => f.File, StringComparer.OrdinalIgnoreCase);
    }

    static bool Protected(string path) => path.Split('/').Any(CodeWorkspace.Forbidden);

    static byte[]? OnDisk(string root, string path)
    {
        try { var info = new FileInfo(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))); return info.Exists && info.Length <= CodeSnapshots.MaxFileBytes ? File.ReadAllBytes(info.FullName) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>One record of git status (porcelain v2): its kind ('!' ignored, '?' untracked, 'T' tracked), path and HEAD's
    /// object id (null when HEAD does not have the file). Null for a header or a submodule.</summary>
    static (char Kind, string Path, string? HeadId)? Entry(string record)
    {
        if (record.Length < 3 || record[1] != ' ') return null;
        if (record[0] is '?' or '!') return (record[0], record[2..].Replace('\\', '/'), null);
        // "1 XY sub mH mI mW hH hI path"; an unmerged file is "u XY sub m1 m2 m3 mW h1 h2 h3 path", where 2 is HEAD's side.
        int fields = record[0] == '1' ? 8 : record[0] == 'u' ? 10 : 0;
        if (fields == 0) return null;
        var parts = record.Split(' ', fields + 1);
        if (parts.Length != fields + 1 || parts[2].StartsWith('S')) return null;
        var id = parts[record[0] == '1' ? 6 : 8];
        return ('T', parts[fields].Replace('\\', '/'), id.All(c => c == '0') ? null : id);
    }

    /// <summary>
    /// Two snapshots taken at different commits (review-fixes.md §3), the earlier one first. A file one of them does not
    /// list is as that side's own commit has it, so every file that differs between the two commits is added to both
    /// lists, with its version there. <paramref name="fresh"/>: the later one was taken just now, so the folder is still
    /// as it says. Null when Git can no longer tell (a commit is gone, or the folder is no repository any more).
    /// </summary>
    internal static (WorkspaceSnapshot Earlier, WorkspaceSnapshot Later)? Complete(string root, WorkspaceSnapshot earlier, WorkspaceSnapshot later, bool fresh, Func<byte[], string> store, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return null;
        try
        {
            var programs = CodeOwnGit.Programs(root, ct);
            if (Differences(root, programs, earlier.Head, later.Head, ct) is not { } rows) return null;
            var sides = new[] { new Side(earlier), new Side(later) };
            var wanted = new List<(int Side, string Id, string Path)>();
            rows.RemoveAll(row => Protected(row.Path));
            // Reading hundreds of files a checkout just wrote takes many times as long as asking Git for them, which has the same.
            bool many = rows.Count > KeepCopies;
            var plain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Links and submodules are not files a snapshot keeps, so whatever is at that path is left alone. So is what is
            // past the limit.
            foreach (var row in rows.Where((row, i) => i >= CodeSnapshots.MaxFiles || row.ModeA is Link or Module || row.ModeB is Link or Module))
            {
                sides[0].Leave(row.ModeA == Module ? row.Path + "/" : row.Path);
                sides[1].Leave(row.ModeB == Module ? row.Path + "/" : row.Path);
            }
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                // A clean file that is not in the folder was never checked out (a sparse checkout). One that another program
                // holds open is there, and Git says what is in it.
                if (fresh && sides[1].Snapshot.Head != null && row.IdB != null && sides[1].Find(row.Path) == null && !sides[1].LeftOut(row.Path) && !File.Exists(Path.Combine(root, row.Path)))
                {
                    sides[0].Leave(row.Path); sides[1].Leave(row.Path); continue;
                }
                byte[]? now = null; bool looked = false;
                for (int s = 0; s < 2; s++)
                {
                    // Without a commit on this side, its own list already says what there was.
                    if (sides[s].Snapshot.Head == null || sides[s].Find(row.Path) != null || sides[s].LeftOut(row.Path)) continue;
                    if ((s == 0 ? row.IdA : row.IdB) is not { } id) { sides[s].Add(new(row.Path, -1, -1, "") { Missing = true }); continue; }
                    // The earlier side read this file and nothing has written to it since: the later side has the same content.
                    if (s == 1 && sides[0].Find(row.Path) is { Missing: false } same && Untouched(root, same, earlier)) { sides[1].Add(same with { Base = same.Hash, BaseLost = false }); continue; }
                    if (!looked) { now = many ? null : OnDisk(root, row.Path); looked = true; }
                    // The folder has this version now (Git stores text with LF where the folder may have CRLF).
                    if (now != null && (s == 1 && fresh || CodeOwnGit.ObjectId(now, id) == id || CodeOwnGit.ObjectId(CodeOwnGit.WithoutCr(now), id) == id)) Take(s, row.Path, null, now);
                    else wanted.Add((s, id, row.Path));
                }
            }
            // The later versions first: the line endings of a file there are those it had before.
            if (many) wanted = wanted.OrderByDescending(w => w.Side).ToList();
            CodeOwnGit.Versions(root, programs, wanted.Select(w => (w.Id, w.Path)).ToArray(), CodeSnapshots.MaxFileBytes, i => many && sides[1].Find(wanted[i].Path) == null ? null : OnDisk(root, wanted[i].Path), (i, version) =>
            {
                var (s, id, path) = wanted[i];
                if (version.TooLarge) sides[s].Leave(path);
                else if (version.Hash == null) sides[s].Lose(path);
                else if (version.Size > CodeSnapshots.MaxFileBytes) sides[s].Leave(path);
                else if (version.Bytes == null) sides[s].Add(new(path, version.Size, -1, version.Hash) { Base = version.Hash });
                else if (many) { var there = AsInFolder(s, path, version.Bytes); Take(s, path, there.FromGit ? id : null, there.Bytes); }
                else Take(s, path, null, version.Bytes);
            }, ct);
            return (sides[0].Completed(later), sides[1].Completed(earlier));

            // A few versions are kept like any other. When a run moved to a very different commit, only their names are (<paramref
            // name="inGit"/>): writing hundreds of copies would hold up the end of the run, and Git has them.
            void Take(int s, string path, string? inGit, byte[] bytes)
            {
                var hash = inGit == null ? store(bytes) : CodeProtocol.Hash(bytes);
                sides[s].Add(new(path, bytes.Length, -1, hash) { Base = hash, Blob = inGit });
            }
            // A version of Git's as the folder has it. The size of the file tells whether its line endings are the ones Git writes
            // here, or LF only, as tools leave them. Only a file with another size is read.
            (byte[] Bytes, bool FromGit) AsInFolder(int s, string path, byte[] version)
            {
                if (s == 0) return (plain.Contains(path) ? CodeOwnGit.WithoutCr(version) : version, true);
                var file = new FileInfo(Path.Combine(root, path)); long size = file.Exists ? file.Length : version.Length;
                if (size == version.Length) return (version, true);
                var lf = CodeOwnGit.WithoutCr(version);
                if (size == lf.Length) { plain.Add(path); return (lf, true); }
                return fresh && OnDisk(root, path) is { } now ? (now, false) : (version, true);
            }
        }
        catch (Exception e) when (Failed(e)) { return null; }
    }

    const string Link = "120000", Module = "160000";
    const int KeepCopies = 200;

    /// <summary>Whether the file is still exactly the one the snapshot read.</summary>
    static bool Untouched(string root, SnapshotFile file, WorkspaceSnapshot snapshot) =>
        Untouched(new FileInfo(Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar))), file, snapshot);
    internal static bool Untouched(FileInfo info, SnapshotFile file, WorkspaceSnapshot snapshot) =>
        file.Written >= 0 && file.Written < (snapshot.Began ?? snapshot.At).UtcTicks - CodeSnapshots.SettleTicks &&
        info.Exists && info.Length == file.Size && info.LastWriteTimeUtc.Ticks == file.Written;

    sealed record Row(string Path, string? ModeA, string? IdA, string? ModeB, string? IdB);

    /// <summary>The files that differ between two commits. With only one commit, every file it has.</summary>
    static List<Row>? Differences(string root, string[] programs, string? a, string? b, CancellationToken ct)
    {
        var rows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        if (a != null && b != null)
        {
            var said = CodeOwnGit.Run(root, programs, ["diff-tree", "-r", "-z", "--raw", "--no-renames", "--no-abbrev", a, b], ct: ct);
            if (said.Code != 0) return null;
            var fields = said.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + 1 < fields.Length; i += 2)
            {
                // ":100644 100644 OLD NEW M", then the path. A side without the file has zeros.
                var parts = fields[i].TrimStart(':').Split(' ');
                if (parts.Length < 5) return null;
                var path = fields[i + 1].Replace('\\', '/');
                bool inA = parts[2].Any(c => c != '0'), inB = parts[3].Any(c => c != '0');
                // Only the letter case of a name changed: two records in Git, one file here.
                rows.TryGetValue(path, out var twin);
                rows[path] = new(inB || twin == null ? path : twin.Path, inA ? parts[0] : twin?.ModeA, inA ? parts[2] : twin?.IdA, inB ? parts[1] : twin?.ModeB, inB ? parts[3] : twin?.IdB);
            }
        }
        else if ((a ?? b) is { } only)
        {
            var said = CodeOwnGit.Run(root, programs, ["ls-tree", "-r", "-z", "--full-tree", only], ct: ct);
            if (said.Code != 0) return null;
            foreach (var record in said.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // "100644 blob ID<tab>path"
                int tab = record.IndexOf('\t');
                var parts = tab < 0 ? [] : record[..tab].Split(' ');
                if (parts.Length != 3) return null;
                var path = record[(tab + 1)..].Replace('\\', '/');
                rows[path] = a != null ? new(path, parts[0], parts[2], null, null) : new(path, null, null, parts[0], parts[2]);
            }
        }
        return rows.Values.ToList();
    }

    /// <summary>A snapshot being completed.</summary>
    sealed class Side(WorkspaceSnapshot snapshot)
    {
        readonly SnapshotView view = new(snapshot);
        readonly PathSet leave = new([]);
        readonly List<SnapshotFile> added = [];
        readonly List<string> lost = [];
        public WorkspaceSnapshot Snapshot => snapshot;
        public SnapshotFile? Find(string path) => view.Find(path);
        public bool LeftOut(string path) => view.LeftOut(path) || leave.Covers(path);
        public void Add(SnapshotFile file) => added.Add(file);
        public void Leave(string path) => leave.Add(path);
        public void Lose(string path) => lost.Add(path);
        public WorkspaceSnapshot Completed(WorkspaceSnapshot other) => snapshot with
        {
            Files = added.Count == 0 ? snapshot.Files : CodeSnapshots.Listed(snapshot.Files.Concat(added)),
            // A snapshot of an earlier version noted nothing; the rule for those still holds for the rest of its list.
            LeftOut = snapshot.LeftOut == null ? null : snapshot.LeftOut.Union(leave.All, StringComparer.OrdinalIgnoreCase).ToArray(),
            Lost = Joined(snapshot.Lost, snapshot.LeftOut == null ? lost.Concat(leave.All) : lost),
            Compared = Joined(snapshot.Compared, [SnapshotView.Commit(other)])
        };
        static string[]? Joined(string[]? had, IEnumerable<string> more)
        {
            var all = (had ?? []).Union(more, StringComparer.OrdinalIgnoreCase).ToArray();
            return all.Length == 0 ? null : all;
        }
    }
}
