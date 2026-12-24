using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/harness-parity.md on Windows, files part: §1 ignore rules, §5 sizes, §6 apply_patch, §7 search
/// and §13 images and documents. Fast run: Mason.CodeChecks --parity-files-checks FOLDER.</summary>
static class ParityFilesChecks
{
    static CodeAction Tool(string name, object args, string message = "") => new(message, name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public readonly List<IReadOnlyList<CodeMessage>> Seen = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Seen.Add(messages.ToArray());
            if (step > 30) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }
    sealed class SeeingModel(bool sees, Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : StepModel(next), ICodeImageReader
    {
        public Task<bool> ReadsImages(CancellationToken ct) => Task.FromResult(sees);
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        {
            // §13 requests carry images: @path in the app and mason, -i for mason exec (sent as @"full path").
            var shots = Path.Combine(root, "request-images-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(Path.Combine(shots, "ui"));
            File.WriteAllBytes(Path.Combine(shots, "ui", "a.png"), [0x89, 0x50, 0x4E, 0x47]); File.WriteAllBytes(Path.Combine(shots, "b c.jpg"), [0xFF, 0xD8]);
            File.WriteAllText(Path.Combine(shots, "notes.txt"), "x");
            var found = Mason.Code.CodeDocuments.RequestImages("Compare @ui/a.png with @\"" + Path.Combine(shots, "b c.jpg") + "\", ignore @missing.png, @notes.txt and me@ui/a.png.", shots);
            check(found.Count == 2 && found[0].EndsWith("a.png") && found[1].EndsWith("b c.jpg"), "§13 a request's @image paths (relative, quoted absolute) are attached; missing files, other files and e-mail-like text are not");
            check(Mason.Code.CodeDocuments.RequestImagesNote(found).Contains("does not declare"), "§13 without vision the model is told it cannot see the named images");
        }
        root = Path.Combine(root, "parity-files"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string> files, CodePermission permission = CodePermission.WorkspaceEdits)
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files) { var full = Path.Combine(workspace, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            var session = store.New(workspace); session.Permission = permission; session.Mode = "build"; return session;
        }
        bool approve = true;
        CodeEngine Engine(ICodeModel model) => new(store, model, (_, _) => Task.FromResult(approve), () => { });
        string Error(Action act) { try { act(); return ""; } catch (Exception e) { return e.Message; } }

        // ── §1 ignore rules ─────────────────────────────────────────────────────────────────────────────
        var ignored = Fresh("ignore", new()
        {
            [".gitignore"] = "build/\n*.log\n!keep.log\n/rootonly.txt\n# a comment\ndocs/**/draft.md\n",
            ["sub/.gitignore"] = "local.txt\n",
            [".masonignore"] = "drafts/\n",
            [".git/info/exclude"] = "excluded.txt\n",
            ["build/out.txt"] = "needle in build\n", ["x.log"] = "needle in log\n", ["keep.log"] = "needle kept\n",
            ["rootonly.txt"] = "needle root\n", ["sub/rootonly.txt"] = "needle sub\n", ["sub/local.txt"] = "needle local\n",
            ["drafts/a.txt"] = "needle draft\n", ["excluded.txt"] = "needle excluded\n", ["docs/x/y/draft.md"] = "needle deep draft\n",
            ["node_modules/pkg/index.js"] = "needle module\n", ["src/app.txt"] = "needle app\n", [".env"] = "needle secret\n", ["id_rsa"] = "needle key\n",
        });
        var scope = new CodeWorkspace(ignored.Workspace);
        var listed = scope.Files(".", 1000).Files.ToHashSet();
        check(listed.SetEquals(["keep.log", "sub/rootonly.txt", "src/app.txt", "node_modules/pkg/index.js", ".gitignore", ".masonignore", "sub/.gitignore"]),
            "listing follows nested .gitignore, .git/info/exclude and .masonignore (negation, anchoring, **), with no built-in folder list: " + string.Join(",", listed.Order()));
        using (var search = new CodeRepositorySearch(scope))
        {
            var found = search.Search(new CodeGrep("needle", Mode: "files"), default).Split('\n').ToHashSet();
            check(found.SetEquals(["keep.log", "node_modules/pkg/index.js", "src/app.txt", "sub/rootonly.txt"]), "search skips what the ignore rules hide and never searches secrets: " + string.Join(",", found.Order()));
        }
        check(scope.Read("build/out.txt").Content.Contains("needle") && scope.Read("node_modules/pkg/index.js").Content.Contains("needle"), "a path the model names is read even when the ignore rules hide it");
        check(Error(() => scope.Read(".env")).Length > 0 && Error(() => scope.Read("id_rsa")).Length > 0 && Error(() => scope.Read(".git/info/exclude")).Length > 0, "secrets are refused by name: .env, private keys and .git internals");
        var home = Path.Combine(root, "home"); Directory.CreateDirectory(home);
        check(CodeIgnore.GlobalExcludes(home, null) == Path.Combine(home, ".config", "git", "ignore") && CodeIgnore.GlobalExcludes(home, Path.Combine(root, "xdg")) == Path.Combine(root, "xdg", "git", "ignore"),
            "the global excludes file defaults to %XDG_CONFIG_HOME%\\git\\ignore, else ~/.config/git/ignore");
        File.WriteAllText(Path.Combine(home, ".gitconfig"), "[user]\n\tname = x\n[core]\n\texcludesFile = ~/my-ignore\n");
        check(CodeIgnore.GlobalExcludes(home, null) == Path.Combine(home, "my-ignore"), "core.excludesFile from the user's .gitconfig wins");

        // ── §5 sizes ────────────────────────────────────────────────────────────────────────────────────
        var big = string.Concat(Enumerable.Range(1, 60_000).Select(i => "line " + i + " of a large text file\n"));   // about 1.7 MB
        var huge = string.Concat(Enumerable.Range(1, 120_000).Select(i => "row " + i + " of a file larger than two mebibytes\n"));
        var sizes = Fresh("sizes", new() { ["big.txt"] = big, ["huge.txt"] = huge });
        check(Encoding.UTF8.GetByteCount(big) > 1024 * 1024 && new CodeWorkspace(sizes.Workspace).Read("big.txt").Content == big, "read works on a text file of more than 1 MiB (up to 2 MiB)");
        await Engine(new StepModel((_, step) => step switch
        {
            0 => Tool("read_file", new { path = "big.txt", offset = 59_999, limit = 2 }),
            1 => Tool("edit_file", new { path = "big.txt", old_text = "line 60000 of a large text file", new_text = "line 60000 edited" }),
            2 => Tool("read_file", new { path = "huge.txt" }),
            3 => Tool("read_file", new { path = "huge.txt", offset = 119_999, limit = 5 }),
            _ => Done("Done.")
        })).Run(sizes, "Edit the last line.", default);
        var sized = sizes.Activities.Where(a => a.Tool is "read_file" or "edit_file").ToArray();
        check(sized.Length == 4 && sized[1].State == "Completed" && File.ReadAllText(Path.Combine(sizes.Workspace, "big.txt")).EndsWith("line 60000 edited\n"), "edit_file works on a file of more than 1 MiB");
        check(sized[2].State == "Completed" && sized[2].Result.Contains("Read more with offset=") && sized[3].Result.Contains("120000\trow 120000"), "read_file pages a file larger than 2 MiB with offset and limit");
        var longReply = new string('x', 200_000);
        check(CodeProtocol.Parse(JsonSerializer.Serialize(new { version = 1, message = longReply, tool = (object?)null })).Message.Length == 200_000 &&
              CodeProtocol.Parse(JsonSerializer.Serialize(new { version = 1, message = new string('m', 5000), tool = new { name = "write_file", arguments = new { path = "a.txt", content = longReply } } })).Tool == "write_file",
            "a reply is never refused for its length");

        // ── §6 apply_patch ──────────────────────────────────────────────────────────────────────────────
        var patching = Fresh("patch", new() { ["a.txt"] = "one\ntwo\nthree\nfour\nfive\n", ["gone.txt"] = "bye\n", ["old.txt"] = "alpha\nbeta\n", ["crlf.txt"] = "x\r\ny\r\nz\r\n" });
        const string patch = "*** Begin Patch\n*** Add File: new/added.txt\n+hello\n+world\n*** Update File: a.txt\n@@ two\n three\n-four\n+FOUR\n five\n*** Delete File: gone.txt\n*** Update File: old.txt\n*** Move to: moved/renamed.txt\n@@\n alpha\n-beta\n+BETA\n*** Update File: crlf.txt\n x\n-y\n+Y\n*** End Patch\n";
        await Engine(new StepModel((_, step) => step == 0 ? Tool("apply_patch", new { input = patch }) : Done("Patched."))).Run(patching, "Apply the patch.", default);
        var applied = patching.Activities.Single(a => a.Tool == "apply_patch");
        string P(string relative) => Path.Combine(patching.Workspace, relative);
        check(applied.State == "Completed" && File.ReadAllText(P("new/added.txt")) == "hello\nworld\n" && File.ReadAllText(P("a.txt")) == "one\ntwo\nthree\nFOUR\nfive\n" &&
              !File.Exists(P("gone.txt")) && !File.Exists(P("old.txt")) && File.ReadAllText(P("moved/renamed.txt")) == "alpha\nBETA\n" && File.ReadAllText(P("crlf.txt")) == "x\r\nY\r\nz\r\n",
            "apply_patch adds, updates with @@ context, deletes and moves files, keeping CRLF line endings: " + applied.Result);
        check(applied.Result.Contains("Created new/added.txt") && applied.Result.Contains("Edited a.txt") && applied.Result.Contains("Deleted gone.txt"), "apply_patch reports each file with its changed lines");
        check(patching.Changes.Count(c => !c.Restored) == 6 && patching.Changes.Single(c => c.Path == "gone.txt").AfterMissing, "every file apply_patch touched is a change the user can keep or undo");
        CodeChangeDecisions.Undo(store, patching, "gone.txt"); CodeChangeDecisions.Undo(store, patching, "a.txt");
        check(File.ReadAllText(P("gone.txt")) == "bye\n" && File.ReadAllText(P("a.txt")) == "one\ntwo\nthree\nfour\nfive\n", "undo brings back a file apply_patch deleted, and one it updated");
        check(CodePatch.Apply("a\n  b  \nc\n", CodePatch.Parse("*** Begin Patch\n*** Update File: f\n a\n-b\n+B\n*** End Patch")[0].Hunks, "f") == "a\nB\nc\n", "a hunk matches ignoring surrounding spaces when it must");
        check(Error(() => CodePatch.Parse("*** Update File: a.txt\n*** End Patch")) == "The patch must start with *** Begin Patch." &&
              Error(() => CodePatch.Parse("*** Begin Patch\n*** Update File: a.txt\n-x\n")) == "The patch must end with *** End Patch." &&
              Error(() => CodePatch.Parse("*** Begin Patch\n*** Add File: b.txt\nno plus\n*** End Patch")) == "Line 3 of the patch: every line of an added file starts with +." &&
              Error(() => CodePatch.Parse("*** Begin Patch\n*** Frobnicate: a\n*** End Patch")).StartsWith("Line 2 of the patch: expected *** Add File:"),
            "a malformed patch names the line that is wrong, with the Linux and macOS wording");
        var refused = Fresh("patch-refused", new() { ["a.txt"] = "one\ntwo\n", ["b.txt"] = "keep\n" });
        await Engine(new StepModel((_, step) =>
        {
            if (step == 1) File.WriteAllText(Path.Combine(refused.Workspace, "a.txt"), "one\nchanged by the user\n");
            return step switch
            {
                0 => Tool("read_file", new { path = "a.txt" }),
                1 => Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: a.txt\n one\n-two\n+TWO\n*** End Patch" }),
                2 => Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: b.txt\n-missing\n+x\n*** Delete File: a.txt\n*** End Patch" }),
                _ => Done("Stopped.")
            };
        })).Run(refused, "Patch a.txt.", default);
        var tries = refused.Activities.Where(a => a.Tool == "apply_patch").ToArray();
        check(tries.Length == 2 && tries[0].State == "Failed" && tries[0].Result.Contains("changed since you last read it") && File.ReadAllText(Path.Combine(refused.Workspace, "a.txt")).Contains("changed by the user"),
            "apply_patch goes through the same staleness check as edit_file");
        check(tries[1].State == "Failed" && tries[1].Result.StartsWith("Hunk 1 of b.txt does not match the file.") && File.Exists(Path.Combine(refused.Workspace, "a.txt")),
            "nothing is written unless every part of the patch applies");
        var reviewed = Fresh("patch-review", new() { ["a.txt"] = "one\n" }, CodePermission.ReviewEdits);
        approve = false;
        await Engine(new StepModel((_, step) => step == 0 ? Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: a.txt\n-one\n+ONE\n*** End Patch" }) : Done("Declined."))).Run(reviewed, "Patch it.", default);
        approve = true;
        check(reviewed.Activities.Single(a => a.Tool == "apply_patch").State == "Denied" && File.ReadAllText(Path.Combine(reviewed.Workspace, "a.txt")) == "one\n", "apply_patch is reviewed like edit_file at Ask before changes");
        var plan = Fresh("patch-plan", new() { ["a.txt"] = "one\n" }, CodePermission.ReadOnly);
        check(!CodeSchema.Available(plan).Contains("apply_patch") && !CodeSchema.Available(patching).Contains("apply_patch") && CodeSchema.Available(patching).Contains("edit_file") && !CodeSchema.Available(plan).Contains("edit_file"),
            "harness-like-codex-claude §3: apply_patch still runs but is not offered; edit_file is offered when the run can edit, and not at Plan");
        var definitions = CodeSchema.NativeTools(CodeSchema.Available(patching));
        check(definitions.GetRawText().Length <= 32_000, "the offered tool definitions stay within the server request limit (" + definitions.GetRawText().Length + " characters)");

        // ── §7 search ───────────────────────────────────────────────────────────────────────────────────
        var searching = Fresh("search", new()
        {
            ["src/a.cs"] = "int Total = 1;\nint total = 2;\n// TOTAL here\nvar x = Total + total;\n",
            ["src/b.ts"] = "const totals = [1, 2];\nexport function total() {}\n",
            ["notes.md"] = "line one\nline two\nTotal: 3\nline four\nline five\n",
            [".gitignore"] = "out/\n", ["out/gen.cs"] = "Total generated\n",
        });
        var searchScope = new CodeWorkspace(searching.Workspace);
        string Search(object args) { using var s = new CodeRepositorySearch(searchScope); return s.Search(CodeRepositorySearch.Query(JsonSerializer.SerializeToElement(args)), default); }
        bool BothWays(Func<string> run, out string result)
        {
            CodeRepositorySearch.UseRipgrep = false; var builtIn = run(); CodeRepositorySearch.UseRipgrep = true; result = run();
            return result == builtIn;
        }
        check(Search(new { pattern = "total" }).Split('\n').Length == 7 && Search(new { pattern = "total", case_sensitive = true }).Split('\n').Length == 4, "the pattern is literal and case-insensitive unless case_sensitive");
        check(Search(new { pattern = @"\btotal\b", regex = true, case_sensitive = true }) == "src/a.cs:2: int total = 2;\nsrc/a.cs:4: var x = Total + total;\nsrc/b.ts:2: export function total() {}", "regex: true reads the pattern as a regular expression");
        check(Search(new { pattern = "a.b", regex = false }) == "No matches." && Search(new { pattern = "total(" }) == "src/b.ts:2: export function total() {}" && Error(() => Search(new { pattern = "x(y", regex = true })).StartsWith("The pattern is not a valid regular expression"), "a literal pattern is never read as a regular expression");
        check(Search(new { pattern = "Total:", context = 1 }) == "notes.md-2- line two\nnotes.md:3: Total: 3\nnotes.md-4- line four", "context lines come around each match, marked with -");
        check(Search(new { pattern = "total", output_mode = "files" }) == "notes.md\nsrc/a.cs\nsrc/b.ts" && Search(new { pattern = "total", output_mode = "count" }) == "notes.md: 1\nsrc/a.cs: 4\nsrc/b.ts: 2", "output_mode files and count");
        check(Search(new { query = "total", path = "src", glob = "*.ts" }) == "src/b.ts:1: const totals = [1, 2];\nsrc/b.ts:2: export function total() {}" && Search(new { pattern = "Total", path = "notes.md" }) == "notes.md:3: Total: 3",
            "path (a folder or one file) and glob narrow the search; query is still read");
        check(Error(() => Search(new { pattern = "x", output_mode = "all" })) == "output_mode is lines, files or count.", "an unknown output_mode is refused with the Linux wording");
        var rg = CodeRepositorySearch.Ripgrep(null);
        if (rg != null)
        {
            bool same = BothWays(() => Search(new { pattern = "total" }), out _) && BothWays(() => Search(new { pattern = @"to\w+", regex = true, context = 2 }), out _) &&
                BothWays(() => Search(new { pattern = "TOTAL", case_sensitive = true, output_mode = "count" }), out _) && BothWays(() => Search(new { pattern = "Total", glob = "**/*.cs" }), out var last) && !last.Contains("out/");
            check(same, "ripgrep (" + rg + ") and the built-in scanner give the same results with the same ignore rules");
        }
        else Console.WriteLine("NOTE ripgrep is not installed or bundled here, so the ripgrep comparison did not run.");
        var paged = Fresh("search-paged", new() { ["many.txt"] = string.Concat(Enumerable.Range(1, 150).Select(i => "hit " + i + "\n")) });
        await Engine(new StepModel((messages, step) => step switch
        {
            0 => Tool("search_files", new { pattern = "hit" }),
            1 => Tool("search_next", new { cursor = "100" }),
            _ => Done("Found them.")
        })).Run(paged, "Find hits.", default);
        var pages = paged.Activities.Where(a => a.Tool is "search_files" or "search_next").ToArray();
        check(pages[0].Result.EndsWith("[There may be more matches. Continue with search_next and cursor \"100\".]") && pages[1].Result.StartsWith("many.txt:101: hit 101") && pages[1].Result.EndsWith("many.txt:150: hit 150"),
            "search returns 100 matches and search_next goes on from the cursor");

        // ── §13 images and documents ────────────────────────────────────────────────────────────────────
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var notebook = JsonSerializer.Serialize(new { cells = new object[] {
            new { cell_type = "markdown", source = new[] { "# Title\n", "text" } },
            new { cell_type = "code", source = "print(1 + 1)", outputs = new object[] { new { output_type = "stream", text = new[] { "2\n" } }, new { output_type = "error", ename = "ValueError", evalue = "bad" } } } } });
        var docs = Fresh("documents", new() { ["nb.ipynb"] = notebook });
        File.WriteAllBytes(Path.Combine(docs.Workspace, "dot.png"), png);
        File.WriteAllBytes(Path.Combine(docs.Workspace, "hello.pdf"), Pdf("Hello from a PDF"));
        var seeing = new SeeingModel(true, (_, step) => step switch
        {
            0 => Tool("read_file", new { path = "dot.png" }) with { More = [Tool("read_file", new { path = "nb.ipynb" })] },
            1 => Tool("read_file", new { path = "hello.pdf" }),
            _ => Done("Seen.")
        });
        await Engine(seeing).Run(docs, "Look at the files.", default);
        var reads = docs.Activities.Where(a => a.Tool == "read_file").ToArray();
        var pictures = docs.Messages.Where(m => m.Images is { Count: > 0 }).ToArray();
        check(reads[0].Result.StartsWith("[dot.png: an image") && pictures.Length == 1 && pictures[0].Images![0].StartsWith("data:image/png;base64,") && pictures[0].Content == "The images read_file returned: dot.png." &&
              docs.Messages.IndexOf(pictures[0]) > docs.Messages.FindLastIndex(m => m.Content.Contains("\"tool_result\":\"read_file\"") && m.Content.Contains("Cell 1")),
            "read_file returns an image as a picture after the response's results when the model declares vision");
        check(reads[1].Result.Contains("[Cell 1 · markdown]") && reads[1].Result.Contains("print(1 + 1)") && reads[1].Result.Contains("[Output]") && reads[1].Result.Contains("ValueError: bad"), "a notebook comes back as text with its cells and outputs");
        check(reads[2].State == "Completed" && reads[2].Result.Contains("Hello from a PDF"), "a PDF comes back as text (" + (CodeDocuments.PdfToText(null) ?? "Mason's own PDF reader") + "): " + reads[2].Result);
        check(CodeDocuments.BuiltInText(Pdf("Built in reader")).Contains("Built in reader"), "Mason's own PDF reader finds the text of a compressed page");
        var blind = Fresh("documents-blind", new());
        File.WriteAllBytes(Path.Combine(blind.Workspace, "dot.png"), png);
        await Engine(new SeeingModel(false, (_, step) => step == 0 ? Tool("read_file", new { path = "dot.png" }) : Done("Noted."))).Run(blind, "Look at it.", default);
        check(blind.Activities.Single(a => a.Tool == "read_file").Result.Contains("does not declare image input") && !blind.Messages.Any(m => m.Images != null), "an image is a short text note when the model does not declare vision");
        var wire = CodeNativeProtocol.Project([new CodeMessage("system", "s"), new CodeMessage("user", "The images read_file returned: dot.png.") { Images = ["data:image/png;base64,AAAA"] }]);
        check(wire[1].Images is { Count: 1 }, "the picture travels to the model server with its message");
    }

    /// <summary>A one-page PDF whose content stream is compressed with FlateDecode, with a correct cross-reference table.</summary>
    static byte[] Pdf(string text)
    {
        var content = Encoding.ASCII.GetBytes("BT /F1 18 Tf 72 720 Td (" + text + ") Tj ET");
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Optimal, true)) z.Write(content);
        var stream = packed.ToArray();
        var output = new MemoryStream(); var offsets = new List<long>();
        void Write(string s) => output.Write(Encoding.ASCII.GetBytes(s));
        Write("%PDF-1.4\n");
        offsets.Add(output.Position); Write("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        offsets.Add(output.Position); Write("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        offsets.Add(output.Position); Write("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>\nendobj\n");
        offsets.Add(output.Position); Write("4 0 obj\n<< /Length " + stream.Length + " /Filter /FlateDecode >>\nstream\n"); output.Write(stream); Write("\nendstream\nendobj\n");
        offsets.Add(output.Position); Write("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");
        long xref = output.Position;
        Write("xref\n0 6\n0000000000 65535 f \n" + string.Concat(offsets.Select(o => o.ToString("D10") + " 00000 n \n")) + "trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
        return output.ToArray();
    }
}
