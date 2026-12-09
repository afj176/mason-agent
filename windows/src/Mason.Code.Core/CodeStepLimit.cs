namespace Mason.Code;

/// <summary>The step limit a request runs with (docs/design/harness-speed.md §8): 200 unless the user chose 1–500 in
/// Settings › General or with the CLI's /steps. Shared by the desktop app and the CLI through step-limit.txt in the data
/// folder; each run copies it into <see cref="CodeSession.ActionLimit"/>. Helpers keep their own 16.</summary>
public static class CodeStepLimit
{
    public const int Min = 1, Max = CodeSession.MaxActionLimit, Default = CodeSession.DefaultActionLimit;
    public const string FileName = "step-limit.txt";
    /// <summary>The line under the setting in the app.</summary>
    public const string Note = "Model steps one request may take before Mason pauses it (1–500). Continue on the pause card resumes it with a fresh budget. Helpers keep 16 steps.";

    /// <summary>The saved limit, or 200 when none was chosen or the file cannot be read.</summary>
    public static int Saved(string dataHome)
    {
        try
        {
            var path = Path.Combine(dataHome, FileName);
            return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var steps) && steps is >= Min and <= Max ? steps : Default;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return Default; }
    }

    /// <summary>Saves a limit from 1 to 500; 200 removes the file so the default can move with Mason.</summary>
    public static int Save(string dataHome, int steps)
    {
        if (steps is < Min or > Max) throw new ArgumentOutOfRangeException(nameof(steps), $"Choose a step limit from {Min} to {Max}.");
        var path = Path.Combine(dataHome, FileName);
        if (steps == Default) { if (File.Exists(path)) File.Delete(path); return steps; }
        Directory.CreateDirectory(dataHome);
        var temp = path + ".tmp";
        File.WriteAllText(temp, steps.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temp, path, true);
        return steps;
    }

    /// <summary>Parses the CLI's /steps argument: a whole number from 1 to 500, or null.</summary>
    public static int? Parse(string text) =>
        int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var steps) && steps is >= Min and <= Max ? steps : null;
}
