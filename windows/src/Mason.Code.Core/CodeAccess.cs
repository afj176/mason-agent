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
        // docs/design/access.md: the four levels of the access chip, in order. Plan is the ask mode; the others are build.
        new(CodePermission.ReadOnly, "Plan", "Reads and answers. Changes nothing, runs nothing.", "Plan", "plan"),
        new(CodePermission.ReviewEdits, "Ask before changes", "You OK each edit and each command.", "Ask before changes", "ask"),
        new(CodePermission.WorkspaceEdits, "Edit files", "Edits land; asks before running commands.", "Edit files", "edits"),
        new(CodePermission.Auto, "Auto", "Edits land; commands you allowed run, others ask.", "Auto", "auto"),
        // access.md "Full access": never asks; deny rules still refuse and project hooks still ask.
        new(CodePermission.FullAccess, "Full access", "Edits, runs any command and opens any site without asking.", "Full access", "full"),
    ];

    public static readonly CodeAccessInternet[] Internet =
    [
        // Windows: commands always have the user's own internet (no command sandbox), so this controls the web tools only.
        new(CodeNetworkMode.Off, "Off", "Web search and page reading are off.", "Offline", "off"),
        new(CodeNetworkMode.Default, "Web asks", "Web search and page reading ask before each new site.", "Internet asks", "web"),
    ];

    /// <summary>The permission in effect: Ask mode reads and answers only, whatever the stored permission says.</summary>
    public static CodePermission EffectivePermission(CodeSession session) => session.Mode == "ask" ? CodePermission.ReadOnly : session.Permission;

    /// <summary>The session's access level, the chip's words: Plan when it reads only (ask mode, or build with Look only).</summary>
    public static CodeAccessChange Level(CodeSession session) => Change(EffectivePermission(session));

    /// <summary>What every request's system prompt says about access (docs/design/access.md, "What the model is told"):
    /// the level by the name the user sees, and how the user changes it.</summary>
    public static string PromptLine(CodeSession session)
    {
        var level = Level(session);
        return PromptMarker + level.Name + ". " + level.Detail + " The user sets it with the access chip under the message box " +
            "(Plan, Ask before changes, Edit files, Auto, Full access; Shift+Tab switches), or /access in the terminal. You cannot change it. " +
            (level.Permission == CodePermission.ReadOnly
                ? "If the request needs changes or commands, call request_access with the reason; the user picks a level and the request continues."
                : "If the request needs more access than this level allows, say which level it needs and ask the user to pick it from the access chip.");
    }

    public const string PromptMarker = "\nAccess level: ";

    /// <summary>Whether a system prompt's access level lets the run change files (any level but Plan).</summary>
    public static bool PromptAllowsChanges(string system) =>
        system.Contains(PromptMarker, StringComparison.Ordinal) && !system.Contains(PromptMarker + "Plan.", StringComparison.Ordinal);

    /// <summary>Sets a level. Plan is the ask mode and keeps the stored permission, so leaving Plan returns to it; any other
    /// level is build with that permission. A build session never keeps Look only.</summary>
    public static void Apply(CodeSession session, CodePermission level)
    {
        // Picking Plan also ends "Allow all commands this session" (access.md, board B).
        if (level == CodePermission.ReadOnly) { session.Mode = "ask"; CodeSessionAllows.Clear(session.Id); return; }
        session.Mode = "build"; session.Permission = level;
    }

    /// <summary>Shift+Tab: the level after the session's, wrapping from Auto back to Plan.</summary>
    public static CodePermission Next(CodeSession session)
    {
        int at = Array.FindIndex(Changes, c => c.Permission == EffectivePermission(session));
        return Changes[(at + 1) % Changes.Length].Permission;
    }
    /// <summary>The internet setting in effect. A new session copies the computer's setting, so the session's own value is it.</summary>
    public static CodeNetworkMode EffectiveInternet(CodeSession session) => session.Network;

    public static CodeAccessChange Change(CodePermission permission) => Changes.FirstOrDefault(c => c.Permission == permission) ?? Changes[0];
    public static CodeAccessInternet InternetChoice(CodeNetworkMode mode) => Internet.FirstOrDefault(c => c.Mode == mode) ?? Internet[1];

    /// <summary>The Access chip: "Auto · Internet asks".</summary>
    public static string Label(CodeSession session) => Change(EffectivePermission(session)).Short + " · " + InternetWords(session);

    /// <summary>The internet setting's short words; Full access allows every site, so it says so.</summary>
    public static string InternetWords(CodeSession session) =>
        IsFull(session) ? FullInternet : InternetChoice(EffectiveInternet(session)).Short;

    public const string FullInternet = "Allowed by Full access";

    /// <summary>Whether the session is at Full access (access.md): build, with the FullAccess permission.</summary>
    public static bool IsFull(CodeSession session) => EffectivePermission(session) == CodePermission.FullAccess;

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
        return Label(session) + "\n" +
               "  Level     " + changes + "\n" +
               "  Internet  " + line + "\n" +
               "  Shell     " + Shell(session) + "\n" +
               "/access plan|ask|edits|auto|full · /access internet off|web";
    }

    public const string Usage = "Use /access plan|ask|edits|auto|full, or /access internet off|web.";

    /// <summary>Reads the words after /access. Unknown words throw ArgumentException with the usage.</summary>
    public static CodeAccessRequest Parse(string rest)
    {
        var words = rest.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return new(null, null);
        if (words[0] == "internet")
        {
            if (words.Length < 2) throw new ArgumentException(Usage);
            var said = string.Join(' ', words.Skip(1));
            // "all" was the retired choice that also let sandboxed commands ask; it reads as web now.
            if (words[1] == "all") return new(null, CodeNetworkMode.Default);
            var choice = Internet.FirstOrDefault(c => c.Word == words[1] || c.Name.Equals(said, StringComparison.OrdinalIgnoreCase) || c.Short.Equals(said, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException(Usage);
            return new(null, choice.Mode);
        }
        var all = string.Join(' ', words);
        // "look" and "look only" were the old words for Plan.
        if (all is "look" or "look only" or "read only" or "readonly") all = "plan";
        if (all is "full-access" or "full access") all = "full";
        var change = Changes.FirstOrDefault(c => c.Word == all || c.Short.Equals(all, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(all, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(Usage);
        return new(change.Permission, null);
    }

    /// <summary>/access, shared by the CLI and the app's request box: sets the level (<see cref="Apply"/>) and internet;
    /// the caller saves the session.</summary>
    public static string Command(string rest, CodeSession session)
    {
        var request = Parse(rest);
        if (request.Permission is { } permission) Apply(session, permission);
        if (request.Internet is { } mode) session.Network = mode;
        var text = Render(session);
        if (request.Permission >= CodePermission.Auto && CodeShells.Unavailable(session) is { } reason) text += "\n" + reason;
        return text;
    }
}
