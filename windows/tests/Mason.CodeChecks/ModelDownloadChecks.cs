using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// Pausing and resuming model downloads (models-page.md M4) against a local stand-in for Hugging Face, and the
/// Thinking select's "On for planning only" request switch (M1). No real weights are downloaded and no model server
/// is started: the stub serves a few megabytes of random bytes, and the chat checks use an in-process handler.
/// </summary>
internal static class ModelDownloadChecks
{
    /// <summary>A local stand-in for Hugging Face. /resolve/REV/FILE redirects (302) to the CDN host, which serves the
    /// bytes with a strong ETag and honours Range and If-Range unless told otherwise. Every CDN request is logged.</summary>
    sealed class StubHub : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public byte[] Content = [];
        public string ETag = "\"v1\"";
        public bool HonourRange = true, IgnoreIfRange;
        public long StallAfter = -1;
        public SemaphoreSlim Stalled = new(0);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<(string? Range, string? IfRange, int Status)> Log = [];
        public StubHub() { listener.Start(); _ = Accept(); }
        async Task Accept()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
                _ = Task.Run(() => Serve(client));
            }
        }
        async Task Serve(TcpClient client)
        {
            using (client)
            try
            {
                var stream = client.GetStream(); var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) { if (await stream.ReadAsync(one) == 0) return; head.Append((char)one[0]); }
                var lines = head.ToString().Split("\r\n"); var path = lines[0].Split(' ')[1];
                string? Header(string name) => lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim()).FirstOrDefault();
                if (path.Contains("/resolve/", StringComparison.Ordinal))
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: https://cas-bridge.xethub.hf.co/blob" + path[path.LastIndexOf('/')..] + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                    return;
                }
                string? range = Header("Range"), ifRange = Header("If-Range");
                byte[] content; string tag; long stall; lock (Log) { content = Content; tag = ETag; stall = StallAfter; }
                long from = 0; bool partial = false;
                if (range != null && HonourRange && (IgnoreIfRange || ifRange == null || ifRange == tag)) { from = long.Parse(range["bytes=".Length..].TrimEnd('-')); partial = true; }
                lock (Log) Log.Add((range, ifRange, partial ? 206 : 200));
                var header = (partial ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{content.Length - 1}/{content.Length}\r\n" : "HTTP/1.1 200 OK\r\n")
                    + $"Content-Length: {content.Length - from}\r\nETag: {tag}\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                for (long at = from; at < content.Length;)
                {
                    if (stall >= 0 && at >= stall) { Stalled.Release(); await Release.Task; return; }
                    int n = (int)Math.Min(65536, content.Length - at); if (stall >= 0) n = (int)Math.Min(n, stall - at);
                    await stream.WriteAsync(content.AsMemory((int)at, n)); at += n;
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }
        public void Dispose() => listener.Stop();
    }
    /// <summary>Sends the Hub client's https requests to the stub. The client's own rules (https only, the Hub and its
    /// CDN hosts, redirects followed one by one) still run before each request.</summary>
    sealed class ToStub(int port) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new Uri($"http://127.0.0.1:{port}" + request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, ct);
        }
    }

    static async Task<ModelDownload> Until(ModelDownloads queue, Guid id, Func<ModelDownload, bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var job = queue.Snapshot().First(j => j.Id == id);
            if (done(job)) return job;
            if (DateTime.UtcNow > until) throw new Exception($"FAIL timed out waiting for {what}: {job.State} · {job.Detail}");
            await Task.Delay(50);
        }
    }

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "model-downloads-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(area);
        var content = new byte[3 << 20]; new Random(7).NextBytes(content);
        const long half = 1 << 20;
        var file = new HubFile("model-Q4_K_M.gguf", content.Length, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), true);
        var repo = new HubRepository("owner/model", new string('a', 40), "mit", false, [new HubVariant("model-Q4_K_M.gguf", "GGUF", [file], "")]);
        using var stub = new StubHub { Content = content };
        HubClient Hub() => new(() => "", new ToStub(stub.Port));
        int scenario = 0;

        // ---- a finished download whose model was deleted is forgotten, not "Needs attention" ------------------------
        {
            var data = Path.Combine(area, "data-deleted"); var storage = Path.Combine(data, "Models"); Directory.CreateDirectory(storage);
            ModelDownload Saved(string state, string detail, string name) => new() { Repository = "owner/" + name, Revision = new string('a', 40), Variant = name + ".gguf", StorageRoot = storage, State = state, Detail = detail, Files = [file], Completed = DateTimeOffset.UtcNow.AddDays(-2) };
            var deleted = Saved("Ready in library", "All selected files verified. Model has not been started.", "deleted");
            var earlier = Saved("Needs attention", "Published files are missing or changed. Check the destination drive; retry verifies retained files without overwriting published models.", "earlier");
            var failed = Saved("Needs attention", "Hugging Face stopped answering. Partial files retained.", "failed");
            var kept = Saved("Ready in library", "All selected files verified. Model has not been started.", "kept");
            Directory.CreateDirectory(kept.Folder); File.WriteAllBytes(Path.Combine(kept.Folder, file.Path), content);
            File.WriteAllText(Path.Combine(data, "model-downloads.json"), JsonSerializer.Serialize(new[] { deleted, earlier, failed, kept }));
            using var hub = Hub();
            await using (var queue = new ModelDownloads(data, hub))
            {
                var left = queue.Snapshot();
                check(left.All(j => j.Id != deleted.Id && j.Id != earlier.Id), "a finished download whose files were deleted leaves the queue (also one an earlier release marked Needs attention)");
                check(left.Any(j => j.Id == failed.Id && j.State == "Needs attention") && left.Any(j => j.Id == kept.Id && j.State == "Ready in library"), "a failed transfer still needs attention and a model still on disk stays ready");
                check(!File.ReadAllText(Path.Combine(data, "model-downloads.json")).Contains(deleted.Id.ToString()), "the forgotten download is saved as gone");
                File.Delete(Path.Combine(kept.Folder, file.Path)); Directory.Delete(kept.Folder);
                check(queue.ForgetDeleted() == 1 && queue.Snapshot().All(j => j.Id != kept.Id) && queue.Snapshot().Any(j => j.Id == failed.Id), "deleting a model from the library forgets its download; failed ones stay");
            }
        }

        // Starts a download in its own data folder, stops the stub after 1 MB, pauses, and quits (disposes the queue):
        // what is left is a paused download with a 1 MB partial and its saved state.
        async Task<(string Data, string Storage, Guid Id)> PausedHalfway()
        {
            var data = Path.Combine(area, "data-" + ++scenario); var storage = Path.Combine(data, "Models");
            stub.StallAfter = half; stub.Release = new(TaskCreationOptions.RunContinuationsAsynchronously); stub.HonourRange = true; stub.IgnoreIfRange = false; stub.ETag = "\"v1\"";
            using var hub = Hub();
            var queue = new ModelDownloads(data, hub);
            var job = queue.Enqueue(repo, repo.Variants[0], storage);
            await Until(queue, job.Id, j => j.Received == half, "the first megabyte");
            queue.Pause(job.Id);
            job = await Until(queue, job.Id, j => j.State == "Paused", "the pause");
            await queue.DisposeAsync();
            stub.Release.TrySetResult(); stub.StallAfter = -1;
            return (data, storage, job.Id);
        }
        int Requests() { lock (stub.Log) return stub.Log.Count; }
        (string? Range, string? IfRange, int Status)[] Since(int mark) { lock (stub.Log) return stub.Log.Skip(mark).ToArray(); }
        async Task<ModelDownload> ResumeAfterRestart(string data, Guid id)
        {
            using var hub = Hub();
            await using var queue = new ModelDownloads(data, hub);
            check(queue.Snapshot().First(j => j.Id == id).State == "Paused", "a paused download is still paused after Mason quits and starts again");
            queue.Resume(id);
            return await Until(queue, id, j => j.State is "Ready in library" or "Needs attention", "the resumed download");
        }
        bool Published(ModelDownload job) => File.Exists(Path.Combine(job.Folder, file.Path)) && File.ReadAllBytes(Path.Combine(job.Folder, file.Path)).AsSpan().SequenceEqual(content)
            && !Directory.EnumerateFiles(job.Folder, "*" + ModelDownload.PartialSuffix, SearchOption.AllDirectories).Any();

        // ---- pause keeps a named partial and its validator; resume after a restart sends Range + If-Range ----------
        {
            var (data, storage, id) = await PausedHalfway();
            var saved = JsonSerializer.Deserialize<List<ModelDownload>>(File.ReadAllText(Path.Combine(data, "model-downloads.json")))!.Single();
            var partial = Path.Combine(saved.Staging, file.Path + ModelDownload.PartialSuffix);
            check(File.Exists(partial) && new FileInfo(partial).Length == half && !File.Exists(Path.Combine(saved.Staging, file.Path)),
                "a paused download keeps its bytes beside the target as model-Q4_K_M.gguf.partial, never under the model's own name");
            check(saved.ResumeFile == file.Path && saved.ResumeTag == "\"v1\"" && saved.ResumeRevision == repo.Revision, "the saved state keeps the file, its ETag and the pinned revision for the resume");
            int mark = Requests();
            var done = await ResumeAfterRestart(data, id);
            var asked = Since(mark);
            check(done.State == "Ready in library" && Published(done), "the resumed download is verified and published whole");
            check(asked.Length == 1 && asked[0].Range == $"bytes={half}-" && asked[0].IfRange == "\"v1\"" && asked[0].Status == 206,
                "resume asks only for the rest (Range from the partial's length) with If-Range, and the server's 206 is used");
        }

        // ---- the server ignores Range: the whole file arrives and is written from byte 0, not appended ------------
        {
            var (data, _, id) = await PausedHalfway();
            stub.HonourRange = false; int mark = Requests();
            var done = await ResumeAfterRestart(data, id);
            var asked = Since(mark);
            check(asked.Length == 1 && asked[0].Range != null && asked[0].Status == 200 && done.State == "Ready in library" && Published(done),
                "Range ignored: the 200 body restarts the file cleanly and the published file is exactly the remote file");
            stub.HonourRange = true;
        }

        // ---- the remote file changed: If-Range answers with the whole file --------------------------------------
        {
            var (data, _, id) = await PausedHalfway();
            stub.ETag = "\"v2\""; int mark = Requests();
            var done = await ResumeAfterRestart(data, id);
            var asked = Since(mark);
            check(asked.Length == 1 && asked[0].IfRange == "\"v1\"" && asked[0].Status == 200 && done.State == "Ready in library" && Published(done),
                "file changed (new ETag): If-Range makes the server send the whole file, which restarts cleanly");
        }
        // ---- the remote file changed but the server sends 206 anyway: Mason sees the new ETag and asks again ------
        {
            var (data, _, id) = await PausedHalfway();
            stub.ETag = "\"v3\""; stub.IgnoreIfRange = true; int mark = Requests();
            var done = await ResumeAfterRestart(data, id);
            var asked = Since(mark);
            check(asked.Length == 2 && asked[0].Status == 206 && asked[1].Range == null && asked[1].Status == 200 && done.State == "Ready in library" && Published(done),
                "file changed but a 206 came back with another ETag: the range is dropped and the whole file fetched from byte 0");
            stub.IgnoreIfRange = false;
        }

        // ---- the hash covers the whole resumed file: a bad byte from before the pause is caught ------------------
        {
            var (data, _, id) = await PausedHalfway();
            var saved = JsonSerializer.Deserialize<List<ModelDownload>>(File.ReadAllText(Path.Combine(data, "model-downloads.json")))!.Single();
            var partial = Path.Combine(saved.Staging, file.Path + ModelDownload.PartialSuffix);
            using (var damage = new FileStream(partial, FileMode.Open, FileAccess.ReadWrite)) { damage.Position = 10; int b = damage.ReadByte(); damage.Position = 10; damage.WriteByte((byte)(b ^ 0xFF)); }
            int mark = Requests();
            var done = await ResumeAfterRestart(data, id);
            var asked = Since(mark);
            check(asked.Length == 2 && asked[0].Status == 206 && asked[1].Range == null && asked[1].Status == 200 && done.State == "Ready in library" && Published(done),
                "the hash runs over the bytes kept before the pause too: a damaged partial fails it and the file is fetched again from the start");
        }

        // ---- Cancel deletes the partial: while running, and when paused -------------------------------------------
        {
            var data = Path.Combine(area, "data-cancel-running"); var storage = Path.Combine(data, "Models");
            stub.StallAfter = half; stub.Release = new(TaskCreationOptions.RunContinuationsAsynchronously); stub.ETag = "\"v1\"";
            using var hub = Hub();
            await using (var queue = new ModelDownloads(data, hub))
            {
                var job = queue.Enqueue(repo, repo.Variants[0], storage);
                await Until(queue, job.Id, j => j.Received == half, "the first megabyte");
                queue.Pause(job.Id, cancel: true);
                job = await Until(queue, job.Id, j => j.State == "Cancelled", "the cancel");
                check(!Directory.Exists(job.Staging) && !Directory.Exists(job.Folder) && job.ResumeFile.Length == 0, "Cancel while downloading deletes the partial file and forgets its resume state");
            }
            stub.Release.TrySetResult(); stub.StallAfter = -1;
            var (paused, _, id) = await PausedHalfway();
            using var hub2 = Hub();
            await using (var queue = new ModelDownloads(paused, hub2))
            {
                var staging = queue.Snapshot().First(j => j.Id == id).Staging;
                queue.Pause(id, cancel: true);
                check(queue.Snapshot().First(j => j.Id == id).State == "Cancelled" && !Directory.Exists(staging), "Cancel on a paused download deletes its partial file");
            }
        }

        // ---- the words, as in the app and the CLI -------------------------------------------------------------------
        check(ModelsPage.DownloadLine((long)(3.1 * ModelsPage.GiB), (long)(7.4 * ModelsPage.GiB), "Downloading", 38 << 20) == "3.1 of 7.4 GB · 38 MB/s · 2 min left", "strip: amount, speed and time left as on the board");
        check(ModelsPage.DownloadLine((long)(3.1 * ModelsPage.GiB), (long)(7.4 * ModelsPage.GiB), "Paused", 0) == "3.1 of 7.4 GB · Paused", "strip: a paused download says Paused");
        check(ModelsPage.DownloadActions("Downloading").SequenceEqual(["Pause", "Cancel"]) && ModelsPage.DownloadActions("Paused").SequenceEqual(["Resume", "Cancel"]) && ModelsPage.DownloadActions("Ready in library").Length == 0, "strip actions: Pause · Cancel, then Resume · Cancel");
        check(ModelsPage.DownloadChip("Gemma-4-12B", "Downloading", 42) == "Downloading Gemma-4-12B · 42%" && ModelsPage.DownloadChip("Gemma-4-12B", "Paused", 42) == "Paused Gemma-4-12B · 42%", "header chip: Downloading or Paused, name and percent");

        await Thinking(area, check);
    }

    // ---- Thinking: On for planning only ----------------------------------------------------------------------------

    /// <summary>A llama.cpp stand-in whose chat template declares thinking and native tools. Each chat request's
    /// enable_thinking (null when none is sent) is recorded with whether it carried tools (a tool-call step).</summary>
    sealed class ChatStub : HttpMessageHandler
    {
        public readonly List<(bool Tools, bool? Thinking, string? Effort)> Requests = [];
        static string Event(object delta, string? finish = null) => "data: " + JsonSerializer.Serialize(new { model = "planning-test", choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath, body = "", media = "application/json";
            JsonElement value = default;
            if (request.Content != null) { using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)); value = json.RootElement.Clone(); }
            switch (path)
            {
                case "/v1/models": body = "{\"data\":[{\"id\":\"planning-test\"}]}"; break;
                case "/props": body = JsonSerializer.Serialize(new { build_info = "test", chat_template = "macro flint_text <arg_key> tool_calls {% if enable_thinking %}<think></think>{% endif %}", chat_template_caps = new { supports_tool_calls = true }, default_generation_settings = new { n_ctx = 32768 } }); break;
                case "/apply-template": body = "{\"prompt\":\"Measured\"}"; break;
                case "/tokenize": body = "{\"tokens\":[1,2,3,4]}"; break;
                case "/v1/chat/completions":
                    bool tools = value.TryGetProperty("tools", out _);
                    bool? thinking = value.TryGetProperty("chat_template_kwargs", out var kwargs) && kwargs.TryGetProperty("enable_thinking", out var on) ? on.GetBoolean() : null;
                    string? effort = value.TryGetProperty("reasoning_effort", out var e) ? e.GetString() : null;
                    lock (Requests) Requests.Add((tools, thinking, effort));
                    media = "text/event-stream";
                    if (tools) body = Event(new { tool_calls = new[] { new { index = 0, id = "call_a", type = "function", function = new { name = "list_files", arguments = "{\"path\":\".\"}" } } } }) + Event(new { }, "tool_calls") + "data: [DONE]\n\n";
                    else
                    {
                        string system = value.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
                        string answer = system.Contains("Audit", StringComparison.Ordinal) ? "{\"gaps\":[]}" : "{\"checks\":[{\"Unit\":1,\"Feature\":\"Heading\",\"Kind\":\"browser_heading\",\"Path\":\"index.html\",\"Target\":\"\",\"Expected\":\"Chores\"}]}";
                        body = Event(new { content = answer }) + Event(new { }, "stop") + "data: [DONE]\n\n";
                    }
                    break;
                default: throw new Exception(path);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, media) };
        }
    }

    static async Task Thinking(string area, Action<bool, string> check)
    {
        // The select's words and order, and which are offered.
        check(ModelsPage.ThinkingChoices(true).Select(ModelsPage.ThinkingWord).SequenceEqual(["Off", "On for planning only", "On"]), "Thinking select: Off · On for planning only · On when the model declares thinking");
        check(ModelsPage.ThinkingChoices(false).Select(ModelsPage.ThinkingWord).SequenceEqual(["Off", "On"]), "Thinking select: planning only is not offered when the model doesn't declare thinking");
        check(ModelsPage.ThinkingHint(ThinkingMode.Planning) == "Faster edits, careful plans", "the planning-only hint is the board's words");
        check(ModelThinking.Parse("planning") == ThinkingMode.Planning && ModelThinking.Parse("off") == ThinkingMode.Off && ModelThinking.Parse("on") == ThinkingMode.On && ModelThinking.Parse("maybe") == null, "/thinking off | on | planning");

        // Per request, not per server start: the server keeps reasoning available (--reasoning auto) for planning only.
        var options = new ModelLaunchOptions(16384).With(ThinkingMode.Planning);
        check(options.Thinking && options.PlanningOnly && options.Mode == ThinkingMode.Planning && new ModelLaunchOptions(16384).With(ThinkingMode.Off).Mode == ThinkingMode.Off, "planning only starts the server with thinking available");
        var restored = JsonSerializer.Deserialize<ModelLaunchOptions>(JsonSerializer.Serialize(options))!;
        check(restored.Mode == ThinkingMode.Planning && JsonSerializer.Deserialize<ModelLaunchOptions>("{\"ContextTokens\":4096}")!.Mode == ThinkingMode.On, "a saved launch keeps planning only; an older one without it still thinks (On)");

        // Saved per model and shared by the app and the CLI.
        var data = Path.Combine(area, "thinking-data");
        check(ModelThinking.Read(data, @"C:\models\a.gguf") == ThinkingMode.On, "a model with no saved choice thinks, as before");
        ModelThinking.Save(data, @"C:\models\a.gguf", ThinkingMode.Planning); ModelThinking.Save(data, @"C:\models\b.gguf", ThinkingMode.Off);
        check(ModelThinking.Read(data, @"c:\MODELS\a.gguf") == ThinkingMode.Planning && ModelThinking.Read(data, @"C:\models\b.gguf") == ThinkingMode.Off, "the choice is kept per model in model-thinking.json");

        // The request field: chat_template_kwargs.enable_thinking, true for planning ("on" has no budget of its own).
        var profile = new AiEndpointProfile { Model = "planning-test", Endpoint = "http://127.0.0.1:18140", ManagedCapability = AiCapability.Chat, PlanningOnlyThinking = true };
        var on = new ChatGenerationOptions { Reasoning = "on" }.Body(profile, [new AiMessage("user", "plan")], 100, true);
        check(JsonSerializer.Serialize(on["chat_template_kwargs"]) == "{\"enable_thinking\":true}" && !on.ContainsKey("thinking_budget_tokens") && !on.ContainsKey("reasoning_effort"), "a planning request sends enable_thinking: true with no budget");
        check(JsonSerializer.Deserialize<AiEndpointProfile>(JsonSerializer.Serialize(profile))!.PlanningOnlyThinking && !JsonSerializer.Serialize(profile with { PlanningOnlyThinking = false }).Contains("PlanningOnlyThinking"), "the connection keeps planning only; other connections are saved as before");

        var workspace = Path.Combine(area, "thinking-workspace"); Directory.CreateDirectory(workspace);
        async Task<ChatStub> Exercise(AiEndpointProfile p)
        {
            var stub = new ChatStub();
            var model = new CodeLocalModel(p, "", "default", _ => { }, () => new LocalAiClient(stub));
            var messages = new CodeMessage[] { new("system", CodeProtocol.Instructions + "\nAccess level: Ask before changes."), new("user", "Build the requested change.") };
            await model.Next(messages, _ => { }, default);
            // A step that follows a tool result.
            await model.Next([.. messages, new("assistant", "{\"version\":1,\"message\":\"Reading.\",\"tool\":{\"name\":\"list_files\",\"arguments\":{\"path\":\".\",\"limit\":20}}}"),
                new("user", CodeProtocol.ToolReceipt("list_files", Guid.NewGuid(), "Completed", "[]"))], _ => { }, default);
            await model.PlanAcceptance("Make a chores page with the heading Chores.", ["Make a chores page with the heading Chores."], new CodeFiles([], false), default);
            return stub;
        }
        var planning = await Exercise(profile);
        var steps = planning.Requests.Where(r => r.Tools).ToArray(); var plans = planning.Requests.Where(r => !r.Tools).ToArray();
        check(steps.Length == 2 && steps[0].Thinking == false && steps[0].Effort == "none", "planning only: every coding step, the first one too, runs without thinking so the prompt cache holds (harness-speed §1, as on macOS)");
        check(steps[1].Thinking == false && steps[1].Effort == "none", "planning only: a step after a tool result asks for no thinking (enable_thinking: false)");
        check(plans.Length == 2 && plans.All(r => r.Thinking == true), "planning only: acceptance planning and its review ask for thinking (enable_thinking: true)");
        var usual = await Exercise(profile with { PlanningOnlyThinking = false });
        check(usual.Requests.Where(r => r.Tools).All(r => r.Thinking == null) && usual.Requests.Where(r => !r.Tools).All(r => r.Thinking == false), "On: steps use the session's reasoning and planning stays without thinking, as before");
    }
}
