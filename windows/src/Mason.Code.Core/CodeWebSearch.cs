using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>A search that failed in a way the user can fix or wait out. The message is the exact words from
/// search-providers.md §4: the model gets them as the tool result and the user sees them on the step row. It never holds
/// a key, a response body or exception text.</summary>
public sealed class CodeSearchException(string message) : IOException(message);

/// <summary>
/// web_search (search-providers.md). A query goes only to the provider the user chose, never to another one. The search
/// host is not put to the per-host ask: choosing the provider allowed it. DuckDuckGo, Brave and Tavily are fixed HTTPS
/// hosts reached through the same vetted public addresses as web_fetch. SearXNG is the exact scheme, host and port the
/// user typed and may be on this computer or the local network; nothing else private is reachable through it. No
/// redirects are followed, answers are read up to 2 MB, and a search gives up after 20 seconds.
/// </summary>
public sealed partial class CodeWeb
{
    public const string BraveHost = "api.search.brave.com", TavilyHost = "api.tavily.com";
    public const string Refusal = "DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch.";

    /// <summary>Whether a search page is DuckDuckGo's check for automated traffic rather than results.</summary>
    public static bool Refused(string html) => html.Contains("anomaly", StringComparison.OrdinalIgnoreCase) && ParseSearch(html).Count == 0;

    // §4 words, shared by every platform.
    public static string KeyMissing(CodeWebSearchProvider p) => CodeWebSearchSettings.Name(p) + " needs an API key. Add it in Settings › Web search.";
    public static string KeyRejected(CodeWebSearchProvider p) => CodeWebSearchSettings.Name(p) + " rejected the API key. Check it in Settings › Web search.";
    public static string AllowanceUsed(CodeWebSearchProvider p) => CodeWebSearchSettings.Name(p) + "'s search allowance is used up for now. Try again later or choose another provider in Settings › Web search.";
    public const string NotJson = "Your SearXNG server isn't answering in JSON. Add json under search: formats in its settings.yml and restart it.";
    public const string NoAddress = "SearXNG needs the address of your server. Add it in Settings › Web search.";
    public static string Unreachable(CodeWebSearchProvider p, string address) => p == CodeWebSearchProvider.SearXNG
        ? "Mason couldn't reach your SearXNG server at " + address + "."
        : "Mason couldn't reach " + CodeWebSearchSettings.Name(p) + ". Try again later or choose another provider in Settings › Web search.";
    public static string ProviderError(CodeWebSearchProvider p, int status) => CodeWebSearchSettings.Name(p) + " answered with an error (HTTP " + status + "). Try again later or choose another provider in Settings › Web search.";

    /// <summary>web_search: up to eight results from the chosen provider (DuckDuckGo when none is given), marked untrusted.
    /// A §4 failure throws <see cref="CodeSearchException"/> with its words.</summary>
    public async Task<string> Search(string query, CancellationToken ct, CodeWebSearchChoice? choice = null)
    {
        choice ??= new(CodeWebSearchProvider.DuckDuckGo);
        var results = await Results(query, choice, ct);
        return Header(query.Trim(), choice.Provider) + "\n\n" + FormatResults(results);
    }

    /// <summary>The first line of a search result: what was searched, which provider answered, and that it is untrusted.</summary>
    public static string Header(string query, CodeWebSearchProvider provider) => "Results for \"" + query + "\" from " + CodeWebSearchSettings.Name(provider) + ". " + Untrusted;

