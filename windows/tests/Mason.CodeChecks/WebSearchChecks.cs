using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>Search providers (search-providers.md): request shapes, parsing, every §4 failure, the settings files, and
/// that a search goes only where the user chose. Stub answers only: no network and no real keys.</summary>
internal static class WebSearchChecks
{
    const string Secret = "sk-TEST-not-a-real-key-7731";

    sealed record Seen(string Method, string Url, Dictionary<string, string> Headers, string Body);

    static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    internal static async Task Run(string area, Action<bool, string> check)
    {
        var data = Directory.CreateDirectory(Path.Combine(area, "web-search")).FullName;
        Task<IPAddress[]> Public(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });
        var seen = new List<Seen>();
        var asked = new List<string>();
        Func<HttpRequestMessage, HttpResponseMessage> answer = _ => Json("{}");
        async Task<HttpResponseMessage> Stub(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            if (request.Content != null) foreach (var h in request.Content.Headers) headers[h.Key] = string.Join(",", h.Value);
            seen.Add(new(request.Method.Method, request.RequestUri!.AbsoluteUri, headers, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return answer(request);
        }
        CodeWeb Web() => new((h, _) => { asked.Add(h); return Task.FromResult(true); }, Stub, Public);
        async Task<string> Fails(CodeWebSearchChoice choice, string query = "rust & cargo")
        {
            try { await Web().Results(query, choice, default); return "(no failure)"; }
            catch (CodeSearchException e) { return e.Message; }
        }
        var brave = new CodeWebSearchChoice(CodeWebSearchProvider.Brave, "", Secret);
        var tavily = new CodeWebSearchChoice(CodeWebSearchProvider.Tavily, "", Secret);
        var searx = new CodeWebSearchChoice(CodeWebSearchProvider.SearXNG, "http://localhost:8888");
        var said = new List<string>();

        // ── Words ─────────────────────────────────────────────────────────────────────────────────────
        check(CodeSchema.NativeTools().GetRawText().Contains("\"Search the web. Returns up to 8 results with title, address and snippet. Read a result with web_fetch.\"") &&
              !CodeSchema.NativeTools().GetRawText().Contains("DuckDuckGo") && JsonSerializer.Serialize(ChatTools.Definitions(["web_search"])).Contains("Search the web. Returns up to 8 results") &&
              !JsonSerializer.Serialize(ChatTools.Definitions(["web_search"])).Contains("DuckDuckGo"),
            "The web_search description names no provider, in Coding and in Chat");
        check(CodeWebSearchSettings.All.Select(CodeWebSearchSettings.Name).SequenceEqual(["DuckDuckGo", "SearXNG", "Brave Search", "Tavily"]) &&
              CodeWebSearchSettings.Note(CodeWebSearchProvider.Brave) == "Brave's own index. Free monthly credit, then paid per search." &&
              CodeWebSearchSettings.Note(CodeWebSearchProvider.Tavily) == "Made for AI agents. 1,000 searches a month free, no card.",
            "Provider names and notes are the shared words");

        // ── Brave ─────────────────────────────────────────────────────────────────────────────────────
        answer = _ => Json("""{"web":{"results":[{"title":"Learn <strong>Rust</strong>","url":"https://www.rust-lang.org/learn","description":"Get started with <strong>Rust</strong> &amp; Cargo."},{"title":"Book","url":"https://doc.rust-lang.org/book/","description":"The book."},{"title":"No address","description":"x"},{"title":"FTP","url":"ftp://example.com/"}]}}""");
        var found = await Web().Search("rust & cargo", default, brave);
        var request = seen.Last();
        check(request.Method == "GET" && request.Url == "https://api.search.brave.com/res/v1/web/search?q=rust%20%26%20cargo&count=8" &&
              request.Headers.GetValueOrDefault("X-Subscription-Token") == Secret && request.Headers.GetValueOrDefault("Accept") == "application/json" && !request.Url.Contains(Secret),
            "Brave: GET with count=8, the key in X-Subscription-Token and never in the address");
        check(found == "Results for \"rust & cargo\" from Brave Search. " + CodeWeb.Untrusted + "\n\n1. Learn Rust\n   https://www.rust-lang.org/learn\n   Get started with Rust & Cargo.\n\n2. Book\n   https://doc.rust-lang.org/book/\n   The book.",
            "Brave results read web.results with tags removed and entities decoded, in the usual untrusted numbered list");
        answer = _ => Json("""{"query":{"original":"zzz"}}""");
        check(await Web().Search("zzz", default, brave) == CodeWeb.Header("zzz", CodeWebSearchProvider.Brave) + "\n\n" + CodeWeb.NoResults, "Brave with no web section is No results.");
        answer = _ => Json("{\"web\":{\"results\":[" + string.Join(",", Enumerable.Range(0, 12).Select(i => "{\"title\":\"T" + i + "\",\"url\":\"https://e.example.com/" + i + "\"}")) + "]}}");
        check((await Web().Results("many", brave, default)).Count == 8, "At most 8 results");

        // ── Tavily ────────────────────────────────────────────────────────────────────────────────────
        answer = _ => Json("""{"query":"q","results":[{"title":"Tavily docs","url":"https://docs.tavily.com/","content":"Search API &lt;for&gt; agents","score":0.9}]}""");
        found = await Web().Search("agent search", default, tavily);
        request = seen.Last();
        using (var body = JsonDocument.Parse(request.Body))
            check(request.Method == "POST" && request.Url == "https://api.tavily.com/search" && request.Headers.GetValueOrDefault("Authorization") == "Bearer " + Secret &&
                  request.Headers.GetValueOrDefault("Content-Type")?.StartsWith("application/json") == true && body.RootElement.GetProperty("query").GetString() == "agent search" &&
                  body.RootElement.GetProperty("max_results").GetInt32() == 8 && !body.RootElement.TryGetProperty("api_key", out _) && !request.Url.Contains(Secret) && !request.Body.Contains(Secret),
                "Tavily: POST {query, max_results: 8} with the key only as Bearer");
        check(found.EndsWith("1. Tavily docs\n   https://docs.tavily.com/\n   Search API <for> agents"), "Tavily results read results[] title, url and content");

        // ── SearXNG ───────────────────────────────────────────────────────────────────────────────────
        answer = _ => Json("""{"query":"q","results":[{"title":"SearXNG","url":"https://docs.searxng.org/","content":"A metasearch engine"}]}""");
        asked.Clear();
        found = await Web().Search("searx docs", default, searx);
        request = seen.Last();
        check(request.Method == "GET" && request.Url == "http://localhost:8888/search?q=searx%20docs&format=json" && found.EndsWith("1. SearXNG\n   https://docs.searxng.org/\n   A metasearch engine"),
            "SearXNG: GET <address>/search?q=…&format=json, read from results[]");
        await Web().Search("x", default, new(CodeWebSearchProvider.SearXNG, "https://search.example.net/searx/"));
        check(seen.Last().Url == "https://search.example.net/searx/search?q=x&format=json", "A SearXNG path prefix is kept");
        check(asked.Count == 0, "Search hosts are not put to the per-host ask: choosing the provider allowed them");

        // ── §4 failures ───────────────────────────────────────────────────────────────────────────────
        int before = seen.Count;
        said.Add(await Fails(brave with { Key = "" }));
        check(said[^1] == "Brave Search needs an API key. Add it in Settings › Web search." && seen.Count == before, "A missing key says so and sends nothing");
        said.Add(await Fails(tavily with { Key = "" }));
        check(said[^1] == "Tavily needs an API key. Add it in Settings › Web search.", "Tavily without a key says so");
        foreach (var status in new[] { 401, 403 })
        {
            answer = _ => Json("{\"error\":\"bad key " + Secret + "\"}", (HttpStatusCode)status);
            said.Add(await Fails(brave)); var rejected = said[^1];
            said.Add(await Fails(tavily));
            check(rejected == "Brave Search rejected the API key. Check it in Settings › Web search." && said[^1] == "Tavily rejected the API key. Check it in Settings › Web search.", "HTTP " + status + " is a rejected key");
        }
        answer = _ => Json("{}", (HttpStatusCode)429);
        said.Add(await Fails(brave)); var used = said[^1];
        check(used == "Brave Search's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.", "HTTP 429 is the allowance used up");
        foreach (var status in new[] { 429, 432, 433 })
        {
            answer = _ => Json("{\"detail\":{\"error\":\"limit\"}}", (HttpStatusCode)status);
            said.Add(await Fails(tavily));
            check(said[^1] == "Tavily's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.", "Tavily HTTP " + status + " is the allowance used up");
        }
        answer = _ => Html("<html><body>Forbidden</body></html>", HttpStatusCode.Forbidden);
        said.Add(await Fails(searx));
        check(said[^1] == "Your SearXNG server isn't answering in JSON. Add json under search: formats in its settings.yml and restart it.", "SearXNG 403 is JSON output switched off");
        answer = _ => Html("<!doctype html><html><body><form id=search></form></body></html>");
        said.Add(await Fails(searx));
        check(said[^1] == CodeWeb.NotJson, "SearXNG answering with its HTML page is JSON output switched off");
        answer = _ => Html("<html>Service Unavailable " + Secret + "</html>", HttpStatusCode.ServiceUnavailable);
        said.Add(await Fails(brave));
        check(said[^1] == "Brave Search answered with an error (HTTP 503). Try again later or choose another provider in Settings › Web search.", "Other errors give the status and never the body");
        said.Add(await Fails(searx));
        check(said[^1] == "SearXNG answered with an error (HTTP 503). Try again later or choose another provider in Settings › Web search.", "A SearXNG server error gives the status");
        answer = _ => Html("not json at all " + Secret);
        said.Add(await Fails(tavily));
        answer = _ => Json("{}");
        check((await CodeWebSearchSettings.Test(brave, default, Web())) == (false, "No results."), "A Test with no results is a warning saying No results.");
        answer = _ => Html("not json at all " + Secret);
        said.Add(await Fails(tavily));
        check(said[^1] == "Tavily answered with an error (HTTP 200). Try again later or choose another provider in Settings › Web search.", "A body that isn't the expected JSON is the generic error");
        answer = _ => Json("{\"unexpected\":true}");
        said.Add(await Fails(tavily));
        check(said[^1] == CodeWeb.ProviderError(CodeWebSearchProvider.Tavily, 200), "JSON without results is the generic error");
        answer = _ => throw new HttpRequestException("Connection refused (localhost:8888) " + Secret);
        said.Add(await Fails(searx));
        check(said[^1] == "Mason couldn't reach your SearXNG server at http://localhost:8888.", "A SearXNG that can't be reached names its address");
        said.Add(await Fails(brave));
        check(said[^1] == "Mason couldn't reach Brave Search. Try again later or choose another provider in Settings › Web search.", "An unreachable provider says so plainly");
        said.Add(await Fails(new(CodeWebSearchProvider.SearXNG, "")));
        check(said[^1] == CodeWeb.NoAddress, "SearXNG without an address says where to add it");
        answer = _ => Html("<html><body><script src=\"/anomaly.js?sv=html&cc=sre\"></script></body></html>", HttpStatusCode.Accepted);
        said.Add(await Fails(new(CodeWebSearchProvider.DuckDuckGo)));
        check(said[^1] == "DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch.",
            "DuckDuckGo's check page gives the new refusal words");
        answer = _ => Html("<html><body>No results.</body></html>");
        check(await Web().Search("nothing", default, new(CodeWebSearchProvider.DuckDuckGo)) == "Results for \"nothing\" from DuckDuckGo. " + CodeWeb.Untrusted + "\n\nNo results.", "An empty search is \"No results.\"");
        check(said.All(s => !s.Contains(Secret) && !s.Contains("Exception") && !s.Contains("<html")), "No failure shows the key, an exception or a response body");

        // ── No redirects, no fallback, SearXNG's allowance is that address only ───────────────────────
        before = seen.Count;
        answer = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://192.168.1.1/admin") } };
        said.Add(await Fails(searx));
        check(said[^1] == CodeWeb.ProviderError(CodeWebSearchProvider.SearXNG, 302) && seen.Count == before + 1, "A redirect from SearXNG is not followed");
        before = seen.Count;
        answer = _ => Json("{}", HttpStatusCode.InternalServerError);
        await Fails(brave);
        check(seen.Count == before + 1 && seen[^1].Url.StartsWith("https://api.search.brave.com/"), "A failed search is not sent to another provider");
        var privateResolve = new CodeWeb((_, _) => Task.FromResult(true), Stub, (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }));
        before = seen.Count;
        try { await privateResolve.Results("x", brave, default); check(false, "Brave resolving to a private address is not used"); }
        catch (CodeSearchException e) { check(e.Message == "Mason couldn't reach Brave Search. Try again later or choose another provider in Settings › Web search." && seen.Count == before, "Brave resolving to a private address is not used"); }
        bool Refused(string url) { try { CodeWeb.Destination(url); return false; } catch (Exception e) when (e is UnauthorizedAccessException or ArgumentException) { return true; } }
        check(Refused("http://localhost:8888/search?q=x") && Refused("https://localhost:8888/") && Refused("https://192.168.1.10/"), "Choosing a local SearXNG does not open local addresses to web_fetch");

        // ── Settings files ────────────────────────────────────────────────────────────────────────────
        var settings = Directory.CreateDirectory(Path.Combine(data, "settings")).FullName;
        var file = Path.Combine(settings, CodeWebSearchSettings.FileName);
        check(CodeWebSearchSettings.Load(settings) == new CodeWebSearchChoice(CodeWebSearchProvider.DuckDuckGo) && CodeWebSearchSettings.Status(settings) == "Web search: DuckDuckGo", "No file means DuckDuckGo");
        File.WriteAllText(file, "{not json");
        check(CodeWebSearchSettings.Status(settings) == Unread, "An unreadable file is named: /search shows no provider");
        File.WriteAllText(file, "{\"provider\":\"bing\",\"searxng\":\"http://localhost:8888\"}");
        check(CodeWebSearchSettings.Saved(settings) == (CodeWebSearchProvider.DuckDuckGo, "http://localhost:8888"), "An unknown provider means DuckDuckGo");
        check(CodeWebSearchSettings.SetSearXNG(settings, " http://localhost:8888/ ") == "http://localhost:8888", "The SearXNG address is saved without a trailing slash");
        CodeWebSearchSettings.SetProvider(settings, CodeWebSearchProvider.Brave);
        using (var json = JsonDocument.Parse(File.ReadAllText(file)))
            check(json.RootElement.GetProperty("provider").GetString() == "brave" && json.RootElement.GetProperty("searxng").GetString() == "http://localhost:8888", "Choosing another provider keeps the SearXNG address");
        check(CodeWebSearchSettings.Status(settings) == "Web search: Brave Search · no key" && CodeWebSearchSettings.Load(settings).Key == "", "No key saved yet");
        CodeWebSearchSettings.SaveKey(settings, CodeWebSearchProvider.Brave, Secret);
        var keyFile = Path.Combine(settings, "web-search-brave.key");
        check(File.Exists(keyFile) && !File.ReadAllText(keyFile).Contains(Secret) && !File.ReadAllText(file).Contains(Secret), "The key is kept protected in web-search-brave.key, never in web-search.json");
        check(CodeWebSearchSettings.Load(settings) == brave with { SearXNG = "http://localhost:8888" } && CodeWebSearchSettings.Status(settings) == "Web search: Brave Search · key saved" &&
              !CodeWebSearchSettings.Status(settings).Contains(Secret), "The key reads back for the search and /search shows only that it is saved");
        check(CodeWebSearchSettings.Load(settings) is { } loaded && !loaded.ToString().Contains(Secret), "A choice never prints its key");
        CodeWebSearchSettings.RemoveKey(settings, CodeWebSearchProvider.Brave);
        check(!File.Exists(keyFile) && !CodeWebSearchSettings.HasKey(settings, CodeWebSearchProvider.Brave), "Remove key deletes it");
        bool BadAddress(string text) { try { CodeWebSearchSettings.Address(text); return false; } catch (ArgumentException) { return true; } }
        check(BadAddress("localhost:8888") && BadAddress("ftp://search.example.net") && BadAddress("http://user:pw@localhost:8888") && BadAddress("http://localhost:8888/?q=x") && BadAddress("") &&
              CodeWebSearchSettings.Address("http://192.168.1.20:8080/search") == "http://192.168.1.20:8080", "SearXNG addresses: http(s), host and port, no credentials or query");
        check(Directory.GetFiles(settings).All(f => !f.EndsWith(".tmp")), "Settings are written atomically");

        // ── Test ──────────────────────────────────────────────────────────────────────────────────────
        answer = _ => Json("{\"results\":[" + string.Join(",", Enumerable.Range(0, 8).Select(i => "{\"title\":\"T" + i + "\",\"url\":\"https://e.example.com/" + i + "\"}")) + "]}");
        var (ok, words) = await CodeWebSearchSettings.Test(tavily, default, Web());
        check(ok && Regex.IsMatch(words, @"^Found 8 results in \d+\.\d s\.$") && seen.Last().Body.Contains("\"mason agent\""), "Test searches \"mason agent\" and says Found 8 results in X.X s.");
        answer = _ => Json("{}", HttpStatusCode.Unauthorized);
        (ok, words) = await CodeWebSearchSettings.Test(tavily, default, Web());
        check(!ok && words == "Tavily rejected the API key. Check it in Settings › Web search.", "A failed Test says the plain problem");

        // ── Chat reads the choice for every search ────────────────────────────────────────────────────
        var chatHome = Directory.CreateDirectory(Path.Combine(data, "chat")).FullName;
        var chat = new ChatTools.Session(chatHome, (_, _) => Task.FromResult(ChatApprovalAnswer.No)) { Send = Stub, Resolve = Public };
        CodeWebSearchSettings.SetProvider(chatHome, CodeWebSearchProvider.Tavily);
        CodeWebSearchSettings.SaveKey(chatHome, CodeWebSearchProvider.Tavily, Secret);
        answer = _ => Json("""{"results":[{"title":"A","url":"https://a.example.com/","content":"a"}]}""");
        var step = new ChatToolStep();
        var result = await ChatTools.Execute("web_search", "{\"query\":\"first\"}", chat, new ChatToolSwitches(), step, default);
        check(seen.Last().Url == "https://api.tavily.com/search" && result.Contains("1. A") && !step.Failed, "Chat searches with the chosen provider");
        CodeWebSearchSettings.SetProvider(chatHome, CodeWebSearchProvider.Brave);
        step = new ChatToolStep();
        result = await ChatTools.Execute("web_search", "{\"query\":\"second\"}", chat, new ChatToolSwitches(), step, default);
        check(result == CodeWeb.KeyMissing(CodeWebSearchProvider.Brave) && step.Failed && step.Outcome == result && !seen.Last().Url.Contains("brave"),
            "A change applies to the next search, and a failure gives the model and the step the same words");
        CodeWebSearchSettings.SaveKey(chatHome, CodeWebSearchProvider.Brave, Secret);
        answer = _ => Json("{}", (HttpStatusCode)429);
        step = new ChatToolStep();
        result = await ChatTools.Execute("web_search", "{\"query\":\"third\"}", chat, new ChatToolSwitches(), step, default);
        check(result == CodeWeb.AllowanceUsed(CodeWebSearchProvider.Brave) && seen.Last().Url.StartsWith("https://api.search.brave.com/") && !result.Contains(Secret) && !step.Label.Contains(Secret),
            "The key never reaches the model or the step row");

        await Unreadable(Directory.CreateDirectory(Path.Combine(data, "unreadable")).FullName, check);
    }

