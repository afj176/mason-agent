using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>An app computer use can be allowed in: on Windows its id is the executable's full path in lower case, and its
/// name is what Windows shows for it (docs/design/computer-use.md §11.1).</summary>
public sealed record CodeComputerApp([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("name")] string Name);

/// <summary>
/// computer-use.json in the settings folder (§11.1), beside full-access-confirmed: the switch (off by default), the
/// Always-allowed and Denied apps, and whether hidden apps come back when Mason finishes. A missing or unreadable file
/// means all defaults. Shared by the app and the CLI.
/// </summary>
public sealed class CodeComputerSettings
{
    public const string FileName = "computer-use.json";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("alwaysAllowed")] public List<CodeComputerApp> AlwaysAllowed { get; set; } = [];
    [JsonPropertyName("denied")] public List<CodeComputerApp> Denied { get; set; } = [];
    [JsonPropertyName("showHiddenAppsAfter")] public bool ShowHiddenAppsAfter { get; set; } = true;

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string PathIn(string settingsRoot) => System.IO.Path.Combine(settingsRoot, FileName);

    public static CodeComputerSettings Load(string settingsRoot)
    {
        try
        {
            var path = PathIn(settingsRoot);
            return File.Exists(path) ? Whole(JsonSerializer.Deserialize<CodeComputerSettings>(File.ReadAllText(path), Json)) : new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    const string What = "The settings for computer use";
    /// <summary>Why everything looks switched off although something is saved, or null.</summary>
    public static string? Problem(string settingsRoot) => CodeSavedFile.Problem<CodeComputerSettings>(PathIn(settingsRoot), What, Json);
    static CodeComputerSettings Whole(CodeComputerSettings? read)
    {
        read ??= new();
        read.AlwaysAllowed = (read.AlwaysAllowed ?? []).Where(a => a is { Id.Length: > 0 }).ToList();
        read.Denied = (read.Denied ?? []).Where(a => a is { Id.Length: > 0 }).ToList();
        return read;
    }

    public void Save(string settingsRoot)
    {
        Directory.CreateDirectory(settingsRoot);
        var path = PathIn(settingsRoot);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, true);
    }

    static CodeComputerSettings Change(string settingsRoot, Action<CodeComputerSettings> change)
    {
        var settings = Whole(CodeSavedFile.ToChange<CodeComputerSettings>(PathIn(settingsRoot), What, Json));
        change(settings);
        settings.Save(settingsRoot);
        return settings;
    }

    public static CodeComputerSettings SetEnabled(string settingsRoot, bool on) => Change(settingsRoot, s => s.Enabled = on);
    public static CodeComputerSettings SetShowHiddenAppsAfter(string settingsRoot, bool on) => Change(settingsRoot, s => s.ShowHiddenAppsAfter = on);

    /// <summary>Always allow: the app leaves Denied and joins Always-allowed.</summary>
    public static CodeComputerSettings AlwaysAllow(string settingsRoot, CodeComputerApp app) => Change(settingsRoot, s =>
    {
        s.Denied.RemoveAll(a => Same(a, app));
        if (!s.AlwaysAllowed.Any(a => Same(a, app))) s.AlwaysAllowed.Add(app);
    });

    /// <summary>Denied apps are refused without asking; the app leaves Always-allowed.</summary>
    public static CodeComputerSettings Deny(string settingsRoot, CodeComputerApp app) => Change(settingsRoot, s =>
    {
        s.AlwaysAllowed.RemoveAll(a => Same(a, app));
        if (!s.Denied.Any(a => Same(a, app))) s.Denied.Add(app);
    });

    /// <summary>Remove (Settings) and /computer forget NAME: takes the app off both lists by id or name. True when one was removed.</summary>
    public static bool Forget(string settingsRoot, string idOrName)
    {
        bool removed = false;
        Change(settingsRoot, s =>
        {
            removed = s.AlwaysAllowed.RemoveAll(a => Matches(a, idOrName)) + s.Denied.RemoveAll(a => Matches(a, idOrName)) > 0;
        });
        return removed;
    }

    public bool IsAlwaysAllowed(string id) => AlwaysAllowed.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    public bool IsDenied(string id) => Denied.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    static bool Same(CodeComputerApp a, CodeComputerApp b) => a.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase);
    static bool Matches(CodeComputerApp app, string idOrName) =>
        app.Id.Equals(idOrName.Trim(), StringComparison.OrdinalIgnoreCase) || app.Name.Equals(idOrName.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>/computer: what is saved, or that it could not be read.</summary>
    public static string Status(string settingsRoot) => Problem(settingsRoot) ?? Load(settingsRoot).Describe();
    /// <summary>/computer: "Computer use: on|off", then the two lists (§11.4).</summary>
    public string Describe() =>
        "Computer use: " + (Enabled ? "on" : "off") + "\n" +
        "Always allowed: " + (AlwaysAllowed.Count == 0 ? "none" : string.Join(", ", AlwaysAllowed.Select(a => a.Name))) + "\n" +
        "Denied: " + (Denied.Count == 0 ? "none" : string.Join(", ", Denied.Select(a => a.Name)));
}

