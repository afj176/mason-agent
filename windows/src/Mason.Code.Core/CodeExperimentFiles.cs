using System.Security.Cryptography;
using System.Text;

namespace Mason.Code;

/// <summary>What an experiment changed, read once for several uses: its folder as a Git tree, and the files that differ from where it began.</summary>
internal sealed record ExperimentChanges(string Tree, ExperimentFile[] Files);

/// <summary>A changed file as Git has it before and after: its mode ("000000" where there is none) and its object.</summary>
internal sealed record ExperimentFile(string Path, string OldMode, string OldId, string NewMode, string NewId)
{
    internal bool Was => OldMode != "000000";
    internal bool Is => NewMode != "000000";
    /// <summary>A file or nothing on both sides, and no link or submodule.</summary>
    internal bool Plain => !new[] { OldMode, NewMode }.Any(mode => mode is "120000" or "160000");
}

/// <summary>The files of an experiment or a background run, brought into the project they came from (docs/design/review-fixes.md §24).</summary>
public static partial class CodeExperiment
{
    /// <summary>The largest file that is held in memory.</summary>
    const long Largest = 256L << 20;

    /// <summary>What Git printed, byte for byte.</summary>
    static byte[] Printed(CodeWorkspace scope, IEnumerable<string> args, CancellationToken ct)
    {
        var said = CodeOwnGit.Run(scope.Root, CodeOwnGit.Programs(scope.Root, ct), args, seconds: 90, limit: Largest, ct: ct);
        return said.Code == 0 ? said.Output : throw new InvalidDataException("git failed: " + said.Error.Trim());
    }

    internal static async Task<ExperimentChanges> Look(CodeWorkspace fork, ExperimentOrigin origin, CancellationToken ct, bool forCommit = false)
    {
        var tree = await Snapshot(fork, ct, forCommit ? GitUse.Add : GitUse.Look);
        // ":100644 100644 ID ID M", a zero, the path and a zero again.
        var fields = Encoding.UTF8.GetString(await Task.Run(() => Printed(fork, ["diff-tree", "-r", "-z", "--raw", "--no-renames", origin.Revision, tree, "--"], ct), ct)).Split('\0');
        return new(tree, fields.Chunk(2).Where(f => f.Length == 2).Select(f =>
        {
            var about = f[0][1..].Split(' ');
            return new ExperimentFile(f[1], about[0], about[2], about[1], about[3]);
        }).ToArray());
    }

