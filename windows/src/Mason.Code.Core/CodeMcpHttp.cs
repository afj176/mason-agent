using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>A server reached by its address (MCP's Streamable HTTP): each message is a POST, answered with JSON or with a
/// stream of events. The server may close that stream before it has answered and go on when it is asked for again
/// (MCP 2025-11-25), and it may send its own requests in between (docs/design/review-fixes.md §20).</summary>
internal sealed class CodeMcpHttp : IAsyncDisposable
{
    readonly McpRegistration server;
    readonly string home;
    readonly bool signsIn, signIn;
    readonly CancellationToken stop;
    readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    readonly List<Task> told = [];
    string? session, version, bearer;

    CodeMcpHttp(McpRegistration server, string home, bool signIn, CancellationToken stop)
    {
        this.server = server; this.home = home; this.signIn = signIn; this.stop = stop;
        // OAuth (harness-parity §11): a token from an earlier sign-in goes with every request to an HTTPS server; a 401 starts the sign-in once.
        signsIn = server.Headers?.Keys.Any(h => h.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) != true && CodeMcp.RemoteHost(server).Length > 0;
    }

    internal static async Task<CodeMcpHttp> Open(McpRegistration server, string home, bool signIn, CancellationToken stop)
    {
        var link = new CodeMcpHttp(server, home, signIn, stop);
        try
        {
            if (link.signsIn) link.bearer = await CodeMcpOAuth.AccessToken(home, server.Endpoint, stop);
            await CodeMcpMessages.Greet(link.Send, agreed => link.version = agreed);
            return link;
        }
        catch { await link.DisposeAsync(); throw; }
    }

    HttpRequestMessage Message(HttpMethod verb, string? body)
    {
        var request = new HttpRequestMessage(verb, server.Endpoint);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (body != null) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        foreach (var (header, value) in server.Headers ?? []) request.Headers.TryAddWithoutValidation(header, value);
        if (bearer != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        if (session != null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        if (version != null) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version);
        return request;
    }
    async Task<HttpResponseMessage> Post(string body, CancellationToken token)
    {
        using var request = Message(HttpMethod.Post, body);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    internal async Task<JsonElement> Send(string method, object parameters, int? id)
    {
        var body = CodeMcpMessages.Text(method, parameters, id);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop); limit.CancelAfter(server.Timeout);
        try
        {
            var response = await Post(body, limit.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && signsIn && signIn)
            {
                // The person in the browser has their own time; the request's time starts again afterwards.
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                var challenge = response.Headers.WwwAuthenticate.ToString(); response.Dispose();
                bearer = (await CodeMcpOAuth.SignIn(home, server.Endpoint, challenge, 300, stop)).AccessToken;
                limit.CancelAfter(server.Timeout);
                response = await Post(body, limit.Token);
            }
            using (response)
            {
                if (!response.IsSuccessStatusCode) throw await Refusal(response, method, limit.Token);
                if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) session = ids.First();
                if (id is not int wanted) return default;
                if (Streams(response)) return await Follow(response, method, wanted, limit.Token);
                var answers = CodeMcpMessages.Read(await Whole(response, method, limit.Token));
                foreach (var answer in answers) if (CodeMcpMessages.Answers(answer, wanted)) return CodeMcpMessages.Result(answer, server.Name);
                // An error that names no request can only be about this one.
                foreach (var answer in answers) if (answer.TryGetProperty("error", out _)) return CodeMcpMessages.Result(answer, server.Name);
                throw new InvalidDataException(server.Name + " did not answer " + method + ".");
            }
        }
        catch (OperationCanceledException)
        {
            if (id is int given && method != "initialize") Tell(CodeMcpMessages.Text("notifications/cancelled", new { requestId = given, reason = stop.IsCancellationRequested ? "Stopped by the user." : "Took too long." }, null));
            stop.ThrowIfCancellationRequested();
            throw new IOException(server.Name + " did not answer " + method + " within " + (int)server.Timeout.TotalSeconds + " seconds.");
        }
        catch (HttpRequestException error) { throw new IOException(server.Name + " could not be reached.", error); }
    }

    static bool Streams(HttpResponseMessage response) => response.Content.Headers.ContentType?.MediaType == "text/event-stream";

    /// <summary>Why a request was refused: the error the server wrote, or else the answer's number.</summary>
    async Task<Exception> Refusal(HttpResponseMessage response, string method, CancellationToken token)
    {
        try
        {
            foreach (var answer in CodeMcpMessages.Read(await Whole(response, method, token)))
                if (answer.TryGetProperty("jsonrpc", out _) && answer.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) return new CodeMcpErrorException(server.Name, error);
        }
        catch (Exception e) when (e is IOException or InvalidDataException) { }
        return new IOException(server.Name + " answered " + method + " with HTTP " + (int)response.StatusCode + ".");
    }

    async Task<string> Whole(HttpResponseMessage response, string method, CancellationToken token)
    {
        var text = new StringBuilder(); var buffer = new char[8192]; int count;
        try
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token), Encoding.UTF8);
            while ((count = await reader.ReadAsync(buffer, token)) > 0)
                if (text.Append(buffer, 0, count).Length > CodeMcpMessages.Limit) throw CodeMcpMessages.TooLarge(server.Name);
        }
        catch (IOException) { throw new IOException(server.Name + " stopped before answering " + method + "."); }
        return text.ToString();
    }

    /// <summary>Reads events until the answer comes. When the stream ends before that, it is asked for again from the last
    /// event that had a number, after the pause the server asks for, for as long as the request may take.</summary>
    async Task<JsonElement> Follow(HttpResponseMessage response, string method, int id, CancellationToken token)
    {
        string? last = null; var pause = TimeSpan.FromSeconds(1);
        var data = new StringBuilder(); bool cut = false;
        JsonElement? Event()
        {
            var text = data.ToString(); bool tooLong = cut; data.Clear(); cut = false;
            if (tooLong) return CodeMcpMessages.StartsAnswer(text) ? throw CodeMcpMessages.TooLarge(server.Name) : null;
            if (text.Length == 0) return null;
            foreach (var message in CodeMcpMessages.Read(text))
                if (CodeMcpMessages.Answers(message, id)) return CodeMcpMessages.Result(message, server.Name);
                else if (CodeMcpMessages.Reply(message) is { } reply) Tell(reply);
            return null;
        }
        JsonElement? Line(string text, bool longer)
        {
            if (text.Length == 0) return Event();
            if (text.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                var part = text.AsSpan(5).TrimStart(' '); int room = Math.Max(0, CodeMcpMessages.Limit - data.Length);
                cut |= longer || part.Length > room; data.Append(part[..Math.Min(part.Length, room)]);
            }
            else if (text.StartsWith("id:", StringComparison.Ordinal)) last = text[3..].Trim();
            else if (text.StartsWith("retry:", StringComparison.Ordinal) && int.TryParse(text[6..].Trim(), out var wait)) pause = TimeSpan.FromMilliseconds(Math.Clamp(wait, 100, 60000));
            return null;
        }
        var stream = response;
        try
        {
            while (true)
            {
                try
                {
                    using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(token), Encoding.UTF8);
                    var buffer = new char[8192]; var lines = new CodeMcpLines(); int count;
                    while ((count = await reader.ReadAsync(buffer, token)) > 0)
                        foreach (var (text, longer) in lines.Add(buffer, count)) if (Line(text, longer) is { } found) return found;
                    var (rest, broken) = lines.Rest();
                    if ((rest.Length > 0 ? Line(rest, broken) : null) is { } early) return early;
                    if (Event() is { } answer) return answer;
                }
                catch (IOException) when (last is { Length: > 0 }) { data.Clear(); cut = false; }
                catch (IOException) { throw new IOException(server.Name + " stopped before answering " + method + "."); }
                if (last is not { Length: > 0 }) throw new IOException(server.Name + " did not answer " + method + ".");
                await Task.Delay(pause, token);
                if (stream != response) stream.Dispose();
                using var again = Message(HttpMethod.Get, null); again.Headers.TryAddWithoutValidation("Last-Event-ID", last);
                stream = await client.SendAsync(again, HttpCompletionOption.ResponseHeadersRead, token);
                if (!stream.IsSuccessStatusCode || !Streams(stream)) throw new IOException(server.Name + " stopped before answering " + method + ".");
            }
        }
        finally { if (stream != response) stream.Dispose(); }
    }

    /// <summary>Sends a message nobody waits for.</summary>
    void Tell(string body)
    {
        async Task Go()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { using var _ = await Post(body, limit.Token); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        }
        told.Add(Go());
    }

    /// <summary>Ends the server's session. Stop does not wait for that.</summary>
    public async ValueTask DisposeAsync()
    {
        async Task End()
        {
            using (client)
            {
                await Task.WhenAll(told);
                if (session == null) return;
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { using var request = Message(HttpMethod.Delete, null); using var _ = await client.SendAsync(request, limit.Token); }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
            }
        }
        var end = End();
        if (!stop.IsCancellationRequested) await end;
    }
}
