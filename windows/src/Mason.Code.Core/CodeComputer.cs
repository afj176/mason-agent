using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

/// <summary>§4.2: what the model may do in an app, fixed by the kind of app the operating system records.</summary>
public enum CodeComputerTier { Full, ClickOnly, ViewOnly }

/// <summary>An app on screen: its id and name (§11.1), a process and window, and what Mason may do in it.</summary>
public sealed record CodeComputerTarget(string Id, string Name, int ProcessId, long Window, CodeComputerTier Tier, string? Warning = null, bool Elevated = false, bool Mason = false)
{
    public CodeComputerApp App => new(Id, Name);
}

/// <summary>An accessibility element: its name and role, and whether it is a password box (never typed into).</summary>
public sealed record CodeComputerElement(string Name, string Role, bool Password);

/// <summary>A control app_find returns, with its centre on the screen in physical pixels (null when off screen).</summary>
public sealed record CodeComputerControl(string Id, string Role, string Name, string? Value, bool Press, bool Set, int? X, int? Y, bool Password = false);

/// <summary>Windows that Mason hid; disposing shows them again. <see cref="Show"/> shows the ones of an app allowed later.</summary>
public interface ICodeComputerHidden : IDisposable
{
    void Show(Func<CodeComputerTarget, bool> which);
}

/// <summary>
/// The operating system side of computer use. <see cref="CodeComputerWindows"/> is the real one; checks use a stand-in
/// so the engine's rules (order, refusals, tiers, the patch check, the lock and the asks) are proven without touching the
/// user's desktop.
/// </summary>
public interface ICodeComputerHost
{
    IReadOnlyList<CodeComputerDisplay> Displays();
    /// <summary>The display the session is on: the one with Mason's window, else the primary.</summary>
    int DefaultDisplay();
    /// <summary>The display at physical pixels; windows of apps for which <paramref name="shown"/> is false are covered.</summary>
    CodeComputerCapture Capture(CodeComputerDisplay display, Func<CodeComputerTarget, bool> shown);
    CodeComputerTarget? AppAt(int x, int y);
    CodeComputerTarget? FocusedApp();
    IReadOnlyList<CodeComputerTarget> RunningApps();
    /// <summary>An app that is not running, found by name the way Windows registers apps; null when unknown.</summary>
    CodeComputerTarget? Installed(string name);
    /// <summary>The level and warning of a stored app (Settings, write_clipboard).</summary>
    CodeComputerTarget Describe(CodeComputerApp app);
    Task<CodeComputerTarget?> Launch(CodeComputerTarget installed, CancellationToken ct);
    Task<CodeComputerElement?> ElementAt(int x, int y, CancellationToken ct);
    Task<CodeComputerElement?> FocusedElement(CancellationToken ct);
    Task<IReadOnlyList<CodeComputerControl>> Find(CodeComputerTarget app, string? query, CancellationToken ct);
    Task<string> Act(CodeComputerTarget app, CodeComputerControl control, string operation, string? value, CancellationToken ct);
    CodeComputerInput.VirtualScreen Screen();
    /// <summary>Injects input; false when Windows refused it (a window with higher rights is in front).</summary>
    bool Send(IReadOnlyList<CodeComputerInput.Segment> segments, CancellationToken ct);
    (int X, int Y) Cursor();
    string? ReadClipboard();
    void WriteClipboard(string text);
    ICodeComputerHidden HideOthers(Func<CodeComputerTarget, bool> keep);
    /// <summary>Calls <paramref name="pressed"/> when the user presses Esc anywhere (Mason's own Esc presses are ignored).</summary>
    IDisposable WatchEscape(Action pressed);
}

/// <summary>One action of a computer call as the thread shows it (§11.4) and the model reads it (§11.3).</summary>
public sealed record CodeComputerStep(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("line")] string Line,
    [property: JsonPropertyName("words")] string Words,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("app")] string? App = null,
    [property: JsonPropertyName("shot")] string? Shot = null)
{
    public const string Done = "done", Failed = "failed", NotRun = "not run";
}

