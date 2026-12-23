using System.Text.RegularExpressions;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: crash.txt keeps the last ten crashes with date and version.</summary>
static class CrashLogChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "crash-" + Guid.NewGuid().ToString("N")[..8]); var file = Path.Combine(folder, CodeCrashLog.File);
        string[] Heads() => File.ReadAllLines(file).Where(l => l.StartsWith("== ")).ToArray();
        static Exception Thrown(string message) { try { throw new InvalidOperationException(message); } catch (Exception e) { return e; } }
        var day = new DateTimeOffset(2026, 12, 23, 17, 5, 31, TimeSpan.FromHours(1));

        CodeCrashLog.Add(folder, Thrown("the first"), "2.38.2", day);
        check(Heads() is ["== 2026-12-23 17:05:31 · Mason 2.38.2"] && File.ReadAllText(file).Contains("InvalidOperationException: the first") && File.ReadAllText(file).Contains(nameof(Thrown)), "a crash is written with its date, time, Mason's version and where it happened");
        CodeCrashLog.Add(folder, Thrown("the second"), "2.39.0", day.AddDays(1));
        var text = File.ReadAllText(file);
        check(Heads() is ["== 2026-12-24 17:05:31 · Mason 2.39.0", "== 2026-12-23 17:05:31 · Mason 2.38.2"] && text.IndexOf("the second") < text.IndexOf("the first"), "the next one goes above it, and the first stays");
        for (int i = 3; i <= 14; i++) CodeCrashLog.Add(folder, Thrown("number " + i), "2.39.0", day.AddDays(i));
        text = File.ReadAllText(file);
        check(Heads().Length == CodeCrashLog.Kept && text.Contains("number 14") && text.Contains("number 5\r\n") && !text.Contains("number 4\r\n") && !text.Contains("the first"), "ten are kept, the newest first");
        for (int i = 0; i < 40; i++) CodeCrashLog.Add(folder, Thrown("again and again"), "2.39.0", day.AddDays(20).AddSeconds(i));
        text = File.ReadAllText(file);
        check(Heads().Length == 10 && Regex.Matches(text, "again and again").Count == 1 && Heads()[0].Contains("17:06:10") && text.Contains("number 14") && text.Contains("number 6\r\n"), "the same failure many times in a minute counts once");
        CodeCrashLog.Add(folder, Thrown("again and again"), "2.39.0", day.AddDays(21));
        check(Regex.Matches(File.ReadAllText(file), "again and again").Count == 2, "the same failure on another day is another crash");

        File.WriteAllText(file, "System.NullReferenceException: Object reference not set\r\n   at Mason.App.Old()");
        CodeCrashLog.Add(folder, Thrown("newer"), "2.39.0", day); CodeCrashLog.Add(folder, Thrown("newest"), "2.39.0", day.AddHours(2));
        text = File.ReadAllText(file);
        check(Heads().Length == 2 && text.IndexOf("newest") < text.IndexOf("newer") && text.IndexOf("newer") < text.IndexOf("Object reference not set") && text.TrimEnd().EndsWith("at Mason.App.Old()"), "the crash an older Mason wrote stays, last");
        File.WriteAllBytes(file, [0xff, 0x00, 0xfe, 0x80, 0x3d]); CodeCrashLog.Add(folder, Thrown("after a damaged file"), "2.39.0", day);
        check(File.ReadAllText(file).Contains("after a damaged file"), "a damaged file does not stop the next one");
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) CodeCrashLog.Add(folder, Thrown("locked"), "2.39.0", day.AddDays(1));
        CodeCrashLog.Add(Path.Combine(folder, "a:b|c"), Thrown("no such place"), "2.39.0", day);
        check(File.ReadAllText(file).Contains("after a damaged file") && !File.ReadAllText(file).Contains("locked"), "where it can't be written, nothing is thrown and nothing is lost");
        CodeCrashLog.Add(folder, new InvalidOperationException(new string('x', 900_000)), "2.39.0", day.AddDays(1));
        check(new FileInfo(file).Length < 200_000, "one very long error is cut");
    }
}