    const string Unread = "The web search settings could not be read: web-search.json.";

    /// <summary>docs/design/review-fixes.md §26: Mason never switches to another provider on its own, so when it can't read
    /// which one was chosen it asks none, and says why: in Chat, for Test and in a run.</summary>
    static async Task Unreadable(string home, Action<bool, string> check)
    {
        var file = Path.Combine(home, CodeWebSearchSettings.FileName); var asked = new List<string>();
        var chat = new ChatTools.Session(home, (_, _) => Task.FromResult(ChatApprovalAnswer.No))
        {
            Send = (request, _) => { asked.Add(request.RequestUri!.Authority); return Task.FromResult(Json("""{"results":[{"title":"A","url":"https://a.example.com/","content":"a"}]}""")); },
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })
        };
        async Task<(string Answer, ChatToolStep Step)> Chat()
        {
            asked.Clear(); var step = new ChatToolStep();
            return (await ChatTools.Execute("web_search", "{\"query\":\"bread\"}", chat, new ChatToolSwitches(), step, default), step);
        }
        // What Test uses in Settings and in mason, or why there is none.
        string Test() { try { return CodeWebSearchSettings.Load(home).ToString(); } catch (CodeSearchException e) { return e.Message; } }

        CodeWebSearchSettings.SetSearXNG(home, "http://localhost:8888");
        var whole = File.ReadAllText(file); var wrong = new List<string>();
        foreach (var damaged in new[] { whole[..^3], "not json", "[\"brave\"]" })
        {
            File.WriteAllText(file, damaged); var (answer, step) = await Chat();
            if (asked.Count > 0 || answer != Unread || !step.Failed || step.Outcome != Unread) wrong.Add("Chat asked " + string.Join(", ", asked) + ": " + answer.Split('\n')[0]);
            if (Test() is var used && used != Unread) wrong.Add("Test uses " + used);
        }
        check(wrong.Count == 0, "A choice that can't be read asks no provider, in Chat or for Test, and names the file" + (wrong.Count == 0 ? "" : ": " + string.Join(" | ", wrong)));

        // A run has no stand-in for the internet, so this one only runs when no search can leave.
        if (Test() == Unread)
        {
            using var store = new CodeStore(home); var session = store.New(Directory.CreateDirectory(Path.Combine(home, "project")).FullName); session.Mode = "build";
            var model = new ScriptedModelServer((_, turn) => turn switch { 0 => Calls("tool_calls", Call("enable_tools", new { group = "web" })), 1 => Calls("tool_calls", Call("web_search", new { query = "bread" })), _ => Words("I could not search.") });
            await new CodeEngine(store, model.Coder(), (_, _) => Task.FromResult(false), () => { }).Run(session, "Search for bread.", default);
            var searches = session.Activities.Where(a => a.Tool == "web_search").ToArray();
            check(searches is [{ State: "Failed", Result: Unread }] && Said(model.Chats[^1], "tool").Contains(Unread) && session.State == "Completed" && session.Turns[^1].Text == "I could not search.", "In a run the model and the step get the same words, and the run goes on: " + session.State);
        }

        File.WriteAllText(file, whole); await Chat(); var chosen = string.Join(", ", asked);
        File.Delete(file); await Chat(); var none = string.Join(", ", asked);
        File.WriteAllText(file, ""); await Chat(); var empty = string.Join(", ", asked);
        check(chosen == "localhost:8888" && none == "html.duckduckgo.com" && empty == none, "Once the file is right again the chosen provider is asked; no file, or one with nothing in it, means DuckDuckGo: " + chosen + " | " + none + " | " + empty);

        string[] failures = [CodeWeb.Refusal, CodeWeb.NotJson, CodeWeb.NoAddress, Unread, .. CodeWebSearchSettings.All.SelectMany(p => new[] { CodeWeb.KeyMissing(p), CodeWeb.KeyRejected(p), CodeWeb.AllowanceUsed(p), CodeWeb.Unreachable(p, "http://localhost:8888"), CodeWeb.ProviderError(p, 500) })];
        check(failures.All(CodeWebSearchSettings.FixedInSettings) && !CodeWebSearchSettings.FixedInSettings("Give a search of 1 to 400 characters.") && !CodeWebSearchSettings.FixedInSettings("This session has no internet. The user can turn it on with /network ask."),
            "The step of every search that failed leads to Settings › Web search; a wrong call or a refusal doesn't");
    }
}
