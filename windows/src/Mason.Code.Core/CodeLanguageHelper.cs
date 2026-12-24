using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>
/// harness-speed §9: one long-lived Jedi or TypeScript helper per workspace and language, reused across writes and
/// requests, instead of a cold helper process for every check. Requests are line-delimited JSON over standard input and
/// output; the helper keeps its copy of the project's source, so each request carries only the files that changed since
/// the last one (by write time and size) and the paths that are gone. A helper that dies, times out or answers wrongly is
/// stopped, and the caller falls back to the one-shot helper. Helpers stop when the app or CLI exits (<see cref="StopAll"/>,
/// also on process exit), when their workspace is closed (<see cref="Stop"/>), or after fifteen idle minutes.
/// </summary>
public sealed class CodeLanguageHelper : IDisposable
{
    static readonly object registry = new();
    static readonly Dictionary<string, CodeLanguageHelper> live = new(StringComparer.OrdinalIgnoreCase);
    static int started;
    static Timer? idleTimer;
    /// <summary>Off only to measure or test the one-shot path.</summary>
    public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable("MASON_LANGUAGE_HELPER") != "0";
    /// <summary>How many helpers this process has started.</summary>
    public static int Started => Volatile.Read(ref started);
    /// <summary>How many helpers are running now.</summary>
    public static int Running { get { lock (registry) return live.Count; } }
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);
    const int MaxFiles = 400, MaxBytes = 4_000_000;

    readonly Process process;
    readonly string key;
    readonly SemaphoreSlim gate = new(1, 1);
    /// <summary>What the helper holds: each file's write time and length when it was last sent.</summary>
    readonly Dictionary<string, (DateTime Written, long Length)> held = new(StringComparer.OrdinalIgnoreCase);
    bool reset = true, dead;
    int nextId;
    long lastUsed = Environment.TickCount64;

    CodeLanguageHelper(string key, string exe, IEnumerable<string> args, string directory)
    {
        this.key = key;
        var settings = new ProcessStartInfo(exe)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) settings.ArgumentList.Add(arg);
        foreach (var name in new[] { "NODE_OPTIONS", "NODE_PATH", "PYTHONPATH", "PYTHONHOME", "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT" }) settings.Environment.Remove(name);
        process = Process.Start(settings) ?? throw new IOException("Could not start " + Path.GetFileName(exe));
        // What it prints on standard error is not used, but it must not fill the pipe.
        CodeOwnedHelper.OnItsOwnThread(() => process.StandardError.BaseStream.CopyTo(Stream.Null));
        Interlocked.Increment(ref started);
    }

    /// <summary>The helper's answer (its JSON line) to a query about <paramref name="main"/>, or null when the long-lived
    /// helper could not answer and the caller should run the one-shot helper.</summary>
    internal static async Task<string?> Ask(CodeWorkspace scope, bool python, string exe, string script, string directory, CodeFile main,
        string[] extensions, int line, int column, string mode, CancellationToken ct)
    {
        if (!Enabled) return null;
        string key = scope.Root + "|" + (python ? "python" : "typescript");
        CodeLanguageHelper? helper;
        lock (registry)
        {
            if (!live.TryGetValue(key, out helper) || helper.dead)
            {
                try { helper = new(key, exe, python ? ["-I", "-B", script, "--serve"] : [script, "--serve"], directory); }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
                live[key] = helper;
                idleTimer ??= new Timer(_ => StopIdle(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            }
        }
        return await helper.Query(scope, main, extensions, line, column, mode, ct);
    }

    async Task<string?> Query(CodeWorkspace scope, CodeFile main, string[] extensions, int line, int column, string mode, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (dead) return null;
            lastUsed = Environment.TickCount64;
            // Only what changed since the last request goes over: the file just written, and any other source file whose
            // write time or size moved. Paths no longer listed are removed from the helper's copy.
            var inventory = scope.Files(".", 1000);
            var files = new Dictionary<string, string>(StringComparer.Ordinal) { [main.Path] = main.Content };
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { main.Path };
            bool partial = inventory.Truncated;
            if (reset) held.Clear();
            long size = main.Content.Length; int count = 1;
            var stamps = new Dictionary<string, (DateTime, long)>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in inventory.Files)
            {
                if (path.Equals(main.Path, StringComparison.OrdinalIgnoreCase) || !extensions.Contains(Path.GetExtension(path).ToLowerInvariant())) continue;
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(Path.Combine(scope.Root, path));
                if (!info.Exists) continue;
                if (size + info.Length > MaxBytes || count >= MaxFiles) { partial = true; break; }
                listed.Add(path); size += info.Length; count++;
                var stamp = (info.LastWriteTimeUtc, info.Length);
                if (held.TryGetValue(path, out var known) && known == stamp) continue;
                try { files[path] = scope.Read(path).Content; stamps[path] = stamp; }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { partial = true; listed.Remove(path); }
            }
            var removed = held.Keys.Where(p => !listed.Contains(p)).ToArray();
            int id = ++nextId;
            var request = JsonSerializer.Serialize(new { id, path = main.Path, line, column, mode, files, removed, partial, reset });
            // From here the helper's copy changes; if anything goes wrong it is stopped, so the next request starts clean.
            try
            {
                await process.StandardInput.WriteLineAsync(request.AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
                reset = false;
                foreach (var path in removed) held.Remove(path);
                foreach (var (path, stamp) in stamps) held[path] = stamp;
                // The file the check is about is always sent; its stamp lets a later check of another file skip it. The
                // text sent was captured at the edit, so the stamp is kept only while the disk still holds that text:
                // a file changed since then goes over again next time.
                held.Remove(main.Path);
                try
                {
                    var mainInfo = new FileInfo(Path.Combine(scope.Root, main.Path));
                    if (mainInfo.Exists)
                    {
                        var mainStamp = (mainInfo.LastWriteTimeUtc, mainInfo.Length);
                        if (scope.Read(main.Path).Content == main.Content) held[main.Path] = mainStamp;
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timer.CancelAfter(TimeSpan.FromSeconds(25));
                while (true)
                {
                    var answer = await process.StandardOutput.ReadLineAsync(timer.Token) ?? throw new IOException("The language helper stopped.");
                    if (answer.Length > 2_000_000) throw new InvalidDataException("The language helper's answer is too large.");
                    var node = JsonNode.Parse(answer);
                    // An answer to an earlier request that was given up on is skipped.
                    if (node?["id"] is JsonValue value && value.TryGetValue<int>(out var answered) && answered != id) continue;
                    if (node?["error"] != null) { reset = true; return null; }
                    lastUsed = Environment.TickCount64;
                    return answer;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Kill(); return null; }
            catch (OperationCanceledException) { reset = true; throw; }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or InvalidOperationException or ObjectDisposedException) { Kill(); return null; }
        }
        finally { gate.Release(); }
    }

    void Kill()
    {
        dead = true;
        lock (registry) { if (live.TryGetValue(key, out var current) && current == this) live.Remove(key); }
        try { process.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
        try { if (!process.HasExited) process.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }

    public void Dispose() => Kill();

    /// <summary>Stops the helpers of one workspace (its session ended or the project was closed).</summary>
    public static void Stop(string workspace)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        CodeLanguageHelper[] doomed;
        lock (registry) doomed = live.Where(p => p.Key.StartsWith(root + "|", StringComparison.OrdinalIgnoreCase)).Select(p => p.Value).ToArray();
        foreach (var helper in doomed) helper.Kill();
    }

    /// <summary>Stops every helper: the app or CLI is closing.</summary>
    public static void StopAll()
    {
        CodeLanguageHelper[] doomed;
        lock (registry) { doomed = live.Values.ToArray(); idleTimer?.Dispose(); idleTimer = null; }
        foreach (var helper in doomed) helper.Kill();
    }

    static void StopIdle()
    {
        CodeLanguageHelper[] idle;
        lock (registry) idle = live.Values.Where(h => Environment.TickCount64 - Volatile.Read(ref h.lastUsed) > IdleLimit.TotalMilliseconds).ToArray();
        foreach (var helper in idle)
        {
            // A helper answering a request now is left alone.
            if (!helper.gate.Wait(0)) continue;
            try { helper.Kill(); } finally { helper.gate.Release(); }
        }
    }

    static CodeLanguageHelper() => AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAll();
}
