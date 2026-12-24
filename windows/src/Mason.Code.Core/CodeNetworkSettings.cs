using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// The internet setting for web_fetch and web_search, for the computer (network.json, {"mode":"offline"}) and for each
/// session (/network). Unset, the web tools ask before each new host; "off" means they are not offered and Chat has no
/// web tools. Commands are not affected: on Windows they run with the user's account and internet. A new session starts
/// with the computer's setting. "Always" answers are approval rules with the tool "network" and the exact host, one list
/// per project. Chat, which has no project, keeps its own computer-wide list in chat-hosts.json.
/// </summary>
public static class CodeNetworkSettings
{
    public const string Help = "Internet for web_fetch/web_search: ask before each new host, or off";
    public const string Notice = "Web pages are read over HTTPS from public hosts only. Every new host asks first.";

    static string File_(string root) => Path.Combine(root, "network.json");
    const string ComputerWhat = "The internet setting of this computer";
    sealed record Saved(string? Mode);
    static readonly JsonSerializerOptions AsSaved = new(JsonSerializerDefaults.Web);
    static string ChatFile(string root) => Path.Combine(root, "chat-hosts.json");
    const string ChatWhat = "The sites always allowed in Chat";

    /// <summary>The computer's setting. While its file can't be read it counts as off, because "off" may be what it says
    /// (docs/design/review-fixes.md §26).</summary>
    public static CodeNetworkMode Computer(string root)
    {
        try { return CodeSavedFile.Read<Saved>(File_(root), ComputerWhat, AsSaved)?.Mode is "offline" or "off" ? CodeNetworkMode.Off : CodeNetworkMode.Default; }
        catch (IOException) { return CodeNetworkMode.Off; }
    }

    /// <summary>Why the internet counts as off although nobody may have chosen that, or null.</summary>
    public static string? ComputerProblem(string root) => CodeSavedFile.Problem<Saved>(File_(root), ComputerWhat, AsSaved);

