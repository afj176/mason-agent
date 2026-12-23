using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>A model server on another computer of the local network, added by the user, with the API key entered for it.</summary>
public sealed record RemoteModelServer(string Url, string Key);

/// <summary>docs/design/harness-parity.md §15: Mason talks to models on this computer, and to a server on the local
/// network the user added explicitly. Settings and mason mark it as remote, and an API key is sent only to the host it was
/// entered for: a remote server gets the key added with it, never a key saved for another connection. The list is
/// remote-model-servers.json in Mason's data folder (the same name as Linux), with each key protected for this Windows user.</summary>
public static class RemoteModelServers
{
    static string File_(string home) => Path.Combine(home, "remote-model-servers.json");
    const string What = "The list of model servers on other computers";

    /// <summary>The server root of an http(s) URL ("http://host:port/"), dropping a trailing /v1.</summary>
    public static string Root(string url)
    {
        var root = url.Trim().TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];
        return root + "/";
    }

    static string Host(string url) => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host.Trim('[', ']').ToLowerInvariant() : "";

    public static bool LoopbackHost(string host) => host == "localhost" || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);

    /// <summary>A host on the local network: a private or link-local address, a .local/.lan/.home.arpa/.internal name or a one-word name.</summary>
    public static bool LanHost(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
        }
        if (!host.Contains('.')) return host.Length > 0;
        return new[] { ".local", ".lan", ".home.arpa", ".internal" }.Any(suffix => host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether a URL is a server on another computer.</summary>
    public static bool IsRemote(string url) { var host = Host(url); return host.Length > 0 && !LoopbackHost(host); }

    /// <summary>The remote servers the user added; keys read back for this Windows user.</summary>
    public static List<RemoteModelServer> List(string? home = null)
    {
        var found = new List<RemoteModelServer>();
        try
        {
            var file = File_(home ?? CodeDataHome.Path);
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonArray list) return found;
            foreach (var item in list.OfType<JsonObject>())
                if (item["url"] is JsonValue url && url.TryGetValue<string>(out var text))
                    found.Add(new(text, CodeProtect.Unprotect(item["key"] is JsonValue key && key.TryGetValue<string>(out var k) ? k : "")));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        return found;
    }

    /// <summary>The saved list with the entries for this server root. The others stay as they are saved, also a key this
    /// Windows user can't read.</summary>
    static (JsonArray List, JsonNode[] Same) ToChange(string home, string root)
    {
        var list = CodeSavedFile.ToChange<JsonArray>(File_(home), What) ?? [];
        return (list, list.OfType<JsonObject>().Where(s => s["url"] is JsonValue url && url.TryGetValue<string>(out var text) && Root(text).Equals(root, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    static void Write(string home, JsonArray list)
    {
        Directory.CreateDirectory(home);
        var file = File_(home); var temporary = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temporary, list.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); File.Move(temporary, file, true);
    }

    /// <summary>Adds one: a private address (10.x, 172.16–31.x, 192.168.x, fd../fe80 IPv6), a .local or .lan name, or a
    /// one-word host name. Its key is sent to that host only.</summary>
    public static string Add(string url, string key = "", string? home = null)
    {
        home ??= CodeDataHome.Path;
        var host = Host(url);
        if (host.Length == 0) throw new ArgumentException("Use the server's address, such as http://192.168.1.20:8080.");
        if (LoopbackHost(host)) throw new ArgumentException("That server is on this computer; it needs no adding.");
        if (!LanHost(host)) throw new ArgumentException(host + " is not on the local network. Add a server by its private address (192.168.x.x, 10.x.x.x), a .local name, or its one-word host name.");
        var root = Root(url);
        var (servers, same) = ToChange(home, root);
        foreach (var old in same) servers.Remove(old);
        servers.Add(new JsonObject { ["url"] = root, ["key"] = CodeProtect.Protect(key) });
        Write(home, servers);
        return root;
    }

    public static void Remove(string url, string? home = null)
    {
        home ??= CodeDataHome.Path;
        var (servers, same) = ToChange(home, Root(url));
        if (same.Length == 0) throw new ArgumentException("No remote server " + url + " was added.");
        foreach (var old in same) servers.Remove(old);
        Write(home, servers);
    }

    /// <summary>Whether the user added this server (compared by root, without regard to case).</summary>
    public static bool Added(string url, string? home = null) => List(home).Any(s => Root(s.Url).Equals(Root(url), StringComparison.OrdinalIgnoreCase));

    /// <summary>The key to send to endpoint: a server on this computer gets the connection's own key; a remote server gets
    /// only the key added with it (none when it was added without one).</summary>
    public static string KeyFor(Uri endpoint, string key, string? home = null)
    {
        var url = endpoint.GetLeftPart(UriPartial.Authority) + "/";
        if (!IsRemote(url)) return key;
        return List(home).FirstOrDefault(s => Root(s.Url).Equals(Root(url), StringComparison.OrdinalIgnoreCase))?.Key ?? "";
    }

    /// <summary>/remote [add URL [KEY] | remove URL]: what to print. The same words as Linux.</summary>
    public static string Command(string arguments, string? home = null)
    {
        var words = arguments.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = words.Length == 0 ? "" : words[0].ToLowerInvariant();
        if (verb == "add" && words.Length is >= 2 and <= 3)
        {
            var root = Add(words[1], words.Length == 3 ? words[2] : "", home);
            return "Added " + root + " (remote)." + (words.Length == 3 ? " Its key is sent to that host only." : "") + " Choose it with --endpoint or /model.";
        }
        if (verb == "remove" && words.Length == 2) { Remove(words[1], home); return "Removed " + Root(words[1]) + "."; }
        if (verb.Length > 0) throw new ArgumentException("Use /remote, /remote add URL [API_KEY] or /remote remove URL.");
        if (CodeSavedFile.Problem<JsonArray>(File_(home ?? CodeDataHome.Path), What) is { } problem) return problem;
        var servers = List(home);
        if (servers.Count == 0) return "No model servers on other computers. Add one with /remote add http://192.168.1.20:8080 [API_KEY].";
        return string.Join("\n", servers.Select(s => s.Url + "  (remote" + (s.Key.Length == 0 ? "" : ", with a key") + ")"));
    }
}
