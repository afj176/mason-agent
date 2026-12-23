using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Mason.Code;
using Microsoft.Playwright;

/// <summary>docs/design/review-fixes.md §4: a page shown in the app reaches only this computer. The page here tries the ways out
/// that Mason is never asked about, in an Edge started the way the app starts its web views. The browser's own network log
/// tells what it looked up and where it connected.</summary>
static class WebViewChecks
{
    const string Page = """
        <!doctype html><title>Ways out</title>
        <link rel="dns-prefetch" href="//name.leak-check.test"><link rel="preconnect" href="http://ahead.leak-check.test"><link rel="preconnect" href="https://ahead-s.leak-check.test">
        <link rel="stylesheet" href="http://style.leak-check.test/x.css"><h1>Here</h1><iframe src="http://frame.leak-check.test/"></iframe>
        <form id="f" action="http://form.leak-check.test/" target="other"><input name="q" value="1"></form><iframe name="other"></iframe><iframe name="third"></iframe>
        <script>
        const own = location.port, tried = []; window.own = [];
        const go = (name, way) => { try { way(); tried.push(name); } catch (e) { tried.push(name + ": " + e.message); } };
        for (const host of ["127.0.0.1", "localhost"]) go(host, () => { const s = new WebSocket(`ws://${host}:${own}/socket`); s.onopen = () => window.own.push(host); });
        go("socket", () => new WebSocket("ws://socket.leak-check.test/"));
        go("address", () => new WebSocket("ws://192.0.2.1/"));
        go("fetch", () => fetch("http://fetch.leak-check.test/", { mode: "no-cors" }).catch(() => {}));
        go("call", () => { const c = new RTCPeerConnection({ iceServers: [{ urls: "stun:stun.leak-check.test" }, { urls: "turn:turn.leak-check.test", username: "a", credential: "b" }] }); c.createDataChannel("x"); c.createOffer().then(o => c.setLocalDescription(o)); });
        go("transport", () => new WebTransport("https://transport.leak-check.test/"));
        go("click", () => { const a = document.createElement("a"); a.href = "http://click.leak-check.test/"; a.target = "third"; document.body.append(a); a.click(); });
        go("form", () => document.getElementById("f").submit());
        setTimeout(() => { window.done = tried; }, 2500);
        </script>
        """;

    public static async Task Run(string root, Action<bool, string> check)
    {
        var edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }.Select(f => Path.Combine(Environment.GetFolderPath(f), "Microsoft", "Edge", "Application", "msedge.exe")).First(File.Exists);
        var log = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "web-view")).FullName, "network.json");
        int port; using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        using var site = new HttpListener(); site.Prefixes.Add($"http://127.0.0.1:{port}/"); site.Prefixes.Add($"http://localhost:{port}/"); site.Start();
        var serving = Serve(site);
        string[] tried, own; string title;
        using (var driver = await Playwright.CreateAsync())
        await using (var browser = await driver.Chromium.LaunchAsync(new() { ExecutablePath = edge, Headless = true, ChromiumSandbox = true, Args = [.. CodeWebsite.BrowserArguments, "--log-net-log=" + log] }))
        {
            var page = await browser.NewPageAsync();
            await page.GotoAsync($"http://127.0.0.1:{port}/", new() { WaitUntil = WaitUntilState.Commit });
            await page.WaitForFunctionAsync("window.done", null, new() { Timeout = 20000 });
            tried = await page.EvaluateAsync<string[]>("window.done"); own = await page.EvaluateAsync<string[]>("window.own"); title = await page.TitleAsync();
        }
        site.Stop(); await serving;
        var (looked, connected, sent) = Read(log);
        check(title == "Ways out" && own.Order().SequenceEqual(["127.0.0.1", "localhost"]), "web views: a page of this computer opens, and its live updates connect: " + title + " · " + string.Join(", ", own));
        check(tried.Length == 9 && !tried.Any(t => t.Contains(':')), "web views: the page tried every way out: " + string.Join(", ", tried));
        check(looked.Count == 0, "web views: no name of another computer is looked up: " + string.Join(", ", looked.Distinct().Take(6)));
        check(connected.Count > 0 && connected.All(a => a.StartsWith("127.", StringComparison.Ordinal) || a.StartsWith("[::1]", StringComparison.Ordinal)), "web views: nothing is connected to but this computer: " + string.Join(", ", connected.Distinct().Take(6)));
        check(sent == 0, "web views: and no call between browsers starts: " + sent);
    }

    static async Task Serve(HttpListener site)
    {
        while (true)
            try
            {
                var visit = await site.GetContextAsync();
                if (visit.Request.IsWebSocketRequest) { _ = await visit.AcceptWebSocketAsync(null); continue; }
                var page = Encoding.UTF8.GetBytes(visit.Request.Url!.AbsolutePath == "/" ? Page : "");
                visit.Response.ContentType = "text/html"; await visit.Response.OutputStream.WriteAsync(page); visit.Response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException or WebSocketException or IOException) { if (!site.IsListening) return; }
    }

    /// <summary>The names the browser looked up, the addresses it connected to, and how often it sent something without a connection.</summary>
    static (List<string> Looked, List<string> Connected, int Sent) Read(string log)
    {
        var lines = File.ReadLines(log).Select(l => l.Trim().TrimEnd(',')).ToArray();
        using var head = JsonDocument.Parse(lines[0] + "}");
        var kinds = head.RootElement.GetProperty("constants").GetProperty("logEventTypes").EnumerateObject().ToDictionary(k => k.Value.GetInt32(), k => k.Name);
        List<string> looked = [], connected = []; int sent = 0;
        foreach (var line in lines.Skip(1).Where(l => l.StartsWith('{')))
        {
            JsonDocument one; try { one = JsonDocument.Parse(line.EndsWith("]}", StringComparison.Ordinal) && line.Count(c => c == '{') < line.Count(c => c == '}') ? line[..^2] : line); } catch (JsonException) { continue; }
            using (one)
            {
                var kind = kinds.GetValueOrDefault(one.RootElement.GetProperty("type").GetInt32(), "");
                string Given(string name) => one.RootElement.TryGetProperty("params", out var given) && given.TryGetProperty(name, out var value) ? value.ToString() : "";
                if (kind is "HOST_RESOLVER_DNS_TASK" or "HOST_RESOLVER_SYSTEM_TASK" or "DNS_TRANSACTION") looked.Add((Given("hostname") + Given("host")) is { Length: > 0 } name ? name : kind);
                if (kind == "TCP_CONNECT_ATTEMPT" && Given("address") is { Length: > 0 } address) connected.Add(address);
                if (kind == "UDP_BYTES_SENT") sent++;
            }
        }
        return (looked, connected, sent);
    }
}