/// <summary>What a computer, app_find, app_act or request_app_access call kept for the thread: the app, its steps and the
/// last picture. The activity's result holds it as JSON; the model reads <see cref="ModelText"/>.</summary>
public sealed record CodeComputerResult(
    [property: JsonPropertyName("app")] string? App,
    [property: JsonPropertyName("steps")] CodeComputerStep[] Steps,
    [property: JsonPropertyName("screen")] string? Screen = null,
    [property: JsonPropertyName("shot")] string? Shot = null,
    [property: JsonPropertyName("seen")] string? Seen = null)
{
    public string ModelText() =>
        string.Join("\n", Steps.Select((s, i) => (i + 1) + ". " + s.Line)) + (Screen is { Length: > 0 } screen ? "\n" + screen : "") + (Seen is { Length: > 0 } seen ? "\n" + seen : "");
    public string Json() => JsonSerializer.Serialize(this);
    public static CodeComputerResult? Read(string json)
    {
        if (json.Length == 0 || json[0] != '{') return null;
        try { var r = JsonSerializer.Deserialize<CodeComputerResult>(json); return r?.Steps == null ? null : r; }
        catch (JsonException) { return null; }
    }
    public int Worked => Steps.Count(s => s.State == CodeComputerStep.Done);
    public int FailedCount => Steps.Count(s => s.State == CodeComputerStep.Failed);
}

/// <summary>One action of computer {actions:[…]} as the model sent it (§11.2).</summary>
public sealed record CodeComputerAction(string Action, int[]? Coordinate, int[]? StartCoordinate, int[]? Region, string? Modifiers, string? ScrollDirection,
    int? ScrollAmount, string? Text, int? Repeat, double? Duration, int? Display, string? Target);

/// <summary>Reading, checking and wording computer actions: the same rules on every platform (§1, §11).</summary>
public static class CodeComputer
{
    public const string Tool = "computer", FindTool = "app_find", ActTool = "app_act", AccessTool = "request_app_access";
    public static readonly string[] Tools = [Tool, FindTool, ActTool, AccessTool];
    public static bool IsTool(string name) => name is Tool or FindTool or ActTool or AccessTool;

    public static readonly string[] Actions = ["screenshot", "zoom", "left_click", "right_click", "middle_click", "double_click", "triple_click", "left_click_drag",
        "mouse_move", "left_mouse_down", "left_mouse_up", "scroll", "type", "key", "hold_key", "wait", "cursor_position", "switch_display", "read_clipboard", "write_clipboard"];
    /// <summary>§1: at Plan the model can look but not act.</summary>
    public static readonly HashSet<string> PlanActions = ["screenshot", "zoom", "cursor_position", "switch_display"];
    public static readonly HashSet<string> Clicks = ["left_click", "right_click", "middle_click", "double_click", "triple_click"];
    /// <summary>Actions that need a point: clicks, drags, moves and scrolls are checked against the app under it.</summary>
    public static bool Pointer(string action) => Clicks.Contains(action) || action is "left_click_drag" or "mouse_move" or "left_mouse_down" or "left_mouse_up" or "scroll";
    public static bool Keyboard(string action) => action is "type" or "key" or "hold_key";
    static readonly string[] Fields = ["action", "coordinate", "start_coordinate", "region", "modifiers", "scroll_direction", "scroll_amount", "text", "repeat", "duration", "display", "target"];

