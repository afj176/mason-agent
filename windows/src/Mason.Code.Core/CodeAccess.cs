namespace Mason.Code;

/// <summary>One choice in the Access popover's Changes list: the session permission it stores and its words.</summary>
public sealed record CodeAccessChange(CodePermission Permission, string Name, string Detail, string Short, string Word);
/// <summary>One choice in the Access popover's Internet control: the session network setting it stores and its words.</summary>
public sealed record CodeAccessInternet(CodeNetworkMode Mode, string Name, string Detail, string Short, string Word);
/// <summary>What /access asked for: a Changes choice, an Internet choice, or neither (print only).</summary>
public sealed record CodeAccessRequest(CodePermission? Permission, CodeNetworkMode? Internet);

/// <summary>
/// "What Mason can touch": the session permission and the session internet setting, under the words every platform uses
/// (docs/design/access-tools-updates.md). The Access chip, the Access popover, /access in the CLI and /access in the app's
/// request box all read this table, so the labels cannot drift apart.
/// </summary>
public static class CodeAccess
{
    public static readonly CodeAccessChange[] Changes =
    [
        new(CodePermission.ReadOnly, "Look only", "Reads and answers. No edits, no commands.", "Look only", "look"),
        new(CodePermission.ReviewEdits, "Ask before each change", "Shows every edit and command for your OK.", "Ask first", "ask"),
        new(CodePermission.WorkspaceEdits, "Edit files, ask for commands", "Changes files in this project; asks before running anything.", "Edits", "edits"),
        new(CodePermission.Auto, "Auto", "Edits and runs commands in a sandbox limited to this project.", "Auto", "auto"),
    ];

    public static readonly CodeAccessInternet[] Internet =
    [
        new(CodeNetworkMode.Off, "Off", "No internet. Web tools are off and commands stay offline.", "Offline", "off"),
        new(CodeNetworkMode.Default, "Web asks", "Web search and page reading ask before each new site. Commands stay offline.", "Internet asks", "web"),
        new(CodeNetworkMode.Ask, "All ask", "Web tools and commands both ask before each new site, HTTPS only.", "All ask", "all"),
    ];

    /// <summary>The permission in effect: Ask mode reads and answers only, whatever the stored permission says.</summary>
    public static CodePermission EffectivePermission(CodeSession session) => session.Mode == "ask" ? CodePermission.ReadOnly : session.Permission;
    /// <summary>The internet setting in effect. A new session copies the computer's setting, so the session's own value is it.</summary>
    public static CodeNetworkMode EffectiveInternet(CodeSession session) => session.Network;

    public static CodeAccessChange Change(CodePermission permission) => Changes.FirstOrDefault(c => c.Permission == permission) ?? Changes[0];
    public static CodeAccessInternet InternetChoice(CodeNetworkMode mode) => Internet.FirstOrDefault(c => c.Mode == mode) ?? Internet[1];

    /// <summary>The Access chip: "Auto · Internet asks".</summary>
    public static string Label(CodeSession session) => Change(EffectivePermission(session)).Short + " · " + InternetChoice(EffectiveInternet(session)).Short;

    /// <summary>The shell commands run in, by name.</summary>
    public static string Shell(CodeSession session) => session.Shell == CodeShellKind.Direct ? "Executables only" : CodeShells.Name(CodeShells.Effective(session));

    /// <summary>/access with no words: the popover as text.</summary>
    public static string Render(CodeSession session)
    {
        var permission = EffectivePermission(session); var internet = EffectiveInternet(session);
        static string Mark(bool on) => on ? "●" : "○";
        var changes = string.Join("   ", Changes.Select(c => Mark(c.Permission == permission) + " " + c.Word));
        var choices = Internet.Select(c => Mark(c.Mode == internet) + " " + c.Name.ToLowerInvariant()).ToArray();
        var line = choices[0].PadRight(6) + "   " + string.Join("   ", choices.Skip(1));
        return "What Mason can touch · this session\n" +
               "  Changes   " + changes + "\n" +
               "  Internet  " + line + "\n" +
               "  Shell     " + Shell(session) + "\n" +
               "/access auto · /access internet off";
    }

    public const string Usage = "Use /access look|ask|edits|auto, or /access internet off|web|all.";

    /// <summary>Reads the words after /access. Unknown words throw ArgumentException with the usage.</summary>
    public static CodeAccessRequest Parse(string rest)
    {
        var words = rest.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return new(null, null);
        if (words[0] == "internet")
        {
            if (words.Length < 2) throw new ArgumentException(Usage);
            var said = string.Join(' ', words.Skip(1));
            var choice = Internet.FirstOrDefault(c => c.Word == words[1] || c.Name.Equals(said, StringComparison.OrdinalIgnoreCase) || c.Short.Equals(said, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException(Usage);
            return new(null, choice.Mode);
        }
        var all = string.Join(' ', words);
        var change = Changes.FirstOrDefault(c => c.Word == all || c.Short.Equals(all, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(all, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(Usage);
        return new(change.Permission, null);
    }

    /// <summary>/access, shared by the CLI and the app's request box. <paramref name="setPermission"/> stores a Changes
    /// choice the way the caller stores it (the CLI also switches between ask and build mode); the caller saves the session.</summary>
    public static string Command(string rest, CodeSession session, Action<CodePermission> setPermission)
    {
        var request = Parse(rest);
        if (request.Permission is { } permission) setPermission(permission);
        if (request.Internet is { } mode) session.Network = mode;
        var text = Render(session);
        if (request.Permission == CodePermission.Auto && CodeShells.Unavailable(session) is { } reason) text += "\n" + reason;
        return text;
    }
}
