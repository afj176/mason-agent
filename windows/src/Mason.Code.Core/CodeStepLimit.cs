namespace Mason.Code;

/// <summary>The step limit (docs/design/harness-like-codex-claude.md §1). Attended runs (the app and interactive mason)
/// have no limit unless the user sets one from 1 to 500 in Settings › General or with the CLI's /steps. Unattended runs
/// (background agents, helpers, mason exec) stop at a 200-step backstop, or at the user's limit when one is set, or at
/// exec's --max-steps. Shared by the desktop app and the CLI through step-limit.txt in the data folder.</summary>
public static class CodeStepLimit
{
    public const int Min = 1, Max = CodeSession.MaxActionLimit, Backstop = CodeSession.DefaultActionLimit;
    public const string FileName = "step-limit.txt";
    /// <summary>The words for no limit, in Settings and the CLI.</summary>
    public const string NoLimit = "No limit";
    /// <summary>The line under the setting in the app.</summary>
    public const string Note = "No limit by default: a request runs until it is done or you stop it. Set a number from 1 to 500 to pause each request after that many steps; Continue on the pause card goes on. Background agents, helpers and mason exec stop at 200 steps unless you set a limit here.";
    /// <summary>What a saved file adds after a number the user chose, so a chosen 200 is told apart from the old default.</summary>
    const string Chosen = "chosen";

    /// <summary>The limit the user chose, or null for no limit. A file that holds exactly "200" was written for the old
    /// default, which the user never chose, so it reads as no limit.</summary>
    public static int? Saved(string dataHome)
    {
        try
        {
            var path = Path.Combine(dataHome, FileName);
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            if (text == Backstop.ToString(System.Globalization.CultureInfo.InvariantCulture)) return null;
            if (text.EndsWith(Chosen, StringComparison.Ordinal)) text = text[..^Chosen.Length].Trim();
            return Parse(text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The limit a run gets: the user's limit, else none when someone is watching and the 200-step backstop when
    /// nobody is.</summary>
    public static int? ForRun(string dataHome, bool unattended) => Saved(dataHome) ?? (unattended ? Backstop : null);

    /// <summary>Saves a limit from 1 to 500, or null for no limit (the file is removed).</summary>
    public static int? Save(string dataHome, int? steps)
    {
        var path = Path.Combine(dataHome, FileName);
        if (steps is not { } chosen) { if (File.Exists(path)) File.Delete(path); return null; }
        if (chosen is < Min or > Max) throw new ArgumentOutOfRangeException(nameof(steps), $"Choose a step limit from {Min} to {Max}, or no limit.");
        Directory.CreateDirectory(dataHome);
        var temp = path + ".tmp";
        File.WriteAllText(temp, chosen.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + Chosen);
        File.Move(temp, path, true);
        return chosen;
    }

    /// <summary>Parses the CLI's /steps argument or --max-steps: a whole number from 1 to 500, or null.</summary>
    public static int? Parse(string text) =>
        int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var steps) && steps is >= Min and <= Max ? steps : null;

    /// <summary>What /steps prints: "Step limit: none" or "Step limit: N".</summary>
    public static string Words(int? steps) => "Step limit: " + (steps is { } n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none");

    /// <summary>§1: the line that ends each step's context when a limit applies, with the 90% sentence once 90% of a limit
    /// is used; null when no limit is set, so the model sees nothing.</summary>
    public static string? LimitsLine(int step, int? steps, TimeSpan worked, TimeSpan? time)
    {
        if (steps == null && time == null) return null;
        var parts = new List<string>();
        bool close = false;
        if (steps is { } most) { parts.Add($"step {step} of {most}"); close |= step >= most * 0.9; }
        if (time is { } limit)
        {
            bool minutes = limit.TotalMinutes >= 1;
            int used = Math.Max(0, (int)Math.Floor(minutes ? worked.TotalMinutes : worked.TotalSeconds)), of = (int)Math.Round(minutes ? limit.TotalMinutes : limit.TotalSeconds);
            parts.Add($"{used} of {of} {(minutes ? "minutes" : "seconds")}");
            close |= worked.Ticks >= limit.Ticks * 0.9;
        }
        var line = "Limits: " + string.Join(" · ", parts) + ".";
        return close ? line + " " + CloseToLimit : line;
    }
    public const string CloseToLimit = "Close to the limit: finish the current part and summarise what is left.";
}