/// <summary>
/// "Allow for this session" (§4.1): kept in this process's memory only, so closing the app or the CLI clears it, and a
/// forked session or a background run (its own session id or its own mason.exe) never inherits it.
/// </summary>
public static class CodeComputerAllows
{
    static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, CodeComputerApp>> apps = new();
    static readonly ConcurrentDictionary<Guid, bool> clipboard = new();

    public static event Action<Guid>? Changed;

    public static void Allow(Guid session, CodeComputerApp app)
    {
        apps.GetOrAdd(session, _ => new(StringComparer.OrdinalIgnoreCase))[app.Id] = app;
        Changed?.Invoke(session);
    }
    public static bool Allowed(Guid session, string id) => apps.TryGetValue(session, out var set) && set.ContainsKey(id);
    public static IReadOnlyList<CodeComputerApp> For(Guid session) => apps.TryGetValue(session, out var set) ? set.Values.ToArray() : [];
    public static bool ClipboardRead(Guid session) => clipboard.ContainsKey(session);
    public static void AllowClipboardRead(Guid session) => clipboard[session] = true;
    public static void Clear(Guid session)
    {
        bool had = apps.TryRemove(session, out _) | clipboard.TryRemove(session, out _);
        if (had) Changed?.Invoke(session);
    }
}

/// <summary>
/// One controller at a time (§4.5, §11.5): computer-use.lock in the settings folder, JSON {pid, session}. A lock whose
/// process is gone is free, so a crash never leaves the computer taken.
/// </summary>
public static class CodeComputerLock
{
    public const string FileName = "computer-use.lock";
    sealed record Owner(int pid, Guid session);

    public static string PathIn(string settingsRoot) => System.IO.Path.Combine(settingsRoot, FileName);

    /// <summary>The session holding the lock, or null when it is free (or held by this session).</summary>
    public static (int Pid, Guid Session)? Holder(string settingsRoot, Guid session)
    {
        var owner = Read(settingsRoot);
        if (owner == null || owner.session == session && owner.pid == Environment.ProcessId) return null;
        if (owner.pid != Environment.ProcessId && !Alive(owner.pid)) return null;
        return (owner.pid, owner.session);
    }

