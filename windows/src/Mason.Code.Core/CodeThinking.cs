namespace Mason.Code;

/// <summary>How much the model thinks (docs/design/models-page.md, Thinking): a choice on the message box, kept with the
/// session. It never reloads the model.</summary>
public static class CodeThinking
{
    public const string Auto = "auto";
    public static readonly string[] Choices = [Auto, "off", "low", "medium", "high"];

    /// <summary>Reads a saved or typed value; older sessions hold "default" (now auto), "on" and "max" (now high).</summary>
    public static string Normalize(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "off" or "none" => "off", "low" => "low", "medium" => "medium", "high" or "max" => "high", _ => Auto
    };
    /// <summary>Whether a person typed one of the choices ("default" still works by habit).</summary>
    public static bool Valid(string value) => Choices.Contains(value.Trim().ToLowerInvariant()) || value.Trim().Equals("default", StringComparison.OrdinalIgnoreCase);

    public static string Label(string choice) => Normalize(choice) switch { "off" => "Off", "low" => "Low", "medium" => "Medium", "high" => "High", _ => "Auto" };
    public static string Hint(string choice, bool code) => Normalize(choice) switch
    {
        "off" => "Answers straight away", "low" => "A short think first", "medium" => "More care, a bit slower", "high" => "Most care, slowest",
        _ => code ? "Thinks to plan, skips it on small steps" : "Lets the model decide"
    };

    /// <summary>What one coding request sends on every step. Auto lets the model think at Plan and answers straight away
    /// while building. It is decided once per request, so the steps of a request share the server's prompt cache.</summary>
    public static string ForCode(string choice, bool planning) => Normalize(choice) is var c && c != Auto ? c : planning ? "default" : "off";
    public static string ForCode(CodeSession session) => ForCode(session.Reasoning, session.Mode != "build" || session.Permission == CodePermission.ReadOnly);
    /// <summary>What one chat message sends: auto leaves it to the model.</summary>
    public static string ForChat(string choice) => Normalize(choice) is var c && c != Auto ? c : "default";
}
