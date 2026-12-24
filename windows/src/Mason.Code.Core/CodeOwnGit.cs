using System.Diagnostics;
using System.Text;

namespace Mason.Code;

/// <summary>What one Git call printed: bytes, because a file's content is not always text.</summary>
internal sealed record OwnGitResult(int Code, byte[] Output, string Error)
{
    public string Text => Encoding.UTF8.GetString(Output);
}

/// <summary>What a Git call may do beyond looking.</summary>
internal enum GitUse
{
    /// <summary>Mason's own look at the repository: none of its programs runs and nothing is fetched.</summary>
    Look,
    /// <summary>Adding files for a commit the user asked for. The filters run, as with the user's own "git add":
    /// without them a Git LFS file would be committed whole and an encrypted file in plain text.</summary>
    Add,
    /// <summary>A commit the user asked for. It is signed when they sign their commits, and the hooks they set up for all their
    /// repositories run; the programs for both are theirs, never the repository's.</summary>
    Commit,
    /// <summary>A push the user asked for: it may reach the network, and is signed like a commit.</summary>
    Push
}

/// <summary>
/// Every Git call Mason makes for itself (docs/design/review-fixes.md §4). A folder can bring a .git/config that names
/// programs: hooks, a file monitor, filters, a diff or text conversion program. None of them runs in these calls, and
/// submodules are not entered. The repository chooses the names of its filters and of the hooks in its configuration,
/// so those are switched off through the environment (GIT_CONFIG_KEY_n), where a name may hold any character; "-c" would
/// cut a name at its first "=". Git's housekeeping after a commit is left to the user's own next Git call: it can start a
/// program of the repository's too (gc.recentObjectsHook).
/// </summary>
internal static class CodeOwnGit
{
    static readonly string[] Always = ["-c", "core.fsmonitor=false", "-c", "maintenance.auto=false", "-c", "gc.auto=0"],
        // What the user set for their own diffs and patches changes nothing in Mason's (docs/design/review-fixes.md §24).
        Plain = new[] { "core.quotePath=false", "diff.noprefix=false", "diff.mnemonicPrefix=false", "diff.srcPrefix=a/", "diff.dstPrefix=b/", "diff.context=3", "diff.interHunkContext=0",
            "diff.suppressBlankEmpty=false", "diff.relative=false", "diff.orderFile=NUL", "apply.ignoreWhitespace=no" }.SelectMany(setting => new[] { "-c", setting }).ToArray(),
        // A commit's hooks inherit what is set here, so theirs is only what concerns the commit.
        Fixed = ["--no-pager", "--no-optional-locks", "--literal-pathspecs", "-c", "core.hooksPath=NUL", "-c", "submodule.recurse=false", .. Plain, .. Always];
    const string Probe = "mason.environment";

    /// <summary>The filters and hooks set up in the configuration (the repository's, the user's and the system's, with
    /// what they include), by section and name: "filter.lfs". Reading them runs nothing.</summary>
    internal static string[] Programs(string root, CancellationToken ct = default)
    {
        var said = Start(root, [], ["config", "--null", "--name-only", "--get-regexp", @"^(filter|hook|mason)\."], null, null, GitUse.Look, 30, long.MaxValue, ct, Probe);
        if (said.Code is not (0 or 1)) throw new InvalidDataException("git failed: " + said.Error.Trim());
        var keys = said.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var names = keys.Where(k => k != Probe && k.IndexOf('.') != k.LastIndexOf('.')).Select(k => k[..k.LastIndexOf('.')]).Distinct(StringComparer.Ordinal).ToArray();
        // A Git too old to read settings from the environment would run these programs, so it is not asked at all.
        if (names.Length > 0 && !keys.Contains(Probe)) throw new InvalidDataException("This repository uses Git filters or hooks, and Mason needs Git 2.31 or newer to work with those.");
        return names;
    }

