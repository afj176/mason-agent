using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedRun;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §2 on Windows: the design files the user changes in the Design tab or with /design. When one of them can't
/// be read, all files of that change stay as they are and nothing is recorded. One that is changed keeps its byte order mark and the way its
/// lines end, and "Undo file" brings back exactly what it held.</summary>
static class DesignFileChecks
{
    const string Page = "design/home.html", Variant = "design/home.v2.html", Other = "design/home.v3.html", Rules = "design/DESIGN.md", Tokens = "design/tokens.css";
    static readonly string[] Design = [Page, Variant, Other, Rules, Tokens];
    static readonly DesignKnob Gap = new("Gap", "--gap", "8px", "number", 0, 40, "frame", Page), Accent = new("Accent", "--accent", "#2563eb", "color", null, null, "tokens", Tokens);
    static readonly byte[] Mark = [0xEF, 0xBB, 0xBF];

    static string Text(string path) => path switch
    {
        Page => "<style>\n:root { --gap: 8px; }\n</style>\n<h1>Hi</h1>\n<p>Welcome</p>\n",
        Variant => "<h1>Hi there</h1>\n<p>Second</p>\n",
        Other => "<h1>Hello</h1>\n<p>Third</p>\n",
        Rules => "# Shop\n\nCalm.\n",
        _ => ":root {\n  --accent: #2563eb;\n}\n"
    };

    /// <summary>What the user can do, with the files each of them changes.</summary>
    static (string Name, string[] Files, Action<Project> Act)[] Everything(CodeStore store) =>
    [
        ("Restore", [Page], p => CodeDesign.Restore(store, p.Session, Page, DesignVersions.List(p.Root, Page)[0])),
        ("Keep this one", [Page, Variant, Other], p => CodeDesign.KeepVariant(store, p.Session, Variant)),
        ("Done in the review", [Rules, Tokens], p => DesignProposal.Load(p.Root)!.Finish(store, p.Session)),
        ("Keep on two knobs", [Page, Tokens], p => CodeDesign.KeepKnobs(store, p.Session, [(Gap, "9px"), (Accent, "#112233")])),
        ("Keep on Look", [Tokens], p => CodeDesign.KeepLook(store, p.Session, Tokens, [("--accent", "#112233")])),
        ("Use 72 px", [Page, Variant], p => CodeDesign.Change(store, p.Session, [Variant, Page], (_, text) => DesignMatch.UseTitle(text, "--big"), _ => "Matched the title size")),
        ("Edit text", [Page], p => CodeDesign.EditText(store, p.Session, Page, "Welcome", "Come in\nand look")),
        ("Link to…", [Page], p => CodeDesign.Change(store, p.Session, [Page], (_, text) => DesignAdjust.LinkTo(text, "h1", 0, "shop.html"), _ => "Linked h1 to shop.html")),
        ("Apply myself", [Page, Variant], p => CodeDesign.Change(store, p.Session, [Variant, Page], (page, text) => DesignAdjust.ApplyMyself(text, [new(page, "h1", "Hi", "h1", 0, "color", "#000", "#333")]), _ => "You adjusted h1"))
    ];

    static SortedDictionary<string, string> Bytes(Project p, bool all = false) => new(Directory.EnumerateFiles(p.Root, "*", SearchOption.AllDirectories)
        .Select(path => (Name: Path.GetRelativePath(p.Root, path).Replace('\\', '/'), Path: path)).Where(f => all || f.Name.StartsWith("design/", StringComparison.Ordinal))
        .ToDictionary(f => f.Name, f => Convert.ToHexString(File.ReadAllBytes(f.Path))), StringComparer.Ordinal);
    static string Differ(SortedDictionary<string, string> a, SortedDictionary<string, string> b) => string.Join(", ", a.Keys.Union(b.Keys).Where(k => a.GetValueOrDefault(k) != b.GetValueOrDefault(k)));
    static string Noted(CodeSession s) => JsonSerializer.Serialize(new { s.Changes, s.Turns, s.Activities, s.DesignNotes });
    static string Try(Project p, Action<Project> act)
    {
        try { act(p); return "done"; }
        // The Design tab and the terminal say what an error of this kind says.
        catch (IOException e) { return e.Message; }
        catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
    }

