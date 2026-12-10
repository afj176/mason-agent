using System.Collections.Concurrent;

namespace Mason.Code;

/// <summary>
/// "Allow all commands this session" (docs/design/access.md, board B): sessions whose commands run without asking.
/// Kept in this process's memory only, so closing the app or the CLI clears it, nothing is written, and background runs
/// (their own mason.exe) never inherit it. Saved deny rules still refuse first.
/// </summary>
public static class CodeSessionAllows
{
    static readonly ConcurrentDictionary<Guid, bool> commands = new();

    /// <summary>Raised when a session's allow turns on or off, so the pill can follow.</summary>
    public static event Action<Guid>? Changed;

    public static bool Commands(Guid session) => commands.ContainsKey(session);

    public static void AllowCommands(Guid session)
    {
        if (commands.TryAdd(session, true)) Changed?.Invoke(session);
    }

    public static void Clear(Guid session)
    {
        if (commands.TryRemove(session, out _)) Changed?.Invoke(session);
    }

    /// <summary>Whether an approval is a command ask, the only kind the session allow answers.</summary>
    public static bool IsCommand(CodeApproval request) => request.Tool is "run_command" or "run_shell";

    /// <summary>The ask's second button and the CLI's second choice.</summary>
    public const string Button = "Allow all commands this session";
    public const string Pill = "Commands allowed";
    public const string PillOff = "Ask before commands again";
    public const string Note = "Allowed for this session";
}

/// <summary>Full access's one-time warning (access.md, board A): asked once per computer, in the app or the CLI.</summary>
public static class CodeFullAccess
{
    public const string Title = "Give Mason full access?";
    public const string Text = "For the rest of this session Mason will run any command and open any site without asking. Commands run as you, with your files and internet.";
    public static readonly string[] Points =
    [
        "Your \"Always deny\" rules still block what they name.",
        "Every change can still be undone from the result card.",
        "Pick another level any time to start asking again.",
    ];
    public const string Confirm = "Turn on full access";
    public const string Note = "Allowed by Full access";

    static string Marker(string settingsRoot) => Path.Combine(settingsRoot, "full-access-confirmed");

    public static bool Confirmed(string settingsRoot) => File.Exists(Marker(settingsRoot));

    public static void SetConfirmed(string settingsRoot)
    {
        Directory.CreateDirectory(settingsRoot);
        File.WriteAllText(Marker(settingsRoot), DateTimeOffset.UtcNow.ToString("O"));
    }
}