    /// <summary>Runs Git in <paramref name="root"/> with the programs <see cref="Programs"/> named switched off.</summary>
    internal static OwnGitResult Run(string root, string[] programs, IEnumerable<string> args, byte[]? input = null, string? index = null,
        GitUse use = GitUse.Look, int seconds = 60, long limit = long.MaxValue, CancellationToken ct = default)
    {
        if (use is not (GitUse.Commit or GitUse.Push)) return Start(root, programs, args, input, index, use, seconds, limit, ct, null);
        var own = Own(root, use, ct);
        // The files of a commit went through their filters when they were added, so the commit itself needs none; but the
        // user's own hooks may call Git, and then find theirs as always.
        var off = use == GitUse.Push ? programs : programs.Where(p => p.StartsWith("hook.", StringComparison.Ordinal) ? own.Theirs.Contains(p) : !own.Hooks).ToArray();
        return Start(root, off, own.Arguments.Concat(args), input, index, use, seconds, limit, ct, null);
    }

    /// <summary>What a commit or a push takes from the user's own Git settings, whatever the repository's say: the programs that
    /// sign and, for a commit, the hooks. Whether to sign and with which key can be the repository's choice. Where the user
    /// set nothing, Git's usual program signs and no hook runs. <c>Theirs</c> names the hooks of the repository's configuration.</summary>
    internal static (string[] Arguments, HashSet<string> Theirs, bool Hooks) Own(string root, GitUse use, CancellationToken ct = default)
    {
        // Asked the way the commit runs, without the hooks folder Mason sets for its other calls: that one would answer here.
        var said = Start(root, [], ["config", "--show-scope", "--null", "--get-regexp", @"^(core\.hookspath|gpg\.(.+\.)?(program|defaultkeycommand)|hook\..+\.command)$"], null, null, GitUse.Commit, 30, long.MaxValue, ct, null);
        var own = new Dictionary<string, string>(StringComparer.Ordinal); var replaced = new HashSet<string>(StringComparer.Ordinal);
        var theirs = new HashSet<string>(StringComparer.Ordinal); bool hooks = false; string folder = "NUL";
        // A Git before 2.26 can't say whose settings these are, so its own programs are used.
        if (said.Code is not (0 or 1)) replaced.UnionWith(["gpg.openpgp.program", "gpg.x509.program", "gpg.ssh.program"]);
        var fields = said.Text.Split('\0');
        for (int i = 0; said.Code == 0 && i + 1 < fields.Length; i += 2)
        {
            var setting = fields[i + 1].Split('\n', 2); var value = setting.ElementAtOrDefault(1) ?? "";
            string key = setting[0] == "gpg.program" ? "gpg.openpgp.program" : setting[0]; // Git's older name for the same setting
            bool repository = fields[i] is "local" or "worktree";
            // A relative folder leads back into the repository.
            if (key == "core.hookspath") { if (!repository) folder = Path.IsPathFullyQualified(value) || value.StartsWith('~') || value.StartsWith('/') || value.StartsWith("%(prefix)/", StringComparison.Ordinal) ? value : "NUL"; }
            else if (key.StartsWith("hook.", StringComparison.Ordinal)) { if (repository) theirs.Add(key[..key.LastIndexOf('.')]); else hooks = true; }
            else if (repository) replaced.Add(key);
            else own[key] = value;
        }
        string[] signing = replaced.SelectMany(key => new[] { "-c", key + "=" + (own.GetValueOrDefault(key) ?? key switch
        {
            "gpg.openpgp.program" => "gpg", "gpg.x509.program" => "gpgsm", "gpg.ssh.program" => "ssh-keygen", _ => ""
        }) }).ToArray();
        return use == GitUse.Commit ? ([.. signing, "-c", "core.hooksPath=" + folder], theirs, hooks || folder != "NUL") : (signing, theirs, false);
    }

