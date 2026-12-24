using System.Text;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §24 on Windows: the files of a background run come into the project, and into a draft pull
/// request, as the run left them: whatever their encoding, line endings and names, and whatever the user's Git settings for diffs.
/// A change goes only where it can be one place.</summary>
static class ApplyRunChecks
{
    /// <summary>A file before a run and after it.</summary>
    sealed record Kept(string Path, byte[]? Before, byte[]? After);

    /// <summary>A background run in its own copy of the project. Nothing is applied yet.</summary>
    sealed class BackgroundRun(Project project, BackgroundPlace place)
    {
        static int number;
        public string Copy => place.Workspace;
        public ExperimentOrigin Origin => place.Origin!;
        public static async Task<BackgroundRun> Start(Project p, Action<string>? work = null)
        {
            var place = await CodeBackground.Prepare(p.Root, System.IO.Path.Combine(System.IO.Path.GetDirectoryName(p.Root)!, "h" + ++number), "Change the files", false, default);
            if (!place.InWorktree) throw new Exception("No copy: " + place.Warning);
            work?.Invoke(place.Workspace);
            return new(p, place);
        }
        LocalTaskSpec Spec => new(Guid.NewGuid(), Copy, "Change the files", "", "model", CodePermission.WorkspaceEdits, Project: project.Root, Branch: place.Branch, Origin: Origin);
        public async Task<string> Listed() => string.Join(", ", (await CodeBackground.Files(Spec, null, default)).Select(f => $"{f.Path} +{f.Added} -{f.Removed}"));
        public async Task<string[]> Apply(params string[] paths) =>
            await CodeBackground.Apply(Spec, paths.Length > 0 ? paths : (await CodeBackground.Files(Spec, null, default)).Select(f => f.Path), default);
    }

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
    static byte[] Marked(string text) => [0xEF, 0xBB, 0xBF, .. Utf8(text)];
    static byte[] Latin(string text) => Encoding.Latin1.GetBytes(text);
    static byte[] Wide(string text) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
    static string Numbered(int count, string end = "\n", params (int Line, string Text)[] changed) =>
        string.Concat(Enumerable.Range(1, count).Select(i => (changed.FirstOrDefault(c => c.Line == i).Text ?? "line " + i) + end));
    static void Put(string folder, string path, byte[] bytes)
    {
        var full = System.IO.Path.Combine(folder, path.Replace('/', '\\'));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!); File.WriteAllBytes(full, bytes);
    }
    static void Put(string folder, string path, string text) => Put(folder, path, Utf8(text));
    static string Get(string folder, string path) => File.Exists(System.IO.Path.Combine(folder, path)) ? Encoding.Latin1.GetString(File.ReadAllBytes(System.IO.Path.Combine(folder, path))) : "<none>";
    static string Show(string text) => text.Length > 300 ? text[..300].Replace("\r", "␍").Replace("\n", "␊") + "…" : text.Replace("\r", "␍").Replace("\n", "␊");

    /// <summary>Every file outside .git, byte for byte, by its exact name.</summary>
    static SortedDictionary<string, string> Files(string folder)
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (System.IO.Path.GetRelativePath(folder, file).Replace('\\', '/') is var name && name != ".git" && !name.StartsWith(".git/", StringComparison.Ordinal)) all[name] = Encoding.Latin1.GetString(File.ReadAllBytes(file));
        return all;
    }
    static string Differences(SortedDictionary<string, string> wanted, SortedDictionary<string, string> found) =>
        string.Join(", ", wanted.Keys.Union(found.Keys).Where(k => wanted.GetValueOrDefault(k) != found.GetValueOrDefault(k))
            .Select(k => k + (found.TryGetValue(k, out var there) ? wanted.ContainsKey(k) ? " has other content (" + Show(there) + ")" : " is there" : " is gone")));

    /// <summary>Files of every kind, each with a change like one a run makes.</summary>
    static Kept[] KindsOfFiles()
    {
        string cafe = "caf\u00E9 Gr\u00F6\u00DFe\n";
        return
        [
            // Encodings.
            new("mark-first.cs", Marked("using System;\r\nusing B;\r\nclass A\r\n{\r\n}\r\n"), Marked("using System;\r\nusing System.IO;\r\nusing B;\r\nclass A\r\n{\r\n}\r\n")),
            new("mark-far.cs", Marked(Numbered(20)), Marked(Numbered(20, "\n", (15, "LINE 15")))),
            new("mark-added.cs", Utf8(Numbered(9)), Marked(Numbered(9))),
            new("latin.txt", Latin(cafe + "b\nc\nd\ne\nf\ng\n"), Latin(cafe + "b\nc\nd\ne\nf\nG\n")),
            new("latin-new.txt", null, Latin(cafe)),
            new("latin-gone.txt", Latin(cafe), null),
            new("utf16.txt", Wide("one\r\ntwo\r\n"), Wide("one\r\nTWO\r\n")),
            // Characters that some programs take for the end of a line.
            new("feed.c", Utf8("one\n\f\ntwo\nthree\n"), Utf8("one\n\f\ntwo\nTHREE\n")),
            new("feed-inside.c", Utf8("one\nx\fy\ntwo\nthree\n"), Utf8("one\nx\fy\ntwo\nTHREE\n")),
            new("separator.js", Utf8("one\nx\u2028y\ntwo\nthree\n"), Utf8("one\nx\u2028y\ntwo\nTHREE\nx\u2028y\n")),
            new("return.txt", Utf8("one\nx\ry\ntwo\nthree\n"), Utf8("one\nx\ry\ntwo\nTHREE\n")),
            // Line endings, and the last line without one.
            new("crlf.txt", Utf8(Numbered(9, "\r\n")), Utf8(Numbered(9, "\r\n", (5, "five\r\nand more")))),
            new("crlf-new.txt", null, Utf8("a\r\nb\r\n")),
            new("endings.txt", Utf8(Numbered(9, "\r\n")), Utf8(Numbered(9))),
            new("mixed.txt", Utf8("a\r\nb\nc\r\nd\ne\nf\ng\n"), Utf8("a\r\nnew\r\nb\nc\r\nd\ne\nf\nG\nh\n")),
            new("open.txt", Utf8("a\nb\nc"), Utf8("A\nb\nc")),
            new("open-added.txt", Utf8("a\nb\nc"), Utf8("a\nb\nc\n")),
            new("open-removed.txt", Utf8("a\nb\nc\n"), Utf8("a\nb\nc")),
            new("blank.txt", Utf8("a\n\n\nb\n\n\nc\n"), Utf8("a\n\n\n\nb\n\n\nC\n")),
            new("patch.txt", Utf8("-- a\n++ b\n@@ -1 +1 @@\n\\ No newline\nend\n"), Utf8("-- a\n++ b\n@@ -1 +1 @@\nnew mode 100755\n-- x\n++ y\n@@ -9 +9 @@\nend\n")),
            // Not text, and empty.
            new("a.bin", [0, 1, 2, 3, 0xFF, 0xFE], [0, 9, 2, 3, 0xFF, 0xFE, 13, 10]),
            new("new.bin", null, [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))]),
            new("emptied.txt", Utf8("a\nb\n"), []),
            new("filled.txt", [], Utf8("a\nb\n")),
            new("sub/__init__.py", null, []),
            // A file and a folder that change places, a file that moves, and names of every kind.
            new("swap", Utf8("a file\n"), null), new("swap/in.txt", null, Utf8("in\n")),
            new("folder/a", Utf8("a\n"), null), new("folder", null, Utf8("a file now\n")),
            new("moved.txt", Utf8(Numbered(9)), null), new("é ü/b c.txt", null, Utf8(Numbered(9))),
            new("é ü'q'.txt", Utf8("a\n"), Utf8("b\n")),
            new("名前/ファイル.txt", Utf8("a\n"), Utf8("b\n")), new("名前/新 しい.txt", null, Utf8("n\n")),
            new("[x]{y}$z%.txt", Utf8("a\n"), Utf8("b\n")),
            new("-dash.txt", Utf8("a\n"), Utf8("b\n")), new("-new.txt", null, Utf8("n\n")),
        ];
    }

    static void PutAll(string folder, Kept[] files, bool after)
    {
        foreach (var file in files.Where(f => after && f.After == null))
        {
            var full = System.IO.Path.Combine(folder, file.Path.Replace('/', '\\')); File.Delete(full);
            if (System.IO.Path.GetDirectoryName(full)! is var parent && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        }
        foreach (var file in files) if ((after ? file.After : file.Before) is { } bytes) Put(folder, file.Path, bytes);
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = System.IO.Path.Combine(root, "apply-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(System.IO.Path.Combine(root, "sessions"), System.IO.Path.Combine(root, "profile"));
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + e.Message.ReplaceLineEndings(" ")); }
        }
        const string Left = ", so its changes do not fit and nothing was changed.", Since = " changed in the project since" + Left;

        await Case("files of every kind", async () =>
        {
            var files = KindsOfFiles(); var p = new Project(store, root, "kinds"); PutAll(p.Root, files, false);
            Put(p.Root, "hidden.txt", "one\n"); p.Commit("start"); File.SetAttributes(p.At("hidden.txt"), FileAttributes.Hidden);
            var run = await BackgroundRun.Start(p, copy => { PutAll(copy, files, true); Put(copy, "hidden.txt", "two\n"); });
            var wanted = Files(run.Copy);
            foreach (var time in new[] { "once", "twice" })
            {
                var said = await run.Apply();
                check(said.Length == files.Length + 1 && said.All(s => s.StartsWith("Applied ", StringComparison.Ordinal)), "applied " + time + ": every file: " + string.Join(" | ", said.Where(s => !s.StartsWith("Applied ", StringComparison.Ordinal))));
                check(Differences(wanted, Files(p.Root)) == "", "applied " + time + ", byte for byte: " + Differences(wanted, Files(p.Root)));
            }
            check((File.GetAttributes(p.At("hidden.txt")) & FileAttributes.Hidden) != 0, "a hidden file stays hidden");
            check(p.Run("diff", "--cached", "--name-only") == "", "nothing is staged");
        });

        await Case("line endings that Git converts", async () =>
        {
            var p = new Project(store, root, "endings"); p.Run("config", "core.autocrlf", "true");
            string crlf = Numbered(9, "\r\n"), lf = Numbered(9);
            foreach (var (name, text) in new[] { ("crlf.txt", crlf), ("lf.txt", lf), ("rewritten.txt", lf), ("empty.txt", ""), ("empty-crlf.txt", ""), ("open.txt", "a") }) Put(p.Root, name, text);
            p.Commit("start");
            var run = await BackgroundRun.Start(p, copy =>
            {
                foreach (var name in new[] { "crlf.txt", "lf.txt" }) Put(copy, name, Get(copy, name).Replace("line 5\r\n", "five\r\nand more\r\n"));
                Put(copy, "rewritten.txt", lf.Replace("line 5\n", "five\n")); Put(copy, "empty.txt", "a\nb\n"); Put(copy, "empty-crlf.txt", "a\r\nb\r\n"); Put(copy, "open.txt", "a\nb\n");
                Put(copy, "new.sh", "#!/bin/sh\necho hi\n"); Put(copy, "new.txt", "a\r\nb\r\n");
            });
            var wanted = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["crlf.txt"] = crlf.Replace("line 5", "five\r\nand more"), ["lf.txt"] = lf.Replace("line 5", "five\nand more"), ["rewritten.txt"] = lf.Replace("line 5", "five"),
                ["empty.txt"] = "a\nb\n", ["empty-crlf.txt"] = "a\r\nb\r\n", ["open.txt"] = "a\nb\n", ["new.sh"] = "#!/bin/sh\necho hi\n", ["new.txt"] = "a\r\nb\r\n",
            };
            foreach (var time in new[] { "once", "twice" })
            {
                var said = await run.Apply();
                check(said.All(s => s.StartsWith("Applied ", StringComparison.Ordinal)) && Differences(wanted, Files(p.Root)) == "", "where Git converts line endings, a file keeps the project's and one without any takes the run's, " + time + ": " + Differences(wanted, Files(p.Root)) + " " + string.Join(" | ", said));
            }
        });

        await Case("the project meanwhile", async () =>
        {
            var p = new Project(store, root, "meanwhile");
            string[] both = ["other.txt", "same.txt", "gone.txt", "already.txt", "open.txt", "readonly.txt"];
            foreach (var name in both.Concat(["changed.txt", "both.txt", "staged.txt", "filtered.enc"])) Put(p.Root, name, Numbered(40));
            Put(p.Root, "made/a.txt", "a\n"); Put(p.Root, "linked.txt", "one\n"); Put(p.Root, ".gitignore", "*.log\n"); Put(p.Root, ".gitattributes", "*.enc filter=enc\n");
            p.Run("config", "filter.enc.clean", "tr a-z b-za"); p.Run("config", "filter.enc.smudge", "tr b-za a-z");
            // Older than the index, so Git has no reason to look into it.
            File.SetLastWriteTimeUtc(p.At("filtered.enc"), DateTime.UtcNow.AddHours(-1)); p.Commit("start");
            Put(p.Root, "made/build.log", "kept by nobody\n"); Put(p.Root, "staged.txt", Numbered(40, "\n", (39, "staged by me"))); p.Run("add", "staged.txt");
            var run = await BackgroundRun.Start(p, copy =>
            {
                foreach (var name in both) Put(copy, name, Numbered(40, "\n", (5, "five"), (35, "thirty-five")));
                Put(copy, "staged.txt", Numbered(40, "\n", (5, "five"), (39, "staged by me"))); Put(copy, "filtered.enc", Get(copy, "filtered.enc") + "more\n"); Put(copy, "linked.txt", "two\n");
                File.Delete(copy + "\\changed.txt"); File.Delete(copy + "\\both.txt"); Directory.Delete(copy + "\\made", true); Put(copy, "made", "a file now\n");
                Put(copy, "there.txt", "by the run\n"); Put(copy, "there-too.txt", "the same\n");
            });
            Put(p.Root, "other.txt", "mine\n" + Numbered(40, "\n", (20, "twenty by me"))); Put(p.Root, "same.txt", Numbered(40, "\n", (35, "thirty-five by me")));
            File.Delete(p.At("gone.txt")); File.Delete(p.At("both.txt")); Put(p.Root, "already.txt", Numbered(40, "\n", (5, "five"), (35, "thirty-five"))); Put(p.Root, "changed.txt", Numbered(40) + "mine\n");
            Put(p.Root, "there.txt", "mine\n"); Put(p.Root, "there-too.txt", "the same\n"); File.SetAttributes(p.At("readonly.txt"), FileAttributes.ReadOnly);
            // Another name for the same file, outside the project.
            var elsewhere = System.IO.Path.Combine(root, "elsewhere.txt"); bool linked = CreateHardLink(elsewhere, p.At("linked.txt"), 0);
            var index = p.Run("ls-files", "-s");
            string[] said;
            using (File.Open(p.At("open.txt"), FileMode.Open, FileAccess.Read, FileShare.Read)) said = await run.Apply();
            File.SetAttributes(p.At("readonly.txt"), FileAttributes.Normal);
            check(said.Where(s => s.StartsWith("Applied ", StringComparison.Ordinal)).Select(s => s[8..]).SequenceEqual(["already.txt", "both.txt", "gone.txt", "linked.txt", "made/a.txt", "other.txt", "staged.txt", "there-too.txt"]), "what fits is applied: " + string.Join(" | ", said));
            string[] why = ["changed.txt" + Since, "filtered.enc goes through a Git filter" + Left, "made · a folder with other files is in its place, so nothing was changed.", "open.txt could not be written: another program has it open.",
                "readonly.txt could not be written: it is marked read-only.", "same.txt" + Since, "there.txt" + Since];
            check(said.Where(s => s.StartsWith("Not applied: ", StringComparison.Ordinal)).Select(s => s[13..]).SequenceEqual(why), "the others are named with the true reason: " + string.Join(" | ", said.Where(s => s.StartsWith("Not", StringComparison.Ordinal))));
            check(Get(p.Root, "other.txt") == "mine\n" + Numbered(40, "\n", (5, "five"), (20, "twenty by me"), (35, "thirty-five")), "a file you changed in another place has both changes");
            check(Get(p.Root, "gone.txt") == Numbered(40, "\n", (5, "five"), (35, "thirty-five")) && !File.Exists(p.At("both.txt")), "one you deleted comes back with the run's changes");
            check(Get(p.Root, "same.txt") == Numbered(40, "\n", (35, "thirty-five by me")) && Get(p.Root, "changed.txt") == Numbered(40) + "mine\n" && Get(p.Root, "there.txt") == "mine\n" && Get(p.Root, "open.txt") == Numbered(40) && Get(p.Root, "readonly.txt") == Numbered(40) &&
                Get(p.Root, "filtered.enc") == Numbered(40) && Get(p.Root, "made/build.log") == "kept by nobody\n", "what does not fit stays as you left it");
            check(!linked || Get(p.Root, "linked.txt") == "two\n" && File.ReadAllText(elsewhere) == "one\n", "another name of a file outside the project keeps its content");
            check(p.Run("ls-files", "-s") == index && !Files(p.Root).Keys.Any(k => k.Contains(".mason-", StringComparison.Ordinal)), "what you staged stays staged, and nothing is left behind");
        });

        await Case("a folder that is a link", async () =>
        {
            var p = new Project(store, root, "linked"); Put(p.Root, "data/a.txt", "a\n"); Put(p.Root, "data/b.txt", "b\n"); Put(p.Root, "c.txt", "c\n"); p.Commit("start");
            var run = await BackgroundRun.Start(p, copy => { Put(copy, "data/a.txt", "by the run\n"); File.Delete(copy + "\\data\\b.txt"); Put(copy, "data/new.txt", "new\n"); Put(copy, "c.txt", "C\n"); });
            // The user moved the folder to another place and left a link to it.
            var outside = System.IO.Path.Combine(root, "outside"); Directory.Move(p.At("data"), outside); Junction(p.At("data"), outside);
            var said = await run.Apply(); const string place = ": its folder in the project is a link to another place.";
            check(said.SequenceEqual(["Applied c.txt", "Not applied: data/a.txt could not be written" + place, "Not applied: data/b.txt could not be deleted" + place, "Not applied: data/new.txt could not be written" + place]), "nothing is written by way of a link to a folder: " + string.Join(" | ", said));
            check(Get(outside, "a.txt") == "a\n" && Get(outside, "b.txt") == "b\n" && !File.Exists(outside + "\\new.txt"), "and what is behind it stays as it was");
        });

        await Case("whatever Git lists", async () =>
        {
            // Names Mason's own tools refuse, a file that is ignored but was added, one that was staged and then deleted, and a folder where a file was.
            var p = new Project(store, root, "listed"); Put(p.Root, "a.txt", "one\n"); Put(p.Root, ".env.example", "KEY=\n"); Put(p.Root, "swap", "a file\n"); Put(p.Root, "moved/a.txt", "a\n"); Put(p.Root, ".gitignore", "*.log\n"); p.Commit("start");
            foreach (var name in new[] { ".env", "keys/id_rsa", "x.pem" }) Put(p.Root, name, "secret\n");
            Put(p.Root, "kept.log", "one\n"); p.Run("add", "-f", "kept.log"); Put(p.Root, "kept.log", "two\n"); Put(p.Root, "staged.txt", "gone\n"); p.Run("add", "staged.txt"); File.Delete(p.At("staged.txt"));
            File.Delete(p.At("swap")); Put(p.Root, "swap/in.txt", "in\n"); Put(p.Root, "swap/build.log", "ignored\n");
            // Links to folders outside, one of them where a folder of the project was, and a repository of its own.
            var outside = Path.Combine(root, "listed-outside"); Put(outside, "private.txt", "not the project's\n"); Put(outside, "a.txt", "nor this\n"); Directory.CreateDirectory(p.At("folder")); Junction(p.At("folder/shared"), outside);
            Directory.Delete(p.At("moved"), true); Junction(p.At("moved"), outside); Put(p.Root, "own/b.txt", "b\n"); p.Run("init", "-q", "own");
            bool link; try { File.CreateSymbolicLink(p.At("link.txt"), "a.txt"); link = true; } catch (IOException) { link = false; }
            var staged = p.Run("status", "--porcelain");

            var run = await BackgroundRun.Start(p); var there = Files(run.Copy); there.Remove("link.txt", out var kept);
            if (link) check((kept ?? new FileInfo(Path.Combine(run.Copy, "link.txt")).LinkTarget) == "a.txt", "a link is in the run's copy as Git keeps it: " + kept);
            check(string.Join(", ", there.Select(f => f.Key + "=" + f.Value.TrimEnd())) == ".env=secret, .env.example=KEY=, .gitignore=*.log, a.txt=one, kept.log=two, keys/id_rsa=secret, moved/a.txt=a, swap/in.txt=in, x.pem=secret",
                "a run starts with everything Git lists, whatever its name, and with nothing from behind a link: " + string.Join(", ", there.Select(f => f.Key + "=" + Show(f.Value))));
            check(await run.Listed() == "" && p.Run("status", "--porcelain") == staged, "nothing counts as changed by the run, and what you staged stays: " + await run.Listed());
            bool refused = false; try { new CodeWorkspace(run.Copy).Read(".env"); } catch (UnauthorizedAccessException) { refused = true; }
            check(refused, "the model's own tools still don't open such a file there");

            Put(run.Copy, "a.txt", "ONE\n"); Junction(Path.Combine(run.Copy, "made"), outside); Put(run.Copy, "own.txt", "x\n");
            var said = await run.Apply(); check(said.SequenceEqual(["Applied a.txt", "Applied own.txt"]) && Get(p.Root, ".env") == "secret\n" && Get(p.Root, "a.txt") == "ONE\n", "a run that doesn't touch your .env leaves it alone, and a link it makes to a folder brings nothing: " + string.Join(" | ", said));
        });

        await Case("a file a command makes", async () =>
        {
            var p = new Project(store, root, "made"); Put(p.Root, ".env.example", "KEY=\r\n"); Put(p.Root, "a.txt", "one\n"); p.Commit("start");
            var run = await BackgroundRun.Start(p, copy => { File.Copy(Path.Combine(copy, ".env.example"), Path.Combine(copy, ".env")); Put(copy, "certs/x.pem", "made\n"); });
            check(await run.Listed() == ".env +1 -0, certs/x.pem +1 -0", "a .env that a run's command made is in the list: " + await run.Listed());
            var fork = new CodeWorkspace(run.Copy); var hunks = await CodeExperiment.Hunks(fork, run.Origin, ".env", default);
            check(hunks.Length == 1 && hunks[0].Patch.Contains("+KEY=", StringComparison.Ordinal), "and can be read: " + hunks.Length);
            var said = await run.Apply(".env"); check(said.SequenceEqual(["Applied .env"]) && Get(p.Root, ".env") == "KEY=\r\n" && !Directory.Exists(p.At("certs")), "and applied, by itself: " + string.Join(" | ", said));
            foreach (var path in new[] { "../made/a.txt", "sub/../../a.txt", "/a.txt", p.At("a.txt"), "" })
            {
                bool refused = false; try { await CodeExperiment.Hunks(fork, run.Origin, path, default); } catch (ArgumentException) { refused = true; }
                bool left = false; try { await CodeExperiment.ApplyFile(fork, run.Origin, path, default); } catch (ArgumentException) { left = true; }
                check(refused && left, "a path that leads out of the copy is refused: " + path.Replace(p.Root, "PROJECT"));
            }
            // The user's own .env meanwhile.
            Put(p.Root, ".env", "KEY=mine\n"); said = await run.Apply(".env"); check(said.SequenceEqual(["Not applied: .env" + Since]) && Get(p.Root, ".env") == "KEY=mine\n", "a .env of your own is not written over: " + string.Join(" | ", said));
        });

        Places(check);

        await Case("equal places", async () =>
        {
            const string block = "begin\n  x\nend\n";
            // "top", twelve equal blocks with one of them changed, and three lines more at the top.
            static string Blocks(int changed = -1, bool more = false) => "top\n" + (more ? "more 1\nmore 2\nmore 3\n" : "") + string.Concat(Enumerable.Range(0, 12).Select(i => i == changed ? "begin\n  y\nend\n" : block));
            var p = new Project(store, root, "equal");
            foreach (var name in new[] { "as-found.txt", "above.txt" }) Put(p.Root, name, Blocks());
            Put(p.Root, "two.txt", block + block); p.Commit("start");
            var run = await BackgroundRun.Start(p, copy => { foreach (var name in new[] { "as-found.txt", "above.txt" }) Put(copy, name, Blocks(8, true)); Put(copy, "two.txt", block + "begin\n  y\nend\n"); });
            Put(p.Root, "two.txt", block + block + block); Put(p.Root, "above.txt", "mine\nmine\nmine\n" + Blocks());
            var said = await run.Apply();
            check(said.SequenceEqual(["Not applied: above.txt" + Since, "Applied as-found.txt", "Not applied: two.txt" + Since]), "a change that could be another block's is not made, and the file is named: " + string.Join(" | ", said));
            check(Get(p.Root, "two.txt") == block + block + block && Get(p.Root, "above.txt") == "mine\nmine\nmine\n" + Blocks(), "those files stay as you left them: " + Show(Get(p.Root, "two.txt")));
            check(Get(p.Root, "as-found.txt") == Blocks(8, true), "in a file that is as the run found it, the changes go where they were made");

            // One change of an experiment at a time.
            var q = new Project(store, root, "one-by-one"); foreach (var name in new[] { "a.txt", "b.txt" }) Put(q.Root, name, Blocks()); q.Commit("start");
            var copy = await BackgroundRun.Start(q, copy => { foreach (var name in new[] { "a.txt", "b.txt" }) Put(copy, name, Blocks(8, true)); });
            async Task Second(string file) { var fork = new CodeWorkspace(copy.Copy); var hunks = await CodeExperiment.Hunks(fork, copy.Origin, file, default); if (hunks.Length != 2) throw new Exception(hunks.Length + " hunks"); await CodeExperiment.Apply(fork, copy.Origin, file, hunks[1].Id, default); }
            await Second("a.txt");
            check(Get(q.Root, "a.txt") == Blocks(8), "the second change alone goes into the block it was made in: " + Show(Get(q.Root, "a.txt")));
            var moved = string.Concat(Enumerable.Repeat("mine\n", 6)) + Blocks(); Put(q.Root, "b.txt", moved); var why = "";
            try { await Second("b.txt"); } catch (IOException e) { why = e.Message; }
            check(why == "The hunk does not fit the project as it is now, so nothing was changed." && Get(q.Root, "b.txt") == moved, "where the lines have moved it could be another block, so it is not made: " + why);
        });

        await Case("some of a file's changes", () => Chosen(store, root, check));
        await Case("settings for diffs", () => Settings(store, root, check));

        await Case("a draft of every kind", async () =>
        {
            var files = KindsOfFiles(); var p = new Project(store, root, "draft"); PutAll(p.Root, files, false); p.Commit("start"); PutAll(p.Root, files, true);
            var review = await CodeDelivery.Review(new CodeWorkspace(p.Root), "main", default);
            var draft = await CodeDelivery.Draft(new CodeWorkspace(p.Root), p.Session, "main", review.Revision, "Change it", review.Patches.Select(x => x.Hunk.Id).ToArray(), default);
            p.Run("add", "-A"); var differs = p.Run("diff", "--cached", "--name-status", draft.Commit);
            check(draft.Commit.Length == 40 && differs == "", "a draft holds files of every kind byte for byte: " + differs);
            check(review.Patches.Single(x => x.Path == "latin-new.txt").Hunk.Patch.Contains("caf\u00E9 Gr\u00F6\u00DFe", StringComparison.Ordinal), "and a change of a file that isn't UTF-8 can be read");
        });

        await Case("a draft in a folder inside the repository", async () =>
        {
            const string folder = "apps/web shop/"; var outer = new Project(store, root, "draft-inside");
            foreach (var name in new[] { "top.txt", folder + "a.txt", folder + "b.txt", folder + "c.txt" }) outer.Write(name, "start\n");
            outer.Commit("start"); outer.Run("switch", "-q", "-c", "work");
            outer.Write("top.txt", "committed\n"); outer.Write(folder + "b.txt", "committed\n"); outer.Commit("work");
            outer.Write(folder + "a.txt", "start\nmore\n"); outer.Write(folder + "new one.txt", "new\n"); File.Delete(outer.At(folder + "c.txt")); outer.Write("beside.txt", "mine\n");
            string Open() => outer.Run("status", "--porcelain", "--untracked-files=all"); var open = Open();
            var p = new Project(store, outer.Root, "apps/web shop", git: false); var scope = new CodeWorkspace(p.Root);
            var review = await CodeDelivery.Review(scope, "main", default); var names = string.Join(", ", review.Patches.Select(x => x.Path));
            check(names == folder + "a.txt, " + folder + "b.txt, " + folder + "c.txt, " + folder + "new one.txt", "a folder inside the repository: a draft offers what the project has that main does not: " + names);
            var draft = await CodeDelivery.Draft(scope, p.Session, "main", review.Revision, "The shop", review.Patches.Select(x => x.Hunk.Id).ToArray(), default);
            var held = outer.Run("diff", "--name-status", "--no-renames", "main", draft.Commit).Replace('\t', ' ').Replace("\n", ", ");
            check(held == "M " + folder + "a.txt, M " + folder + "b.txt, D " + folder + "c.txt, A " + folder + "new one.txt", "and the commit holds only that: " + held);
            check(outer.Run("show", draft.Commit + ":" + folder + "a.txt") == "start\nmore" && Open() == open, "with the text it has here, and the checkout stays as it was");
        });
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string name, string existing, nint security);
    static void Junction(string link, string folder)
    {
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{folder}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.StandardOutput.ReadToEnd(); made.WaitForExit(); if (made.ExitCode != 0) throw new Exception("no junction");
    }

    /// <summary>Where a change may go in a file, and how its lines end there.</summary>
    static void Places(Action<bool, string> check)
    {
        const string none = "<no place>";
        void Is(string hunks, string file, string wanted, string what, bool asFound = false)
        {
            var got = CodePatchPlaces.Applied(Utf8("diff --git a/f b/f\n--- a/f\n+++ b/f\n" + hunks), Utf8(file), asFound) is { } made ? Encoding.UTF8.GetString(made) : none;
            check(got == wanted, "a change goes " + what + ": " + Show(got));
        }
        const string change = "@@ -2,3 +2,3 @@\n a\n-b\n+B\n c\n", two = "@@ -1 +1 @@\n-one\n+ONE\n@@ -9 +9 @@\n-nine\n+NINE\n";
        Is(change, "x\na\nb\nc\na\nb\nc\n", "x\na\nB\nc\na\nb\nc\n", "where the run made it, although the lines are there twice", true);
        Is(change, "x\na\nb\nc\na\nb\nc\n", none, "nowhere in a file that changed since, when it could be the other place");
        Is(change, "new\nx\na\nb\nc\n", "new\nx\na\nB\nc\n", "elsewhere, when that is the only place");
        Is(change, "new\nx\na\nb\nc\n", none, "nowhere in a file that is said to be as found when the lines are not at their place", true);
        Is(change, "x\na\nc\n", none, "nowhere when a line is gone");
        Is(two, "zero\none\nnine\n", "zero\nONE\nNINE\n", "in together with a second one");
        Is(two, "nine\none\n", none, "nowhere when the two have traded places");
        Is(two, "one\n", none, "nowhere when the other one has no place");
        Is("@@ -0,0 +1 @@\n+first\n", "", "first\n", "into an empty file", true);
        Is("@@ -0,0 +1 @@\n+first\n", "mine\n", none, "nowhere in one that is not empty any more");
        Is("GIT binary patch\n", "x\n", none, "nowhere when it is no text");
        Is("@@ -1,3 +1,4 @@\n a\n-b\n+B\n+new\n c\n", "a\r\nb\r\nc\r\nd\r\n", "a\r\nB\r\nnew\r\nc\r\nd\r\n", "into a file whose endings the repository keeps another way");
        Is("@@ -1,3 +1,4 @@\n a\r\n-b\n+B\n+new\r\n c\n", "0\na\r\nb\nc\n", "0\na\r\nB\nnew\r\nc\n", "in with the endings the run wrote, where both are used");
        Is("@@ -1,2 +1,3 @@\n a\n-b\n\\ No newline at end of file\n+b\n+c\n\\ No newline at end of file\n", "0\na\nb", "0\na\nb\nc", "onto a last line without an ending");
        Is("@@ -1,2 +1,2 @@\n a\n-b\n\\ No newline at end of file\n+B\n\\ No newline at end of file\n", "a\nb\nmine\n", none, "nowhere when that is not the last line any more");
        Is("@@ -1,3 +1,3 @@\n a\n-x\fy\rz\n+X\n\n", "\uFEFF0\na\nx\fy\rz\n\n", "\uFEFF0\na\nX\n\n", "by lines that end at a line feed only, and a blank one may come without its space");
    }

    /// <summary>Some of a file's changes, chosen in a draft pull request or taken from an experiment one at a time: the rest of the file
    /// stays byte for byte, whatever its encoding and line endings.</summary>
    static async Task Chosen(CodeStore store, string root, Action<bool, string> check)
    {
        static string Lf(int line) => "\n"; static string CrLf(int line) => "\r\n";
        var kinds = new (string Path, byte[] Start, byte[] Line, Func<int, string> End)[]
        {
            ("crlf.txt", [], Utf8("line "), CrLf), ("feed.c", [], Utf8("a\fb\rc\u2028"), Lf), ("latin.txt", [], Latin("l\u00EFne \u00E9"), Lf), ("mark.cs", [0xEF, 0xBB, 0xBF], Utf8("line "), CrLf),
            ("mixed.txt", [], Utf8("line "), line => line % 3 == 0 ? "\r\n" : "\n"), ("open é.txt", [], Utf8("line "), line => line == 40 ? "" : "\n"),
        };
        static byte[] Text((string Path, byte[] Start, byte[] Line, Func<int, string> End) kind, bool first, bool second)
        {
            var made = new List<byte>(kind.Start);
            for (int i = 1; i <= 40; i++)
            {
                var end = Utf8(kind.End(i));
                if (i == 5 && first) made.AddRange([.. kind.Line, .. Utf8("five"), .. end, .. Utf8("and more"), .. end]);
                else made.AddRange([.. i == 38 && second ? Utf8("thirty-eight") : [.. kind.Line, .. Utf8("" + i)], .. end]);
            }
            return [.. made];
        }
        // Among equal blocks a change has to stay in its own.
        static byte[] Blocks(bool first, bool second) => Utf8("top\n" + (first ? "more 1\nmore 2\nmore 3\n" : "") + string.Concat(Enumerable.Range(0, 12).Select(i => i == 8 && second ? "begin\n  y\nend\n" : "begin\n  x\nend\n")));
        void All(string folder, bool first, bool second) { foreach (var kind in kinds) Put(folder, kind.Path, Text(kind, first, second)); Put(folder, "~blocks.txt", Blocks(first, second)); }
        foreach (int chosen in new[] { 1, 2, 3 })
        {
            var p = new Project(store, root, "chosen" + chosen); All(p.Root, false, false); p.Commit("start"); All(p.Root, true, true);
            var review = await CodeDelivery.Review(new CodeWorkspace(p.Root), "main", default);
            check(review.Patches.Length == (kinds.Length + 1) * 2, "two changes in each file: " + review.Patches.Length);
            var draft = await CodeDelivery.Draft(new CodeWorkspace(p.Root), p.Session, "main", review.Revision, "Some of it", review.Patches.Where((_, i) => (chosen & (i % 2 == 0 ? 1 : 2)) != 0).Select(x => x.Hunk.Id).ToArray(), default);
            All(p.Root, (chosen & 1) != 0, (chosen & 2) != 0); p.Run("add", "-A"); var differs = p.Run("-c", "core.quotepath=false", "diff", "--cached", "--name-status", draft.Commit);
            check(draft.Commit.Length == 40 && differs == "", "a draft of " + (chosen == 1 ? "the first changes" : chosen == 2 ? "the second ones" : "both") + " holds them and nothing else: " + differs);
        }
        var q = new Project(store, root, "parts"); All(q.Root, false, false); q.Commit("start");
        var run = await BackgroundRun.Start(q, copy => All(copy, true, true)); var fork = new CodeWorkspace(run.Copy);
        foreach (var kind in kinds)
            try
            {
                async Task One(int number) => await CodeExperiment.Apply(fork, run.Origin, kind.Path, (await CodeExperiment.Hunks(fork, run.Origin, kind.Path, default))[number].Id, default);
                string Now() => Get(q.Root, kind.Path); static string As(byte[] bytes) => Encoding.Latin1.GetString(bytes);
                await One(1); bool second = Now() == As(Text(kind, false, true));
                await One(0); check(second && Now() == As(Text(kind, true, true)), kind.Path + ": the second change alone, and then the first");
            }
            catch (Exception e) { check(false, kind.Path + ": " + e.Message); }
    }

    /// <summary>The user's own settings for diffs and patches change nothing: not in the list, not in what is applied, not in a draft.</summary>
    static async Task Settings(CodeStore store, string root, Action<bool, string> check)
    {
        var settings = new (string Name, string Values)[]
        {
            ("no prefix", "diff.noprefix=true"), ("mnemonic prefixes", "diff.mnemonicPrefix=true"), ("other prefixes", "diff.srcPrefix=old/x/ diff.dstPrefix=new/x/"),
            ("all others", "diff.suppressBlankEmpty=true diff.context=0 diff.interHunkContext=9 diff.relative=true diff.orderFile=/nowhere/order diff.algorithm=histogram diff.renames=copies diff.wordRegex=. diff.external=false " +
                "diff.colorMoved=zebra color.ui=always core.quotepath=true core.whitespace=blank-at-eol,cr-at-eol apply.whitespace=fix apply.ignoreWhitespace=change status.showUntrackedFiles=no"),
        };
        var plain = string.Concat(Enumerable.Range(1, 40).Select(i => "line " + i + " \n" + (i % 3 == 0 ? "\n" : "")));
        static string Change(string text, string line, string by) => text.Replace("line " + line + " \n", by + "\n");
        string mine = "mine\n" + Change(plain, "20", "twenty by me"), byRun = Change(Change(plain, "6", "six"), "35", "thirty-five"); int number = 0;
        foreach (var (name, values) in settings)
            try
            {
                var p = new Project(store, root, "settings" + ++number); Put(p.Root, "src/a.txt", plain); Put(p.Root, "src/gone é.txt", "gone\n"); p.Commit("start");
                foreach (var value in values.Split(' ')) p.Run("config", value.Split('=')[0], value.Split('=')[1]);
                static void Work(string folder, string byRun) { Put(folder, "src/a.txt", byRun); Put(folder, "src/new.txt", "new \n\n"); File.Delete(folder + "\\src\\gone é.txt"); }
                var run = await BackgroundRun.Start(p, copy => Work(copy, byRun)); var listed = await run.Listed();
                check(listed == "src/a.txt +2 -2, src/gone é.txt +0 -1, src/new.txt +2 -0", name + ": the list counts the lines: " + listed);
                Put(p.Root, "src/a.txt", mine); var said = await run.Apply();
                var wanted = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["src/a.txt"] = Change(Change(mine, "6", "six"), "35", "thirty-five"), ["src/new.txt"] = "new \n\n" };
                check(said.All(s => s.StartsWith("Applied ", StringComparison.Ordinal)) && Differences(wanted, Files(p.Root)) == "", name + ": the run's changes go where they belong: " + Differences(wanted, Files(p.Root)) + " · " + string.Join(" | ", said));

                // The same change as a draft pull request.
                p.Run("checkout", "-q", "--", "."); File.Delete(p.At("src/new.txt")); Work(p.Root, byRun);
                var review = await CodeDelivery.Review(new CodeWorkspace(p.Root), "main", default);
                var draft = await CodeDelivery.Draft(new CodeWorkspace(p.Root), p.Session, "main", review.Revision, "Change it", review.Patches.Select(x => x.Hunk.Id).ToArray(), default);
                p.Run("add", "-A"); var differs = p.Run("-c", "diff.orderFile=NUL", "diff", "--no-ext-diff", "--no-color", "--cached", "--name-status", draft.Commit);
                check(draft.Commit.Length == 40 && differs == "", name + ": the draft holds the files as they are: " + differs);
            }
            catch (Exception e) { check(false, name + ": " + e.Message.ReplaceLineEndings(" ")); }
    }
}
