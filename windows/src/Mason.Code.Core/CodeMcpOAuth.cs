using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>OAuth 2.1 with PKCE for MCP servers over HTTPS (docs/design/harness-parity.md §11), as the MCP authorization
/// spec describes: the server's protected-resource metadata names its authorization server, whose metadata gives the
/// endpoints; Mason registers itself when the server offers dynamic client registration, opens the browser, takes the
/// code on a loopback redirect, and keeps the token (and refreshes it) in Mason's data folder, protected for this Windows
/// user. A port of linux/core/mcp_oauth.cpp, with the same steps and words.</summary>
public static partial class CodeMcpOAuth
{
    public sealed record Token(string AccessToken, string RefreshToken, string TokenEndpoint, string ClientId, string Resource, long ExpiresAt);

    /// <summary>How the browser is opened; checks replace it. The default opens the address with the shell.</summary>
    public static Action<string> Opener { get; set; } = url => { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } };
    /// <summary>The HTTP handler for discovery and token requests; checks replace it.</summary>
    public static Func<HttpMessageHandler> Handler { get; set; } = () => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static string Encode(string text) => Uri.EscapeDataString(text);
    static string Form(params (string Name, string Value)[] fields) => string.Join("&", fields.Where(f => f.Value.Length > 0).Select(f => Encode(f.Name) + "=" + Encode(f.Value)));
    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string RandomText(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
        return string.Create(length, 0, (span, _) => { for (int i = 0; i < span.Length; i++) span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]; });
    }
    /// <summary>PKCE pieces, exposed for checks: a random verifier and its S256 challenge.</summary>
    public static string MakeVerifier() => RandomText(64);
    public static string ChallengeOf(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    [GeneratedRegex(@"^(https?://[^/?#]+)")] private static partial Regex OriginPattern();
    static string OriginOf(string url) => OriginPattern().Match(url) is { Success: true } m ? m.Groups[1].Value : "";
    static string PathOf(string url)
    {
        var path = url[OriginOf(url).Length..];
        int cut = path.IndexOfAny(['?', '#']); if (cut >= 0) path = path[..cut];
        return path.TrimEnd('/');
    }

    [GeneratedRegex(@"^http://(127(\.\d{1,3}){3}|\[::1\]|localhost)(:\d{1,5})?(/.*)?$")] private static partial Regex LocalPattern();
    /// <summary>OAuth endpoints go over https, or plain http only on this computer.</summary>
    static void CheckSecure(string url, string what)
    {
        if (url.StartsWith("https://", StringComparison.Ordinal) || LocalPattern().IsMatch(url)) return;
        throw new InvalidOperationException("The " + what + " " + url + " is not https, so Mason will not sign in through it.");
    }

    static async Task<JsonObject?> GetJson(string url, CancellationToken ct)
    {
        CheckSecure(url, "address");
        using var client = new HttpClient(Handler()) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 256 * 1024 };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url); request.Headers.Accept.ParseAdd("application/json");
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    static async Task<JsonObject> Post(string url, string type, string body, CancellationToken ct)
    {
        CheckSecure(url, "address");
        using var client = new HttpClient(Handler()) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 256 * 1024 };
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, type) };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, ct);
        JsonObject? parsed = null;
        try { parsed = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject; } catch (JsonException) { }
        if (!response.IsSuccessStatusCode)
        {
            var detail = parsed?["error_description"]?.GetValue<string>() ?? parsed?["error"]?.GetValue<string>() ?? "";
            throw new InvalidOperationException(url + " answered HTTP " + (int)response.StatusCode + (detail.Length == 0 ? "." : ": " + detail));
        }
        return parsed ?? throw new InvalidOperationException(url + " did not answer with JSON.");
    }

    static Token FromReply(JsonObject reply, Token token)
    {
        if (reply["access_token"] is not JsonValue access || !access.TryGetValue<string>(out var accessToken)) throw new InvalidOperationException("The sign-in gave no access token.");
        var refresh = reply["refresh_token"] is JsonValue r && r.TryGetValue<string>(out var refreshed) ? refreshed : token.RefreshToken;
        long expires = reply["expires_in"] is JsonValue e && e.TryGetValue<long>(out var seconds) ? Now + seconds : 0;
        return token with { AccessToken = accessToken, RefreshToken = refresh, ExpiresAt = expires };
    }

    /// <summary>Where a server's token is kept: &lt;home&gt;/mcp-tokens/&lt;hash&gt;.json, protected for this Windows user.</summary>
    public static string TokenFile(string home, string endpoint)
    {
        ulong hash = 1469598103934665603UL;
        foreach (var b in Encoding.UTF8.GetBytes(endpoint)) { hash ^= b; hash *= 1099511628211UL; }
        return Path.Combine(home, "mcp-tokens", hash.ToString("x16") + ".json");
    }

    public static Token? Load(string home, string endpoint)
    {
        var file = TokenFile(home, endpoint);
        try
        {
            if (!File.Exists(file)) return null;
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject saved || saved["endpoint"]?.GetValue<string>() != endpoint) return null;
            var secret = CodeProtect.Unprotect(saved["protected"]?.GetValue<string>() ?? "");
            if (JsonNode.Parse(secret.Length == 0 ? "{}" : secret) is not JsonObject inner) return null;
            string S(string name) => inner[name]?.GetValue<string>() ?? "";
            var token = new Token(S("accessToken"), S("refreshToken"), S("tokenEndpoint"), S("clientId"), S("resource"), inner["expiresAt"]?.GetValue<long>() ?? 0);
            return token.AccessToken.Length == 0 ? null : token;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException or FormatException) { return null; }
    }

    public static void Save(string home, string endpoint, Token token)
    {
        var file = TokenFile(home, endpoint);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var inner = new JsonObject { ["accessToken"] = token.AccessToken, ["refreshToken"] = token.RefreshToken, ["tokenEndpoint"] = token.TokenEndpoint, ["clientId"] = token.ClientId, ["resource"] = token.Resource, ["expiresAt"] = token.ExpiresAt };
        var text = new JsonObject { ["endpoint"] = endpoint, ["protected"] = CodeProtect.Protect(inner.ToJsonString()) }.ToJsonString();
        var temporary = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temporary, text); File.Move(temporary, file, true);
    }

    public static void Forget(string home, string endpoint) { try { File.Delete(TokenFile(home, endpoint)); } catch (IOException) { } }

    /// <summary>A usable access token for the server: the stored one, refreshed first when it has expired. Null when there
    /// is none (or the refresh failed).</summary>
    public static async Task<string?> AccessToken(string home, string endpoint, CancellationToken ct)
    {
        if (Load(home, endpoint) is not { } token) return null;
        if (token.ExpiresAt == 0 || token.ExpiresAt > Now + 30) return token.AccessToken;
        if (token.RefreshToken.Length == 0 || token.TokenEndpoint.Length == 0) return null;
        try
        {
            var reply = await Post(token.TokenEndpoint, "application/x-www-form-urlencoded",
                Form(("grant_type", "refresh_token"), ("refresh_token", token.RefreshToken), ("client_id", token.ClientId), ("resource", token.Resource)), ct);
            var fresh = FromReply(reply, token); Save(home, endpoint, fresh); return fresh.AccessToken;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    [GeneratedRegex("resource_metadata\\s*=\\s*\"([^\"]+)\"")] private static partial Regex ResourceMetadata();

    /// <summary>The whole sign-in: discovery from the 401's WWW-Authenticate (may be empty) or the well-known addresses,
    /// client registration when offered, the browser, the loopback redirect, the code exchange. Saves and returns the
    /// token. Waits at most seconds for the browser.</summary>
    public static async Task<Token> SignIn(string home, string endpoint, string wwwAuthenticate, double seconds, CancellationToken ct)
    {
        // 1. The protected resource's metadata: from the 401's resource_metadata, else the well-known addresses.
        var places = new List<string>();
        if (ResourceMetadata().Match(wwwAuthenticate) is { Success: true } named) places.Add(named.Groups[1].Value);
        string origin = OriginOf(endpoint), path = PathOf(endpoint);
        if (path.Length > 0) places.Add(origin + "/.well-known/oauth-protected-resource" + path);
        places.Add(origin + "/.well-known/oauth-protected-resource");
        JsonObject? resource = null;
        foreach (var place in places) if ((resource = await GetJson(place, ct)) != null) break;
        string issuer = resource?["authorization_servers"] is JsonArray { Count: > 0 } servers && servers[0] is JsonValue first && first.TryGetValue<string>(out var named0) ? named0 : origin;
        string resourceId = resource?["resource"] is JsonValue id && id.TryGetValue<string>(out var given) ? given : endpoint;
        // 2. The authorization server's metadata.
        issuer = issuer.TrimEnd('/');
        string issuerOrigin = OriginOf(issuer), issuerPath = PathOf(issuer);
        JsonObject? metadata = null;
        foreach (var place in new[] { issuerOrigin + "/.well-known/oauth-authorization-server" + issuerPath, issuerOrigin + "/.well-known/openid-configuration" + issuerPath, issuer + "/.well-known/openid-configuration" })
            if ((metadata = await GetJson(place, ct)) is { } found && found.ContainsKey("authorization_endpoint")) break;
        if (metadata?["authorization_endpoint"] is not JsonValue a || !a.TryGetValue<string>(out var authorize) || metadata["token_endpoint"] is not JsonValue t || !t.TryGetValue<string>(out var tokenEndpoint))
            throw new InvalidOperationException(endpoint + " asks for a sign-in, but its authorization server does not say how.");
        CheckSecure(authorize, "sign-in page");
        CheckSecure(tokenEndpoint, "token address");
        if (metadata["code_challenge_methods_supported"] is JsonArray methods && !methods.Any(m => m is JsonValue v && v.TryGetValue<string>(out var s) && s == "S256"))
            throw new InvalidOperationException("The authorization server does not offer PKCE (S256), so Mason will not sign in through it.");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/callback";
        // 3. The client: the one registered before for this server, else a new registration when the server offers it.
        var clientId = Load(home, endpoint)?.ClientId ?? "";
        if (clientId.Length == 0 && metadata["registration_endpoint"] is JsonValue r && r.TryGetValue<string>(out var registration))
        {
            var registered = await Post(registration, "application/json", new JsonObject
            {
                ["client_name"] = "Mason Agent", ["redirect_uris"] = new JsonArray(redirect), ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
                ["response_types"] = new JsonArray("code"), ["token_endpoint_auth_method"] = "none"
            }.ToJsonString(), ct);
            clientId = registered["client_id"] is JsonValue c && c.TryGetValue<string>(out var made) ? made : "";
        }
        if (clientId.Length == 0) throw new InvalidOperationException(endpoint + " asks for a sign-in, and its authorization server offers no client registration.");
        // 4. The browser, with PKCE and a state the redirect must bring back.
        string verifier = MakeVerifier(), state = RandomText(32);
        var scope = resource?["scopes_supported"] is JsonArray scopes ? string.Join(" ", scopes.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()) : "";
        var address = authorize + (authorize.Contains('?') ? "&" : "?") + Form(("response_type", "code"), ("client_id", clientId), ("redirect_uri", redirect), ("code_challenge", ChallengeOf(verifier)),
            ("code_challenge_method", "S256"), ("state", state), ("scope", scope), ("resource", resourceId));
        var open = Opener; _ = Task.Run(() => open(address));
        var answer = await WaitForRedirect(listener, seconds, ct);
        if (answer.TryGetValue("error", out var refused)) throw new InvalidOperationException("The sign-in was refused: " + refused + (answer.TryGetValue("error_description", out var why) ? " (" + why + ")" : ""));
        if (!answer.TryGetValue("state", out var back) || back != state) throw new InvalidOperationException("The sign-in came back with the wrong state, so it was not used.");
        if (!answer.TryGetValue("code", out var code) || code.Length == 0) throw new InvalidOperationException("The sign-in came back without a code.");
        // 5. The code for a token.
        var reply = await Post(tokenEndpoint, "application/x-www-form-urlencoded",
            Form(("grant_type", "authorization_code"), ("code", code), ("redirect_uri", redirect), ("client_id", clientId), ("code_verifier", verifier), ("resource", resourceId)), ct);
        var token = FromReply(reply, new Token("", "", tokenEndpoint, clientId, resourceId, 0));
        Save(home, endpoint, token);
        return token;
    }

    /// <summary>The query of the first request to /callback on the one-shot loopback listener.</summary>
    static async Task<Dictionary<string, string>> WaitForRedirect(TcpListener listener, double seconds, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(deadline.Token);
                using var stream = client.GetStream();
                var request = new StringBuilder(); var buffer = new byte[4096];
                using var read = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token); read.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    while (!request.ToString().Contains("\r\n\r\n") && request.Length < 16384)
                    {
                        int count = await stream.ReadAsync(buffer, read.Token);
                        if (count <= 0) break;
                        request.Append(Encoding.ASCII.GetString(buffer, 0, count));
                    }
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                var line = request.ToString().Split("\r\n")[0];
                var words = line.Split(' ');
                var target = words.Length > 1 ? words[1] : "";
                bool ours = target.StartsWith("/callback", StringComparison.Ordinal);
                var page = ours ? "<html><body><p>Signed in. You can close this tab and go back to Mason.</p></body></html>" : "Not found";
                var reply = "HTTP/1.1 " + (ours ? "200 OK" : "404 Not Found") + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + Encoding.UTF8.GetByteCount(page) + "\r\nConnection: close\r\n\r\n" + page;
                await stream.WriteAsync(Encoding.UTF8.GetBytes(reply), deadline.Token);
                if (!ours) continue;
                var query = new Dictionary<string, string>(StringComparer.Ordinal);
                int mark = target.IndexOf('?');
                if (mark >= 0)
                    foreach (var pair in target[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int equals = pair.IndexOf('=');
                        string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
                        query[Decode(equals < 0 ? pair : pair[..equals])] = equals < 0 ? "" : Decode(pair[(equals + 1)..]);
                    }
                return query;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("The sign-in was not finished in the browser in time."); }
    }
}