    static readonly string[] Patches = ["diff-tree", "-r", "-p", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames"];

    /// <summary>One file's whole diff since the experiment began.</summary>
    static byte[] Diff(CodeWorkspace fork, ExperimentOrigin origin, string tree, string path, CancellationToken ct) =>
        // A folder that has the file's name on the other side is not meant.
        Printed(fork, ["--no-literal-pathspecs", .. Patches, "--binary", origin.Revision, tree, "--", ":(literal)" + path, ":(exclude,literal)" + path + "/"], ct);

    /// <summary>The files an experiment changed, with the lines each gained and lost and its hunks.</summary>
    internal static async Task<BackgroundFile[]> Counted(CodeWorkspace fork, ExperimentOrigin origin, CancellationToken ct)
    {
        var changes = await Look(fork, origin, ct);
        if (changes.Files.Length == 0) return [];
        var diff = await Task.Run(() => Printed(fork, [.. Patches, origin.Revision, changes.Tree, "--"], ct), ct);
        // By the line each file's part starts with. A file that became a link has two.
        var counts = new Dictionary<string, (int Added, int Removed, int Hunks)>(StringComparer.Ordinal);
        for (int at = 0, end; at < diff.Length; at = end)
        {
            int next = diff.AsSpan(at).IndexOf("\ndiff --git "u8); end = next < 0 ? diff.Length : at + next + 1;
            var part = diff[at..end]; var title = Encoding.UTF8.GetString(part, 0, Array.IndexOf(part, (byte)'\n'));
            var (added, removed) = CodePatchPlaces.Counts(part); var before = counts.GetValueOrDefault(title);
            counts[title] = (before.Added + added, before.Removed + removed, before.Hunks + (CodePatchPlaces.OnePiece(part) ? 1 : CodePatchPlaces.Starts(part).Count));
        }
        return changes.Files.Select(f =>
        {
            var (added, removed, hunks) = counts.GetValueOrDefault("diff --git a/" + f.Path + " b/" + f.Path);
            return new BackgroundFile(f.Path, added, removed, hunks);
        }).ToArray();
    }

    /// <summary>Applies everything the experiment changed in one file, or nothing.</summary>
    public static async Task ApplyFile(CodeWorkspace fork, ExperimentOrigin origin, string path, CancellationToken ct)
    {
        if ((await ApplyFiles(fork, origin, [Inside(path)], ct))[0] is { } left) throw left;
    }

    /// <summary>Brings everything the experiment changed in these files into the project it came from. A file the project still has as the
    /// experiment found it, or doesn't have, is taken over byte for byte. One that changed there since takes the changes when every one
    /// fits. Says for each file why it was left as it was; null when it is applied.</summary>
    internal static async Task<Exception?[]> ApplyFiles(CodeWorkspace fork, ExperimentOrigin origin, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var parent = new CodeWorkspace(origin.Parent); var changes = await Look(fork, origin, ct);
        return await Task.Run(() =>
        {
            var files = paths.Select(path => changes.Files.FirstOrDefault(f => f.Path == path)).ToArray();
            var given = Given(parent, files.OfType<ExperimentFile>(), ct); var left = new Exception?[files.Length];
            // Files that go come first, so a file can take the place of a folder and a folder that of a file.
            foreach (int i in Enumerable.Range(0, files.Length).OrderBy(i => files[i]?.Is == true))
                left[i] = files[i] is { } file ? Tried(parent, file, () => Bring(fork, parent, file, given.GetValueOrDefault(file.Path), () => Diff(fork, origin, changes.Tree, file.Path, ct), ct))
                    : new ArgumentException(paths[i] + " has no changes to apply.");
            return left;
        }, ct);
    }

    /// <summary>Applies one of a file's changes, when it has one place in the project's file.</summary>
    public static async Task Apply(CodeWorkspace fork, ExperimentOrigin origin, string path, string selected, CancellationToken ct)
    {
        path = Inside(path);
        var parent = new CodeWorkspace(origin.Parent); var changes = await Look(fork, origin, ct);
        var hunk = (await Hunks(fork, origin, changes.Tree, path, ct)).SingleOrDefault(h => h.Id == selected) ?? throw new IOException("The experiment changed. Review the hunk again.");
        var file = changes.Files.First(f => f.Path == path);
        if (!file.Plain || CodePatchPlaces.OnePiece(hunk.Bytes)) { await ApplyFile(fork, origin, path, ct); return; }
        await Task.Run(() =>
        {
            var there = There(parent, file); byte[]? made = null;
            using var held = there == null || Directory.Exists(there) || new FileInfo(there).LinkTarget != null ? null : Open(file, there, FileShare.Read | FileShare.Delete);
            if (held is { Length: <= Largest })
            {
                var now = All(held);
                made = CodePatchPlaces.Applied(hunk.Bytes, now, Given(parent, [file], ct)[path].Hash == Hash(held) || Same(now, file.OldId));
            }
            if (made == null) throw new IOException("The hunk does not fit the project as it is now, so nothing was changed.");
            if (Tried(parent, file, () => Put(new MemoryStream(made), there!, held)) is { } failed) throw failed;
        }, ct);
    }

    /// <summary>The files as the experiment was given them, which is how Git checks them out.</summary>
    static Dictionary<string, CodeOwnGit.Version> Given(CodeWorkspace parent, IEnumerable<ExperimentFile> files, CancellationToken ct)
    {
        var asked = files.Where(f => f.Was && f.Plain).Select(f => (f.OldId, f.Path)).ToArray();
        var given = new Dictionary<string, CodeOwnGit.Version>(StringComparer.Ordinal);
        CodeOwnGit.Versions(parent.Root, CodeOwnGit.Programs(parent.Root, ct), asked, Largest, null, (i, version) => given[asked[i].Path] = version with { Bytes = null }, ct);
        return given;
    }

    static void Bring(CodeWorkspace fork, CodeWorkspace parent, ExperimentFile file, CodeOwnGit.Version? given, Func<byte[]> diff, CancellationToken ct)
    {
        string path = file.Path, source = Path.Combine(fork.Root, path); var there = There(parent, file);
        if (!file.Plain) { ByGit(parent, file, there, source, diff, ct); return; }
        // Gone already, or only there with other letters in its name.
        if (!file.Is && (there == null || Directory.Exists(there) || Path.GetRelativePath(parent.Root, there).Replace('\\', '/') != path)) return;
        if (there != null && new FileInfo(there).LinkTarget != null) throw Misfit(file, given);
        if (there != null && Directory.Exists(there))
        {
            if (Directory.EnumerateFileSystemEntries(there).Any()) throw new IOException(path + " · a folder with other files is in its place, so nothing was changed.");
            Directory.Delete(there); there = null;
        }
        // Nobody else can write to the project's file while it is looked at and replaced.
        using var held = there == null ? null : Open(file, there, FileShare.Read | FileShare.Delete);
        using var run = file.Is ? Open(file, source, FileShare.Read) : null;
        Stream? made = run;
        if (held != null)
        {
            var hash = Hash(held);
            if (run != null && Hash(run) == hash) return;
            bool asGiven = given != null && (given.TooLarge ? Encoding.UTF8.GetString(Printed(parent, ["hash-object", "--", path], ct)).Trim() == file.OldId : given.Hash == hash);
            if (!asGiven)
            {
                var now = held.Length <= Largest ? All(held) : throw Misfit(file, given);
                // The same text with other line endings than Git gave the run: those stay.
                if (file.Was && Same(now, file.OldId)) { if (run != null && CodePatchPlaces.Applied(diff(), now, asFound: true) is { } text) made = new MemoryStream(text); }
                else if (file.Is && Same(now, file.NewId)) return;
                else made = new MemoryStream((file.Is && file.Was ? CodePatchPlaces.Applied(diff(), now, asFound: false) : null) ?? throw Misfit(file, given));
            }
        }
        if (made != null) { Put(made, there ?? Path.Combine(parent.Root, path), held); return; }
        File.Delete(there!); held!.Dispose();
        // The folders it leaves empty go with it, as Git does it.
        for (var folder = Path.GetDirectoryName(there)!; folder.Length > parent.Root.Length; folder = Path.GetDirectoryName(folder)!)
            try { Directory.Delete(folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { break; }
    }

    /// <summary>A link or a submodule: Git puts it in place.</summary>
    static void ByGit(CodeWorkspace parent, ExperimentFile file, string? there, string source, Func<byte[]> diff, CancellationToken ct)
    {
        static string? Link(string? at) => at == null ? null : new FileInfo(at).LinkTarget;
        // The project may have it already.
        if (file.Is ? Link(source) is { } link && link == Link(there) : there == null) return;
        var programs = CodeOwnGit.Programs(parent.Root, ct); var patch = diff();
        bool Git(params string[] options) => CodeOwnGit.Run(parent.Root, programs, ["apply", .. options, "--whitespace=nowarn", "-"], patch, ct: ct).Code == 0;
        if (!Git("--check")) throw Misfit(file, null);
        if (!Git()) throw new IOException(file.Path + Undone(file) + ".");
    }

    /// <summary>The file or folder that is in the file's place in the project, by the name it has there: its letters can differ. Null when
    /// there is none. Nothing is read or written by way of a link to a folder.</summary>
    static string? There(CodeWorkspace parent, ExperimentFile file)
    {
        var at = parent.Root;
        foreach (var part in file.Path.Split('/'))
        {
            if (at != parent.Root && new DirectoryInfo(at).LinkTarget != null) throw new IOException(file.Path + Undone(file) + ": its folder in the project is a link to another place.");
            if (!Directory.Exists(at) || Directory.EnumerateFileSystemEntries(at, part).FirstOrDefault() is not { } found) return null;
            at = found;
        }
        return at;
    }

    // ---- words ---------------------------------------------------------------------------------------------------

    /// <summary>Why a file's changes can't go in. What the repository holds of a file with a filter is not what the folder holds, whether
    /// or not the file changed.</summary>
    static IOException Misfit(ExperimentFile file, CodeOwnGit.Version? given) =>
        new(file.Path + (given is { Hash: null, TooLarge: false } ? " goes through a Git filter" : " changed in the project since") + ", so its changes do not fit and nothing was changed.");
    static string Undone(ExperimentFile file) => file.Is ? " could not be written" : " could not be deleted";

    /// <summary>Does something with one file, and says why it was not done. Mason's own words name the file; what Windows says is put in such words.</summary>
    static Exception? Tried(CodeWorkspace parent, ExperimentFile file, Action act)
    {
        try { act(); return null; }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            return e.Message.StartsWith(file.Path + " ", StringComparison.Ordinal) ? e : new IOException(file.Path + Undone(file) + (e.HResult & 0xffff) switch
            {
                32 or 33 => ": another program has it open.",
                39 or 112 => ": the disk is full.",
                _ => new FileInfo(Path.Combine(parent.Root, file.Path)) is { Exists: true, IsReadOnly: true } ? ": it is marked read-only." : "."
            }, e);
        }
    }

    // ---- files ---------------------------------------------------------------------------------------------------

    static FileStream Open(ExperimentFile file, string at, FileShare share)
    {
        try { return new(at, FileMode.Open, FileAccess.Read, share); }
        catch (UnauthorizedAccessException e) { throw new IOException(file.Path + " can't be read, so nothing was changed.", e); }
    }
    static string Hash(FileStream file) { file.Position = 0; return Convert.ToHexStringLower(SHA256.HashData(file)); }
    static byte[] All(FileStream file) { var bytes = new byte[file.Length]; file.Position = 0; file.ReadExactly(bytes); return bytes; }
    /// <summary>Whether this is the text of a Git object, whichever way its lines end.</summary>
    static bool Same(byte[] text, string id) => CodeOwnGit.ObjectId(text, id) == id || CodeOwnGit.ObjectId(CodeOwnGit.WithoutCr(text), id) == id;

    /// <summary>Writes a file of the project whole. <paramref name="held"/> is the one it replaces, whose other properties stay: who may
    /// read it, for one.</summary>
    internal static void Put(Stream content, string target, FileStream? held)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var made = target + ".mason-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            content.Position = 0;
            using (var file = new FileStream(made, FileMode.CreateNew, FileAccess.Write)) content.CopyTo(file);
            for (int attempt = 0; ; attempt++)
                try { if (held == null) File.Move(made, target); else File.Replace(made, target, null, true); return; }
                // Another program may have it open for a moment, even if only to read it.
                catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 && attempt < 20) { Thread.Sleep(50); }
                // Not every drive can do that.
                catch (IOException e) when (held != null && (e.HResult & 0xffff) is not (32 or 33)) { held.Dispose(); File.Move(made, target, true); return; }
        }
        finally { File.Delete(made); }
    }
}