    /// <summary>The JSON schema of computer {actions} (§11.2).</summary>
    public static object Schema()
    {
        object point = new { type = "array", items = new { type = "integer" }, minItems = 2, maxItems = 2 };
        var action = new Dictionary<string, object>
        {
            ["action"] = new { type = "string", @enum = Actions },
            ["coordinate"] = point, ["start_coordinate"] = point,
            ["region"] = new { type = "array", items = new { type = "integer" }, minItems = 4, maxItems = 4 },
            ["modifiers"] = new { type = "string" },
            ["scroll_direction"] = new { type = "string", @enum = new[] { "up", "down", "left", "right" } },
            ["scroll_amount"] = new { type = "integer", minimum = 1, maximum = 20 },
            ["text"] = new { type = "string" },
            ["repeat"] = new { type = "integer", minimum = 1, maximum = 100 },
            ["duration"] = new { type = "number", minimum = 0, maximum = 10 },
            ["display"] = new { type = "integer" },
            ["target"] = new { type = "string" },
        };
        return new
        {
            type = "object", additionalProperties = false, required = new[] { "actions" },
            properties = new Dictionary<string, object>
            {
                ["actions"] = new { type = "array", minItems = 1, maxItems = 16, items = new { type = "object", additionalProperties = false, required = new[] { "action" }, properties = action } }
            }
        };
    }

