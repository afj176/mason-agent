using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason;

public sealed record LlamaBuildInfo(string Path, int? Build, string Version, IReadOnlySet<string> Architectures, string Backend);
/// <summary>runtime-check.json: the newest llama.cpp release for a backend, as last checked.</summary>
public sealed record LlamaRuntimeCheck(DateTimeOffset? Checked = null, int? Build = null, string? Tag = null, string? Page = null, string? Backend = null, string? Server = null, int? Have = null, string? Label = null)
{
    /// <summary>The models <see cref="LacksIn"/> (a build, as LlamaRuntime.Stamp names it) turned out too old for, wholly or for their images.</summary>
    public string[] Lacks { get; init; } = [];
    public string? LacksIn { get; init; }
    /// <summary>The models whose own prediction layers <see cref="UnpredictedIn"/> could not use.</summary>
    public string[] Unpredicted { get; init; } = [];
    public string? UnpredictedIn { get; init; }
}
/// <summary>"llama.cpp b&lt;New&gt; is out · You have b&lt;Old&gt; · &lt;Label&gt;", for a build Mason manages.</summary>
public sealed record LlamaNotice(int New, int Old, string Label, string Tag, Uri Page, string Backend);
public sealed record LlamaAsset(string Name, long Size, string Sha256, Uri Url);
public sealed record LlamaRelease(int Build, string Tag, DateTimeOffset Published, Uri Page, LlamaAsset[] Assets, bool Prerelease = false)
{
    /// <summary>Main archive plus, for CUDA, the matching CUDA runtime libraries.</summary>
    public LlamaAsset[]? For(string backend)
    {
        var main = Assets.FirstOrDefault(a => a.Name.Equals($"llama-{Tag}-bin-win-{backend}-x64.zip", StringComparison.OrdinalIgnoreCase));
        if (main == null) return null;
        if (!backend.StartsWith("cuda-", StringComparison.Ordinal)) return [main];
        var cudart = Assets.FirstOrDefault(a => a.Name.Equals($"cudart-llama-bin-win-{backend}-x64.zip", StringComparison.OrdinalIgnoreCase));
        return cudart == null ? null : [main, cudart];
    }
}