    /// <summary>One Git call off the caller's thread: what it printed, or an exception with Git's words when it failed.</summary>
    internal static Task<string> Ask(string root, IEnumerable<string> args, CancellationToken ct, string input = "", string? index = null, bool raw = false,
        GitUse use = GitUse.Look, int seconds = 60, long limit = 2 * 1024 * 1024) => Ask(root, args, Encoding.UTF8.GetBytes(input), ct, index, raw, use, seconds, limit);
    internal static Task<string> Ask(string root, IEnumerable<string> args, byte[] input, CancellationToken ct, string? index = null, bool raw = false,
        GitUse use = GitUse.Look, int seconds = 60, long limit = 2 * 1024 * 1024) => Task.Run(() =>
        {
            var said = Run(root, Programs(root, ct), args, input, index, use, seconds, limit, ct);
            if (said.Code != 0) throw new InvalidDataException("git failed: " + said.Error.Trim());
            return raw ? said.Text : said.Text.Trim();
        }, ct);

    static OwnGitResult Start(string root, string[] programs, IEnumerable<string> args, byte[]? input, string? index, GitUse use, int seconds, long limit, CancellationToken ct, string? probe)
    {
        ct.ThrowIfCancellationRequested();
        var git = CodePrograms.Find("git.exe", root) ?? throw new FileNotFoundException("Git is not installed, or not on PATH.");
        var settings = new ProcessStartInfo(git) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in (use == GitUse.Commit ? Always : Fixed).Concat(args)) settings.ArgumentList.Add(arg);
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG_PARAMETERS", "GIT_DIFF_OPTS" }) settings.Environment.Remove(key);
        if (index != null) settings.Environment["GIT_INDEX_FILE"] = index;
        // Settings the user's own environment gives Git this way stay; Mason's come after them, so they win.
        int count = settings.Environment.TryGetValue("GIT_CONFIG_COUNT", out var given) && int.TryParse(given, out var own) && own > 0 ? own : 0;
        void Set(string key, string value)
        {
            settings.Environment["GIT_CONFIG_KEY_" + count] = key;
            settings.Environment["GIT_CONFIG_VALUE_" + count++] = value;
        }
        if (probe != null) Set(probe, "1");
        foreach (var name in programs)
            if (name.StartsWith("hook.", StringComparison.Ordinal)) Set(name + ".enabled", "false");
            else if (use != GitUse.Add) { Set(name + ".clean", ""); Set(name + ".smudge", ""); Set(name + ".process", ""); Set(name + ".required", "false"); }
        settings.Environment["GIT_CONFIG_COUNT"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (use != GitUse.Push)
        {
            // A clone that left objects behind would fetch a missing one, with the ssh and credential programs its configuration names.
            settings.Environment["GIT_NO_LAZY_FETCH"] = "1";
            // The user's own hooks may well fetch.
            if (use != GitUse.Commit) settings.Environment["GIT_ALLOW_PROTOCOL"] = "none";
        }
        using var process = Process.Start(settings) ?? throw new IOException("Could not start git.");
        void Kill() { try { process.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } }
        using var stop = ct.Register(Kill);
        using var output = new MemoryStream();
        bool tooLong = false;
        var reading = Task.Run(() =>
        {
            var buffer = new byte[64 * 1024]; int read;
            while ((read = process.StandardOutput.BaseStream.Read(buffer)) > 0)
            {
                if (output.Length + read > limit) { tooLong = true; Kill(); return; }
                output.Write(buffer, 0, read);
            }
        }, CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            try { if (input is { Length: > 0 }) process.StandardInput.BaseStream.Write(input); process.StandardInput.Close(); }
            catch (IOException) { /* Git ended before it had read everything; its exit code and words say why. */ }
            var until = Stopwatch.StartNew();
            int Left() => (int)Math.Max(0, seconds * 1000L - until.ElapsedMilliseconds);
            bool ended;
            try { ended = process.WaitForExit(Left()) && Task.WaitAll([reading, errors], Left()); }
            catch (AggregateException e) { ct.ThrowIfCancellationRequested(); throw new IOException("git's answer could not be read.", e.InnerException); }
            if (!ended) { ct.ThrowIfCancellationRequested(); throw new IOException("git did not answer in time."); }
            ct.ThrowIfCancellationRequested();
            if (tooLong) throw new InvalidDataException("git printed more than Mason reads.");
            return new(process.ExitCode, output.ToArray(), errors.Result);
        }
        finally { if (!process.HasExited) Kill(); }
    }