    /// <summary>The results themselves, for web_search and Test.</summary>
    public async Task<IReadOnlyList<Result>> Results(string query, CodeWebSearchChoice choice, CancellationToken ct)
    {
        query = (query ?? "").Trim();
        if (query.Length is 0 or > 400) throw new ArgumentException("Give a search of 1 to 400 characters.");
        var provider = choice.Provider;
        if (CodeWebSearchSettings.NeedsKey(provider) && choice.Key.Length == 0) throw new CodeSearchException(KeyMissing(provider));
        Uri target; string address = "";
        HttpRequestMessage request;
        switch (provider)
        {
            case CodeWebSearchProvider.SearXNG:
                try { address = CodeWebSearchSettings.Address(choice.SearXNG); } catch (ArgumentException) { throw new CodeSearchException(NoAddress); }
                target = new Uri(address + "/search?q=" + Uri.EscapeDataString(query) + "&format=json");
                request = new(HttpMethod.Get, target);
                request.Headers.Accept.ParseAdd("application/json");
                break;
            case CodeWebSearchProvider.Brave:
                target = new Uri("https://" + BraveHost + "/res/v1/web/search?q=" + Uri.EscapeDataString(query) + "&count=" + MaxResults);
                request = new(HttpMethod.Get, target);
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.TryAddWithoutValidation("X-Subscription-Token", choice.Key);
                break;
            case CodeWebSearchProvider.Tavily:
                target = new Uri("https://" + TavilyHost + "/search");
                request = new(HttpMethod.Post, target)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { query, max_results = MaxResults }), Encoding.UTF8, "application/json"),
                };
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", choice.Key);
                break;
            default:
                target = new Uri("https://" + SearchHost + "/html/?q=" + Uri.EscapeDataString(query));
                request = new(HttpMethod.Get, target);
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");
                break;
        }
        request.Headers.UserAgent.ParseAdd(UserAgent);
        var host = provider == CodeWebSearchProvider.SearXNG ? target.Authority : target.Host;
        int status; string media, body; bool over;
        using (request)
        {
            try { (status, media, body, over) = await Exchange(request, provider == CodeWebSearchProvider.SearXNG, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is HttpRequestException or IOException or SocketException or OperationCanceledException or UnauthorizedAccessException)
            {
                Record(host, "failed");
                throw new CodeSearchException(Unreachable(provider, address));
            }
        }
        try
        {
            var results = Interpret(provider, status, media, body, over);
            Record(host, "allowed · " + Size(Encoding.UTF8.GetByteCount(body)));
            return results;
        }
        catch (CodeSearchException) { Record(host, "failed"); throw; }
    }

    /// <summary>Maps one answer to results or to the §4 words. Never puts the body into the message.</summary>
    static IReadOnlyList<Result> Interpret(CodeWebSearchProvider provider, int status, string media, string body, bool over)
    {
        bool keyed = CodeWebSearchSettings.NeedsKey(provider);
        if (keyed && status is 401 or 403) throw new CodeSearchException(KeyRejected(provider));
        if (provider == CodeWebSearchProvider.SearXNG && status == 403) throw new CodeSearchException(NotJson);
        if (status == 429 || provider == CodeWebSearchProvider.Tavily && status is 432 or 433) throw new CodeSearchException(AllowanceUsed(provider));
        if (provider == CodeWebSearchProvider.DuckDuckGo)
        {
            if (status is not (200 or 202)) throw new CodeSearchException(ProviderError(provider, status));
            var found = ParseSearch(body);
            // small-model-harness.md §5: DuckDuckGo answers automated searches it distrusts with a check page (HTTP 202 and
            // its anomaly script). That is a refusal, not an empty search, and Mason does not try to get past it.
            if (found.Count == 0 && Refused(body)) throw new CodeSearchException(Refusal);
            return found;
        }
        if (status is < 200 or > 299) throw new CodeSearchException(ProviderError(provider, status));
        if (over) throw new CodeSearchException(ProviderError(provider, status));
        JsonDocument json;
        try { json = JsonDocument.Parse(body); }
        catch (JsonException)
        {
            // A SearXNG without JSON output switched on answers with its HTML page.
            if (provider == CodeWebSearchProvider.SearXNG) throw new CodeSearchException(NotJson);
            throw new CodeSearchException(ProviderError(provider, status));
        }
        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new CodeSearchException(provider == CodeWebSearchProvider.SearXNG ? NotJson : ProviderError(provider, status));
            JsonElement list = default;
            bool hasList = provider == CodeWebSearchProvider.Brave
                ? !root.TryGetProperty("web", out var web) || web.ValueKind == JsonValueKind.Object && (!web.TryGetProperty("results", out list) || list.ValueKind == JsonValueKind.Array)
                : root.TryGetProperty("results", out list) && list.ValueKind == JsonValueKind.Array;
            if (!hasList) throw new CodeSearchException(provider == CodeWebSearchProvider.SearXNG ? NotJson : ProviderError(provider, status));
            var results = new List<Result>();
            if (list.ValueKind != JsonValueKind.Array) return results; // Brave leaves "web" out when nothing matched.
            string snippetField = provider == CodeWebSearchProvider.Brave ? "description" : "content";
            foreach (var item in list.EnumerateArray())
            {
                if (results.Count >= MaxResults) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                string Field(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                var url = Field("url").Trim();
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;
                var title = Inline(Field("title"));
                var snippet = Inline(Field(snippetField));
                if (snippet.Length > 600) snippet = snippet[..599] + "…";
                results.Add(new(title.Length > 0 ? title : uri.Host, uri.AbsoluteUri, snippet));
            }
            return results;
        }
    }

    /// <summary>One request, no redirects, at most 2 MB read, 20 seconds. Fixed hosts go through vetted public addresses on
    /// 443; SearXNG connects only to the exact host and port configured.</summary>
    async Task<(int Status, string Media, string Body, bool Over)> Exchange(HttpRequestMessage request, bool local, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(Timeout);
        var target = request.RequestUri!;
        HttpResponseMessage response;
        if (send != null)
        {
            if (!local) await Vet(target.IdnHost, deadline.Token);
            response = await send(request, deadline.Token);
        }
        else
        {
            var host = target.IdnHost; int port = target.Port;
            IPAddress[] vetted = local ? [] : await Vet(CodeNetworkPolicy.Host(host, 443), deadline.Token);
            if (!local && (target.Scheme != Uri.UriSchemeHttps || port != 443)) throw new UnauthorizedAccessException("Unexpected destination.");
            var handler = new SocketsHttpHandler
            {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false, Credentials = null, PreAuthenticate = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectCallback = async (context, token) =>
                {
                    // Only the exact host and port this search is for.
                    if (!string.Equals(context.DnsEndPoint.Host.Trim('[', ']'), host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port != port) throw new UnauthorizedAccessException("Unexpected destination.");
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        if (local) await socket.ConnectAsync(IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? new IPEndPoint(literal, port) : context.DnsEndPoint, token);
                        else await socket.ConnectAsync(vetted, 443, token);
                        return new NetworkStream(socket, true);
                    }
                    catch { socket.Dispose(); throw; }
                }
            };
            var client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
            catch { client.Dispose(); throw; }
            using (client)
            using (response) return await ReadBounded(response, deadline.Token);
        }
        using (response) return await ReadBounded(response, deadline.Token);
    }

    static async Task<(int Status, string Media, string Body, bool Over)> ReadBounded(HttpResponseMessage response, CancellationToken ct)
    {
        var media = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream(); var buffer = new byte[16384]; int read;
        while (bytes.Length <= MaxBytes && (read = await stream.ReadAsync(buffer, ct)) > 0) bytes.Write(buffer, 0, read);
        bool over = bytes.Length > MaxBytes;
        var text = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)Math.Min(bytes.Length, MaxBytes));
        return ((int)response.StatusCode, media, text, over);
    }
}
