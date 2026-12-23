using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §13 and §24 on Windows: a file saved while its approval card is open, apply_patch (a hunk
/// without context, line endings, several sections for one file), and a background run whose changes no longer all fit.</summary>
static class EditApplyChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    sealed class Script(params CodeAction[] steps) : ICodeModel
    {
        int step;
        public readonly List<string> Told = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Told.Add(messages[^1].Content);
            return Task.FromResult(step < steps.Length ? steps[step++] : new CodeAction("Done with the edit now.", null, default));
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "edit-apply-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        await SavedWhileOpen(store, root, check);
        await Patches(store, root, check);
        await WholeFiles(store, root, check);
        check(CodeTurnRewind.Norm(".gitignore") == ".gitignore" && CodeTurnRewind.Norm("./.github/x.yml") == ".github/x.yml" && CodeTurnRewind.Norm(".\\src\\a.cs") == "src/a.cs" && CodeTurnRewind.Norm("..data/a") == "..data/a",
            "the rewind and changes lists keep the first dot of a name such as .gitignore");
        check(CodeScenes.Normalize(".gitignore") == ".gitignore" && CodeScenes.Normalize("./.env.example") == ".env.example" && CodeScenes.Normalize("..\\..\\a.cs") == "a.cs" && CodeScenes.Normalize(".") == "." && CodeScenes.Normalize("..data/a") == "..data/a" && CodeDesign.Normalize("./design/home.html") == "design/home.html",
            "the steps of a run and the links to files keep it too");
    }

    static async Task SavedWhileOpen(CodeStore store, string root, Action<bool, string> check)
    {
        async Task<(CodeSession Session, Script Model, string Folder)> Edit(string name, Action<string> saved, params CodeAction[] steps)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "a.txt"), "one\ntwo\n"); File.WriteAllText(Path.Combine(folder, "b.txt"), "bee\n");
            var session = store.New(folder); session.Mode = "build"; session.Permission = CodePermission.ReviewEdits;
            var model = new Script(steps); bool first = true;
            await new CodeEngine(store, model, (_, _) => { if (first) { first = false; saved(folder); } return Task.FromResult(true); }, () => { }).Run(session, "Change a.txt", default);
            return (session, model, folder);
        }
        static string At(string folder, string file) => File.Exists(Path.Combine(folder, file)) ? File.ReadAllText(Path.Combine(folder, file)) : "<none>";
        void Mine(string folder) => File.WriteAllText(Path.Combine(folder, "a.txt"), "one\ntwo\nmine\n");
        const string words = "a.txt changed while the edit was waiting for approval, so nothing was written.";
        var read = Tool("read_file", new { path = "a.txt" });
        foreach (var (name, step) in new (string, CodeAction)[]
        {
            ("edit_file", Tool("edit_file", new { path = "a.txt", old_text = "one", new_text = "ONE" })),
            ("edits", Tool("edit_file", new { path = "a.txt", edits = new[] { new { old_text = "one", new_text = "ONE" }, new { old_text = "two", new_text = "TWO" } } })),
            ("write_file", Tool("write_file", new { path = "a.txt", content = "ONE\n" })),
            ("apply_patch", Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: b.txt\n-bee\n+BEE\n*** Update File: a.txt\n-one\n+ONE\n*** End Patch" }))
        })
        {
            var (session, model, folder) = await Edit("open-" + name, Mine, read, step, Tool("edit_file", new { path = "a.txt", old_text = "mine", new_text = "mine too" }));
            var told = model.Told.FirstOrDefault(t => t.Contains(words, StringComparison.Ordinal)) ?? string.Join(" | ", model.Told.Skip(2));
            check(told.Contains(words + " Its current text:", StringComparison.Ordinal) && told.Contains("mine", StringComparison.Ordinal), name + ": the model is told, with the current text: " + told.ReplaceLineEndings(" ⏎ "));
            check(At(folder, "a.txt") == "one\ntwo\nmine too\n" && At(folder, "b.txt") == "bee\n", name + ": your version stays, nothing else is written, and the next edit works on it: " + At(folder, "a.txt").ReplaceLineEndings(" ⏎ ") + At(folder, "b.txt"));
            CodeChangeDecisions.Undo(store, session, "a.txt");
            check(At(folder, "a.txt") == "one\ntwo\nmine\n", name + ": Undo brings back your version, not the older text: " + At(folder, "a.txt").ReplaceLineEndings(" ⏎ "));
        }
        var (_, appeared, there) = await Edit("open-create", folder => File.WriteAllText(Path.Combine(folder, "new.txt"), "yours\n"), Tool("write_file", new { path = "new.txt", content = "model\n" }));
        check(At(there, "new.txt") == "yours\n" && appeared.Told[^1].Contains("new.txt changed while the edit was waiting for approval, so nothing was written. Its current text:", StringComparison.Ordinal) && appeared.Told[^1].Contains("yours", StringComparison.Ordinal),
            "a file that appeared while the card for creating it was open stays: " + appeared.Told[^1].ReplaceLineEndings(" ⏎ "));
        var (removed, gone, empty) = await Edit("open-deleted", folder => File.Delete(Path.Combine(folder, "a.txt")), read, Tool("edit_file", new { path = "a.txt", old_text = "one", new_text = "ONE" }));
        check(At(empty, "a.txt") == "<none>" && gone.Told[^1].Contains(words, StringComparison.Ordinal) && removed.Changes.Count == 0, "a file deleted while its card was open is not written again: " + gone.Told[^1]);
        var (_, same, untouched) = await Edit("open-untouched", _ => { }, read, Tool("edit_file", new { path = "a.txt", old_text = "one", new_text = "ONE" }));
        check(At(untouched, "a.txt") == "ONE\ntwo\n", "an approved edit of a file nobody touched is written");
    }

    static async Task Patches(CodeStore store, string root, Action<bool, string> check)
    {
        static string Apply(string text, string hunks) => CodePatch.Apply(text, CodePatch.Parse("*** Begin Patch\n*** Update File: f\n" + hunks + "\n*** End Patch")[0].Hunks, "f");
        static string Show(string text) => text.Replace("\r", "␍").Replace("\n", "␊");
        void Same(string found, string wanted, string name) => check(found == wanted, name + ": " + Show(found));
        Same(Apply("one\ntwo\n", "+three"), "one\ntwo\nthree\n", "a hunk with only added lines goes to the end of the file");
        Same(Apply("one\ntwo\n", "@@\n+three\n+four"), "one\ntwo\nthree\nfour\n", "the same after an empty @@ line");
        Same(Apply("one\ntwo\n", "-one\n+ONE\n@@\n+three"), "ONE\ntwo\nthree\n", "the same when another hunk comes first");
        Same(Apply("one\ntwo", "+three"), "one\ntwo\nthree", "a file without a final newline stays without one");
        Same(Apply("def a():\n  1\ndef b():\n  2\n", "@@ def a():\n+  0"), "def a():\n  0\n  1\ndef b():\n  2\n", "an added line goes below the place its @@ line names");
        string missing; try { missing = Apply("one\n", "@@ def zzz():\n+two"); } catch (CodeSnippetMismatchException e) { missing = e.Message; }
        check(missing.StartsWith("Hunk 1 of f does not match the file. Its lines were:\n  @@ def zzz():\n", StringComparison.Ordinal), "an @@ line that is nowhere in the file is an error, not a guess: " + Show(missing));
        Same(Apply("one\r\ntwo\nthree\nfour\n", "-two\n+TWO"), "one\r\nTWO\nthree\nfour\n", "one stray CRLF does not convert the file");
        Same(Apply("one\r\ntwo\r\nthree\r\n", " one\n-two\n+TWO\n+more"), "one\r\nTWO\r\nmore\r\nthree\r\n", "a CRLF file stays CRLF");
        Same(Apply("one\r\ntwo\r\nthree\nfour\r\n", " two\n three\n+more\n four"), "one\r\ntwo\r\nthree\nmore\r\nfour\r\n", "every line keeps its own ending, and an added one takes the usual one");
        Same(Apply("one  \ntwo\n", " one\n-two\n+TWO"), "one  \nTWO\n", "a kept line keeps its trailing spaces");

        var folder = Directory.CreateDirectory(Path.Combine(root, "patches")).FullName;
        string At(string file) => File.Exists(Path.Combine(folder, file)) ? File.ReadAllText(Path.Combine(folder, file)) : "<none>";
        var session = store.New(folder); session.Mode = "build"; session.Permission = CodePermission.WorkspaceEdits;
        async Task<string> Patch(string sections)
        {
            var model = new Script(Tool("apply_patch", new { input = "*** Begin Patch\n" + sections + "\n*** End Patch" }));
            await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { }).Run(session, "Apply the patch", default);
            return model.Told[^1];
        }
        File.WriteAllText(Path.Combine(folder, "a.txt"), "one\r\ntwo\r\nthree\r\nfour\r\n");
        var said = await Patch("*** Update File: a.txt\n-one\n+ONE\n*** Add File: n.txt\n+first\n*** Update File: a.txt\n ONE\n-two\n+TWO\n*** Update File: n.txt\n first\n+second");
        check(At("a.txt") == "ONE\r\nTWO\r\nthree\r\nfour\r\n" && At("n.txt") == "first\nsecond\n", "two sections for one file are applied in order, the second on what the first left: " + Show(At("a.txt")) + " · " + said.ReplaceLineEndings(" ⏎ "));
        check(session.Changes.Count(c => !c.Restored) == 2 && session.Changes.First(c => c.Path == "a.txt").Before == "one\r\ntwo\r\nthree\r\nfour\r\n", "and count as one change to the file");
        CodeRewind.Undo(store, session, session.Turns.Last(t => t.Role == "user").Id);
        check(At("a.txt") == "one\r\ntwo\r\nthree\r\nfour\r\n" && At("n.txt") == "<none>", "Undo puts back what was there before both");
        said = await Patch("*** Update File: a.txt\n-one\n+ONE\n*** Update File: a.txt\n-nowhere\n+x");
        check(At("a.txt") == "one\r\ntwo\r\nthree\r\nfour\r\n" && said.Contains("Hunk 1 of a.txt does not match the file.", StringComparison.Ordinal), "when a later section does not fit, the file stays as it was: " + said.ReplaceLineEndings(" ⏎ "));
        said = await Patch("*** Update File: a.txt\n*** Move to: b.txt\n-one\n+ONE\n*** Update File: b.txt\n-two\n+TWO\n*** Add File: a.txt\n+new");
        check(At("b.txt") == "ONE\r\nTWO\r\nthree\r\nfour\r\n" && At("a.txt") == "new\n", "a section may follow a moved file, and a new one take its place: " + Show(At("b.txt")) + " · " + said.ReplaceLineEndings(" ⏎ "));
    }

    static async Task WholeFiles(CodeStore store, string root, Action<bool, string> check)
    {
        static Task<string> Git(string folder, params string[] args) => CodeOwnedHelper.Run(CodeCommand.ResolveExecutable("git", folder), args, "", folder, default);
        var project = Directory.CreateDirectory(Path.Combine(root, "background", "project")).FullName; var home = Path.Combine(root, "background", "home");
        string At(string file) => File.ReadAllText(Path.Combine(project, file));
        void Write(string folder, string file, string text) => File.WriteAllText(Path.Combine(folder, file), text);
        static string Lines(params (int Line, string Text)[] changed) => string.Concat(Enumerable.Range(1, 60).Select(i => (changed.FirstOrDefault(c => c.Line == i).Text ?? "line " + i) + "\n"));
        await Git(project, "init", "-q", "-b", "main"); await Git(project, "config", "core.autocrlf", "false");
        Write(project, "a.txt", Lines()); Write(project, "b.txt", Lines()); Write(project, "same.txt", string.Concat(Enumerable.Repeat("x {\n  y\n}\n", 20))); Write(project, "gone.txt", "gone\n");
        await Git(project, "add", "-A"); await Git(project, "-c", "user.name=QA", "-c", "user.email=qa@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "start");
        var place = await CodeBackground.Prepare(project, home, "Change two places", sameFolder: false, default);
        Write(place.Workspace, "a.txt", Lines((5, "five by the run"), (50, "fifty by the run"))); Write(place.Workspace, "b.txt", Lines((5, "five by the run"), (50, "fifty by the run")));
        Write(place.Workspace, "same.txt", string.Concat(Enumerable.Range(0, 20).Select(i => "x {\n  " + (i is 4 or 15 ? "z" : "y") + "\n}\n"))); Write(place.Workspace, "new.txt", "new\n"); File.Delete(Path.Combine(place.Workspace, "gone.txt"));
        // The user goes on working in the project: the second change to a.txt no longer fits.
        Write(project, "a.txt", Lines((50, "fifty by me"))); Write(project, "b.txt", "a line of mine\r\n" + Lines());
        var spec = new LocalTaskSpec(Guid.NewGuid(), place.Workspace, "Change two places", "", "model", CodePermission.WorkspaceEdits, Project: project, Branch: place.Branch, Origin: place.Origin);
        var said = await CodeBackground.Apply(spec, ["a.txt", "b.txt", "same.txt", "new.txt", "gone.txt"], default);
        check(At("a.txt") == Lines((50, "fifty by me")), "a file with one change that does not fit stays exactly as it was: " + At("a.txt").Split('\n')[4]);
        check(said[0] == "Not applied: a.txt changed in the project since, so its changes do not fit and nothing was changed.", "and it is named: " + said[0]);
        check(said.Skip(1).SequenceEqual(["Applied b.txt", "Applied same.txt", "Applied new.txt", "Applied gone.txt"]) && At("b.txt") == "a line of mine\r\n" + Lines((5, "five by the run"), (50, "fifty by the run")) && !File.Exists(Path.Combine(project, "gone.txt")),
            "the other files are applied whole, also where lines moved: " + string.Join(" | ", said));
        check(At("same.txt") == File.ReadAllText(Path.Combine(place.Workspace, "same.txt")), "changes among repeated lines go where the run made them");
    }
}
