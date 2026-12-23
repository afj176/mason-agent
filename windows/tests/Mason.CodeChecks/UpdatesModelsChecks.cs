using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// docs/design/updates-models.md on Windows: pinned Mason release files and their checksums, the relauncher, the
/// llama.cpp release pick and notice, architecture gating, and "loaded means ready" against a fake server. Nothing
/// here reaches the network or installs anything; every file is written inside the check's own folder.
/// </summary>
internal static class UpdatesModelsChecks
{
    /// <summary>Answers each request with the first matching route; records every request as "METHOD path".</summary>
    sealed class Fake(Func<HttpRequestMessage, int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<string> Seen = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int n; lock (Seen) { Seen.Add(request.Method.Method + " " + request.RequestUri!.AbsolutePath); n = Seen.Count; }
            return Task.FromResult(answer(request, n));
        }
    }

    static HttpResponseMessage Status(int code, string body = "") => new((HttpStatusCode)code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
    static HttpResponseMessage Redirect(string to) { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri(to); return r; }
    static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    static async Task<bool> Throws<T>(Func<Task> action, Func<T, bool>? also = null) where T : Exception
    {
        try { await action(); return false; }
        catch (T e) { return also?.Invoke(e) ?? true; }
    }

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "updates-models");
        if (Directory.Exists(area)) Directory.Delete(area, true);
        Directory.CreateDirectory(area);
        Releases(check);
        await Downloads(Path.Combine(area, "download"), check);
        await Relauncher(Path.Combine(area, "relaunch"), check);
        await Llama(check);
        Gating(check);
        await Readiness(check);
        await LoadingRetry(check);
    }

    // ── Mason releases: pinning, digests, page fallback, first note ─────────────────────────────────────────────────
    static void Releases(Action<bool, string> check)
    {
        const string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        string Asset(string name, string url, long size = 1000, string digest = "sha256:" + sha) =>
            JsonSerializer.Serialize(new { name, size, digest, browser_download_url = url });
        var good = CodeUpdates.DownloadPrefix + "v2.14.0/MasonAgent-2.14.0-Setup-x64.exe";
        var json = "{\"tag_name\":\"v2.14.0\",\"html_url\":\"https://evil.example.com/x\",\"body\":\"## What's Changed\\n* In-app updates by @someone in https://github.com/afj176/mason-agent/pull/81\\n* More\",\"assets\":[" + string.Join(",",
            Asset("MasonAgent-2.14.0-Setup-x64.exe", good),
            Asset("Foreign.exe", "https://evil.example.com/afj176/mason-agent/releases/download/v2.14.0/Foreign.exe"),
            Asset("OtherRepo.exe", "https://github.com/someone/else/releases/download/v2.14.0/OtherRepo.exe"),
            Asset("WrongTag.exe", CodeUpdates.DownloadPrefix + "v2.13.0/WrongTag.exe"),
            Asset("NoDigest.exe", CodeUpdates.DownloadPrefix + "v2.14.0/NoDigest.exe", digest: ""),
            Asset("Huge.exe", CodeUpdates.DownloadPrefix + "v2.14.0/Huge.exe", size: CodeUpdates.MaxAssetBytes + 1),
            Asset("Plain.exe", "http://github.com/afj176/mason-agent/releases/download/v2.14.0/Plain.exe")) + "]}";
        using var doc = JsonDocument.Parse(json);
        var release = CodeUpdates.ParseRelease(doc.RootElement)!;
        check(release.Version == "2.14.0" && release.Tag == "v2.14.0" && release.Assets.Length == 1 && release.Assets[0].Url == good && release.Assets[0].Sha256 == sha,
            "Update: only this repository's https release downloads with this tag, a sha256 digest and a sane size are kept");
        check(release.Url == CodeUpdates.ReleasePages + "tag/v2.14.0", "Update: a foreign html_url falls back to the canonical release page");
        check(release.Notes == "In-app updates", "Update: the first note skips headings and drops the bullet and the \"by @x in url\" tail");
        using var odd = JsonDocument.Parse("{\"tag_name\":\"v2.14.0/../x\"}");
        check(CodeUpdates.ParseRelease(odd.RootElement) == null && CodeUpdates.Parse("2.14") == (2, 14, 0) && CodeUpdates.Parse("v3") == (3, 0, 0) && CodeUpdates.Parse("2.x") == null,
            "Update: versions read as x, x.y or x.y.z; a tag with a path in it is refused");
        check(CodeUpdates.Pinned(good, "v2.14.0", "MasonAgent-2.14.0-Setup-x64.exe") && !CodeUpdates.Pinned(good + "?x=1", "v2.14.0", "MasonAgent-2.14.0-Setup-x64.exe") &&
              !CodeUpdates.Pinned("https://github.com:8443/afj176/mason-agent/releases/download/v2.14.0/a.exe", null, "a.exe"), "Update: pinning refuses queries and other ports");
        var state = new CodeUpdateState(Latest: "2.14.0", Assets: release.Assets);
        check(CodeUpdates.SetupAsset(state)?.Name == "MasonAgent-2.14.0-Setup-x64.exe" && CodeUpdates.SetupAsset(state with { Latest = "2.15.0" }) == null,
            "Update: the installer is MasonAgent-<version>-Setup-x64.exe of the latest release");
        check(CodeUpdates.AllowedHost(new Uri("https://objects.githubusercontent.com/a")) && CodeUpdates.AllowedHost(new Uri("https://github.com/a")) &&
              !CodeUpdates.AllowedHost(new Uri("http://objects.githubusercontent.com/a")) && !CodeUpdates.AllowedHost(new Uri("https://githubusercontent.com.evil.example/a")),
            "Update: redirects may only go to github.com or *.githubusercontent.com over https");
    }

    // ── Downloads: redirect, size and checksum, SHA256SUMS.txt, foreign hosts ───────────────────────────────────────
    static async Task Downloads(string folder, Action<bool, string> check)
    {
        var payload = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Mason installer bytes. ", 4000)));
        var name = "MasonAgent-2.14.0-Setup-x64.exe";
        var asset = new CodeReleaseAsset(name, payload.Length, Sha(payload), CodeUpdates.DownloadPrefix + "v2.14.0/" + name);
        var sumsText = Encoding.ASCII.GetBytes(Sha(payload) + "  " + name + "\n" + new string('a', 64) + " *Other.zip\n");
        var sums = new CodeReleaseAsset("SHA256SUMS.txt", sumsText.Length, Sha(sumsText), CodeUpdates.DownloadPrefix + "v2.14.0/SHA256SUMS.txt");
        HttpResponseMessage Serve(HttpRequestMessage r, byte[] body, byte[] sumsBody)
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.RequestUri.Host == "github.com") return Redirect("https://objects.githubusercontent.com" + path);
            return Bytes(path.EndsWith("SHA256SUMS.txt") ? sumsBody : body);
        }
        long seen = 0;
        var fake = new Fake((r, _) => Serve(r, payload, sumsText));
        var saved = await CodeUpdates.Download(asset, folder, (got, _) => seen = got, CancellationToken.None, fake, sums);
        check(File.ReadAllBytes(saved).SequenceEqual(payload) && seen == payload.Length && fake.Seen.Count == 4 && !File.Exists(saved + ".partial") && CodeUpdates.Verify(saved, asset),
            "Update download: follows GitHub's redirect to objects.githubusercontent.com, checks SHA256SUMS.txt and the digest, and keeps the verified file");

        var tampered = payload.ToArray(); tampered[10] ^= 1;
        var bad = Path.Combine(folder, "tampered");
        check(await Throws<InvalidDataException>(() => CodeUpdates.Download(asset, bad, null, CancellationToken.None, new Fake((r, _) => Serve(r, tampered, sumsText))), e => e.Message == "The download didn't match the published file, so it was discarded.") &&
              !File.Exists(Path.Combine(bad, name)) && !File.Exists(Path.Combine(bad, name + ".partial")), "Update download: a checksum mismatch is discarded, with nothing left behind");
        var otherSums = Encoding.ASCII.GetBytes(new string('b', 64) + "  " + name + "\n");
        var sumsWrong = sums with { Size = otherSums.Length, Sha256 = Sha(otherSums) };
        check(await Throws<InvalidDataException>(() => CodeUpdates.Download(asset, Path.Combine(folder, "sums"), null, CancellationToken.None, new Fake((r, _) => Serve(r, payload, otherSums)), sumsWrong), e => e.Message.Contains("published file")),
            "Update download: a different checksum in SHA256SUMS.txt stops the download");
        check(await Throws<IOException>(() => CodeUpdates.Download(asset, Path.Combine(folder, "foreign"), null, CancellationToken.None, new Fake((_, _) => Redirect("https://evil.example.com/setup.exe")))),
            "Update download: a redirect away from GitHub is refused");
        check(await Throws<InvalidDataException>(() => CodeUpdates.Download(asset with { Url = "https://evil.example.com/" + name }, Path.Combine(folder, "pinned"), null, CancellationToken.None, new Fake((r, _) => Serve(r, payload, sumsText)))),
            "Update download: an asset that isn't a pinned release file is never fetched");

        // DownloadInstaller records the verified file for the latest version; a newer release clears it.
        var data = Path.Combine(folder, "data");
        CodeUpdates.Save(data, new CodeUpdateState(Latest: "2.14.0", Assets: [asset, sums]));
        var installer = await CodeUpdates.DownloadInstaller(data, null, CancellationToken.None, new Fake((r, _) => Serve(r, payload, sumsText)));
        var after = CodeUpdates.Load(data);
        check(after.Downloaded == installer && after.DownloadedVersion == "2.14.0" && CodeUpdates.ReadyInstaller(after) == installer && installer.StartsWith(CodeUpdates.UpdatesFolder(data)),
            "Update download: the verified installer is saved under updates and recorded as ready to install");
        check(CodeUpdates.ReadyInstaller(after with { Latest = "2.15.0" }) == null, "Update download: an installer for an older release is not offered");

        // Tidy: what installed and passed-by releases left under updates goes; the latest release's download waits to be installed.
        var updates = CodeUpdates.UpdatesFolder(data);
        string Left(string version)
        {
            var left = Directory.CreateDirectory(Path.Combine(updates, version)).FullName;
            File.WriteAllText(Path.Combine(left, CodeUpdates.SetupName(version)), "installer"); File.WriteAllText(Path.Combine(left, "install-and-relaunch.cmd"), "@echo off\r\n");
            File.WriteAllText(Path.Combine(left, "setup-20261201-000000.log"), "log"); File.WriteAllText(Path.Combine(left, "setup-20261201-000000.log.exit"), "0");
            return left;
        }
        var running = Left("2.11.0");
        using (File.Open(Path.Combine(running, CodeUpdates.SetupName("2.11.0")), FileMode.Open, FileAccess.Read, FileShare.Read))
            check(CodeUpdates.Tidy(data, "2.13.0") == 0 && File.Exists(Path.Combine(running, "install-and-relaunch.cmd")) && File.Exists(installer),
                "Update cleanup: while an installer is still running, its folder and the relauncher beside it are left alone");
        Left("2.12.0"); Left("2.13.0");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(updates, "notes")).FullName, "mine.txt"), "mine"); File.WriteAllText(Path.Combine(updates, "loose.txt"), "loose");
        var outside = Directory.CreateDirectory(Path.Combine(folder, "outside")).FullName; File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        bool linked = true;
        try { Directory.CreateSymbolicLink(Path.Combine(updates, "2.9.0"), outside); Directory.CreateSymbolicLink(Path.Combine(updates, "2.12.0", "elsewhere"), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { linked = false; }
        int went = CodeUpdates.Tidy(data, "2.13.0");
        check(went == (linked ? 4 : 3) && Directory.GetDirectories(updates).Select(Path.GetFileName).Order().SequenceEqual(["2.14.0", "notes"]) && File.Exists(installer) &&
              File.Exists(Path.Combine(updates, "notes", "mine.txt")) && File.Exists(Path.Combine(updates, "loose.txt")),
            "Update cleanup: the downloads, logs and relaunchers of every release but the latest go; the latest one waiting to be installed stays, and so does anything not named like a version");
        check(File.Exists(Path.Combine(outside, "keep.txt")), "Update cleanup: a link under updates is removed, never followed" + (linked ? "" : " (not run: this account can't make links)"));
        check(CodeUpdates.Tidy(data, "2.14.0") == 1 && !Directory.Exists(Path.Combine(updates, "2.14.0")) && CodeUpdates.ReadyInstaller(CodeUpdates.Load(data)) == null && CodeUpdates.Tidy(data, "2.14.0") == 0 &&
              CodeUpdates.Tidy(Path.Combine(folder, "no-such-data"), "2.14.0") == 0,
            "Update cleanup: once this Mason is the latest release its own installer goes too, and nothing is offered from it");
        var portable = Directory.CreateDirectory(Path.Combine(folder, "portable")).FullName;
        File.WriteAllText(Path.Combine(portable, "unins000.exe"), "");
        bool installed = !CodeUpdates.ZipCopy(portable);
        File.WriteAllText(Path.Combine(portable, "portable.flag"), "");
        check(installed && CodeUpdates.ZipCopy(portable), "Update: a copy with portable.flag is portable (Update opens the release page)");
    }

    // ── The relauncher, run for real with this program standing in for Setup ────────────────────────────────────────
    static async Task Relauncher(string folder, Action<bool, string> check)
    {
        var setup = UpdateInstallChecks.StandIn(Path.Combine(folder, "50% off"), CodeUpdates.SetupName("2.14.0"));
        var log = Path.Combine(folder, "50% off", "setup.log");
        const string app = @"C:\Users\x\AppData\Local\Programs\MasonAgent\MasonAgent.exe";
        var plan = CodeUpdates.Relauncher(setup, log, 4242, app); var script = File.ReadAllText(plan.Environment["MASON_RELAUNCHER"]!);
        check(script.Contains("\"%MASON_SETUP%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=\"%MASON_SETUP_LOG%\"") && script.Contains("PID eq %MASON_WAIT_FOR%") &&
              script.Contains("if defined MASON_REOPEN \"%SystemRoot%\\explorer.exe\" \"%MASON_REOPEN%\"") && !script.Contains(folder) &&
              plan.Environment["MASON_WAIT_FOR"] == "4242" && plan.Environment["MASON_SETUP"] == setup && plan.Environment["MASON_SETUP_LOG"] == log && plan.Environment["MASON_REOPEN"] == app,
            "Relauncher: waits for the PID, runs Setup silently with a log and reopens Mason through Explorer; no path stands in the script");

        // A short-lived process stands in for Mason; the script must wait for it before running "Setup".
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        using var mason = Process.Start(new ProcessStartInfo(Path.Combine(system, "PING.EXE"), "-n 4 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        // The stand-in Setup asks Windows whether that process is still running at the moment it starts, so the check
        // reads an exit state rather than comparing file times to the exit time.
        var start = CodeUpdates.Relauncher(setup, log, mason.Id, null);
        start.Environment["MASON_FAKE_SETUP_WAITED"] = mason.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Git's Unix tools first on PATH (a common Git for Windows choice) must not change how the script waits.
        var gitTools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin");
        start.Environment["PATH"] = gitTools + ";" + start.Environment["PATH"];
        bool waitedFor = !mason.HasExited;
        using var run = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await run.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // A blocked tasklist can outlive the test and keep the runner's output pipes open.
            if (!run.HasExited) run.Kill(entireProcessTree: true);
            throw;
        }
        await mason.WaitForExitAsync();
        var args = File.Exists(log + ".args") ? File.ReadAllText(log + ".args") : "";
        var exit = File.Exists(log + ".exit") ? File.ReadAllText(log + ".exit").Trim() : "";
        var seen = File.Exists(log + ".waited") ? File.ReadAllText(log + ".waited").Trim() : "";
        check(waitedFor && seen == "exited" && args.StartsWith("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=" + log),
            $"Relauncher: Setup runs only after Mason has exited, with the silent switches and the log path (a folder with % in it) (Mason at Setup: {(seen.Length == 0 ? "not recorded" : seen)})");
        check(exit == "7", "Relauncher: Setup's exit code is written beside its log");
    }

    /// <summary>Program.cs runs this when the relauncher starts this program as a stand-in for Setup.</summary>
    internal static int FakeSetup(string[] args)
    {
        var log = args.FirstOrDefault(a => a.StartsWith("/LOG=", StringComparison.Ordinal))?[5..];
        if (log != null) File.WriteAllText(log + ".args", string.Join(" ", args));
        if (log != null && int.TryParse(Environment.GetEnvironmentVariable("MASON_FAKE_SETUP_WAITED"), out int pid))
        {
            string state;
            try { using var waited = Process.GetProcessById(pid); state = waited.HasExited ? "exited" : "running"; }
            catch (ArgumentException) { state = "exited"; }
            File.WriteAllText(log + ".waited", state);
        }
        return 7;
    }

    // ── llama.cpp: release pick, outdated, notice ──────────────────────────────────────────────────────────────────
    static async Task Llama(Action<bool, string> check)
    {
        const string sha = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        object Asset(string tag, string name) => new { name, size = 100, digest = "sha256:" + sha, browser_download_url = $"https://github.com/ggml-org/llama.cpp/releases/download/{tag}/{name}" };
        var json = JsonSerializer.Serialize(new object[]
        {
            new { tag_name = "b9000", prerelease = true, draft = false, assets = new[] { Asset("b9000", "llama-b9000-bin-win-cpu-x64.zip") } },
            new { tag_name = "b8990", prerelease = false, draft = false, assets = new[] { Asset("b8990", "llama-b8990-bin-win-vulkan-x64.zip") } },
            new { tag_name = "b8980", prerelease = false, draft = false, assets = new[] { Asset("b8980", "llama-b8980-bin-win-cpu-x64.zip"), Asset("b8980", "llama-b8980-bin-win-vulkan-x64.zip"), Asset("b8980", "llama-b8980-bin-win-cuda-12.4-x64.zip") } },
        });
        using var list = JsonDocument.Parse(json);
        var releases = LlamaRuntime.ParseReleases(list.RootElement).ToArray();
        var cpu = LlamaRuntime.Pick(releases, "cpu");
        check(cpu?.Tag == "b8980" && LlamaRuntime.Pick(releases, "vulkan")?.Tag == "b8990" && LlamaRuntime.Pick(releases, "cuda-12.4") == null,
            "llama.cpp: skip unpinned prereleases and releases without the backend's asset (CUDA also needs its cudart archive)");
        const string api = "https://api.github.com/repos/ggml-org/llama.cpp/releases";
        const string pointer = "https://github.com/ggml-org/llama.cpp/releases/download/v1.1.1/nightly-tag.txt";
        var stable = JsonSerializer.Serialize(new { tag_name = "v1.1.1", assets = new[] {
            new { name = "nightly-tag.txt", size = 7, digest = "sha256:" + Sha("b12977\n"u8.ToArray()), browser_download_url = pointer } } });
        var nightly = JsonSerializer.Serialize(new { tag_name = "b12977", prerelease = true, draft = false, assets = new[] {
            Asset("b12977", "llama-b12977-bin-win-cpu-x64.zip"), Asset("b12977", "llama-b12977-bin-win-cuda-13.5-x64.zip"),
            Asset("b12977", "cudart-llama-bin-win-cuda-13.5-x64.zip") } });
        async Task<LlamaRelease?> Resolve(string build, string tag = "b12977\n", string backend = "cpu")
        {
            using var client = new HttpClient(new Fake((request, _) => request.RequestUri!.AbsoluteUri switch
            {
                api + "/latest" => Status(200, stable),
                pointer => Redirect("https://release-assets.githubusercontent.com/pointer"),
                "https://release-assets.githubusercontent.com/pointer" => Bytes(Encoding.UTF8.GetBytes(tag)),
                api + "/tags/b12977" => Status(200, build),
                _ => throw new Exception("Unexpected llama.cpp URL")
            }));
            return await LlamaRuntime.Latest(client, backend, CancellationToken.None);
        }
        check((await Resolve(nightly))?.Tag == "b12977" && (await Resolve(nightly, backend: "cuda-13.5"))?.For("cuda-13.5")?.Length == 2 &&
              await Resolve(nightly, backend: "vulkan") == null, "llama.cpp: resolve the stable release's exact build and backend");
        check(await Throws<InvalidDataException>(() => Resolve(nightly, "b12978\n")) &&
              await Resolve(nightly.Replace("b12977", "b12978")) == null && await Resolve(nightly.Replace("false", "true")) == null &&
              await Resolve(nightly.Replace(sha, new string('z', 64))) == null && await Resolve(nightly.Replace("github.com", "example.com")) == null,
            "llama.cpp: reject changed pointers, wrong tags, drafts, invalid hashes and foreign assets");

        // A build that is too old for a model here: past the stable release when that is no newer.
        var numbered = JsonSerializer.Serialize(new object[] {
            new { tag_name = "b13002", prerelease = true, draft = false, assets = new[] { Asset("b13002", "llama-b13002-bin-win-vulkan-x64.zip") } },
            new { tag_name = "b13001", prerelease = true, draft = false, assets = new[] { Asset("b13001", "llama-b13001-bin-win-cpu-x64.zip") } } });
        int listed = 0;
        async Task<string?> Past(int beyond)
        {
            using var client = new HttpClient(new Fake((request, _) => request.RequestUri!.AbsoluteUri switch
            {
                api + "/latest" => Status(200, stable),
                pointer => Bytes("b12977\n"u8.ToArray()),
                api + "/tags/b12977" => Status(200, nightly),
                api + "?per_page=10" => Status(200, listed++ >= 0 ? numbered : ""),
                _ => throw new Exception("Unexpected llama.cpp URL")
            }));
            return (await LlamaRuntime.Latest(client, "cpu", CancellationToken.None, beyond))?.Tag;
        }
        check(await Past(0) == "b12977" && await Past(12900) == "b12977" && listed == 0, "llama.cpp: the stable release is offered while it is newer than the build that is too old");
        check(await Past(12977) == "b13001" && await Past(13001) == "b12977" && listed == 2, "llama.cpp: else the newest numbered build with this backend's files, and never an older one as newer");
        var lackRoot = Path.Combine(Path.GetTempPath(), "mason-lacks-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(lackRoot);
        try
        {
            var server = Path.Combine(lackRoot, "llama-server.exe"); File.WriteAllText(server, "one");
            LlamaRuntime.SaveLack(lackRoot, server, @"D:\m\a.gguf"); LlamaRuntime.SaveLack(lackRoot, server, @"D:\m\b.gguf"); LlamaRuntime.SaveLack(lackRoot, server, @"d:\M\A.gguf");
            bool kept = LlamaRuntime.Lacks(lackRoot, server) is { Count: 2 } lacks && lacks.Contains(@"D:\m\A.gguf") && LlamaRuntime.LoadCheck(lackRoot).Checked == null;
            File.SetLastWriteTimeUtc(server, DateTime.UtcNow.AddHours(1));
            check(kept && LlamaRuntime.Lacks(lackRoot, server).Count == 0 && LlamaRuntime.Lacks(lackRoot, "").Count == 0, "llama.cpp: what a build is too old for is remembered until that build is replaced");
        }
        finally { Directory.Delete(lackRoot, true); }

        var managed = Path.Combine(LlamaRuntime.ManagedRoot, "b8000-cpu", "llama-server.exe");
        var own = @"C:\tools\llama\llama-server.exe";
        var cache = new LlamaRuntimeCheck(DateTimeOffset.UtcNow, 8980, "b8980", "https://github.com/ggml-org/llama.cpp/releases/tag/b8980", "cpu");
        var names = new HashSet<string>();
        var notice = LlamaRuntime.Notice(new LlamaBuildInfo(managed, 8000, "", names, "CPU"), cache);
        check(LlamaRuntime.IsManaged(managed) && !LlamaRuntime.IsManaged(own) && !LlamaRuntime.IsManaged(LlamaRuntime.ManagedRoot + "-evil\\llama-server.exe") && !LlamaRuntime.IsManaged(""),
            "llama.cpp: only builds in Mason's runtimes folder are managed");
        check(notice is { New: 8980, Old: 8000, Tag: "b8980", Backend: "cpu" } && notice.Page.Host == "github.com" &&
              LlamaRuntime.Notice(new LlamaBuildInfo(own, 8000, "", names, "CPU"), cache) == null &&
              LlamaRuntime.Notice(new LlamaBuildInfo(managed, null, "", names, "CPU"), cache) == null &&
              LlamaRuntime.Notice(new LlamaBuildInfo(managed, 8980, "", names, "CPU"), cache) == null &&
              LlamaRuntime.Notice(new LlamaBuildInfo(managed, 8000, "", names, "CPU"), cache with { Backend = "vulkan" }) == null,
            "llama.cpp notice: only for a managed build whose number is known, older than the release for its own backend");
        check(LlamaRuntime.BackendKey(managed) == "cpu" && LlamaRuntime.BackendKey(null) == "cpu", "llama.cpp: a build with no GPU libraries beside it is the CPU build");
    }

    // ── Architecture gating and load failures in plain words ───────────────────────────────────────────────────────
    static void Gating(Action<bool, string> check)
    {
        var runtime = new RuntimeFacts(true, 8000, new HashSet<string> { "llama", "qwen3" }, false, false, []);
        var newer = new LocalModel("Inkling-2", @"D:\models\inkling.gguf", "Local", "GGUF", "Chat", 1L << 30, "") { Architecture = "inkling2_loop" };
        var known = newer with { Architecture = "qwen3" };
        var managed = Path.Combine(LlamaRuntime.ManagedRoot, "b8000-cpu", "llama-server.exe");
        check(ModelCompatibility.Pick(known, runtime, managed, true).CanPick && ModelCompatibility.Pick(newer with { Architecture = "" }, runtime, managed, true).CanPick &&
              ModelCompatibility.Pick(newer, RuntimeFacts.None, managed, true).CanPick, "Gating: a known or unreadable architecture stays selectable (llama.cpp decides at load)");
        check(ModelCompatibility.Pick(newer, runtime, managed, true) == new ModelPick(ModelPickKind.NeedsRuntime, "Needs a newer llama.cpp · you have b8000"),
            "Gating: a managed build that can't run it reads \"Needs a newer llama.cpp · you have b8000\"");
        check(ModelCompatibility.Pick(newer, runtime, @"C:\tools\llama\llama-server.exe", false) == new ModelPick(ModelPickKind.OwnRuntimeTooOld, @"Needs a newer llama.cpp than the one at C:\tools\llama"),
            "Gating: the user's own build names its folder");
        check(ModelCompatibility.CantRun("inkling2_loop") == "This llama.cpp can't run inkling2_loop models yet. Update llama.cpp and try again.",
            "Gating: the message before a load is the spec's sentence");
        var refused = "llama_model_loader: loaded meta data\nllama_model_load: error loading model: error loading model architecture: unknown model architecture: 'inkling2_loop'\nmain: exiting due to model loading error";
        check(ModelLoadLog.Plain(refused) == ModelCompatibility.CantRun("inkling2_loop") && ModelCompatibility.UnknownArchitecture(refused) == "inkling2_loop",
            "Gating: llama.cpp's \"unknown model architecture\" becomes the same sentence");
        var memory = "load_tensors: loading model tensors\nggml_backend_cuda_buffer_type_alloc_buffer: allocating 20480.00 MiB on device 0: cudaMalloc failed: out of memory\nllama_model_load: error loading model";
        check(ModelLoadLog.Plain(memory, 11.6) == "Not enough GPU memory: needs 20 GB, 11 GB free" && ModelLoadLog.Plain(memory) == "Not enough GPU memory: needs 20 GB",
            "Load failure: out of GPU memory reads with the sizes");
        check(ModelLoadLog.Plain("srv  load_model: failed to open GGUF file 'x.gguf'\n") == "llama.cpp stopped while loading: srv  load_model: failed to open GGUF file 'x.gguf'" &&
              ModelLoadLog.Plain("") == "llama.cpp stopped while loading before it wrote anything", "Load failure: otherwise the line llama.cpp stopped on");
        const string readerLog = "0.10.447.405 E mtmd_init_from_file: error: load_hparams: unknown projector type: muse-glimmer-1.5\n0.10.447.416 E srv    load_model: failed to load multimodal model, 'mmproj.gguf'\n0.10.449.069 E srv  server_run_i: exiting due to model loading error";
        check(ModelLoadLog.UnknownReader(readerLog) && ModelLoadLog.ReaderFailed(readerLog) && !ModelLoadLog.UnknownReader(refused) && !ModelLoadLog.ReaderFailed(refused) && !ModelLoadLog.ReaderFailed(memory) &&
              ModelLoadLog.ReaderFailed("srv load_model: failed to load multimodal model, 'x'") && !ModelLoadLog.ReaderFailed(memory + "\nsrv load_model: failed to load multimodal model, 'x'"),
            "Load failure: a reader that can't be used is told from a model that can't, and from too little memory");
        check(ModelLoadLog.ReaderOff(true, true) == "Images are off: this llama.cpp can’t read them for this model yet." && ModelLoadLog.ReaderOff(false, true) == "Images are off: the image reader beside this model didn’t load." &&
              ModelLoadLog.ReaderOff(true, false) == "Sound is off: this llama.cpp can’t read it for this model yet.", "A model running without its reader says what is off and why");
        var claims = new Mason.Code.ModelDeclaration { ToolCalls = true, Vision = true, PipelineTag = "image-text-to-text" };
        check(ModelsCard.ReadsImages(claims, false) == true && ModelsCard.ReadsImages(ModelsCard.WithoutReader(claims), false) == false && ModelsCard.WithoutReader(claims)!.ToolCalls == true,
            "A model running without its reader doesn't claim to read images, whatever its file says");
        check(ModelLoadLog.Percent("llama_model_load: loading tensors 12%\nllama_model_load: loading tensors 62%\n") == 62 && ModelLoadLog.Percent("main: server is listening") == null,
            "Loading %: the newest percent from the log, none when the build prints none");
    }

    // ── Loaded means ready: listed while loading → 503 health → 200 → warm-up 503 then 200 ────────────────────────────
    static async Task Readiness(Action<bool, string> check)
    {
        var profile = new AiEndpointProfile { Name = "Qwen", Endpoint = "http://127.0.0.1:18777/", Model = "qwen" };
        const string models = "{\"object\":\"list\",\"data\":[{\"id\":\"qwen\",\"object\":\"model\"}]}";
        const string reply = "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"OK\"}}]}";
        int health = 0, warm = 0;
        var fake = new Fake((r, _) => r.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => Status(200, models),
            "/health" => ++health <= 2 ? Status(503, "{\"error\":{\"code\":503,\"message\":\"Loading model\"}}") : Status(200, "{\"status\":\"ok\"}"),
            "/v1/chat/completions" => ++warm == 1 ? Status(503, "{\"error\":{\"message\":\"Loading model\"}}") : Status(200, reply),
            _ => Status(404)
        });
        var phases = new List<ModelStartupPhase>();
        using (var client = new LocalAiClient(fake))
        {
            var (listing, answer) = await client.WaitUntilReady(profile, AiCapability.Chat, () => null, phases.Add, CancellationToken.None, TimeSpan.FromMilliseconds(5));
            check(fake.Seen.SequenceEqual(["GET /v1/models", "GET /health", "GET /health", "GET /health", "POST /v1/chat/completions", "POST /v1/chat/completions"]) &&
                  listing.State == "Passed" && answer.State == "Passed" && phases.SequenceEqual([ModelStartupPhase.Checking]),
                "Readiness: a model listed while loading waits through /health 503 to 200, then retries the warm-up 503 until a real reply");
        }

        // An older server without /health goes straight to the warm-up.
        var old = new Fake((r, _) => r.RequestUri!.AbsolutePath switch { "/v1/models" => Status(200, models), "/v1/chat/completions" => Status(200, reply), _ => Status(404) });
        using (var client = new LocalAiClient(old))
        {
            var (_, answer) = await client.WaitUntilReady(profile, AiCapability.Chat, () => null, null, CancellationToken.None, TimeSpan.FromMilliseconds(5));
            check(answer.State == "Passed" && old.Seen.Count == 3, "Readiness: a server without /health (404) goes on to the warm-up");
        }

        // Not listed yet, then the server dies: the plain reason comes back, nothing hangs.
        int polls = 0;
        var empty = new Fake((_, _) => Status(200, "{\"object\":\"list\",\"data\":[]}"));
        using (var client = new LocalAiClient(empty))
            check(await Throws<ModelLoadException>(() => client.WaitUntilReady(profile, AiCapability.Chat, () => ++polls > 3 ? "Not enough GPU memory: needs 20 GB" : null, null, CancellationToken.None, TimeSpan.FromMilliseconds(5)),
                e => e.Message == "Not enough GPU memory: needs 20 GB") && empty.Seen.Count == 3, "Readiness: a server that stops while loading reports its plain reason");

        // A warm-up that fails for good is not retried; one that can't answer at all is a load failure.
        var broken = new Fake((r, _) => r.RequestUri!.AbsolutePath switch { "/v1/models" => Status(200, models), "/health" => Status(200), _ => Status(500, "{}") });
        using (var client = new LocalAiClient(broken))
            check(await Throws<ModelLoadException>(() => client.WaitUntilReady(profile, AiCapability.Chat, () => null, null, CancellationToken.None, TimeSpan.FromMilliseconds(5)), e => e.Message.Contains("HTTP 500")) &&
                  broken.Seen.Count(s => s.StartsWith("POST")) == 1, "Readiness: a warm-up that fails with anything but 503 stops the load");

        // Cancel is prompt even while the server keeps answering 503.
        var busy = new Fake((r, _) => r.RequestUri!.AbsolutePath == "/v1/models" ? Status(200, models) : Status(503));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();
        using (var client = new LocalAiClient(busy))
            check(await Throws<OperationCanceledException>(() => client.WaitUntilReady(profile, AiCapability.Chat, () => null, null, cancel.Token, TimeSpan.FromMilliseconds(50))) && watch.Elapsed < TimeSpan.FromSeconds(3),
                "Readiness: cancelling stops the wait at once");
    }

    // ── Chat waits through 503 "Loading model" ─────────────────────────────────────────────────────────────────────
    static async Task LoadingRetry(Action<bool, string> check)
    {
        var profile = new AiEndpointProfile { Name = "Qwen", Endpoint = "http://127.0.0.1:18777/", Model = "qwen" };
        int calls = 0;
        var fake = new Fake((r, _) => r.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => ++calls <= 2 ? Status(503, "{\"error\":{\"message\":\"Loading model\"}}") : Status(200, "{\"data\":[{\"id\":\"qwen\"}]}"),
            _ => Status(404)
        });
        var before = LocalAiClient.LoadingWait;
        try
        {
            using (var client = new LocalAiClient(fake))
            {
                var info = await client.ChatServer(profile, "", CancellationToken.None);
                check(info.IdentityVerified && fake.Seen.Count(s => s == "GET /v1/models") == 3, "Chat: a request answered 503 while the model loads is sent again until the server answers");
            }
            LocalAiClient.LoadingWait = TimeSpan.Zero;
            var still = new Fake((_, _) => Status(503));
            using (var client = new LocalAiClient(still))
                check(await Throws<HttpRequestException>(() => client.ChatServer(profile, "", CancellationToken.None)) && still.Seen.Count == 1, "Chat: past the loading wait, the 503 is reported");
        }
        finally { LocalAiClient.LoadingWait = before; }
    }
}