    /// <summary>Takes the lock for the session. With <paramref name="force"/> ("Stop it and continue") it takes it from its holder.</summary>
    public static bool TryTake(string settingsRoot, Guid session, bool force = false)
    {
        if (!force && Holder(settingsRoot, session) != null) return false;
        Directory.CreateDirectory(settingsRoot);
        var path = PathIn(settingsRoot);
        var temp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Owner(Environment.ProcessId, session)));
        File.Move(temp, path, true);
        return true;
    }

    /// <summary>Whether this process's session still holds the lock (another session may have taken it over).</summary>
    public static bool Holds(string settingsRoot, Guid session) => Read(settingsRoot) is { } owner && owner.pid == Environment.ProcessId && owner.session == session;

    public static void Release(string settingsRoot, Guid session)
    {
        try { if (Holds(settingsRoot, session)) File.Delete(PathIn(settingsRoot)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static Owner? Read(string settingsRoot)
    {
        try { var path = PathIn(settingsRoot); return File.Exists(path) ? JsonSerializer.Deserialize<Owner>(File.ReadAllText(path)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static bool Alive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

/// <summary>The words of computer use (§11.3, §11.4), the same in the app, the CLI and the model's results.</summary>
public static class CodeComputerText
{
    public const string Off = "Computer use is off. The user can turn it on in Settings › Computer use (or /computer on).";
    public static string NotAllowed(string app) => app + " is not allowed this session. Call request_app_access first.";
    public static string Denied(string app) => app + " is in the user's Denied apps. Don't use it.";
    public static string ViewOnly(string app) => app + " is view only: Mason can look but not click or type there.";
    public static string ClickOnly(string app) => app + " is click only: Mason can click and scroll there, not type.";
    public const string Password = "Didn't type into a password box. Ask the user to type it, then continue.";
    public static string Elevated(string app) => app + " can't be used: it runs with administrator rights.";
    public const string Itself = "Mason can't use its own window.";
    public static string Changed(int x, int y) => $"The screen changed under ({x}, {y}). Take a new screenshot.";
    public static string Outside(int x, int y) => $"({x}, {y}) is outside the screenshot.";
    /// <summary>"Outlook is in front now, not Paint. Take a new screenshot."</summary>
    public static string InFrontInstead(string app, string? now) => (now == null ? app + " is no longer in front." : now + " is in front now, not " + app + ".") + " Take a new screenshot.";
    /// <summary>" Mason stopped after 32 of 300 characters.", or nothing when it had not begun.</summary>
    public static string StoppedAfter(int done, int all, string what) => done == 0 ? "" : $" Mason stopped after {done} of {all} {what}.";
    public const string Stopped = "Stopped: the user pressed Esc.";
    public const string Busy = "Another session is using the computer.";
    public const string NotRun = "not run (an earlier action failed)";
    public const string PlanOnly = "At Plan, Mason only looks: screenshot, zoom, cursor_position and switch_display. Ask the user to pick a level that can change things.";
    public const string WriteClipboardNeedsFull = "Writing the clipboard needs at least one app allowed at Full.";
    public const string ClipboardDeclined = "The user did not let Mason read the clipboard.";

    // Board A: the ask card.
    public static string AskTitle(string app) => "Let Mason use " + app + "?";
    public static string ViewOnlyLine(string app) => "View only: Mason can see " + app + " but not click or type.";
    public const string ClickOnlyLine = "Click only: Mason can click and scroll here, not type.";
    public const string AllowSession = "Allow for this session", AlwaysAllow = "Always allow", Deny = "Deny";
    public static readonly string[] Choices = [AllowSession, AlwaysAllow, Deny];
    public const string WarnCommands = "Can run commands on your computer.";
    public const string WarnFiles = "Can open, change, or delete any file, and run apps and scripts.";
    public const string WarnSettings = "Can change system settings.";
    public const string ClipboardTitle = "Let Mason read the clipboard?";
    public const string BusyTitle = "Another session is using the computer.";
    public const string Wait = "Wait", TakeOver = "Stop it and continue";

    // Board B: Settings › Computer use.
    public const string Title = "Computer use";
    public const string Switch = "Let Mason use apps on this computer";
    public const string SwitchDetail = "Mason sees the screen and clicks and types in apps you allow. It asks before using each app.";
    public const string AlwaysAllowedHeading = "Always-allowed apps", DeniedHeading = "Denied apps", Remove = "Remove";
    public const string DeniedDetail = "Mason never asks for these.";
    public const string ShowHidden = "Show hidden apps again when Mason finishes";
    public const string ShowHiddenDetail = "Other apps are hidden while Mason works, so it only sees the ones you allowed.";
    public const string WindowsNote = "Windows needs nothing more: Mason uses the apps you allow with your account. Apps that run as administrator are never used.";
    public const string NoApps = "None yet.";

    // Board C: the strip and the CLI status line.
    public static string Strip(string app) => "Mason is using " + app;
    public const string StripStop = "Esc to stop";
    public static string StatusLine(string app) => "● Mason is using " + app + " · Esc to stop";
    public static string Used(string app, int steps) => "Used " + app + " · " + steps + (steps == 1 ? " step" : " steps");

    /// <summary>Tool descriptions (§11.2), one line each.</summary>
    public const string ComputerDescription = "See the screen and use apps the user allowed: click, type, press keys, scroll. Coordinates are pixels of the latest screenshot.";
    public const string FindDescription = "List or find controls of an allowed app, with their centre in screenshot pixels.";
    public const string ActDescription = "Press or set a control from the latest app_find.";
    public const string AccessDescription = "Ask the user to let you use one app. Call it before the first action in an app.";
    /// <summary>§2: the order Claude uses, said once when computer use is on.</summary>
    public const string Order = "Computer use is on. Prefer your own tools and connectors first, then commands, then the browser tools (check_page, browse_page); use computer use (computer, app_find, app_act) only for apps nothing else can reach, after request_app_access.";
}
