using System.Net;
using System.Net.Sockets;
using System.Text;
using Mason;
using Mason.Code;

/// <summary>A model server's key goes with every request to it, and to no other server (docs/design/review-fixes.md §21).</summary>
internal static class ServerKeyChecks
{
    /// <summary>A server that was started with a key: without it, it only says that it is there and which models it has.</summary>
    sealed class Server : IDisposable
    {
        readonly HttpListener listener = new(); readonly List<(string Path, string Key)> asked = []; readonly Task serving;
        public string Kind = "llama.cpp", Moved = ""; public string Url { get; }
        public Server()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Url = $"http://127.0.0.1:{port}/"; listener.Prefixes.Add(Url); listener.Start(); serving = Task.Run(Serve);
        }
        async Task Serve()
        {
            while (true)
            {
                HttpListenerContext exchange; try { exchange = await listener.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                var (request, response) = (exchange.Request, exchange.Response); var path = request.Url!.AbsolutePath; var key = request.Headers["Authorization"] ?? "";
                using (var reader = new StreamReader(request.InputStream)) await reader.ReadToEndAsync();
                lock (asked) asked.Add((path, key));
                string? body = path switch
                {
                    "/health" => "{\"status\":\"ok\"}",
                    "/v1/models" => "{\"data\":[{\"id\":\"nova\",\"meta\":{\"n_ctx_train\":131072}}]}",
                    _ when key != "Bearer k1" => "",
                    "/props" when Kind == "llama.cpp" => "{\"build_info\":\"b9999\",\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template\":\"x\",\"modalities\":{\"vision\":true}}",
                    "/api/show" when Kind == "Ollama" => "{\"capabilities\":[\"completion\",\"vision\"]}",
                    "/api/v0/models" when Kind == "LM Studio" => "{\"data\":[{\"id\":\"nova\",\"type\":\"vlm\"}]}",
                    "/apply-template" => "{\"prompt\":\"hello\"}",
                    "/tokenize" => "{\"tokens\":[1,2,3]}",
                    "/v1/chat/completions" => "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                    _ => null
                };
                response.StatusCode = Moved.Length > 0 ? 307 : body == null ? 404 : body.Length == 0 ? 401 : 200;
                if (Moved.Length > 0) response.Headers["Location"] = Moved + path[1..];
                if (path == "/v1/chat/completions") response.ContentType = "text/event-stream";
                try { await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(response.StatusCode == 200 ? body! : "{}")); response.Close(); } catch (HttpListenerException) { }
            }
        }
        /// <summary>What was asked since the last time: every address once, and "without a key" after one that came without it.</summary>
        public string Asked() { lock (asked) { var said = string.Join(' ', asked.Select(a => a.Path + (a.Key == "Bearer k1" ? "" : a.Key == "" ? " without a key" : " with " + a.Key)).Distinct().Order(StringComparer.Ordinal)); asked.Clear(); return said; } }
        public void Dispose() { listener.Close(); serving.Wait(TimeSpan.FromSeconds(5)); }
    }
    /// <summary>Stands in for a computer on the network.</summary>
    sealed class Elsewhere : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri + " " + request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath == "/props" ? "{\"modalities\":{\"vision\":true}}" : "{\"data\":[]}") });
        }
    }

    public static async Task Run(string area, Action<bool, string> check)
    {
        var home = CodeDataHome.Path; var own = Path.Combine(area, "server-keys"); Directory.CreateDirectory(own); CodeDataHome.Path = own;
        try { await OnThisComputer(check); await OnAnother(check); } finally { CodeDataHome.Path = home; }
    }

    static async Task OnThisComputer(Action<bool, string> check)
    {
        using var server = new Server(); using var client = new LocalAiClient();
        var profile = new AiEndpointProfile { Name = "Nova", Endpoint = server.Url, Model = "nova" };
        ModelDeclaration? Said() => ModelDeclarations.Find(Store.Root, ModelAbilities.KeyFor(profile));
        foreach (var (kind, source, questions) in new[] { ("llama.cpp", "server", "/props /v1/models"), ("Ollama", "ollama", "/api/show /props"), ("LM Studio", "lmstudio", "/api/show /api/v0/models /props") })
        {
            server.Kind = kind; await ModelAbilities.RememberDeclaration(profile, "k1"); var asked = server.Asked();
            check(Said() is { } said && said.Source == source && said.ReadsImages && asked == questions, $"Server key: {kind} says what the model can do: {Said()?.Source} · {asked}");
        }
        server.Kind = "llama.cpp";
        var info = await client.ChatServer(profile, "k1", default); List<AiMessage> hello = [new("user", "hello " + Guid.NewGuid())];
        var measured = await client.MeasureChat(profile, "k1", hello, new(), info, default);
        var answer = ""; await client.StreamChat(profile, "k1", hello, 16, text => answer += text, default, server: info); var asks = server.Asked();
        check(info.Context == 32768 && measured != null && answer == "Hello." && !asks.Contains("without") && asks.Contains("/props") && asks.Contains("/tokenize") && asks.Contains("/v1/chat/completions"),
            $"Server key: the context size, the counting and the chat itself: {info.Context} · {asks}");
        await ModelAbilities.RememberDeclaration(profile, ""); var bare = server.Asked();
        check(bare.Contains("/props without a key"), "Server key: a server without one isn't sent an empty one: " + bare);

        // Sent on to another server, Mason doesn't follow, so neither the key nor the question gets there.
        using var stranger = new Server(); var moved = profile with { Model = "moved" }; server.Moved = stranger.Url;
        await ModelAbilities.RememberDeclaration(moved, "k1"); var listing = await client.Check(moved, AiCapability.Models, "k1", default); var there = stranger.Asked();
        check(there == "" && listing.State != "Passed" && ModelDeclarations.Find(Store.Root, ModelAbilities.KeyFor(moved)) == null, "Server key: another server that this one points to is asked nothing: " + there);
    }

    static async Task OnAnother(Action<bool, string> check)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); int free = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        check(LocalAiClient.Listening(new Uri($"http://192.168.1.20:{free}/")) && !LocalAiClient.Listening(new Uri($"http://127.0.0.1:{free}/")), "Remote server: it is asked, whatever listens on this PC");
        RemoteModelServers.Add("http://192.168.1.20:8080/v1", "k2"); RemoteModelServers.Add("http://192.168.1.21:8080");
        foreach (var (address, sent) in new[] { ("http://192.168.1.20:8080/v1", "Bearer k2"), ("http://192.168.1.21:8080/", "") })
        {
            var web = new Elsewhere(); using var http = new HttpClient(web); var declared = await ModelDeclaration.Fetch(http, address, "nova", default, "k1");
            check(declared?.Source == "server" && web.Asked.Count == 2 && web.Asked.All(a => a.EndsWith(" " + sent, StringComparison.Ordinal) && a.Contains(":8080/") && !a.Contains("/v1/props")),
                $"Server key: a server on another computer gets the key added with it, not this connection's: {string.Join(" · ", web.Asked)}");
        }
    }
}
