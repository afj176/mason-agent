using System.Diagnostics;
using System.Net;
using Mason;

/// <summary>Mason's own time limits are not the user's Stop (docs/design/review-fixes.md §21): one slow model leaves the
/// Discover list as it is, a slow engine doesn't end the app's start, and a silent model server is said to be silent.</summary>
internal static class ModelTimeoutChecks
{
    static readonly string Sha = new('b', 40), Hash = new('a', 64);

    /// <summary>Hugging Face with two models. <see cref="Slow"/> says which requests are never answered.</summary>
    sealed class Hub : HttpMessageHandler
    {
        public Func<string, bool> Slow = _ => false; public bool SlowBody; public Exception? Broken;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            if (Slow(url))
            {
                if (Broken != null) throw Broken;
                if (SlowBody) return new(HttpStatusCode.OK) { Content = new StreamContent(new Silence()) };
                await Task.Delay(Timeout.Infinite, ct);
            }
            string Made(string name) => $"\"baseModels\":{{\"relation\":\"quantized\",\"models\":[{{\"id\":\"acme/{name}\"}}]}}";
            string? body = null;
            foreach (var name in new[] { "Nova-30B", "Tortoise-7B" })
                body ??= url switch
                {
                    _ when url.StartsWith("/api/models?", StringComparison.Ordinal) && url.Contains("base_model:quantized:acme/" + name) => $"[{{\"id\":\"u/{name}-GGUF\",\"tags\":[\"gguf\"],\"downloads\":100}}]",
                    _ when url.StartsWith("/api/models/acme/" + name + "?", StringComparison.Ordinal) => $"{{\"id\":\"acme/{name}\",\"pipeline_tag\":\"text-generation\",\"tags\":[],\"downloads\":2000}}",
                    _ when url == "/api/models/u/" + name + "-GGUF" => $"{{\"id\":\"u/{name}-GGUF\",\"sha\":\"{Sha}\",\"tags\":[\"gguf\"]}}",
                    _ when url.StartsWith("/api/models/u/" + name + "-GGUF/tree/", StringComparison.Ordinal) => $"[{{\"type\":\"file\",\"path\":\"{name}-Q4_K_M.gguf\",\"size\":15000000000,\"oid\":\"{Sha}\",\"lfs\":{{\"oid\":\"{Hash}\",\"size\":15000000000}}}}]",
                    _ => null
                };
            if (body == null && url.StartsWith("/api/models?", StringComparison.Ordinal) && !url.Contains("base_model:"))
                body = "[" + string.Join(',', new[] { "Nova-30B", "Tortoise-7B" }.Select(n => $"{{\"id\":\"u/{n}-GGUF\",\"pipeline_tag\":\"text-generation\",\"tags\":[\"gguf\"],\"trendingScore\":40,{Made(n)}}}")) + "]";
            return new(body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "") };
        }
    }
    /// <summary>A body that never comes.</summary>
    sealed class Silence : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    sealed class Server(Func<string, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => answer(request.RequestUri!.AbsolutePath, ct);
    }
    static HttpResponseMessage Json(string body, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(body) };
    static async Task<Exception?> Failure(Func<Task> work) { try { await work(); return null; } catch (Exception e) { return e; } }

    public static async Task Run(string area, Action<bool, string> check)
    {
        Directory.CreateDirectory(area);
        await Discovered(area, check); await Engine(area, check); await ChatServer(check);
    }

    static async Task Discovered(string area, Action<bool, string> check)
    {
        static bool Tortoise(string url) => url == "/api/models/u/Tortoise-7B-GGUF";
        string Home() { var home = Path.Combine(area, "home-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(home); return home; }
        foreach (var (how, set) in new (string, Action<Hub>)[] { ("doesn't answer", _ => { }), ("stops in the middle of its answer", h => h.SlowBody = true), ("drops the connection", h => h.Broken = new HttpRequestException("reset")) })
        {
            var web = new Hub { Slow = Tortoise }; set(web); using var hub = new HubClient(handler: web) { Limit = TimeSpan.FromMilliseconds(300) };
            DiscoverDay? day = null; var failed = await Failure(async () => day = await new DiscoverReader(hub, Home()).Day(default));
            check(failed == null && day!.Models.Length == 2 && day.Models.Single(m => m.Id == "acme/Nova-30B").Build?.Variants.Length == 1 && day.Models.Single(m => m.Id == "acme/Tortoise-7B").Build == null,
                $"Discover: a model whose page {how} leaves the others in the list" + (failed == null ? "" : ": " + failed.GetType().Name));
        }
        {
            var web = new Hub { Slow = Tortoise }; using var hub = new HubClient(handler: web); using var stop = new CancellationTokenSource(300);
            var failed = await Failure(() => new DiscoverReader(hub, Home()).Day(stop.Token));
            check(failed is OperationCanceledException, "Discover: leaving the page still stops the reading: " + failed?.GetType().Name);
        }
        {
            var web = new Hub { Slow = url => url.StartsWith("/api/models/u/", StringComparison.Ordinal) }; using var hub = new HubClient(handler: web) { Limit = TimeSpan.FromMilliseconds(200) };
            var failed = await Failure(() => hub.Inspect("u/Nova-30B-GGUF", default));
            check(failed is IOException { Message: "Hugging Face didn’t answer." }, "Hugging Face: a silent answer is a failed one, not a cancelled one: " + failed?.GetType().Name);
        }
    }

    static async Task Engine(string area, Action<bool, string> check)
    {
        // Windows runs a .cmd like a program, so a script can stand in for an engine that takes its time.
        var folder = Path.Combine(area, "slow-engine"); Directory.CreateDirectory(folder); var server = Path.Combine(folder, "llama-server.cmd");
        File.WriteAllText(server, "@ping -n 30 127.0.0.1 >nul\r\n@echo version: 1.0.0 (build 9999, commit abc)\r\n");
        LlamaBuildInfo? info = null; var watch = Stopwatch.StartNew();
        var failed = await Failure(async () => info = await LlamaRuntime.Inspect(server, default, TimeSpan.FromMilliseconds(400)));
        check(failed == null && info is { Build: null } && watch.Elapsed < TimeSpan.FromSeconds(10), "Engine: one that takes long to say its version is used with an unknown version: " + (failed?.GetType().Name ?? info?.Version));
        File.WriteAllText(server, "@echo version: 1.0.0 (build 9999, commit abc)\r\n");
        check((await LlamaRuntime.Inspect(server, default))?.Build == 9999, "Engine: it is asked again the next time");
        var other = Path.Combine(folder, "other-server.cmd"); File.WriteAllText(other, "@ping -n 30 127.0.0.1 >nul\r\n");
        using var stop = new CancellationTokenSource(300); check(await Failure(() => LlamaRuntime.Inspect(other, stop.Token)) is OperationCanceledException, "Engine: a Stop is still a Stop");
    }

    static async Task ChatServer(Action<bool, string> check)
    {
        var profile = new AiEndpointProfile { Name = "Nova", Endpoint = "http://127.0.0.1:18779/", Model = "nova" };
        var (server, measure) = (LocalAiClient.ServerLimit, LocalAiClient.MeasureLimit);
        try
        {
            LocalAiClient.ServerLimit = TimeSpan.FromMilliseconds(300);
            static async Task<HttpResponseMessage> Never(CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); }
            using (var client = new LocalAiClient(new Server((_, ct) => Never(ct))))
            {
                var failed = await Failure(() => client.ChatServer(profile, "", default));
                check(failed is HttpRequestException { Message: "The model server took too long to answer." }, "Chat: a silent server is said to be silent: " + failed?.GetType().Name + " " + failed?.Message);
                using var stop = new CancellationTokenSource(100); check(await Failure(() => client.ChatServer(profile, "", stop.Token)) is OperationCanceledException, "Chat: a Stop is still a Stop");
            }
            // The limit is for a silent server. One that says it is loading its model has answered.
            LocalAiClient.ServerLimit = TimeSpan.FromMilliseconds(2500); int asked = 0;
            using (var client = new LocalAiClient(new Server((path, _) => Task.FromResult(path == "/v1/models" ? ++asked <= 2 ? Json("{\"error\":{\"message\":\"Loading model\"}}", 503) : Json("{\"data\":[{\"id\":\"nova\"}]}") : Json("", 404)))))
            {
                ChatServerInfo? info = null; var failed = await Failure(async () => info = await client.ChatServer(profile, "", default));
                check(failed == null && info!.IdentityVerified && asked == 3, "Chat: a server that is loading its model may take longer than the limit: " + failed?.Message);
            }
            LocalAiClient.ServerLimit = server; LocalAiClient.MeasureLimit = TimeSpan.FromMilliseconds(300);
            using (var client = new LocalAiClient(new Server((path, ct) => path switch
            {
                "/v1/models" => Task.FromResult(Json("{\"data\":[{\"id\":\"nova\",\"meta\":{\"n_ctx\":4096}}]}")),
                "/props" => Task.FromResult(Json("{\"build_info\":\"b9999\",\"default_generation_settings\":{\"n_ctx\":4096},\"chat_template\":\"x\"}")),
                _ => Never(ct)
            })))
            {
                var info = await client.ChatServer(profile, "", default);
                var failed = await Failure(() => client.MeasureChat(profile, "", [new("user", "hello " + Guid.NewGuid())], new(), info, default));
                check(failed is HttpRequestException { Message: "The model server took too long to answer." }, "Chat: a server that doesn't count in time is said to be silent: " + failed?.GetType().Name + " " + failed?.Message);
            }
        }
        finally { (LocalAiClient.ServerLimit, LocalAiClient.MeasureLimit) = (server, measure); }
    }
}