    public static void Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "design-files-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        int made = 0;
        Project Made(Func<string, byte[]>? bytes = null)
        {
            var p = new Project(store, root, "p" + ++made, git: false);
            Directory.CreateDirectory(p.At("design"));
            foreach (var path in Design) File.WriteAllBytes(p.At(path), bytes?.Invoke(path) ?? Encoding.UTF8.GetBytes(Text(path)));
            p.Write(".mason/design-proposal/tokens.css", ":root {\n  --accent: #112233;\n}\n"); p.Write(".mason/design-proposal/DESIGN.md", "# Shop\n\n## Components\n\n- Button: accent fill\n");
            DesignVersions.Save(p.Root, Page, "<h1>Old</h1>\n<p>Before</p>\n", "mason", "Draw it");
            return p;
        }
        void Refused(string what, string says, Project p, Action<Project> act, Func<IDisposable>? open = null)
        {
            var files = Bytes(p, all: true); string noted = Noted(p.Session), said; using (open?.Invoke()) said = Try(p, act);
            string changed = Differ(files, Bytes(p, all: true));
            check(said == says && changed == "" && Noted(p.Session) == noted, what + ": " + said + (changed == "" ? "" : " · changed: " + changed) + (Noted(p.Session) == noted ? "" : " · recorded: " + Rows(p.Session)));
        }

        // One file that can't be read, and nothing is written.
        foreach (var (why, more) in new[] { ("is not UTF-8 text.", new byte[] { 0xFC }), ("is larger than 2 MiB.", Encoding.ASCII.GetBytes(new string(' ', CodeWorkspace.FileLimit))) })
            foreach (var (name, files, act) in Everything(store))
                foreach (var unread in files)
                    Refused(name + ", " + unread + " " + why, unread + " " + why, Made(path => [.. Encoding.UTF8.GetBytes(Text(path)), .. path == unread ? more : []]), act);

        // With a byte order mark and Windows line endings, or without: what is written keeps them, and Undo file goes back to the same bytes.
        foreach (var (kind, bytes) in new (string, Func<string, byte[]>)[]
        {
            ("Windows line endings and a byte order mark", path => [.. Mark, .. Encoding.UTF8.GetBytes(Text(path).Replace("\n", "\r\n"))]),
            ("line feeds only", path => Encoding.UTF8.GetBytes(Text(path))),
            ("a mark in the variants only", path => [.. path is Variant or Other ? Mark : [], .. Encoding.UTF8.GetBytes(Text(path))]),
            ("a mark in the page only", path => [.. path is Page ? Mark : [], .. Encoding.UTF8.GetBytes(Text(path))])
        })
            foreach (var (name, files, act) in Everything(store))
            {
                var p = Made(bytes); var before = Bytes(p); string said = Try(p, act);
                var after = Bytes(p); bool windows = kind.StartsWith("Windows");
                // In place of the page there is the variant now, as it was.
                var wrong = name == "Keep this one" ? (after[Page] == before[Variant] && after["design/old/home.html"] == before[Page] && after["design/old/home.v3.html"] == before[Other] && after.Count == 5 ? [] : new[] { Page })
                    : files.Where(f => after[f] == before[f] || after[f].StartsWith("EFBBBF") != before[f].StartsWith("EFBBBF") || Encoding.UTF8.GetString(Convert.FromHexString(after[f])) is var now && (windows ? now.Replace("\r\n", "").Contains('\n') : now.Contains('\r'))).ToArray();
                check(said == "done" && wrong.Length == 0, name + ", " + kind + ": every file is changed and stays of its kind: " + said + " " + string.Join(", ", wrong));
                string rows = Rows(p.Session), undone = string.Join(" ", CodeChangeDecisions.Listed(p.Session).Select(c => c.Path).ToArray().Select(path => UndoFile(p, path)).Distinct());
                check(Differ(before, Bytes(p)) == "", name + ", " + kind + ": Undo file brings back every byte: " + rows + " · " + undone + " · differ: " + Differ(before, Bytes(p)));
            }

        {
            var p = Made(path => Encoding.UTF8.GetBytes(path == Page ? "<h1>Hi</h1>\r\n<p>Welcome</p>\n<p>Bye</p>\r\n" : Text(path)));
            check(CodeDesign.EditText(store, p.Session, Page, "Welcome", "Come in") && p.Read(Page) == "<h1>Hi</h1>\r\n<p>Come in</p>\n<p>Bye</p>\r\n", "lines that end in different ways each keep their end: " + Line(p.Read(Page)));
            p = Made(path => Encoding.UTF8.GetBytes(path == Page ? "<p>Hi</p><p>Hi</p>" : Text(path)));
            Refused("text that is there twice is not changed", "done", p, p => check(!CodeDesign.EditText(store, p.Session, Page, "Hi", "Hello"), "and the tab is told so"));
        }

