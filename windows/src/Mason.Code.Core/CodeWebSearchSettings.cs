using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>Where web_search sends searches (search-providers.md). One computer-wide choice for Coding, Chat and mason.</summary>
public enum CodeWebSearchProvider { DuckDuckGo, SearXNG, Brave, Tavily }

/// <summary>What one search uses: the provider, the SearXNG address (kept when another is chosen) and the provider's key
/// ("" when it needs none or none is saved). Never written anywhere as a whole; the key lives in its own protected file.</summary>
public sealed record CodeWebSearchChoice(CodeWebSearchProvider Provider, string SearXNG = "", string Key = "")
{
    public override string ToString() => CodeWebSearchSettings.Name(Provider);
}

/// <summary>
/// The choice is web-search.json in Mason's data folder, {"provider":"brave","searxng":"http://localhost:8888"}; missing or
/// unknown means DuckDuckGo. When it can't be read, no provider is asked. Keys are never in it: each is
/// web-search-&lt;provider&gt;.key, protected with Windows data protection (CurrentUser) like MCP sign-ins. Every search
/// reads both afresh (§6).
/// </summary>
public static class CodeWebSearchSettings
{
    public const string FileName = "web-search.json";
    public const string TestQuery = "mason agent";
    public const string Intro = "Where web_search sends searches, in Coding, Chat and mason. Pages opened from the results still ask per site.";
    public const string Footer = "Your search words go to the provider you choose. Mason never switches to another one on its own.";
    public const string Place = "Settings › Web search";
    public static readonly CodeWebSearchProvider[] All = [CodeWebSearchProvider.DuckDuckGo, CodeWebSearchProvider.SearXNG, CodeWebSearchProvider.Brave, CodeWebSearchProvider.Tavily];

    public static string Id(CodeWebSearchProvider provider) => provider switch
    {
        CodeWebSearchProvider.SearXNG => "searxng", CodeWebSearchProvider.Brave => "brave", CodeWebSearchProvider.Tavily => "tavily", _ => "duckduckgo",
    };
    public static CodeWebSearchProvider? FromId(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "duckduckgo" => CodeWebSearchProvider.DuckDuckGo, "searxng" => CodeWebSearchProvider.SearXNG, "brave" => CodeWebSearchProvider.Brave, "tavily" => CodeWebSearchProvider.Tavily, _ => null,
    };
    public static string Name(CodeWebSearchProvider provider) => provider switch
    {
        CodeWebSearchProvider.SearXNG => "SearXNG", CodeWebSearchProvider.Brave => "Brave Search", CodeWebSearchProvider.Tavily => "Tavily", _ => "DuckDuckGo",
    };
    public static string Note(CodeWebSearchProvider provider) => provider switch
    {
        CodeWebSearchProvider.SearXNG => "Free and private: your own metasearch server. Its JSON output must be switched on.",
        CodeWebSearchProvider.Brave => "Brave's own index. Free monthly credit, then paid per search.",
        CodeWebSearchProvider.Tavily => "Made for AI agents. 1,000 searches a month free, no card.",
        _ => "Free, no key. Often refuses automated searches.",
    };
    public static bool NeedsKey(CodeWebSearchProvider provider) => provider is CodeWebSearchProvider.Brave or CodeWebSearchProvider.Tavily;
    public static (string Text, string Url)? KeyLink(CodeWebSearchProvider provider) => provider switch
    {
        CodeWebSearchProvider.Brave => ("Get a Brave Search key", "https://brave.com/search/api/"),
        CodeWebSearchProvider.Tavily => ("Get a Tavily key", "https://app.tavily.com/"),
        _ => null,
    };

    static string ChoiceFile(string root) => Path.Combine(root, FileName);
    static string KeyFile(string root, CodeWebSearchProvider provider) => Path.Combine(root, "web-search-" + Id(provider) + ".key");

    const string What = "The web search settings";
    static (CodeWebSearchProvider Provider, string SearXNG) Read(string root) => From(CodeSavedFile.Read<Dictionary<string, JsonElement>>(ChoiceFile(root), What));
    static (CodeWebSearchProvider Provider, string SearXNG) From(Dictionary<string, JsonElement>? saved)
    {
        string? Field(string name) => saved != null && saved.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return (FromId(Field("provider")) ?? CodeWebSearchProvider.DuckDuckGo, Field("searxng")?.Trim() ?? "");
    }

    /// <summary>The saved provider and SearXNG address, to show them; DuckDuckGo when nothing is saved, or when
    /// <see cref="Problem"/> says that it can't be read.</summary>
    public static (CodeWebSearchProvider Provider, string SearXNG) Saved(string root)
    {
        try { return Read(root); }
        catch (IOException) { return (CodeWebSearchProvider.DuckDuckGo, ""); }
    }

    /// <summary>Why the choice can't be read, so that nothing is searched for, or null.</summary>
    public static string? Problem(string root) => CodeSavedFile.Problem<Dictionary<string, JsonElement>>(ChoiceFile(root), What);

    /// <summary>The choice for one search, with the chosen provider's key read back. Mason never switches to another
    /// provider on its own, so when it can't read which one was chosen it asks none: a <see cref="CodeSearchException"/>
    /// says why.</summary>
    public static CodeWebSearchChoice Load(string root)
    {
        try
        {
            var (provider, address) = Read(root);
            return new(provider, address, NeedsKey(provider) ? Key(root, provider) : "");
        }
        catch (IOException e) { throw new CodeSearchException(e.Message); }
    }