    /// <summary>Reads computer {actions}: 1–16 actions with known names and fields of the right types. A malformed call is
    /// refused whole; a missing field for one action makes only that action fail when it is reached.</summary>
    public static CodeComputerAction[] Parse(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("actions", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("computer takes {\"actions\": [ {\"action\": \"screenshot\"}, … ]}.");
        foreach (var key in arguments.EnumerateObject()) if (key.Name != "actions") throw new ArgumentException("computer takes only actions; " + key.Name + " is not a field.");
        int count = list.GetArrayLength();
        if (count is < 1 or > 16) throw new ArgumentException("Give 1 to 16 actions in one computer call.");
        var parsed = new List<CodeComputerAction>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each action is an object such as {\"action\": \"left_click\", \"coordinate\": [400, 300]}.");
            foreach (var field in item.EnumerateObject()) if (!Fields.Contains(field.Name)) throw new ArgumentException(field.Name + " is not a field of a computer action.");
            var name = item.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : throw new ArgumentException("Each action needs an action name.");
            if (!Actions.Contains(name)) throw new ArgumentException("Unknown action \"" + name + "\". Use one of: " + string.Join(", ", Actions) + ".");
            int[]? Ints(string key, int length)
            {
                if (!item.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != length || v.EnumerateArray().Any(n => n.ValueKind != JsonValueKind.Number))
                    throw new ArgumentException(key + " is " + length + " whole numbers, such as " + (length == 2 ? "[400, 300]" : "[0, 0, 640, 400]") + ".");
                return v.EnumerateArray().Select(n => (int)Math.Round(n.GetDouble())).ToArray();
            }
            string? Str(string key) => item.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null
                ? v.ValueKind == JsonValueKind.String ? v.GetString() : throw new ArgumentException(key + " must be text.") : null;
            int? Int(string key, int min, int max)
            {
                if (!item.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.Number) throw new ArgumentException(key + " must be a number.");
                var n = (int)Math.Round(v.GetDouble());
                if (n < min || n > max) throw new ArgumentException(key + " is " + min + " to " + max + ".");
                return n;
            }
            double? Seconds()
            {
                if (!item.TryGetProperty("duration", out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind != JsonValueKind.Number || v.GetDouble() is < 0 or > 10) throw new ArgumentException("duration is 0 to 10 seconds.");
                return v.GetDouble();
            }
            var direction = Str("scroll_direction");
            if (direction != null && direction is not ("up" or "down" or "left" or "right")) throw new ArgumentException("scroll_direction is up, down, left or right.");
            parsed.Add(new(name, Ints("coordinate", 2), Ints("start_coordinate", 2), Ints("region", 4), Str("modifiers"), direction, Int("scroll_amount", 1, 20),
                Str("text"), Int("repeat", 1, 100), Seconds(), Int("display", 0, 64), Str("target")));
        }
        return [.. parsed];
    }

    /// <summary>What a step line says in the model's result: the action and its point or key, and the app.</summary>
    public static string Line(CodeComputerAction a, string? app, string state, string? why = null)
    {
        string point(int[]? p) => p is { Length: 2 } ? $" ({p[0]}, {p[1]})" : "";
        string what = a.Action switch
        {
            "left_click_drag" => a.Action + point(a.StartCoordinate) + " →" + point(a.Coordinate),
            "scroll" => a.Action + " " + (a.ScrollDirection ?? "") + " " + (a.ScrollAmount ?? 3) + point(a.Coordinate),
            "key" or "hold_key" => a.Action + " " + (a.Text ?? ""),
            "wait" => a.Action + " " + (a.Duration ?? 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s",
            "zoom" when a.Region is { Length: 4 } r => $"zoom ({r[0]}, {r[1]}, {r[2]}, {r[3]})",
            "switch_display" => a.Action + " " + a.Display,
            _ => a.Action + point(a.Coordinate)
        };
        if (a.Coordinate == null && a.Target is { Length: > 0 } target && Pointer(a.Action)) what += " \"" + target + "\"";
        return what.TrimEnd() + (app is { Length: > 0 } && a.Action is not ("screenshot" or "zoom" or "wait" or "cursor_position" or "switch_display") ? " in " + app : "") + ": " + state + (why is { Length: > 0 } ? (state == CodeComputerStep.Failed ? " — " : " — ") + why : "");
    }

    /// <summary>The thread's words for a step that ran (§11.4).</summary>
    public static string Words(CodeComputerAction a, string? app, string? control, (int X, int Y)? at)
    {
        string where = control is { Length: > 0 } name ? name : at is { } p ? $"at ({p.X}, {p.Y})" : a.Coordinate is { Length: 2 } c ? $"at ({c[0]}, {c[1]})" : a.Target ?? "";
        return a.Action switch
        {
            "screenshot" => "Took a screenshot",
            "zoom" => "Zoomed in",
            "left_click" => "Clicked " + where,
            "right_click" => "Right-clicked " + where,
            "middle_click" => "Middle-clicked " + where,
            "double_click" => "Double-clicked " + where,
            "triple_click" => "Triple-clicked " + where,
            "left_click_drag" or "left_mouse_down" or "left_mouse_up" => "Dragged on " + (app ?? "the screen"),
            "mouse_move" => "Moved the pointer " + where,
            "scroll" => "Scrolled " + (a.ScrollDirection ?? "down"),
            "type" => "Typed " + Cut(a.Text ?? "", 40),
            "key" => "Pressed " + CodeComputerInput.Words(a.Text ?? ""),
            "hold_key" => "Held " + CodeComputerInput.Words(a.Text ?? ""),
            "wait" => "Waited " + (a.Duration ?? 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s",
            "cursor_position" => "Found the pointer",
            "switch_display" => "Switched to display " + a.Display,
            "read_clipboard" => "Read the clipboard",
            "write_clipboard" => "Copied text to the clipboard",
            _ => a.Action.Replace('_', ' ')
        };
    }

    public static string Cut(string text, int length)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= length ? flat : flat[..(length - 1)] + "…";
    }

    /// <summary>§4.2: can this tier take this action?</summary>
    public static bool TierAllows(CodeComputerTier tier, CodeComputerAction a) => tier switch
    {
        CodeComputerTier.Full => true,
        CodeComputerTier.ViewOnly => false,
        // Click only: click and scroll; no typing, keys, right-click, drag, modifier clicks or menus.
        _ => a.Action is "left_click" or "double_click" or "triple_click" or "scroll" or "mouse_move" && string.IsNullOrWhiteSpace(a.Modifiers)
    };

    public static string TierRefusal(CodeComputerTier tier, string app) => tier == CodeComputerTier.ViewOnly ? CodeComputerText.ViewOnly(app) : CodeComputerText.ClickOnly(app);

    /// <summary>The ask card's limit line (§11.4), or null for Full.</summary>
    public static string? LimitLine(CodeComputerTier tier, string app) => tier switch
    {
        CodeComputerTier.ViewOnly => CodeComputerText.ViewOnlyLine(app),
        CodeComputerTier.ClickOnly => CodeComputerText.ClickOnlyLine,
        _ => null
    };

    /// <summary>Finds an app by the name the model gave: exact name, then the program's file name, then a name that contains it.</summary>
    public static CodeComputerTarget? Match(IEnumerable<CodeComputerTarget> apps, string name)
    {
        var list = apps.Where(a => !a.Mason).ToArray();
        name = name.Trim();
        bool File(CodeComputerTarget a) => Path.GetFileNameWithoutExtension(a.Id).Equals(name, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(a.Id).Equals(name, StringComparison.OrdinalIgnoreCase);
        return list.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(File)
            ?? list.FirstOrDefault(a => a.Id.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? (name.Length >= 3 ? list.FirstOrDefault(a => a.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) : null);
    }

    /// <summary>Whether a session may use an app: allowed this session or always, and not denied.</summary>
    public static bool Allowed(Guid session, CodeComputerSettings settings, string id) =>
        !settings.IsDenied(id) && (CodeComputerAllows.Allowed(session, id) || settings.IsAlwaysAllowed(id));

    /// <summary>The thread step for a run of computer calls: "Used Paint · 4 steps" (§11.4).</summary>
    public static (string App, int Steps, int Failed) Summary(IEnumerable<CodeActivity> calls)
    {
        string app = ""; int steps = 0, failed = 0;
        foreach (var call in calls)
        {
            var result = CodeComputerResult.Read(call.Result);
            if (result == null) { if (call.State is "Completed" or "Failed" or "Denied") { steps++; if (call.State != "Completed") failed++; } continue; }
            if (result.App is { Length: > 0 } named) app = named;
            // Board C: the lines are the actions; an app allowed is not a step (a refused one is).
            steps += result.Steps.Count(s => s.State != CodeComputerStep.NotRun && !(s.Action == AccessTool && s.State == CodeComputerStep.Done));
            failed += result.FailedCount;
        }
        return (app.Length == 0 ? "the computer" : app, steps, failed);
    }

    /// <summary>§8: each action counts toward the model's Computer use job (worked, failed).</summary>
    public static (int Worked, int Failed) Count(CodeActivity activity)
    {
        if (CodeComputerResult.Read(activity.Result) is { } result) return (result.Worked, result.FailedCount);
        return activity.State switch { "Completed" => (1, 0), "Failed" or "Denied" => (0, 1), _ => (0, 0) };
    }

    // ---- per-session state, memory only -------------------------------------------------------------------------

    internal sealed class State
    {
        public CodeComputerFrame? Frame;
        public int? Display;
        public readonly Dictionary<string, (CodeComputerTarget App, CodeComputerControl Control)> Controls = new(StringComparer.Ordinal);
        public ICodeComputerHidden? Hidden;
        public IDisposable? Escape;
        public CancellationTokenSource? Running;
        public volatile bool Escaped;
        public bool Locked;
        public int Shots;
        public string? Using;
    }
    static readonly ConcurrentDictionary<Guid, State> states = new();
    internal static State For(Guid session) => states.GetOrAdd(session, _ => new());

    /// <summary>Raised when a session starts using an app (the strip and the CLI status line) and with null when it stops.</summary>
    public static event Action<Guid, string?>? Using;
    internal static void RaiseUsing(Guid session, string? app) => Using?.Invoke(session, app);

    /// <summary>The app the session is using now, or null.</summary>
    public static string? Current(Guid session) => states.TryGetValue(session, out var s) ? s.Using : null;

    /// <summary>The strip's Esc and the CLI: stops the session's computer use as if Esc were pressed.</summary>
    public static void Stop(Guid session)
    {
        if (!states.TryGetValue(session, out var s)) return;
        s.Escaped = true;
        try { s.Running?.Cancel(); } catch (ObjectDisposedException) { }
    }
}