    /// <summary>Saves the computer's setting; Default removes it, so the computer is back to the default.</summary>
    public static void SetComputer(string root, CodeNetworkMode mode)
    {
        var path = File_(root);
        CodeSavedFile.ToChange<Saved>(path, ComputerWhat, AsSaved);
        if (mode != CodeNetworkMode.Off) { if (File.Exists(path)) File.Delete(path); return; }
        Directory.CreateDirectory(root);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { mode = "offline" }));
        File.Move(temp, path, true);
    }

    /// <summary>The settings in the order the app lists them.</summary>
    public static readonly CodeNetworkMode[] Modes = [CodeNetworkMode.Default, CodeNetworkMode.Off];
    public static readonly string[] ModeLabels = ["Default: web tools ask", "Off: no web tools"];

    /// <summary>Whether web_fetch and web_search are offered: by default, never with "off".</summary>
    public static bool WebOffered(CodeNetworkMode mode) => mode != CodeNetworkMode.Off;
    /// <summary>Whether a session has the web tools: Full access opens any site, whatever the Internet setting (access.md).</summary>
    public static bool WebOffered(CodeSession session) => CodeAccess.IsFull(session) || WebOffered(session.Network);

    /// <summary>What a setting means, in one plain sentence.</summary>
    public static string Describe(CodeNetworkMode mode) => mode switch
    {
        CodeNetworkMode.Off => "Off: web_fetch/web_search are not offered.",
        _ => "web_fetch/web_search ask before each new host.",
    };

    /// <summary>The hosts the user chose to always allow for this project. A rule names one host exactly.</summary>
    public static SortedSet<string> AlwaysAllowed(string root, string workspace) =>
        new(CodeApprovalRules.Load(root, workspace).Where(r => r.Tool == "network" && r.Allow).Select(r => r.Subject.Trim().ToLowerInvariant()).Where(h => h.Length > 0), StringComparer.Ordinal);

    public static void Allow(string root, string workspace, string host) =>
        CodeApprovalRules.Add(root, workspace, new("network", CodeNetworkPolicy.Host(host, 443), true, DateTimeOffset.UtcNow));

    public static void Forget(string root, string workspace, string host) =>
        CodeApprovalRules.Save(root, workspace, CodeApprovalRules.ToChange(root, workspace).Where(r => !(r.Tool == "network" && r.Subject.Equals(host, StringComparison.OrdinalIgnoreCase))));

    /// <summary>Chat's computer-wide always-allowed hosts.</summary>
    public static SortedSet<string> ChatHosts(string root)
    {
        try
        {
            var path = ChatFile(root);
            if (!File.Exists(path) || new FileInfo(path).Length > 65536) return new(StringComparer.Ordinal);
            return new((JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) ?? []).Select(h => h.ToLowerInvariant()), StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(StringComparer.Ordinal); }
    }

    /// <summary>Why Chat's list is empty although something is saved, or null.</summary>
    public static string? ChatHostsProblem(string root) => CodeSavedFile.Problem<string[]>(ChatFile(root), ChatWhat);

    public static void SetChatHost(string root, string host, bool allowed)
    {
        var hosts = new SortedSet<string>((CodeSavedFile.ToChange<string[]>(ChatFile(root), ChatWhat) ?? []).OfType<string>().Select(h => h.ToLowerInvariant()), StringComparer.Ordinal);
        if (allowed) { if (hosts.Count >= 200) throw new InvalidOperationException("Chat can always allow up to 200 hosts."); hosts.Add(CodeNetworkPolicy.Host(host, 443)); }
        else hosts.Remove(host.ToLowerInvariant());
        Directory.CreateDirectory(root);
        var path = ChatFile(root); var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(hosts.ToArray()));
        File.Move(temp, path, true);
    }

    static string Name(CodeNetworkMode mode) => mode == CodeNetworkMode.Off ? "off" : "ask";

    /// <summary>/network in a session: ask (or web) or off choose for this session, default takes the computer's setting, and
    /// "computer ask|off|default" changes the computer's setting.</summary>
    public static string SessionCommand(string rest, CodeSession session, string root)
    {
        var words = rest.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (words.FirstOrDefault())
        {
            case "ask": case "web": session.Network = CodeNetworkMode.Default; break;
            case "off": session.Network = CodeNetworkMode.Off; break;
            case "default": session.Network = Computer(root); break;
            case "computer": return Command(string.Join(' ', words.Skip(1)), root);
            case null: break;
            default:
                return "/network                      " + Help + "\n" +
                       "/network ask                  web_fetch/web_search ask before each new host\n" +
                       "/network off                  The web tools are not offered\n" +
                       "/network default              This computer's setting\n" +
                       "/network computer ask|off|default   The setting new sessions and Chat start with (default: ask)\n" +
                       "Commands always use your own internet.";
        }
        var said = "This session: " + Describe(session.Network);
        if (session.Network != CodeNetworkMode.Off) said += " An answer lasts for that request; Always keeps a host for this project.";
        said += "\n" + (ComputerProblem(root) is { } unread ? unread + " It counts as off." : "The computer's setting is " + Name(Computer(root)) + ".");
        var allowed = AlwaysAllowed(root, CodeApprovalRules.Home(session));
        if (allowed.Count > 0) said += "\nAlways allowed in this project: " + string.Join(", ", allowed);
        if (CodeApprovalRules.Read(root, CodeApprovalRules.Home(session)).Problem is { } problem) said += "\n" + problem;
        return said;
    }

    /// <summary>The computer's setting, shared by the command line and the app.</summary>
    public static string Command(string rest, string root)
    {
        var word = rest.Trim().ToLowerInvariant();
        if (word is "ask" or "web" or "off" or "default") SetComputer(root, word == "off" ? CodeNetworkMode.Off : CodeNetworkMode.Default);
        else if (word.Length > 0) return "/network computer ask       New sessions and Chat: web tools ask (the default)\n/network computer off       New sessions and Chat have no web tools\n/network computer default   Back to ask";
        return (ComputerProblem(root) is { } unread ? unread + " It counts as off, so new sessions and Chat have no web tools."
            : "On this computer, new sessions start with: " + Describe(Computer(root)) + (Computer(root) == CodeNetworkMode.Off ? " Chat has no web tools." : " In Chat, web_fetch/web_search ask before each new host.")) +
            "\nThe web tools reach only HTTPS on public hosts: not this computer, not your local network, not plain HTTP.";
    }
}
