using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// The agent loop's setting (docs/design/agent-loop.md §8), kept for every project in loop.json under the settings
/// root: a time limit for one request (none by default; time waiting for the user never counts). The names and words
/// match macOS and Linux.
/// </summary>
public sealed record CodeLoopSettings(int TimeLimitMinutes)
{
    /// <summary>The longest time limit a user may set, in minutes.</summary>
    public const int MaxMinutes = 1440;

    /// <summary>The time limit, or null for none.</summary>
    public TimeSpan? TimeLimit => TimeLimitMinutes > 0 ? TimeSpan.FromMinutes(Math.Min(MaxMinutes, TimeLimitMinutes)) : null;

    static string File_(string root) => Path.Combine(root, "loop.json");

    public static CodeLoopSettings Read(string? root)
    {
        if (root == null) return new(0);
        try
        {
            var path = File_(root);
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return new(0);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            int minutes = json.RootElement.TryGetProperty("timeLimitMinutes", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var n) && n > 0 ? Math.Min(MaxMinutes, n) : 0;
            return new(minutes);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { return new(0); }
    }

    public static void Write(string root, CodeLoopSettings settings)
    {
        if (settings.TimeLimitMinutes is < 0 or > MaxMinutes) throw new ArgumentException($"Use a time limit from 1 to {MaxMinutes} minutes, or none.");
        Directory.CreateDirectory(root);
        var path = File_(root);
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new { timeLimitMinutes = settings.TimeLimitMinutes }));
        File.Move(temp, path, true);
    }

    /// <summary>The words for a time limit, for Settings and the CLI.</summary>
    public static string Words(TimeSpan? limit)
    {
        if (limit is not { } given) return "No time limit";
        int minutes = (int)Math.Round(given.TotalMinutes);
        return minutes % 60 == 0 && minutes >= 60 ? $"A request pauses after {minutes / 60} h" : $"A request pauses after {minutes} min";
    }

    /// <summary>/timelimit in the CLI: no word shows it; MINUTES (1–1440) or off sets it.</summary>
    public static string TimeCommand(string rest, string root)
    {
        var word = rest.Trim().ToLowerInvariant();
        var saved = Read(root);
        if (word.Length > 0)
        {
            if (word is "off" or "none" or "0") saved = saved with { TimeLimitMinutes = 0 };
            else if (int.TryParse(word, out int minutes) && minutes is >= 1 and <= MaxMinutes) saved = saved with { TimeLimitMinutes = minutes };
            else throw new ArgumentException($"Use /timelimit with minutes from 1 to {MaxMinutes}, or off.");
            Write(root, saved);
        }
        return "Time limit: " + (saved.TimeLimitMinutes > 0 ? saved.TimeLimitMinutes + " minutes per request" : "none") + " · time waiting for you never counts · /timelimit MINUTES|off";
    }
}
