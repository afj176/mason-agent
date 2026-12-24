using System.Text;
using Mason.Code;
using static ScriptedRun;
using static UndoCommitChecks;

/// <summary>docs/design/thread-first.md §4 on Windows: "Undo this part" leaves the rest of the file as it is, line endings and all, and with
/// the only part it does what "Undo file" does.</summary>
static class UndoPartChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "undo-part-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));

        // Three unchanged lines between two changes make them parts of their own.
        const string both = "one\r\n2\n3\r\n4\nfive\r\nsix\n", bothNow = "ONE\r\n2\n3\r\n4\nFIVE\nsix\n";
        int made = 0;
        foreach (var (what, before, now, part, wanted) in new[]
        {
            ("a file with both kinds of line ending", both, bothNow, 0, "one\r\n2\n3\r\n4\nFIVE\nsix\n"),
            ("the line that comes back has its own ending", both, bothNow, 1, "ONE\r\n2\n3\r\n4\nfive\r\nsix\n"),
            ("in a file that has only one kind now, it takes that", "one\n2\n3\n4\nfive\n", "ONE\r\n2\r\n3\r\n4\r\nFIVE\r\n", 0, "one\r\n2\r\n3\r\n4\r\nFIVE\r\n"),
            ("a last line without an ending", "one\n2\n3\n4\nfive", "ONE\n2\n3\n4\nFIVE\nmore", 1, "ONE\n2\n3\n4\nfive"),
            ("and one before it", "one\n2\n3\n4\nfive", "ONE\n2\n3\n4\nFIVE\nmore", 0, "one\n2\n3\n4\nFIVE\nmore"),
            ("lines that were deleted at the end", "a\n2\n3\n4\nb\nc\n", "A\n2\n3\n4\n", 1, "A\n2\n3\n4\nb\nc\n"),
            ("lines that were deleted after one without an ending", "a\n2\n3\n4\nb\nc\n", "A\n2\n3\n4", 1, "A\n2\n3\n4\nb\nc"),
            ("a CR that stands alone", "a\r\r\nb\n3\n4\n5\nc\n", "a\r\r\nB\n3\n4\n5\nC\n", 0, "a\r\r\nb\n3\n4\n5\nC\n"),
            ("with the only part the whole file goes back", "one\ntwo\n", "ONE\r\ntwo\r\n", 0, "one\ntwo\n"),
            ("also when only its end differs beside that", "one\ntwo", "one\ntwo\nthree\n", 0, "one\ntwo")
        })
        {
            var p = new Project(store, root, "ends-" + ++made, git: false);
            File.WriteAllBytes(p.At("a.txt"), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(now)]);
            p.Session.Changes.Add(new() { Path = "a.txt", Before = before, BeforeBom = true, After = now, AfterHash = CodeProtocol.Hash(File.ReadAllBytes(p.At("a.txt"))) });
            bool only = CodeChangeDecisions.Hunks(p.Session.Changes[0]).Count == 1;
            string said = UndoFile(p, "a.txt", part), found = Encoding.UTF8.GetString(File.ReadAllBytes(p.At("a.txt"))[3..]);
            check(found == wanted && File.ReadAllBytes(p.At("a.txt")) is [0xEF, 0xBB, 0xBF, ..], what + ": " + Line(found) + " · " + said);
            check(Rows(p.Session) == (only ? "a.txt undone" : "a.txt") && (only || p.Session.Changes[0].After == found), what + ": the list follows: " + Rows(p.Session));
        }

        // A file that the run made or deleted is one part.
        foreach (var git in new[] { false, true })
        {
            var p = new Project(store, root, "whole" + (git ? "-git" : ""), git); p.Write("gone.txt", "one\r\ntwo\n"); if (git) p.Commit("start");
            await Do(p, "Change it", Make("new/made.txt", "made\n"), See("gone.txt"), Patch("*** Delete File: gone.txt"));
            string said = UndoFile(p, "new/made.txt", 0);
            check(said == "Removed new/made.txt, which Mason created." && !File.Exists(p.At("new/made.txt")) && Rows(p.Session) == "gone.txt, new/made.txt undone", "the only part of a new file is the file: " + said + " " + Rows(p.Session));
            said = UndoFile(p, "gone.txt", 0);
            check(p.Read("gone.txt") == "one\r\ntwo\n" && Rows(p.Session) == "new/made.txt undone, gone.txt undone", "and that of a deleted one brings it back: " + said + " " + Rows(p.Session));
        }
    }
}
