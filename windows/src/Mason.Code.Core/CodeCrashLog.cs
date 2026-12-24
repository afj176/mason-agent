using System.Globalization;
using System.Text;

namespace Mason.Code;

/// <summary>crash.txt in Mason's folder: the last ten crashes, newest first, each with its date, time and Mason's version
/// (docs/design/review-fixes.md §25).</summary>
public static class CodeCrashLog
{
    public const string File = "crash.txt";
    public const int Kept = 10;
    const int Longest = 64_000;
    const string Mark = "== ", When = "yyyy-MM-dd HH:mm:ss";

    /// <summary>Adds a crash at the top. It never throws: it is called while the program is falling over.</summary>
    public static void Add(string root, Exception error, string version, DateTimeOffset? at = null)
    {
        try
        {
            Directory.CreateDirectory(root); var path = Path.Combine(root, File);
            string text = error.ToString().ReplaceLineEndings().Trim(); if (text.Length > Longest) text = text[..Longest] + " …";
            var now = (at ?? DateTimeOffset.Now).DateTime; string old = "";
            try { old = System.IO.File.ReadAllText(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            var entries = Entries(old);
            // The same failure again and again, from a timer for example, must not push the others out.
            if (entries.Count > 0 && entries[0] is { At: { } last } newest && newest.Text == text && (now - last).Duration() < TimeSpan.FromMinutes(1)) entries.RemoveAt(0);
            var all = new StringBuilder();
            foreach (var entry in entries.Prepend((now, version, text)).Take(Kept))
            {
                if (entry.At is { } then) all.Append(Mark).Append(then.ToString(When, CultureInfo.InvariantCulture)).Append(" · Mason ").AppendLine(entry.Version);
                all.AppendLine(entry.Text).AppendLine();
            }
            System.IO.File.WriteAllText(path, all.ToString());
        }
        catch (Exception) { }
    }

    /// <summary>The crashes in the file. One without a date is what an older Mason wrote: a file with nothing else in it.</summary>
    static List<(DateTime? At, string Version, string Text)> Entries(string file)
    {
        List<(DateTime?, string, string)> entries = []; DateTime? at = null; string version = ""; var text = new StringBuilder();
        void End() { var said = text.ToString().Trim(); if (said.Length > 0) entries.Add((at, version, said)); text.Clear(); }
        foreach (var line in file.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith(Mark, StringComparison.Ordinal) && line.IndexOf(" · Mason ", StringComparison.Ordinal) is > 0 and var middle
                && DateTime.TryParseExact(line[Mark.Length..middle], When, CultureInfo.InvariantCulture, DateTimeStyles.None, out var then))
            { End(); at = then; version = line[(middle + " · Mason ".Length)..]; }
            else text.AppendLine(line);
        }
        End(); return entries;
    }
}
