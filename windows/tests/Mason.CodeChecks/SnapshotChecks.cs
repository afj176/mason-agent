using System.Runtime.InteropServices;
using System.Text.Json;
using Mason.Code;

/// <summary>
/// Runtime snapshot lifecycle (docs/design/sandbox.md §9): snapshots are compressed, a process's lease keeps another Mason
/// build from moving a snapshot it uses (takeover still works once nobody holds it), and the prune removes only snapshots
/// nobody holds that are unused or replaced, plus leftovers, and nothing else in the cache.
/// </summary>
public static class SnapshotChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var area = Path.Combine(root, "snapshots-" + Guid.NewGuid().ToString("N")[..6]);
        var workspace = Path.Combine(area, "project"); Directory.CreateDirectory(workspace);
        var cache = CodeSandboxTools.CacheRoot;
        if (CodeShells.Find(CodeShellKind.GitBash) is string bash && CodeSandboxTools.GitBashAutoAvailable)
        {
            var prepared = CodeSandboxTools.Prepare(bash, workspace);
            var git = prepared.Roots.Single(r => Path.GetFileName(r).StartsWith("git-", StringComparison.Ordinal));
            long logical = 0, stored = 0;
            foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories))
            {
                logical += new FileInfo(file).Length;
                uint low = GetCompressedFileSize(file, out uint high); stored += low == uint.MaxValue ? new FileInfo(file).Length : (long)high << 32 | low;
            }
            if (CodeSnapshotCompression.Unavailable != 0) Console.WriteLine($"NOTE snapshot compression was not checked: this volume cannot compress files (Windows error {CodeSnapshotCompression.Unavailable})");
            else check(stored < logical * 0.8, $"the Git snapshot is stored compressed: {stored >> 20} MB on disk for {logical >> 20} MB of files (last compression error {CodeSnapshotCompression.LastError})");
            var run = await CodeCommand.Run(bash, ["--noprofile", "--norc", "-c", "echo from-compressed; git --version"], workspace, default, workspace);
            check(run.ExitCode == 0 && run.Output.Contains("from-compressed") && run.Output.Contains("git version"), "Git Bash and git run from the compressed snapshot: " + run.Output.Trim().Split('\n')[0]);

            // Another Mason build takes a snapshot over by renaming it: refused while this process holds its lease.
            var moved = Path.Combine(cache, "git-" + Guid.NewGuid().ToString("N")[..16]);
            bool refused; try { Directory.Move(git, moved); refused = false; } catch (IOException) { refused = true; }
            check(refused && Directory.Exists(git), "a snapshot this process leased cannot be moved by another build (the takeover) or pruned");
            check(!CodeSandboxTools.Prune(TimeSpan.Zero, TimeSpan.Zero).Contains(git, StringComparer.OrdinalIgnoreCase) && Directory.Exists(git), "the prune leaves a leased snapshot even when told everything is unused");

            // Once no process holds it, a newer build still takes it over instead of copying Git again.
            CodeSandboxTools.ReleaseLeasesForChecks();
            Directory.Move(git, moved);
            var started = DateTime.UtcNow;
            var again = CodeSandboxTools.Prepare(bash, workspace);
            check(again.Roots.Contains(git, StringComparer.OrdinalIgnoreCase) && Directory.Exists(git) && !Directory.Exists(moved), $"an unleased snapshot of the same project and Git install is taken over ({(int)(DateTime.UtcNow - started).TotalSeconds} s)");
            var after = await CodeCommand.Run(bash, ["--noprofile", "--norc", "-c", "echo after-takeover"], workspace, default, workspace);
            check(after.ExitCode == 0 && after.Output.Contains("after-takeover"), "Git Bash runs from the taken-over snapshot: " + after.Output.Trim().Split('\n')[0]);
        }
        else Console.WriteLine("NOTE Git Bash is not available in Auto here; the compression and lease checks did not run");

        // The prune, on made-up snapshots beside the real ones.
        Directory.CreateDirectory(cache);
        string Fake(string name, string kind, string source, double daysIdle)
        {
            var folder = Path.Combine(cache, name); Directory.CreateDirectory(Path.Combine(folder, "bin"));
            var program = Path.Combine(folder, "bin", "tool.exe"); File.WriteAllText(program, "x"); File.SetAttributes(program, FileAttributes.ReadOnly);
            var record = Path.Combine(folder, "snapshot.json"); File.WriteAllText(record, JsonSerializer.Serialize(new { kind, source, workspaceBinding = (string?)null }));
            var when = DateTime.UtcNow.AddDays(-daysIdle); File.SetLastWriteTimeUtc(record, when); Directory.SetLastWriteTimeUtc(folder, when);
            return folder;
        }
        string Hex() => Guid.NewGuid().ToString("N")[..16];
        var source = Path.Combine(area, "fake-runtime-" + Hex());
        var old = Fake("node-" + Hex(), "node", source, 20);
        var replaced = Fake("node-" + Hex(), "node", source, 2);
        var current = Fake("node-" + Hex(), "node", source, 0);
        var recentReplaced = Fake("python-" + Hex(), "python", source, 0.1);
        var recentCurrent = Fake("python-" + Hex(), "python", source, 0);
        var held = Fake("dotnet-" + Hex(), "dotnet", source, 30);
        var retired = Path.Combine(cache, "retired-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(retired);
        var stuck = Path.Combine(retired, "left.dll"); File.WriteAllText(stuck, "x"); File.SetAttributes(stuck, FileAttributes.ReadOnly);
        var staging = Path.Combine(cache, "node-" + Hex() + ".staging-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging); Directory.SetLastWriteTimeUtc(staging, DateTime.UtcNow.AddDays(-2));
        var other = Path.Combine(cache, "keep-me"); Directory.CreateDirectory(other); Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-90));
        using (var otherProcess = new FileStream(Path.Combine(held, ".in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            File.SetLastWriteTimeUtc(Path.Combine(held, ".in-use"), DateTime.UtcNow.AddDays(-30));
            var removed = CodeSandboxTools.Prune(TimeSpan.FromDays(14), TimeSpan.FromDays(1));
            check(!Directory.Exists(old) && removed.Contains(old), "the prune removes a snapshot unused for 14 days");
            check(!Directory.Exists(replaced) && Directory.Exists(current), "the prune removes a replaced snapshot unused for a day and keeps the newest one");
            check(Directory.Exists(recentReplaced) && Directory.Exists(recentCurrent), "the prune keeps a replaced snapshot used within the day");
            check(Directory.Exists(held), "the prune keeps a snapshot another process holds open, however old");
        }
        check(!Directory.Exists(retired) && !Directory.Exists(staging), "the prune finishes an earlier removal (read-only files included) and removes a preparation left two days ago");
        check(Directory.Exists(other), "the prune leaves folders in the cache that are not snapshots");
        foreach (var folder in new[] { current, recentReplaced, recentCurrent, held, other })
            if (Directory.Exists(folder)) { foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); Directory.Delete(folder, true); }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetCompressedFileSizeW")] static extern uint GetCompressedFileSize(string path, out uint high);
}