    /// <summary>Of these changed files, the ones that are what Git has after all. With the filters off, Git takes a Git LFS file
    /// it looks at again for a changed one: the repository only holds a pointer to it, which names the same content.</summary>
    internal static HashSet<string> SameAsPointer(string root, string[] programs, IEnumerable<string> paths, CancellationToken ct)
    {
        var same = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, original) in Pointed(root, programs, "", paths, ct))
            try
            {
                using var file = File.OpenRead(Path.Combine(root, path));
                if (file.Length == original.Size && Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file)) == original.Hash) same.Add(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return same;
    }

    /// <summary>Of these files, the Git LFS ones, with the original each has in a commit (or, for "", in the index).</summary>
    internal static Dictionary<string, Version> Pointed(string root, string[] programs, string revision, IEnumerable<string> paths, CancellationToken ct)
    {
        var found = new Dictionary<string, Version>(StringComparer.Ordinal);
        var filtered = Filters(root, programs, paths, ct).Keys.ToArray();
        Versions(root, programs, filtered.Select(p => (revision + ":" + p, p)).ToArray(), long.MaxValue, null, (i, version) => { if (version.Hash != null && version.Bytes == null) found[filtered[i]] = version; }, ct);
        return found;
    }

    /// <summary>A new worktree is checked out with the filters off, so its Git LFS files are the pointers the repository holds.
    /// The ones whose original is on this PC get it, from the store all worktrees of a repository share.</summary>
    internal static void FillPointers(string root, CancellationToken ct)
    {
        var programs = Programs(root, ct);
        if (!programs.Contains("filter.lfs")) return;
        var listed = Run(root, programs, ["--no-literal-pathspecs", "ls-files", "-z", "--", ":(attr:filter=lfs)"], ct: ct);
        if (listed.Code != 0) return;
        foreach (var path in listed.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var file = new FileInfo(Path.Combine(root, path));
            if (!file.Exists || file.Length > 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            try { if (Pointer(File.ReadAllBytes(file.FullName)) is { } original && File.Exists(LfsOriginal(root, original.Hash))) File.Copy(LfsOriginal(root, original.Hash), file.FullName, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- versions of files ------------------------------------------------------------------------------------

    /// <summary>The filter each of these files goes through, by path, for the ones that have one.</summary>
    static Dictionary<string, string> Filters(string root, string[] programs, IEnumerable<string> paths, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var configured = programs.Where(p => p.StartsWith("filter.", StringComparison.Ordinal)).Select(p => p[7..]).ToHashSet(StringComparer.Ordinal);
        if (configured.Count == 0) return found;
        var said = Run(root, programs, ["check-attr", "-z", "--stdin", "filter"], Encoding.UTF8.GetBytes(string.Concat(paths.Distinct(StringComparer.Ordinal).Select(p => p + "\0"))), ct: ct);
        if (said.Code != 0) throw new InvalidDataException("git failed: " + said.Error.Trim());
        var fields = said.Text.Split('\0');
        for (int i = 0; i + 2 < fields.Length; i += 3)
            if (configured.Contains(fields[i + 2])) found[fields[i]] = fields[i + 2];
        return found;
    }

    /// <summary>One version of a file in the repository, as the project folder would hold it (line endings included).
    /// <see cref="Bytes"/> is null for a Git LFS file, whose content <see cref="Hash"/> names, and for one that is over the size
    /// limit. <see cref="Hash"/> is null when the version can't be read: Git no longer has it, or only a filter program could
    /// turn what Git has into the file.</summary>
    internal sealed record Version(string? Hash, long Size, byte[]? Bytes, bool TooLarge = false)
    {
        internal static readonly Version Unreadable = new(null, -1, null);
    }

    /// <summary>Reads versions by their Git object ids, a few megabytes at a time, and hands each to <paramref name="found"/>.
    /// <paramref name="onDisk"/> gives the file as it is in the folder now, when it is there: its line endings say which of
    /// the two forms Git knows (as stored, or as it would check it out) the folder uses.</summary>
    internal static void Versions(string root, string[] programs, IReadOnlyList<(string Id, string Path)> asked, long largest, Func<int, byte[]?>? onDisk, Action<int, Version> found, CancellationToken ct)
    {
        if (asked.Count == 0) return;
        var filters = Task.Run(() => Filters(root, programs, asked.Select(a => a.Path), ct), ct);
        var sizes = Run(root, programs, ["cat-file", "--batch-check", "--buffer"], Encoding.UTF8.GetBytes(string.Concat(asked.Select(a => a.Id + "\n"))), ct: ct);
        var lines = sizes.Code == 0 ? sizes.Text.Split('\n') : [];
        Dictionary<string, string> filtered;
        try { filtered = filters.GetAwaiter().GetResult(); }
        catch (AggregateException e) when (e.InnerException != null) { throw e.InnerException; }
        var read = new List<(int At, long Size, bool AsStored)>(); long waiting = 0;
        for (int i = 0; i < asked.Count; i++)
        {
            var parts = i < lines.Length ? lines[i].Split(' ') : [];
            if (parts.Length != 3 || parts[1] != "blob" || !long.TryParse(parts[2], out var size)) { found(i, Version.Unreadable); continue; }
            bool pointer = filtered.ContainsKey(asked[i].Path);
            // A filtered file is one Mason can read only when what Git has is a Git LFS pointer (or nothing at all).
            if (pointer && size > 1024) { found(i, Version.Unreadable); continue; }
            if (size > largest) { found(i, new(null, size, null, TooLarge: true)); continue; }
            read.Add((i, size, pointer)); waiting += size;
            if (waiting > 32L << 20) { Read(); read.Clear(); waiting = 0; }
        }
        Read();

        void Read()
        {
            foreach (var asStored in new[] { false, true })
            {
                var group = read.Where(r => r.AsStored == asStored).ToArray();
                if (group.Length == 0) continue;
                var contents = Contents(root, programs, group.Select(r => asked[r.At]).ToArray(), asStored, ct);
                for (int k = 0; k < group.Length; k++)
                {
                    var (at, size, _) = group[k]; var bytes = contents[k];
                    if (bytes == null) found(at, Version.Unreadable);
                    else if (asStored && bytes.Length > 0) found(at, Pointer(bytes) is { } original ? new(original.Hash, original.Size, null) : Version.Unreadable);
                    else
                    {
                        // Another length than the stored one: Git converted it.
                        if (bytes.Length != size && onDisk?.Invoke(at) is { } disk) bytes = LikeDisk(bytes, disk);
                        found(at, new(CodeProtocol.Hash(bytes), bytes.Length, bytes));
                    }
                }
            }
        }
    }

    /// <summary>These files as HEAD has them, by path; one HEAD does not have, or whose version can't be read, is left out.</summary>
    internal static Dictionary<string, byte[]> AtHead(string root, string[] paths, CancellationToken ct)
    {
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (paths.Length == 0) return found;
        var programs = Programs(root, ct);
        var names = Run(root, programs, ["cat-file", "--batch-check", "--buffer"], Encoding.UTF8.GetBytes(string.Concat(paths.Select(p => "HEAD:" + p + "\n"))), ct: ct);
        var asked = names.Text.Split('\n').Zip(paths).Where(p => p.First.Split(' ') is { Length: 3 } said && said[1] == "blob" && said[0].All(char.IsAsciiHexDigitLower)).Select(p => (Id: p.First.Split(' ')[0], Path: p.Second)).ToArray();
        Versions(root, programs, asked, CodeSnapshots.MaxFileBytes, i =>
        {
            try { return File.ReadAllBytes(Path.Combine(root, asked[i].Path)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }, (i, version) => { if (version.Bytes != null) found[asked[i].Path] = version.Bytes; }, ct);
        return found;
    }

    /// <summary>The contents of these objects in one call: as Git would check them out, or as it stores them.</summary>
    static byte[]?[] Contents(string root, string[] programs, (string Id, string Path)[] asked, bool asStored, CancellationToken ct)
    {
        var found = new byte[]?[asked.Length];
        // Git gives the stored size even when it converts the content, so a line of its own marks where each one starts.
        var mark = Encoding.ASCII.GetBytes("mason-" + Guid.NewGuid().ToString("N"));
        string[] args = ["cat-file", "--buffer", "--batch=" + Encoding.ASCII.GetString(mark), .. asStored ? Array.Empty<string>() : ["--filters"]];
        var said = Run(root, programs, args, Encoding.UTF8.GetBytes(string.Concat(asked.Select(a => asStored ? a.Id + "\n" : a.Id + " " + a.Path + "\n"))), ct: ct);
        if (said.Code != 0) return found;
        var output = said.Output.AsSpan(); byte[] next = [(byte)'\n', .. mark, (byte)'\n'];
        if (!output.StartsWith(next.AsSpan(1))) return found;
        int at = next.Length - 1;
        for (int i = 0; i < asked.Length; i++)
        {
            int end = i + 1 < asked.Length ? output[at..].IndexOf(next) : output.Length - at - 1;
            if (end < 0) { Array.Clear(found); return found; }
            found[i] = output.Slice(at, end).ToArray();
            at += end + next.Length;
        }
        return found;
    }

    /// <summary>The original a Git LFS pointer stands for, or null when this is not one Mason can follow.</summary>
    internal static (string Hash, long Size)? Pointer(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > 1024) return null;
        var lines = Encoding.UTF8.GetString(bytes).Split('\n');
        if (!lines[0].StartsWith("version https://git-lfs.github.com/spec/", StringComparison.Ordinal) || lines.Any(l => l.StartsWith("ext-", StringComparison.Ordinal))) return null;
        var hash = lines.FirstOrDefault(l => l.StartsWith("oid sha256:", StringComparison.Ordinal))?[11..].Trim();
        var size = lines.FirstOrDefault(l => l.StartsWith("size ", StringComparison.Ordinal))?[5..].Trim();
        return hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower) && long.TryParse(size, out var bytesLong) ? (hash, bytesLong) : null;
    }

    /// <summary>Where Git LFS keeps an original in this repository. The file is there only when it was downloaded or added here.</summary>
    internal static string LfsOriginal(string root, string hash)
    {
        var git = Folder(root);
        try
        {
            // A linked worktree's own folder names the one all worktrees share.
            var common = Path.Combine(git, "commondir");
            if (File.Exists(common)) git = Path.GetFullPath(Path.Combine(git, File.ReadAllText(common).Trim()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return Path.Combine(git, "lfs", "objects", hash[..2], hash[2..4], hash);
    }

    /// <summary>The checkout's Git folder; the project may be a folder inside the checkout. A linked worktree's .git is a file
    /// that names it.</summary>
    static string Folder(string root)
    {
        for (var at = root; at != null; at = Path.GetDirectoryName(at))
        {
            var git = Path.Combine(at, ".git");
            if (File.Exists(Path.Combine(git, "HEAD"))) return git;
            try { if (File.Exists(git) && File.ReadAllText(git).Trim() is { } link && link.StartsWith("gitdir:", StringComparison.Ordinal)) return Path.GetFullPath(Path.Combine(at, link[7..].Trim())); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return Path.Combine(root, ".git");
    }

    /// <summary>Whether the folder belongs to a Git checkout, as its top or inside it.</summary>
    internal static bool InCheckout(string root) => File.Exists(Path.Combine(Folder(root), "HEAD"));

    /// <summary>Where a folder lies in its repository: the repository's top, where Git's names for files begin, and the folder's path
    /// from there ("" or "apps/web/"), as Git writes it. Null when it lies in none.</summary>
    internal static (string Top, string Folder)? Place(string root, CancellationToken ct)
    {
        try
        {
            var answer = Run(root, Programs(root, ct), ["rev-parse", "--is-inside-work-tree", "--show-prefix", "--show-cdup", "--show-toplevel"], ct: ct);
            var said = answer.Text.Split('\n');
            if (answer.Code != 0 || said.Length < 4 || said[0].Trim() != "true") return null;
            // A drive letter can stand for a folder inside the repository, and then the way up ends below the top; but a Git from
            // another toolset names the top in a way Windows doesn't know ("/c/work").
            return (Path.TrimEndingDirectorySeparator(Path.IsPathFullyQualified(said[3]) ? Path.GetFullPath(said[3]) : Path.GetFullPath(Path.Combine(root, said[2]))), said[1]);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>Whether a merge, rebase, cherry-pick or revert was begun and not finished: the next commit would conclude it.</summary>
    internal static bool MidMerge(string root) =>
        new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply" }.Any(name => Path.Exists(Path.Combine(Folder(root), name)));

    /// <summary>Whether another Git program is changing the list of staged files, after a short wait for it to end.</summary>
    internal static async Task<bool> Busy(string root)
    {
        var locked = Path.Combine(Folder(root), "index.lock");
        for (int i = 0; i < 20; i++) { if (!File.Exists(locked)) return false; await Task.Delay(100); }
        return true;
    }

    static (bool CrLf, bool Lf, bool Binary) Endings(ReadOnlySpan<byte> bytes)
    {
        bool crlf = false, lf = false;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0) return (false, false, true);
            if (bytes[i] == '\n') { if (i > 0 && bytes[i - 1] == '\r') crlf = true; else lf = true; }
        }
        return (crlf, lf, false);
    }

    /// <summary>A version with the line endings the folder uses for this file: Git may be set to check text out with CRLF while
    /// the file, written by a tool, has LF only.</summary>
    static byte[] LikeDisk(byte[] version, byte[] disk)
    {
        var mine = Endings(version); var there = Endings(disk);
        if (mine.Binary || there.Binary || !mine.CrLf || mine.Lf || there.CrLf || !there.Lf) return version;
        return WithoutCr(version);
    }

    internal static byte[] WithoutCr(ReadOnlySpan<byte> bytes)
    {
        var text = new byte[bytes.Length]; int length = 0;
        for (int i = 0; i < bytes.Length; i++) if (bytes[i] != '\r' || i + 1 >= bytes.Length || bytes[i + 1] != '\n') text[length++] = bytes[i];
        Array.Resize(ref text, length);
        return text;
    }

    /// <summary>Text with LF line endings, with CRLF instead.</summary>
    internal static byte[] WithCr(ReadOnlySpan<byte> bytes)
    {
        var text = new byte[bytes.Length + bytes.Count((byte)'\n')]; int length = 0;
        foreach (var b in bytes) { if (b == '\n') text[length++] = (byte)'\r'; text[length++] = b; }
        return text;
    }

    /// <summary>Git's name for a file's content, in the hash this repository uses (told by the length of <paramref name="like"/>).</summary>
    internal static string ObjectId(ReadOnlySpan<byte> bytes, string like)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(like.Length == 64 ? System.Security.Cryptography.HashAlgorithmName.SHA256 : System.Security.Cryptography.HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob " + bytes.Length + "\0"));
        hash.AppendData(bytes);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