        {
            // A file that can be read and not written.
            var p = Made(); File.SetAttributes(p.At(Tokens), FileAttributes.ReadOnly);
            Refused("knobs, one of them in a file that is read-only", Tokens + " could not be written: it is marked read-only.", p, p => CodeDesign.KeepKnobs(store, p.Session, [(Gap, "9px"), (Accent, "#112233")]));
            Refused("the review, with a read-only file", Tokens + " could not be written: it is marked read-only.", p, p => DesignProposal.Load(p.Root)!.Finish(store, p.Session));
            File.SetAttributes(p.At(Tokens), FileAttributes.Normal);
            foreach (var (share, done) in new[] { (FileShare.None, "read"), (FileShare.Read, "written") })
                Refused("Look, while another program has the file open", Tokens + " could not be " + done + ": another program has it open.", p, p => CodeDesign.KeepLook(store, p.Session, Tokens, [("--accent", "#112233")]),
                    () => File.Open(p.At(Tokens), FileMode.Open, FileAccess.Read, share));
            // The first two are moved by the time the third one can't be.
            Refused("Keep this one, while another program has one of the variants open", Other + " could not be moved: another program has it open.", p, p => CodeDesign.KeepVariant(store, p.Session, Variant),
                () => File.Open(p.At(Other), FileMode.Open, FileAccess.Read, FileShare.Read));
            string full = Text(Page) + new string(' ', CodeWorkspace.FileLimit - Text(Page).Length); p.Write(Page, full);
            Refused("a text that makes the page too large", Page + " would be larger than 2 MiB.", p, p => CodeDesign.EditText(store, p.Session, Page, "Welcome", "Come in, all of you"));
        }

        {
            // Only what is changed has to be readable.
            var p = Made(path => [.. Encoding.UTF8.GetBytes(Text(path)), .. path is Tokens or Rules ? new byte[] { 0xFC } : []]);
            check(CodeDesign.KeepKnobs(store, p.Session, [(Gap, "9px")]) == null && p.Read(Page).Contains("--gap: 9px;") && Rows(p.Session) == Page, "a knob of the page is kept whatever the other files hold: " + Rows(p.Session));
            check(Try(p, p => CodeDesign.KeepVariant(store, p.Session, Variant)) == "done" && p.Read(Page) == Text(Variant), "and so is a variant: " + Rows(p.Session));
            // A knob that left the file since is named, and the others are kept.
            p = Made(path => Encoding.UTF8.GetBytes(path == Page ? "<h1>Hi</h1>" : Text(path)));
            var missed = CodeDesign.KeepKnobs(store, p.Session, [(Gap, "9px"), (Accent, "#112233")]);
            check(missed == "--gap is no longer in " + Page + "." && p.Read(Tokens).Contains("--accent: #112233;") && Rows(p.Session) == Tokens, "a knob that is gone is named, and the others are kept: " + missed + " " + Rows(p.Session));
        }

        {
            // Files that aren't there.
            var p = Made(); Directory.Delete(p.At("design"), true);
            check(Try(p, p => DesignProposal.Load(p.Root)!.Finish(store, p.Session)) == "done" && p.Read(Tokens).Contains("#112233") && Rows(p.Session) == Rules + ", " + Tokens, "a design system is written where there was none: " + Rows(p.Session));
            check(Try(p, p => CodeDesign.Restore(store, p.Session, Page, DesignVersions.List(p.Root, Page)[0])) == "done" && p.Read(Page) == "<h1>Old</h1>\n<p>Before</p>\n", "a page that was deleted is restored");
            UndoFile(p, Page); UndoFile(p, Tokens); UndoFile(p, Rules);
            check(Bytes(p).Count == 0, "and Undo file removes them again: " + string.Join(", ", Bytes(p).Keys));
            p = Made(); File.Delete(p.At(Page));
            Refused("a page that is gone", Page + " is not there any more.", p, p => CodeDesign.Change(store, p.Session, [Variant, Page], (_, text) => DesignMatch.UseTitle(text, "--big"), _ => "Matched the title size"));
            check(Try(p, p => CodeDesign.KeepVariant(store, p.Session, Variant)) == "done" && p.Read(Page) == Text(Variant) && Rows(p.Session).Split(", ").Contains(Page), "a variant of a page that is gone takes its place, and that is listed too: " + Rows(p.Session));
            File.Delete(p.At("design/old/home.v3.html")); p.Write(Other, Text(Other));
            File.Delete(Path.Combine(p.At(".mason/design-versions/design__home.html"), DesignVersions.List(p.Root, Page)[^1].File));
            Refused("a version that is gone", "That version is not there any more.", p, p => CodeDesign.Restore(store, p.Session, Page, DesignVersions.List(p.Root, Page)[^1]));
            // One element of two can't be found.
            Refused("an adjustment that has no place", "InvalidDataException: Could not find h2 in the source.", p, p => CodeDesign.Change(store, p.Session, [Page, Other],
                (page, text) => DesignAdjust.ApplyMyself(text, [page == Page ? new(page, "h1", "Hi", "h1", 0, "color", "#000", "#333") : new(page, "h2", "Hi", "h2", 0, "color", "#000", "#333")]), _ => "You adjusted"));
        }
    }
}