/// <summary>Inspects and installs llama.cpp builds. Installs are pinned to an official ggml-org release and SHA-256 verified.</summary>
public static partial class LlamaRuntime
{
    public static readonly string[] Backends = ["cuda-13.5", "cuda-12.4", "vulkan", "cpu"];
    public static string BackendLabel(string backend) => backend switch { "cuda-13.5" => "NVIDIA CUDA 13 (driver 580+)", "cuda-12.4" => "NVIDIA CUDA 12 (older drivers)", "vulkan" => "Vulkan (AMD, Intel, NVIDIA)", _ => "CPU only" };
    public static string ManagedRoot => System.IO.Path.Combine(Store.Root, "runtimes", "llama.cpp");
    static readonly Dictionary<string, (DateTime Stamp, LlamaBuildInfo Info)> cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Version from --version and supported architectures from the library's own name table. An engine that takes
    /// longer than <paramref name="limit"/> to say its version keeps an unknown one and is asked again the next time.</summary>
    public static async Task<LlamaBuildInfo?> Inspect(string server, CancellationToken ct, TimeSpan? limit = null)
    {
        if (string.IsNullOrWhiteSpace(server) || !File.Exists(server)) return null;
        var folder = System.IO.Path.GetDirectoryName(server)!;
        var library = System.IO.Path.Combine(folder, "llama.dll");
        var source = File.Exists(library) ? library : server;
        var stamp = File.GetLastWriteTimeUtc(source);
        lock (cache) if (cache.TryGetValue(server, out var hit) && hit.Stamp == stamp) return hit.Info;
        var architectures = await Task.Run(() => Architectures(File.ReadAllBytes(source)), ct).ConfigureAwait(false);
        string version = ""; int? build = null; bool late = false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(server, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder })!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(limit ?? TimeSpan.FromSeconds(15));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token); var error = process.StandardError.ReadToEndAsync(timeout.Token);
            string text = "";
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); text = await output.ConfigureAwait(false) + "\n" + await error.ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
                // Taking too long is not the user's Stop (docs/design/review-fixes.md §21).
                if (ct.IsCancellationRequested) throw;
                late = true;
            }
            var match = BuildPattern().Match(text); if (match.Success) build = int.Parse(match.Groups[1].Value);
            version = text.Split('\n').FirstOrDefault(l => l.StartsWith("version", StringComparison.OrdinalIgnoreCase))?.Trim() ?? "";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
        var backend = File.Exists(System.IO.Path.Combine(folder, "ggml-cuda.dll")) ? "CUDA" : File.Exists(System.IO.Path.Combine(folder, "ggml-vulkan.dll")) ? "Vulkan" : "CPU";
        var info = new LlamaBuildInfo(server, build, version, architectures, backend);
        if (!late) lock (cache) cache[server] = (stamp, info);
        return info;
    }

    /// <summary>Architecture names the llama.cpp library contains. Short names may be compiled into code as
    /// 8-byte immediates, so a name longer than 8 characters also matches as its first 8 bytes followed closely by the rest.</summary>
    public static IReadOnlySet<string> Architectures(byte[] binary) => new LibraryNames(binary);

    sealed class LibraryNames(byte[] binary) : IReadOnlySet<string>
    {
        readonly Dictionary<string, bool> known = new(StringComparer.Ordinal);
        bool Valid => Contains("llama") && Contains("qwen2");
        public bool Contains(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Any(c => c > 127)) return false;
            lock (known)
            {
                if (known.TryGetValue(name, out var hit)) return hit;
                var bytes = Encoding.ASCII.GetBytes(name); var span = binary.AsSpan();
                bool found = span.IndexOf(bytes) >= 0;
                if (!found && bytes.Length > 8)
                    for (int at = span.IndexOf(bytes.AsSpan(0, 8)), from = 0; at >= 0 && !found; from += at + 1, at = span[from..].IndexOf(bytes.AsSpan(0, 8)))
                    {
                        int start = from + at + 8; int length = Math.Min(24, binary.Length - start);
                        found = length > 0 && span.Slice(start, length).IndexOf(bytes.AsSpan(8)) >= 0;
                    }
                return known[name] = found;
            }
        }
        public int Count => Valid ? 1 : 0;
        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public bool IsProperSubsetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool IsProperSupersetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool IsSubsetOf(IEnumerable<string> other) => throw new NotSupportedException();
        public bool IsSupersetOf(IEnumerable<string> other) => other.All(Contains);
        public bool Overlaps(IEnumerable<string> other) => other.Any(Contains);
        public bool SetEquals(IEnumerable<string> other) => throw new NotSupportedException();
    }

    /// <summary>The newest release that is not a prerelease and has a Windows build for <paramref name="backend"/>.</summary>
    public static LlamaRelease? Pick(IEnumerable<LlamaRelease> releases, string backend) =>
        releases.Where(r => !r.Prerelease && r.For(backend) != null).OrderByDescending(r => r.Build).FirstOrDefault();

    /// <summary>A build in Mason's own runtimes folder; only these get update notices and "Update and load".</summary>
    public static bool IsManaged(string? server)
    {
        if (string.IsNullOrWhiteSpace(server) || !System.IO.Path.IsPathFullyQualified(server)) return false;
        var root = System.IO.Path.GetFullPath(ManagedRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        return System.IO.Path.GetFullPath(server).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The release backend a build was made for, read from the libraries beside it: CUDA 12 or 13, Vulkan or CPU.</summary>
    public static string BackendKey(string? server)
    {
        if (string.IsNullOrWhiteSpace(server) || System.IO.Path.GetDirectoryName(server) is not { } folder || !Directory.Exists(folder)) return "cpu";
        if (File.Exists(System.IO.Path.Combine(folder, "ggml-cuda.dll")))
            return Directory.EnumerateFiles(folder, "cudart64_12*.dll").Any() || Directory.EnumerateFiles(folder, "cublas64_12*.dll").Any() ? "cuda-12.4" : "cuda-13.5";
        return File.Exists(System.IO.Path.Combine(folder, "ggml-vulkan.dll")) ? "vulkan" : "cpu";
    }

    /// <summary>The client's own time-out means GitHub didn't answer; only <paramref name="ct"/> is the user's Stop.</summary>
    static async Task<HttpResponseMessage> Ask(HttpClient http, HttpRequestMessage request, HttpCompletionOption how, CancellationToken ct)
    {
        try { return await http.SendAsync(request, how, ct).ConfigureAwait(false); }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new IOException("GitHub didn't answer in time.", e); }
    }
    static async Task<JsonDocument> ReleaseMetadata(HttpClient http, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/ggml-org/llama.cpp/releases" + path);
        request.Headers.UserAgent.ParseAdd("MasonAgent/1.1"); request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await Ask(http, request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new IOException("GitHub release check failed (HTTP " + (int)response.StatusCode + ").");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>The release to install: the stable one. When build <paramref name="beyond"/> is too old for a model here and the
    /// stable one is no newer, the newest numbered build, if that is.</summary>
    public static async Task<LlamaRelease?> Latest(HttpClient http, string backend, CancellationToken ct, int beyond = 0)
    {
        var stable = await Stable(http, backend, ct).ConfigureAwait(false);
        if (beyond <= 0 || stable?.Build > beyond) return stable;
        using var list = await ReleaseMetadata(http, "?per_page=10", ct).ConfigureAwait(false);
        // The newest one may still be uploading its files, so the first with this backend's is taken.
        var newest = ParseReleases(list.RootElement).Where(r => r.For(backend) != null).MaxBy(r => r.Build);
        return newest?.Build > beyond ? newest : stable;
    }

    static async Task<LlamaRelease?> Stable(HttpClient http, string backend, CancellationToken ct)
    {
        using var latest = await ReleaseMetadata(http, "/latest", ct).ConfigureAwait(false);
        var stable = latest.RootElement;
        if (Flag(stable, "draft") || Flag(stable, "prerelease")) return null;
        string version = stable.GetProperty("tag_name").GetString() ?? "";
        if (TagPattern().IsMatch(version)) return ParseRelease(stable) is { } direct && direct.For(backend) != null ? direct : null;

        // A stable v-tag ships a checksum-protected reference to one numbered prerelease.
        if (!Regex.IsMatch(version, @"^v[0-9]+\.[0-9]+\.[0-9]+\z")) return null;
        var pointer = Assets(stable, version).FirstOrDefault(a => a.Name == "nightly-tag.txt" && a.Size <= 32);
        if (pointer == null) return null;
        using var bytes = new MemoryStream();
        await Download(http, pointer, bytes, _ => { }, ct).ConfigureAwait(false);
        string tag = Encoding.UTF8.GetString(bytes.ToArray()).Trim();
        if (!TagPattern().IsMatch(tag)) throw new IOException("The stable llama.cpp release references an invalid build.");
        using var build = await ReleaseMetadata(http, "/tags/" + tag, ct).ConfigureAwait(false);
        return ParseRelease(build.RootElement) is { } found && found.Tag == tag && found.For(backend) != null ? found : null;
    }

    static bool Flag(JsonElement release, string name) => release.TryGetProperty(name, out var flag) && flag.GetBoolean();

    static IEnumerable<LlamaAsset> Assets(JsonElement release, string tag)
    {
        foreach (var item in release.GetProperty("assets").EnumerateArray())
        {
            string name = item.GetProperty("name").GetString() ?? "";
            long size = item.GetProperty("size").GetInt64();
            string url = $"https://github.com/ggml-org/llama.cpp/releases/download/{tag}/{name}";
            if (size <= 0 || item.GetProperty("browser_download_url").GetString() != url ||
                !item.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String ||
                digest.GetString() is not { Length: 71 } hash || !hash.StartsWith("sha256:", StringComparison.Ordinal) ||
                !hash[7..].All(char.IsAsciiHexDigit)) continue;
            yield return new(name, size, hash[7..].ToLowerInvariant(), new Uri(url));
        }
    }

    static LlamaRelease? ParseRelease(JsonElement release)
    {
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        var match = TagPattern().Match(tag);
        if (!match.Success || Flag(release, "draft")) return null;
        var published = release.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var at) ? at : DateTimeOffset.MinValue;
        return new(int.Parse(match.Groups[1].Value), tag, published, new Uri("https://github.com/ggml-org/llama.cpp/releases/tag/" + tag), Assets(release, tag).ToArray(), Flag(release, "prerelease"));
    }

    public static IEnumerable<LlamaRelease> ParseReleases(JsonElement releases)
    {
        foreach (var release in releases.EnumerateArray())
            if (ParseRelease(release) is { } parsed) yield return parsed;
    }

    /// <summary>In the name of a folder a release is being unpacked into.</summary>
    internal const string Installing = ".partial-";

    /// <summary>Downloads, verifies and unpacks a release into Mason's runtime folder. Returns the new llama-server.exe.
    /// <paramref name="part"/> hears how much of all its files has arrived, 0 to 1.</summary>
    public static async Task<string> Install(HttpClient http, LlamaRelease release, string backend, Action<string> progress, CancellationToken ct, Action<double>? part = null)
    {
        var assets = release.For(backend) ?? throw new InvalidOperationException("This release has no " + BackendLabel(backend) + " build for Windows x64.");
        var target = System.IO.Path.Combine(ManagedRoot, release.Tag + "-" + backend);
        var staging = target + Installing + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);
        try
        {
            double all = Math.Max(1, assets.Sum(a => (double)a.Size)), before = 0;
            foreach (var asset in assets)
            {
                double done = before; var zip = System.IO.Path.Combine(staging, asset.Name);
                await using (var output = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
                    await Download(http, asset, output, progress, ct, part == null ? null : got => part((done + got) / all)).ConfigureAwait(false);
                before += asset.Size; part?.Invoke(before / all);
                progress("Unpacking " + asset.Name + "…");
                Extract(zip, staging);
                File.Delete(zip);
            }
            var server = Directory.EnumerateFiles(staging, "llama-server.exe", SearchOption.AllDirectories).OrderBy(p => p.Length).FirstOrDefault()
                ?? throw new InvalidDataException("The release archive has no llama-server.exe.");
            var relative = System.IO.Path.GetRelativePath(staging, server);
            // CUDA runtime DLLs must sit beside the server; move them if the archives used different folders.
            var serverFolder = System.IO.Path.GetDirectoryName(server)!;
            foreach (var dll in Directory.EnumerateFiles(staging, "cu*.dll", SearchOption.AllDirectories).Where(f => System.IO.Path.GetDirectoryName(f) != serverFolder).ToArray())
                File.Move(dll, System.IO.Path.Combine(serverFolder, System.IO.Path.GetFileName(dll)), true);
            // A build already in that folder may be loaded (inside Mason or by a running server): never delete it, use a fresh name.
            for (int n = 2; Directory.Exists(target); n++) target = System.IO.Path.Combine(ManagedRoot, release.Tag + "-" + backend + "-" + n);
            Directory.Move(staging, target);
            return System.IO.Path.Combine(target, relative);
        }
        catch { try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
    }

    static async Task Download(HttpClient http, LlamaAsset asset, Stream output, Action<string> progress, CancellationToken ct, Action<long>? received = null)
    {
        var uri = asset.Url;
        for (int hops = 0; ; hops++)
        {
            if (hops > 5) throw new IOException("Too many download redirects.");
            if (uri.Scheme != "https" || !(uri.Host == "github.com" || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))) throw new IOException("GitHub redirected to an unexpected host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri); request.Headers.UserAgent.ParseAdd("MasonAgent/1.1");
            using var response = await Ask(http, request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next) { uri = next.IsAbsoluteUri ? next : new Uri(uri, next); continue; }
            if (!response.IsSuccessStatusCode) throw new IOException("Download failed (HTTP " + (int)response.StatusCode + ").");
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[Math.Min(asset.Size, 1 << 20)]; long total = 0; int read; var shown = DateTime.MinValue;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += read; if (total > asset.Size) throw new IOException("Download is larger than the release declares.");
                hash.AppendData(buffer, 0, read); await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if (DateTime.UtcNow - shown > TimeSpan.FromMilliseconds(400)) { shown = DateTime.UtcNow; received?.Invoke(total); progress($"Downloading {asset.Name} · {HubFormat.Size(total)} of {HubFormat.Size(asset.Size)}"); }
            }
            if (total != asset.Size) throw new IOException("Download ended early.");
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(asset.Name + " didn't match the published file, so it was discarded.");
            progress("Verified " + asset.Name + " · matches the release.");
            return;
        }
    }

    public static void Extract(string zip, string folder)
    {
        var root = System.IO.Path.GetFullPath(folder).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count > 2000) throw new InvalidDataException("The archive has too many entries.");
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, name.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The archive contains an unsafe path.");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, true);
        }
    }

    // ---- the daily llama.cpp notice (runtime-check.json beside update-check.json) --------------------------------

    static string CheckFile(string root) => System.IO.Path.Combine(root, "runtime-check.json");
    static readonly object checkGate = new();

    public static LlamaRuntimeCheck LoadCheck(string root)
    {
        try
        {
            var path = CheckFile(root);
            if (!File.Exists(path) || new FileInfo(path).Length > 16384) return new();
            return JsonSerializer.Deserialize<LlamaRuntimeCheck>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    static void SaveCheck(string root, LlamaRuntimeCheck check)
    {
        lock (checkGate) Mason.Code.ModelRecords.WriteAtomic(CheckFile(root), JsonSerializer.Serialize(check));
    }

    /// <summary>A build as it is now: one replaced in place is another build.</summary>
    static string Stamp(string server) => server.ToUpperInvariant() + "|" + File.GetLastWriteTimeUtc(server).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>The models this build turned out too old for, wholly or for their images.</summary>
    public static IReadOnlySet<string> Lacks(string root, string? server) =>
        !string.IsNullOrWhiteSpace(server) && LoadCheck(root) is { Lacks.Length: > 0 } check && check.LacksIn == Stamp(server) ? check.Lacks.ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>();
    /// <summary>Remembers that this build is too old for a model, so the next check looks past the stable release.</summary>
    public static void SaveLack(string root, string server, string model)
    {
        var have = Lacks(root, server); if (have.Contains(model)) return;
        try { SaveCheck(root, LoadCheck(root) with { Lacks = [.. have, model], LacksIn = Stamp(server), Checked = null }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Whether this build could not use a model's prediction layers, so a start doesn't try them again
    /// (docs/design/faster-replies.md §4).</summary>
    public static bool Unpredicted(string root, string server, string model) => LoadCheck(root) is { Unpredicted.Length: > 0 } check && check.UnpredictedIn == Stamp(server) && check.Unpredicted.Contains(model, StringComparer.OrdinalIgnoreCase);
    public static void SaveUnpredicted(string root, string server, string model)
    {
        if (Unpredicted(root, server, model)) return;
        try { var check = LoadCheck(root); SaveCheck(root, check with { Unpredicted = [.. check.UnpredictedIn == Stamp(server) ? check.Unpredicted : [], model], UnpredictedIn = Stamp(server) }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>The number of this build when it is too old for a model here, else 0: what Latest has to go beyond.</summary>
    public static async Task<int> Beyond(string root, string? server, CancellationToken ct) =>
        Lacks(root, server).Count > 0 ? (await Inspect(server!, ct).ConfigureAwait(false))?.Build ?? 0 : 0;

    /// <summary>
    /// Looks for a newer llama.cpp for a build Mason manages, at most once a day (or always with <paramref name="force"/>),
    /// and caches the answer. Nothing is asked for a build the user chose themselves, or when update checks are off.
    /// Never throws for network trouble: the last answer is kept.
    /// </summary>
    public static async Task<LlamaRuntimeCheck> CheckDaily(string root, string? server, bool force, CancellationToken ct, HttpMessageHandler? handler = null, DateTimeOffset? now = null)
    {
        var saved = LoadCheck(root); var at = now ?? DateTimeOffset.UtcNow;
        if (!IsManaged(server) || !Mason.Code.CodeUpdates.Load(root).Enabled) return saved;
        var backend = BackendKey(server);
        bool due = force || saved.Checked is not { } last || at - last >= TimeSpan.FromHours(24) || last - at > TimeSpan.FromHours(1) || saved.Backend != backend || !string.Equals(saved.Server, server, StringComparison.OrdinalIgnoreCase);
        if (!due) return saved;
        try
        {
            using var http = handler == null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) : new HttpClient(handler, false);
            http.Timeout = TimeSpan.FromSeconds(20);
            var release = await Latest(http, backend, ct, await Beyond(root, server, ct).ConfigureAwait(false)).ConfigureAwait(false);
            var have = await Inspect(server!, ct).ConfigureAwait(false);
            saved = new(at, release?.Build, release?.Tag, release?.Page.ToString(), backend, server, have?.Build, have?.Backend) { Lacks = saved.Lacks, LacksIn = saved.LacksIn, Unpredicted = saved.Unpredicted, UnpredictedIn = saved.UnpredictedIn };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            if (ct.IsCancellationRequested) throw;
            saved = saved with { Checked = at };
        }
        // A model found too new while GitHub was asked is not forgotten.
        if (LoadCheck(root) is { LacksIn: not null } meanwhile) saved = saved with { Lacks = meanwhile.Lacks, LacksIn = meanwhile.LacksIn };
        if (LoadCheck(root) is { UnpredictedIn: not null } since) saved = saved with { Unpredicted = since.Unpredicted, UnpredictedIn = since.UnpredictedIn };
        try { SaveCheck(root, saved); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return saved;
    }

    /// <summary>"llama.cpp b&lt;new&gt; is out": only for a managed build whose number is known and older than the cached release
    /// for its backend.</summary>
    public static LlamaNotice? Notice(LlamaBuildInfo? current, LlamaRuntimeCheck check)
    {
        if (current is not { Build: { } have } || !IsManaged(current.Path) || check.Build is not { } latest || latest <= have || check.Tag == null) return null;
        if (check.Backend != null && check.Backend != BackendKey(current.Path)) return null;
        var page = Uri.TryCreate(check.Page, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps && link.Host == "github.com" ? link : new Uri("https://github.com/ggml-org/llama.cpp/releases/tag/" + check.Tag);
        return new(latest, have, current.Backend, check.Tag, page, check.Backend ?? BackendKey(current.Path));
    }

    /// <summary>The same notice from the cache alone (no process is started), for the CLI's startup line.</summary>
    public static LlamaNotice? CachedNotice(LlamaRuntimeCheck check, string? server) =>
        check.Have is { } have && server != null && string.Equals(check.Server, server, StringComparison.OrdinalIgnoreCase) && File.Exists(server)
            ? Notice(new LlamaBuildInfo(server, have, "", EmptyNames, check.Label ?? ""), check) : null;
    static readonly IReadOnlySet<string> EmptyNames = new HashSet<string>();

    [GeneratedRegex(@"build[:\s]+(\d+)")] private static partial Regex BuildPattern();
    [GeneratedRegex(@"^b([0-9]{1,9})\z")] private static partial Regex TagPattern();
}