    /// <summary>Whether these are the words of a search that failed (§4), which is put right in Settings › Web search. A
    /// refusal or a wrong call is not.</summary>
    public static bool FixedInSettings(string words) => words.Contains(Place, StringComparison.Ordinal) || words.Contains(FileName, StringComparison.Ordinal) || words.Contains("SearXNG server", StringComparison.Ordinal);

    /// <summary>What is saved, before a change to it. Throws, and says which file it is, when it can't be read: nothing is
    /// saved over it.</summary>
    public static (CodeWebSearchProvider Provider, string SearXNG) ToChange(string root) => From(CodeSavedFile.ToChange<Dictionary<string, JsonElement>>(ChoiceFile(root), What));

    /// <param name="address">Null keeps the saved one.</param>
    static void WriteChoice(string root, CodeWebSearchProvider provider, string? address = null)
    {
        var saved = ToChange(root);
        address ??= saved.SearXNG;
        Directory.CreateDirectory(root);
        var json = new JsonObject { ["provider"] = Id(provider) };
        if (address.Length > 0) json["searxng"] = address;
        Atomic(ChoiceFile(root), json.ToJsonString());
    }

    static void Atomic(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, text, new System.Text.UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    /// <summary>Chooses a provider; the SearXNG address is kept.</summary>
    public static void SetProvider(string root, CodeWebSearchProvider provider) => WriteChoice(root, provider);

    /// <summary>Saves the SearXNG address (normalized) and chooses SearXNG. Throws ArgumentException with plain words.</summary>
    public static string SetSearXNG(string root, string address)
    {
        var normal = Address(address);
        WriteChoice(root, CodeWebSearchProvider.SearXNG, normal);
        return normal;
    }

    public const string AddressHelp = "Give the SearXNG address as http://host:port, for example http://localhost:8888.";

    /// <summary>A SearXNG address: http:// or https://, a host and optional port and path; no user name, password, query or
    /// fragment. Returned without a trailing slash, so the request goes to &lt;address&gt;/search.</summary>
    public static string Address(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length is 0 or > 2000 || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            throw new ArgumentException(AddressHelp);
        if (uri.UserInfo.Length > 0) throw new ArgumentException(AddressHelp);
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0) throw new ArgumentException(AddressHelp);
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)) path = path[..^"/search".Length];
        return uri.Scheme + "://" + uri.Authority + path;
    }

    /// <summary>The saved key, or "" when there is none or it cannot be read on this account.</summary>
    public static string Key(string root, CodeWebSearchProvider provider)
    {
        try
        {
            var path = KeyFile(root, provider);
            if (!NeedsKey(provider) || !File.Exists(path) || new FileInfo(path).Length > 65536) return "";
            return CodeProtect.Unprotect(File.ReadAllText(path).Trim());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    public static bool HasKey(string root, CodeWebSearchProvider provider) => Key(root, provider).Length > 0;

    /// <summary>Saves a key protected for this Windows user; an empty key removes it.</summary>
    public static void SaveKey(string root, CodeWebSearchProvider provider, string key)
    {
        if (!NeedsKey(provider)) throw new ArgumentException(Name(provider) + " needs no key.");
        key = (key ?? "").Trim();
        if (key.Length == 0) { RemoveKey(root, provider); return; }
        if (key.Length > 4096 || key.Any(char.IsControl)) throw new ArgumentException("That doesn't look like an API key.");
        Directory.CreateDirectory(root);
        Atomic(KeyFile(root, provider), CodeProtect.Protect(key));
    }

    public static void RemoveKey(string root, CodeWebSearchProvider provider)
    {
        var path = KeyFile(root, provider);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>One line for /search: "Web search: Brave Search · key saved".</summary>
    public static string Status(string root)
    {
        if (Problem(root) is { } problem) return problem;
        var (provider, address) = Saved(root);
        var detail = provider switch
        {
            CodeWebSearchProvider.SearXNG => address.Length > 0 ? address : "no address",
            CodeWebSearchProvider.Brave or CodeWebSearchProvider.Tavily => HasKey(root, provider) ? "key saved" : "no key",
            _ => "",
        };
        return "Web search: " + Name(provider) + (detail.Length > 0 ? " · " + detail : "");
    }

    /// <summary>Test: one search for "mason agent". Ok with "Found N results in X.X s.", or the §4 words ("No results." is a warning).</summary>
    public static async Task<(bool Ok, string Words)> Test(CodeWebSearchChoice choice, CancellationToken ct, CodeWeb? web = null, string query = TestQuery)
    {
        web ??= new CodeWeb((_, _) => Task.FromResult(false));
        var clock = Stopwatch.StartNew();
        try
        {
            var results = await web.Results(query, choice, ct);
            if (results.Count == 0) return (false, CodeWeb.NoResults);
            var seconds = clock.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            return (true, "Found " + results.Count + (results.Count == 1 ? " result" : " results") + " in " + seconds + " s.");
        }
        catch (CodeSearchException e) { return (false, e.Message); }
        catch (ArgumentException e) { return (false, e.Message); }
    }
}
