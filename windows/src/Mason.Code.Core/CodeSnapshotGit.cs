using System.Diagnostics;
using System.Text;

namespace Mason.Code;

/// <summary>
/// Undo snapshots in a Git repository (docs/design/agent-loop.md §9), the same way Linux and macOS take them: git status
/// names the files that differ from HEAD, and only those are read. A file a Git snapshot leaves out is as HEAD has it,
/// so each listed file also records HEAD's version of itself (its base), for undo. Git runs with the repository's hooks,
/// file monitor and filter programs turned off, as every Git call Mason makes for itself does.
/// </summary>
static class CodeSnapshotGit
{
    sealed record Index(string? Head, Dictionary<string, SnapshotFile> Files);

    /// <summary>The snapshot, or null when the folder is not the top of a Git checkout or Git could not answer (the caller then walks the folder).</summary>
    internal static WorkspaceSnapshot? Capture(string root, string folder, Func<string, byte[], string> store, Func<string, bool> stored, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git"))) return null;
        long started = DateTime.UtcNow.Ticks;
        string[] options;
        byte[] status;
        string? head;
        try
        {
            options = Options(root, ct);
            var (code, said) = Run(root, options, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=all", "--no-renames"], null, ct);
            if (code != 0) return null;
            status = said;
            var (headCode, headText) = Run(root, options, ["rev-parse", "-q", "--verify", "HEAD"], null, ct);
            head = headCode == 0 ? Encoding.UTF8.GetString(headText).Trim() : null;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { return null; }

        var indexPath = Path.Combine(folder, "git-index.json");
        var previous = CodeSnapshots.ReadJsonFile<Index>(indexPath);
        var known = previous?.Files ?? new Dictionary<string, SnapshotFile>(StringComparer.OrdinalIgnoreCase);
        bool sameHead = previous != null && previous.Head == head;
        var ignore = new CodeIgnore(root);
        var files = new List<SnapshotFile>(); var needBase = new List<int>(); bool truncated = false;
        foreach (var record in Encoding.UTF8.GetString(status).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();
            if (record.Length < 4) continue;
            var pair = record[..2]; var path = record[3..].Replace('\\', '/');
            // A nested repository shows as its folder; Mason's own scratch space and protected names are never project files.
            if (path.EndsWith('/') || path.Split('/').Any(CodeWorkspace.Forbidden) || path.StartsWith(CodeWorkspace.SandboxFolder + "/", StringComparison.OrdinalIgnoreCase)) continue;
            if (ignore.Ignored(path, false)) continue;
            if (files.Count >= CodeSnapshots.MaxFiles) { truncated = true; break; }
            bool inHead = head != null && pair != "??" && pair[0] != 'A';
            known.TryGetValue(path, out var before);
            string? baseHash = inHead && sameHead && before?.Base is { } b && stored(b) ? b : null;
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            SnapshotFile entry;
            var info = new FileInfo(full);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (info.Exists) continue;
                entry = new(path, -1, -1, "") { Missing = true };
            }
            else if (info.Length > CodeSnapshots.MaxFileBytes) { truncated = true; continue; }
            else
            {
                long written = info.LastWriteTimeUtc.Ticks;
                if (before is { Missing: false } && before.Size == info.Length && before.Written == written && stored(before.Hash)) entry = new(path, before.Size, written, before.Hash);
                else
                {
                    byte[] bytes;
                    try { bytes = File.ReadAllBytes(full); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                    entry = new(path, bytes.Length, written, store(CodeProtocol.Hash(bytes), bytes));
                }
            }
            files.Add(entry with { Base = baseHash });
            if (inHead && baseHash == null) needBase.Add(files.Count - 1);
        }
        // HEAD's version of the files that need one, in one Git call, checked out the way the work tree has them (line endings).
        if (needBase.Count > 0)
        {
            var asked = string.Concat(needBase.Select(i => "HEAD:" + files[i].Path + "\n"));
            var bases = Bases(root, options, asked, needBase.Count, ct);
            for (int i = 0; i < needBase.Count; i++)
                if (bases[i] is { } data) files[needBase[i]] = files[needBase[i]] with { Base = store(CodeProtocol.Hash(data), data) };
        }
        var snapshot = new WorkspaceSnapshot(Guid.NewGuid(), DateTimeOffset.UtcNow, files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray(), truncated) { Git = true, Head = head };
        // A file written within the settle window is read again next time rather than trusted by size and write time.
        CodeSnapshots.WriteJsonFile(indexPath, new Index(head, snapshot.Files.ToDictionary(f => f.Path, f => f.Written >= started - CodeSnapshots.SettleTicks ? f with { Written = -1 } : f, StringComparer.OrdinalIgnoreCase)));
        return snapshot;
    }

    /// <summary>Each asked-for blob, or null when HEAD has none. Tries the checkout conversion first (--filters).</summary>
    static byte[]?[] Bases(string root, string[] options, string asked, int count, CancellationToken ct)
    {
        foreach (var filters in new[] { true, false })
        {
            try
            {
                var (code, output) = Run(root, options, filters ? ["cat-file", "--batch", "--filters"] : ["cat-file", "--batch"], Encoding.UTF8.GetBytes(asked), ct);
                if (code != 0) continue;
                var found = new byte[]?[count]; int at = 0;
                for (int i = 0; i < count && at < output.Length; i++)
                {
                    int end = Array.IndexOf(output, (byte)'\n', at);
                    if (end < 0) break;
                    var header = Encoding.UTF8.GetString(output, at, end - at).Split(' ');
                    at = end + 1;
                    if (header.Length != 3 || !long.TryParse(header[2], out var size)) continue;
                    if (at + size > output.Length) break;
                    if (header[1] == "blob") found[i] = output.AsSpan(at, (int)size).ToArray();
                    at += (int)size + 1;
                }
                return found;
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        }
        return new byte[]?[count];
    }

    /// <summary>The repository's hooks, file monitor and filter programs off, as for every Git call Mason makes itself.</summary>
    static string[] Options(string root, CancellationToken ct)
    {
        var options = new List<string> { "-c", "core.hooksPath=NUL", "-c", "core.fsmonitor=false", "-c", "submodule.recurse=false", "--no-optional-locks", "--literal-pathspecs" };
        var (code, keys) = Run(root, [], ["config", "--null", "--name-only", "--list"], null, ct);
        if (code != 0) return options.ToArray();
        foreach (var prefix in Encoding.UTF8.GetString(keys).Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(k => k.StartsWith("filter.", StringComparison.OrdinalIgnoreCase))
                     .Select(k => k[..k.LastIndexOf('.')]).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var setting in new[] { ".clean=", ".smudge=", ".process=", ".required=false" }) { options.Add("-c"); options.Add(prefix + setting); }
        return options.ToArray();
    }

    static (int Code, byte[] Output) Run(string root, string[] options, string[] args, byte[]? input, CancellationToken ct)
    {
        var settings = new ProcessStartInfo(CodeCommand.ResolveExecutable("git", root)) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in options.Concat(args)) settings.ArgumentList.Add(arg);
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT" }) settings.Environment.Remove(key);
        using var process = Process.Start(settings) ?? throw new IOException("Could not start git.");
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output, ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            if (input != null) process.StandardInput.BaseStream.Write(input);
            process.StandardInput.Close();
            if (!process.WaitForExit(60_000)) throw new TimeoutException("git did not answer within a minute.");
            reading.Wait(ct); errors.Wait(ct);
            return (process.ExitCode, output.ToArray());
        }
        finally { if (!process.HasExited) { try { process.Kill(true); } catch (InvalidOperationException) { } } }
    }
}
