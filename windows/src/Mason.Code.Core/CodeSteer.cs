namespace Mason.Code;

/// <summary>run-fixes.md §2: a message sent while a run works shows in the thread at once, with a caption until the
/// model was given it at its next step (the first model call after the current tool or compaction). The same words in
/// the app and the CLI on every platform.</summary>
public static class CodeSteer
{
    public const string Caption = "Mason reads this at its next step";
    /// <summary>The CLI prints a line typed during a run as "› your text", with this dimmed after it.</summary>
    public const string CliNote = "(" + Caption + ")";
    public static string CliLine(string text) => "› " + text.ReplaceLineEndings(" ").Trim();
}
