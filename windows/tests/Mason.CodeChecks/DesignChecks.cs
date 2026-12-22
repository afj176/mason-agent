using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/design-tools.md §7 and §9.5: the design state from files, the watcher's one event, view_design,
/// the capture step, both skills, cards from a run, comments, text edits, knobs, variants, exports, the CLI's words and
/// the hand-off arguments.</summary>
static class DesignChecks
{
    /// <summary>design-canvas.md §1, §4 and §5: the shared grouping cases, a run's reserved places and the draw request.</summary>
    static void Board(Action<bool, string> check)
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "shared", "tests", "design-board.json"))) root = Path.GetDirectoryName(root);
        check(root != null, "the shared design-board cases are found");
        using var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(root!, "shared", "tests", "design-board.json")));
        foreach (var c in cases.RootElement.GetProperty("groups").EnumerateArray())
        {
            var frames = c.GetProperty("frames").EnumerateArray().Select(f =>
            {
                string? Text(string name) => f.TryGetProperty(name, out var p) ? p.GetString() : null;
                var path = Text("path")!;
                int w = f.GetProperty("w").GetInt32(), h = f.GetProperty("h").GetInt32();
                return CodeDesign.Describe(path, "design", Text("kind") == "svg" ? $"<svg viewBox=\"0 0 {w} {h}\"></svg>"
                    : $"<meta name=\"mason:frame\" content=\"{w}x{h}\">" + (Text("declared") is { } kind ? $"<meta name=\"mason:kind\" content=\"{kind}\">" : ""));
            }).ToArray();
            string? start = c.GetProperty("start").GetString();
            var got = CodeDesignBoard.Cards(frames, "design", start).Select(k => string.Join("|", k.Path, k.Group, k.Page, k.Size, k.Title, k.Unit)).ToArray();
            var want = c.GetProperty("expected").EnumerateArray().Select(e => string.Join("|", new[] { "path", "group", "page", "size", "title", "unit" }.Select(n => e.GetProperty(n).GetString()))).ToArray();
            check(got.SequenceEqual(want), "design groups: " + c.GetProperty("name").GetString() + ": " + string.Join("; ", got));
        }
        DesignFrame Frame(string path, int w = 1440, int h = 900) => CodeDesign.Describe("design/" + path, "design", $"<meta name=\"mason:frame\" content=\"{w}x{h}\">");
        string Ask(string size, params DesignFrame[] frames) { var cards = CodeDesignBoard.Cards(frames, "design", null); return CodeDesignBoard.DrawRequest(cards, size, CodeDesignBoard.Missing(cards, size)); }
        check(Ask("Phone", Frame("home.html"), Frame("faq.html"), Frame("food.html"), Frame("mobile-home.html", 390, 844))
            == "Draw the phone version of these pages: design/faq.html, design/food.html. Save them as design/mobile-faq.html, design/mobile-food.html at 390x844. Match design/mobile-home.html.", "the draw request names the pages, the new names, the size and the page to match");
        check(Ask("Phone", Frame("home.html"), Frame("faq.html"), Frame("home.phone.html", 375, 812))
            == "Draw the phone version of design/faq.html. Save it as design/faq.phone.html at 375x812. Match design/home.phone.html.", "new names follow the project's own pattern");
        check(Ask("Desktop", Frame("home.html"), Frame("phone/home.html", 390, 844), Frame("phone/faq.html", 390, 844))
            == "Draw the desktop version of design/phone/faq.html. Save it as design/desktop-faq.html at 1440x900. Match design/home.html.", "a page only drawn for a phone can be asked for on a desktop");
        check(CodeDesignBoard.Missing(CodeDesignBoard.Cards([Frame("a.html"), Frame("b.html")], "design", null), "Phone").Count == 0, "with one size nothing is missing");
        check(CodeDesignBoard.Count(2, "page", 9) == "2 of 9 pages" && CodeDesignBoard.Count(1, "piece") == "1 piece" && CodeDesignBoard.Count(3, "slide") == "3 slides", "group counts read as the spec says");

        var work = Path.Combine(Path.GetTempPath(), "mason-board-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(work, "design"));
        try
        {
            File.WriteAllText(Path.Combine(work, "design", "home.html"), "<meta name=\"mason:frame\" content=\"390x844\"><a href=\"shop.html\">Shop</a><a href=\"home.html\">Home</a><a href=\"../readme.html\">No</a>");
            var idle = DesignState.Load(work);
            var running = new DesignState { Workspace = work, Folder = "design", Frames = idle.Frames, DeferMissingLinks = true };
            var places = CodeDesignBoard.Places(running);
            check(CodeDesignBoard.Places(idle).Count == 0 && places.Single() is { Path: "design/shop.html", Waiting: true, Size: "Phone", Width: 390, Title: "Shop" }, "a run's links to frames that do not exist yet reserve places, at the linking page's size");
            DesignFrame Drawn(string text) => CodeDesignBoard.Frames(new DesignState { Workspace = work, Folder = "design", Frames = idle.Frames, DeferMissingLinks = true, Drawing = new Dictionary<string, string> { ["design/shop.html"] = text } }).Single(f => f.Path == "design/shop.html");
            check(Drawn("<!doctype html><html>").Size == "390×844" && Drawn("<meta name=\"mason:frame\" content=\"834x1194\">").Size == "834×1194", "a frame being drawn keeps its place's size until it says its own");
        }
        finally { Directory.Delete(work, true); }
    }

    /// <summary>design-canvas.md §6 and §7: the shared cases for Look and Match, what Keep writes, and Leave it.</summary>
    static void Look(Action<bool, string> check)
    {
        var root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "shared", "tests", "design-look.json"))) root = Path.GetDirectoryName(root);
        check(root != null, "the shared design-look cases are found");
        using var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(root!, "shared", "tests", "design-look.json")));
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string Json(object value) => JsonSerializer.Serialize(value, web);
        string Want(JsonElement e) => JsonSerializer.Serialize(e, web);
        foreach (var c in cases.RootElement.GetProperty("looks").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var look = DesignLook.Read(c.GetProperty("css").GetString()!, c.GetProperty("pages").EnumerateArray().Select(p => p.GetString()!));
            var read = Json(new { look.Colours, look.Spaces, look.Corners, look.Sizes, look.Corner, look.OwnCorners, fontSizes = look.FontSizes.Select(f => new object[] { f.Name, f.Px }) });
            check(read == Want(c.GetProperty("read")), "look: " + name + ": " + read);
            foreach (var s in c.GetProperty("states").EnumerateArray())
            {
                var got = Json(look.Changes(s.GetProperty("state").Deserialize<DesignLookState>(web)!).Select(v => new[] { v.Name, v.Value }));
                check(got == Want(s.GetProperty("expected")), "look values: " + name + ": " + got);
            }
            foreach (var s in c.GetProperty("shuffles").EnumerateArray())
            {
                var next = look.Shuffled(DesignLookState.None, s.GetProperty("angle").GetDouble(), s.GetProperty("set").GetInt32());
                check(Json(look.Colours.Select(f => new[] { f.Base, next.Colours[f.Base] })) == Want(s.GetProperty("expected")), "shuffle: " + name);
            }
        }
        foreach (var c in cases.RootElement.GetProperty("matches").EnumerateArray())
        {
            var cards = c.GetProperty("cards").EnumerateArray().Select(k => new DesignCard(k.GetProperty("path").GetString()!, 1440, 900, k.GetProperty("group").GetString()!, 0, null, k.GetProperty("size").GetString(), k.GetProperty("title").GetString()!)).ToArray();
            var got = Json(DesignMatch.Find(cards, c.GetProperty("parts").Deserialize<Dictionary<string, DesignParts>>(web)!, c.GetProperty("tokens").EnumerateArray().Select(t => (t[0].GetString()!, t[1].GetDouble())).ToArray(),
                c.GetProperty("linked").Deserialize<HashSet<string>>()!));
            check(got == Want(c.GetProperty("expected")), "match: " + c.GetProperty("name").GetString() + ": " + got);
        }
        foreach (var c in cases.RootElement.GetProperty("titles").EnumerateArray())
            check(DesignMatch.UseTitle(c.GetProperty("html").GetString()!, c.GetProperty("token").GetString()!) == c.GetProperty("expected").GetString(), "use a title size: " + c.GetProperty("name").GetString());

        var work = Path.Combine(Path.GetTempPath(), "mason-look-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(work, "design"));
        try
        {
            var file = Path.Combine(work, "design", "tokens.css");
            File.WriteAllText(file, "/* --accent: old */\r\n:root { --accent: #2563eb; --accent-2:#1d4ed8 /* hover */; --x--accent: 1px }\r\n@media print { :root { --accent: #000 } }", new UTF8Encoding(true));
            int kept = CodeDesign.KeepLook(work, "design/tokens.css", [("--accent", "#112233"), ("--accent-2", "#445566"), ("--gone", "1px")]);
            var bytes = File.ReadAllBytes(file);
            check(kept == 2 && bytes is [0xEF, 0xBB, 0xBF, ..] && File.ReadAllText(file) == "/* --accent: old */\r\n:root { --accent: #112233; --accent-2:#445566 /* hover */; --x--accent: 1px }\r\n@media print { :root { --accent: #000 } }", "Keep writes each value where it is declared: " + File.ReadAllText(file));
            bool refused = false; try { CodeDesign.KeepLook(work, "design/tokens.css", [("--accent", "red; } body { color: red")]); } catch (ArgumentException) { refused = true; }
            check(refused, "a value cannot leave its declaration");
            File.WriteAllText(Path.Combine(work, "design", "DESIGN.md"), "# Test design system");
            foreach (var (page, token) in new[] { ("a", "big"), ("b", "big"), ("c", "small") }) File.WriteAllText(Path.Combine(work, "design", page + ".html"), $"<meta name=\"mason:frame\" content=\"1440x900\"><link rel=\"stylesheet\" href=\"tokens.css\"><style>h1{{font-size:var(--{token})}}</style><h1>{page}</h1>");
            File.WriteAllText(file, ":root{--big:60px;--small:40px}");
            var state = DesignState.Load(work); var cards = CodeDesignBoard.Cards(state.Frames, "design", null);
            DesignParts Part(double title) => new(title, null, 0, null, 0, null);
            var parts = new Dictionary<string, DesignParts> { ["design/a.html"] = Part(60), ["design/b.html"] = Part(60), ["design/c.html"] = Part(40) };
            IReadOnlyList<DesignMatchFinding> Found() => DesignMatch.Of(DesignState.Load(work), cards, parts, DesignLook.Of(state));
            check(Found().Single() is { Uses.Count: 2 } first && first.Uses[0] is { Token: "--big", Paths: ["design/c.html"] }, "findings come from the project's files");
            DesignMatch.LeaveIt(work, Found().Single().Key);
            check(Found().Count == 0, "Leave it is remembered");
            parts["design/c.html"] = Part(30); check(Found().Count == 0, "another size on the same page stays left");
            parts["design/b.html"] = Part(40); parts["design/c.html"] = Part(40); check(Found().Count == 1, "a different finding is said");
        }
        finally { Directory.Delete(work, true); }
    }

    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step > 30) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }
    /// <summary>A model that takes a moment per call and counts how many calls are in flight at once.</summary>
    sealed class SlowModel(Func<IReadOnlyList<CodeMessage>, CodeAction> next) : ICodeModel
    {
        int inFlight;
        public int Most;
        public async Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            Most = Math.Max(Most, Interlocked.Increment(ref inFlight));
            try { await Task.Delay(60, ct); return next(messages); }
            finally { Interlocked.Decrement(ref inFlight); }
        }
    }
    sealed class Sink : ICodeLiveSink
    {
        public readonly List<(string Path, string Content)> Content = [];
        public void ModelCallStarted(string purpose, string? label = null) { }
        public void ModelCallEnded(string purpose) { }
        public void Reasoning(string delta) { }
        public void Text(string delta) { }
        public void ToolCallStarted(string name) { }
        public void ToolArgs(string? path, int characters, int lines) { }
        public void ToolContent(string path, string content) => Content.Add((path, content));
    }
    static (int W, int H) PngSize(byte[] png) => ((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19], (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);

    const string Tokens = """
        :root {
          --color-accent: #3366ff;
          --color-ink: rgb(20, 20, 30);
          --space-4: 16px;
          --radius-card: 8px;
          --font-body: "Inter", sans-serif;
          --text-scale: 1.25;
        }
        """;
    const string Home = """
        <!doctype html><html><head><meta name="mason:frame" content="1440x900"><title>Home</title>
        <link rel="stylesheet" href="tokens.css">
        <style>
          :root { --hero-gap: 24px; /* knob: Hero gap, 0–64 */ --hero-tint: #ffeecc; /* knob: Hero tint */ }
          body { margin: 0; font-family: var(--font-body); background: url(assets/dot.svg); }
          .hero { padding: var(--hero-gap); background: var(--hero-tint); }
        </style></head>
        <body><header class="hero"><h1>Welcome home</h1><a class="cta">Sign up</a></header><main><p>Sign up today.</p><img src="assets/dot.svg" alt="dot"></main></body></html>
        """;

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "design");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        var workspace = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        string D(string p) => Path.Combine(workspace, "design", p.Replace('/', Path.DirectorySeparatorChar));
        void Put(string p, string text) { Directory.CreateDirectory(Path.GetDirectoryName(D(p))!); File.WriteAllText(D(p), text); }
        Put("DESIGN.md", "Intro line\n# Acme design system\n\nColours…\n");
        Put("tokens.css", Tokens);
        Put("home.html", Home);
        Put("home.v2.html", Home.Replace("Welcome home", "Hello again"));
        Put("phone.html", "<!doctype html><meta content=\"390x844\" name=\"mason:frame\"><p>Phone</p>");
        Put("plain.html", "<!doctype html><p>No size</p>");
        Put("pitch/01-title.html", "<!doctype html><h1>Pitch</h1>");
        Put("pitch/02-next.html", "<!doctype html><h1>Next</h1>");
        Put("icons/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 48\"><rect width=\"64\" height=\"48\" fill=\"#36f\"/></svg>");
        Put("assets/dot.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 4 4\"><circle cx=\"2\" cy=\"2\" r=\"1\"/></svg>");
        Put("old/retired.html", "<p>old</p>");
        Put("ds-brand/sample.html", "<p>system sample</p>");
        Put("brand/DESIGN.md", "# Brand\n");
        Put("brand/tokens.css", ":root{--color-accent:#ff0000;}");

        // ── state from files (§9.1) ─────────────────────────────────────────────────────────
        var state = DesignState.Load(workspace);
        var paths = state.Frames.Select(f => f.Path).ToArray();
        check(paths.SequenceEqual(["design/home.html", "design/home.v2.html", "design/icons/logo.svg", "design/phone.html", "design/pitch/01-title.html", "design/pitch/02-next.html", "design/plain.html"], StringComparer.OrdinalIgnoreCase),
            "frames are the .html and .svg under design/, sorted, without old/, assets/ and ds*/: " + string.Join(", ", paths));
        check(state.Frame("design/home.html") is { Width: 1440, Height: 900, Kind: "page", Deck: null } && state.Frame("design/phone.html") is { Width: 390, Height: 844 },
            "sizes come from <meta name=\"mason:frame\"> in either attribute order");
        check(state.Frame("design/icons/logo.svg") is { Width: 64, Height: 48, Kind: "svg", Deck: null }, "an SVG frame takes its viewBox size");
        check(state.Frame("design/pitch/01-title.html") is { Width: 1920, Height: 1080, Kind: "slide", Deck: "design/pitch" } && state.Frame("design/plain.html") is { Width: 1440, Height: 900 },
            "a slide in a deck folder is 1920×1080 and other frames 1440×900 by default");
        check(state.Frame("design/home.v2.html")?.VariantOf == "design/home.html" && state.Frame("design/home.html")?.VariantOf == null, "name.vN.html is a variant of name.html");
        check(state.System is { Name: "Acme", Folder: "design", DesignMd: "design/DESIGN.md", TokensCss: "design/tokens.css" } && state.Systems.Count == 2 && state.Systems[1].Name == "Brand",
            "the design system is DESIGN.md's first heading without \"design system\", and design/NAME/ systems are listed: " + state.System?.Name);
        check(state.Tokens.Count == 6 && state.Tokens.First(t => t.Name == "--color-accent").Kind == "color" && state.Tokens.First(t => t.Name == "--color-ink").Kind == "color"
            && state.Tokens.First(t => t.Name == "--space-4").Kind == "length" && state.Tokens.First(t => t.Name == "--text-scale").Kind == "number" && state.Tokens.First(t => t.Name == "--font-body").Kind == "other",
            "tokens are the custom properties of tokens.css with their kinds");
        var knobs = state.Knobs("design/home.html");
        check(knobs.First() is { Label: "Hero gap", Variable: "--hero-gap", Value: "24px", Kind: "length", Min: 0, Max: 64, Source: "frame" } && knobs.Any(k => k is { Label: "Hero tint", Kind: "color", Source: "frame" })
            && knobs.Count(k => k.Source == "tokens") == 4, "knobs are the frame's declared ones then its colour and length tokens: " + string.Join(", ", knobs.Select(k => k.Label + "=" + k.Value + "/" + k.Source)));
        CodeDesign.ChooseSystem(workspace, "design/brand");
        check(DesignState.Load(workspace).System?.Name == "Brand" && DesignState.Load(workspace).Tokens.Single().Value == "#ff0000", "the system picked in the tab is saved per project and its tokens used");
        CodeDesign.ChooseSystem(workspace, "design");
        var doop = Directory.CreateDirectory(Path.Combine(root, "doop")).FullName;
        Directory.CreateDirectory(Path.Combine(doop, "designs")); File.WriteAllText(Path.Combine(doop, "designs", "landing.html"), "<p>doop</p>"); File.WriteAllText(Path.Combine(doop, "designs", "tokens.css"), ":root{--color-bg:#fff}");
        var doopState = DesignState.Load(doop);
        check(doopState.Folder == "designs" && doopState.Frames.Single().Path == "designs/landing.html" && doopState.Tokens.Single().Name == "--color-bg", "doop exports in designs/ open as they are");

        // ── the one event (§9.1) ────────────────────────────────────────────────────────────
        var events = new List<IReadOnlyList<string>>();
        void Heard(string w, IReadOnlyList<string> p) { if (w.Equals(Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase)) lock (events) events.Add(p); }
        CodeDesign.Changed += Heard;
        using (new DesignWatcher(workspace))
        {
            await Task.Delay(100);
            File.WriteAllText(D("a.html"), "<p>a</p>"); File.WriteAllText(D("b.html"), "<p>b</p>"); File.AppendAllText(D("a.html"), "<p>more</p>");
            File.WriteAllText(Path.Combine(workspace, "outside.txt"), "not design");
            await Task.Delay(600);
        }
        lock (events) check(events.Count == 1 && events[0].Contains("design/a.html") && events[0].Contains("design/b.html") && !events[0].Contains("outside.txt"),
            "the watcher raises one designChanged event for a burst of writes, debounced, with every design path: " + string.Join(" | ", events.Select(e => string.Join(",", e))));
        File.Delete(D("a.html")); File.Delete(D("b.html"));

        // ── streaming: a frame fills in while write_file streams (§4.1) ─────────────────────
        var sink = new Sink();
        var stream = new CodeActionStream(sink);
        var action = JsonSerializer.Serialize(new { version = 2, message = "", tools = new[] { new { name = "write_file", arguments = new { path = "design/live.html", content = "<h1>Live</h1>\n<p>Streaming</p>" } } } });
        foreach (var chunk in action.Chunk(7)) stream.Feed(new string(chunk));
        check(sink.Content.Count > 2 && sink.Content[^1] == ("design/live.html", "<h1>Live</h1>\n<p>Streaming</p>") && sink.Content[0].Content.Length < sink.Content[^1].Content.Length,
            "write_file content into a design frame is reported as it streams, growing to the whole text");
        var notDesign = new Sink(); var other = new CodeActionStream(notDesign);
        other.Feed(JsonSerializer.Serialize(new { version = 2, message = "", tools = new[] { new { name = "write_file", arguments = new { path = "src/app.js", content = "x" } } } }));
        check(notDesign.Content.Count == 0, "files outside design/ are not streamed as frames");

        // ── tools and skills (§9.2) ─────────────────────────────────────────────────────────
        using var store = new CodeStore(Path.Combine(root, "profile"));
        var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
        check(CodeSchema.Available(session).Contains("view_design"), "view_design is offered when the project has design/");
        var bare = store.New(Directory.CreateDirectory(Path.Combine(root, "bare")).FullName);
        check(!CodeSchema.Available(bare).Contains("view_design"), "a project without design/ does not get view_design up front");
        await new CodeEngine(store, new StepModel((_, step) => step == 0 ? Tool("enable_tools", new { group = "design" }) : Done("Loaded.")), (_, _) => Task.FromResult(true), () => { }).Run(bare, "Load the design tools.", default);
        var loaded = bare.Activities.Single(a => a.Tool == "enable_tools");
        check(loaded.State == "Completed" && loaded.Result.Contains("view_design(") && CodeToolCatalog.Find("view_design")?.Group == "design", "enable_tools group design loads view_design at any level, listed in the Design group: " + loaded.State + " " + loaded.Result.Split('\n')[0]);
        var native = CodeSchema.NativeTools(new HashSet<string>(["view_design", "enable_tools", "browse_page"]));
        var view = native.EnumerateArray().Single(t => t.GetProperty("function").GetProperty("name").GetString() == "view_design").GetProperty("function");
        check(view.GetProperty("description").GetString() == "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame you write before you finish."
            && view.GetProperty("parameters").GetProperty("required").EnumerateArray().Single().GetString() == "path" && view.GetProperty("parameters").GetProperty("properties").TryGetProperty("region", out _),
            "view_design's description and parameters are the spec's words");
        var browse = native.EnumerateArray().Single(t => t.GetProperty("function").GetProperty("name").GetString() == "browse_page").GetProperty("function");
        check(browse.GetProperty("parameters").GetRawText().Contains("\"capture\"") && CodeSchema.Available(bare).Contains("browse_page"), "browse_page offers the capture step, and is offered without a design folder");
        check(native.EnumerateArray().Single(t => t.GetProperty("function").GetProperty("name").GetString() == "enable_tools").GetProperty("function").GetProperty("parameters").GetRawText().Contains("\"design\""), "enable_tools can load the design group");
        var designSkill = CodeBuiltInSkills.All.Single(s => s.Name == "design");
        // run-fixes.md §6: the ask-first text comes before design-tools §9.2's.
        check(designSkill.Text.StartsWith(CodeBuiltInSkills.AskFirstText + " Design work in this project lives in design/. A frame is one self-contained .html or .svg file;") && designSkill.Text.Contains("Look at every frame you write with view_design before you finish, and fix what it reports.")
            // design-live.md §1 and §8 add the verdict and real links after it.
            && designSkill.Text.EndsWith("Give view_design your verdict when you look: ok, or the issues you still see, one per line. Omit if unknown. Never describe what you plan to check. Link screens to each other with real links (<a href=\"shop.html\">) so the flow can be played. The Design tab redraws by itself when a file changes: never ask the user to refresh it.")
            && designSkill.Text.Contains("/* knob: Label, min–max */"), "the design skill's text is the spec's");
        check(CodeBuiltInSkills.All.Single(s => s.Name == "design-system").Text.StartsWith("Make the project's design system from what it already uses.") && CodeBuiltInSkills.All.Single(s => s.Name == "design-system").Text.Contains("name what you inferred as inferred.")
            // design-live.md §4: the proposal read from code goes to .mason/design-proposal/.
            && CodeBuiltInSkills.All.Single(s => s.Name == "design-system").Text.EndsWith("Mason writes the kept ones into design/."), "the design-system skill's text is the spec's");
        string[] Skills(CodeSession s, string request) => CodeBuiltInSkills.Matching(CodeBuiltInSkills.Look(new CodeWorkspace(s.Workspace), s, request)).Select(k => k.Name).ToArray();
        check(Skills(bare, "Design a landing page for the app").Contains("design") && Skills(bare, "Mock up a phone screen for sign in").Contains("design") && !Skills(bare, "Fix the failing test in parser.cs").Contains("design"),
            "the design skill is added when the request asks to design a page or screen, and not for other work");
        check(Skills(session, "Make the hero shorter on the home frame").Contains("design") && !Skills(bare, "Make the hero shorter").Contains("design"), "with design/ present, a request about frames gets the design skill");
        check(Skills(session, CodeDesign.SystemRequest).Contains("design-system") && !Skills(session, "Design a page").Contains("design-system"), "Make a design system adds the design-system skill");

        // ── a run that writes frames: the event, the card (§4.1, §9.3) ──────────────────────
        events.Clear();
        int asked = 0;
        CodeEngine Engine(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) => new(store, new StepModel(next), (_, _) => { asked++; return Task.FromResult(true); }, () => { });
        await Engine((_, step) => step switch
        {
            0 => Tool("write_file", new { path = "design/drawn.html", content = "<!doctype html><meta name=\"mason:frame\" content=\"390x844\"><h1>Drawn</h1>" }),
            1 => Tool("write_file", new { path = "design/drawn-two.svg", content = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 20\"></svg>" }),
            _ => Done("Drew two frames.")
        }).Run(session, "Design a phone sign-in screen and a mark.", default);
        lock (events) check(events.Any(e => e.Contains("design/drawn.html")) && events.Any(e => e.Contains("design/drawn-two.svg")), "a model write raises the design event directly");
        var request = session.Turns.Last(t => t.Role == "user");
        var drawn = CodeDesign.Drawn(DesignState.Load(workspace, session), request);
        check(drawn.Select(f => f.Name + " " + f.Size).SequenceEqual(["drawn-two.svg 24×20", "drawn.html 390×844"]) && CodeDesign.Words.Drew(drawn.Count) == "Drew 2 frames" && CodeDesign.Words.Drew(1) == "Drew 1 frame",
            "the card lists the frames the run wrote with their sizes: " + string.Join(", ", drawn.Select(f => f.Name + " " + f.Size)));
        check(CodeDesign.Words.SystemLine(DesignState.Load(workspace).System) == "design/ · Acme design system" && CodeDesign.Words.SystemLine(null) == "design/", "the card's line names the design system");
        check(request.BuiltInSkills?.Contains("design") == true, "the run's record says the design skill was added");
        check(CodeDesign.MadeSystem(new CodeTurn { Edits = [new("design/tokens.css", null, false, "")] }) && !CodeDesign.MadeSystem(request), "a run that writes design/tokens.css or DESIGN.md made the design system");

        // ── comments (§4.2) ──────────────────────────────────────────────────────────────────
        var c1 = new CodeDesignComment(Guid.NewGuid(), "design/home.html", "header.hero > h1", "Welcome home", "the heading “Welcome home”", 120, 64, "Make this shorter");
        var c2 = new CodeDesignComment(Guid.NewGuid(), "design/home.html", "a.cta", "Sign up", "the link “Sign up”", 300, 140, "Use the accent");
        check(CodeDesign.Words.Chip([c1]) == "1 comment · home.html ×" && CodeDesign.Words.Chip([c1, c2]) == "2 comments · home.html ×"
            && CodeDesign.Words.Chip([c1, c2 with { Frame = "design/phone.html" }]) == "2 comments on 2 frames ×", "the chip's words");
        var text = CodeDesignComment.Request("", [c1, c2]);
        check(text.Contains("design/home.html · the heading “Welcome home” (header.hero > h1, \"Welcome home\", at 120,64) — Make this shorter") && text.Contains("a.cta, \"Sign up\", at 300,140) — Use the accent"),
            "comments become one request naming each element by selector, text and position: " + text);
        session.DesignComments.AddRange([c1, c2]); store.Save(session);
        string? sent = null;
        await Engine((messages, step) => { if (step == 0) sent = messages.Last(m => m.Role == "user").Content; return Done("Noted."); }).Run(session, "", default, includeReview: true);
        check(sent != null && sent.Contains("Make this shorter") && sent.Contains("Use the accent") && session.DesignComments.Count == 0 && session.Turns.Last(t => t.Role == "user").SubmittedDesign?.Length == 2,
            "Send turns the comments into one request in this session, and the chips clear");

        // ── edit text (§4.2) ─────────────────────────────────────────────────────────────────
        check(CodeDesign.EditText(workspace, "design/home.html", "Welcome home", "Welcome back") && File.ReadAllText(D("home.html")).Contains("<h1>Welcome back</h1>") && !File.ReadAllText(D("home.html")).Contains("Welcome home"),
            "a text edit writes back by replacing that exact text once");
        var beforeAmbiguous = File.ReadAllText(D("home.html"));
        check(!CodeDesign.EditText(workspace, "design/home.html", "Sign up", "Join") && File.ReadAllText(D("home.html")) == beforeAmbiguous
            && CodeDesign.Words.Ambiguous("Sign up") == "Couldn't tell which \"Sign up\" to change: sent as a comment", "text that appears more than once is not changed and becomes a comment");
        check(CodeDesign.Words.TextChanged("home.html", "Welcome home", "Welcome back") == "You changed text in home.html: \"Welcome home\" → \"Welcome back\"", "the thread note's words");

        // A change made in the Design tab joins the latest request's changes, so Undo run and rewind cover it.
        var latest = session.Turns.Last(t => t.Role == "user");
        int editsBefore = latest.Edits.Count;
        CodeDesign.Record(store, session, "design/home.html", beforeAmbiguous.Replace("Welcome back", "Welcome home"), File.ReadAllText(D("home.html")), "Changed text in design/home.html");
        CodeDesign.Record(store, session, "design/home.html", "ignored: the first before stays", File.ReadAllText(D("home.html")), "Changed text in design/home.html");
        var merged = latest.Edits.Where(e => e.Path == "design/home.html").ToArray();
        check(latest.Edits.Count == editsBefore + 1 && merged.Length == 1 && merged[0].Before!.Contains("Welcome home") && merged[0].AfterHash.Length > 0 && session.Changes.Any(c => c.Path == "design/home.html"),
            "a Design tab change joins the latest request's changes, merged per file like a model write");
        var fresh = store.New(workspace); store.Save(fresh);
        CodeDesign.Record(store, fresh, "design/home.html", beforeAmbiguous, File.ReadAllText(D("home.html")), "Changed text in design/home.html");
        check(fresh.Turns.Single() is { Role: "user", Text: "Changed text in design/home.html" } own && own.Edits.Single().Path == "design/home.html",
            "a session with no request gets a turn of its own, named by what was done");
        fresh.State = "Running";
        bool waits = false; try { CodeDesign.EnsureIdle(fresh); } catch (InvalidOperationException e) { waits = e.Message == CodeDesign.Words.WaitForRun; }
        check(waits, "Design tab changes are refused while a run works on the session");

        // The thread note, and the same words with the next request so the model keeps the user's edit.
        CodeDesign.NoteEdit(session, CodeDesign.Words.TextChanged("design/home.html", "Welcome home", "Welcome back"));
        check(session.Turns.Last() is { Role: "assistant" } note && note.Text.StartsWith("You changed text in design/home.html") && session.DesignNotes?.Count == 1, "Edit text leaves a note in the thread and one for the model");
        string? told = null;
        await Engine((messages, step) => { if (step == 0) told = messages.Last(m => m.Role == "user").Content; return Done("Kept."); }).Run(session, "Tighten the hero.", default, includeReview: true);
        check(told != null && told.Contains(CodeDesign.NotesHead) && told.Contains("You changed text in design/home.html") && told.Contains("Welcome back") && session.DesignNotes == null,
            "the next request tells the model about the user's own edit, once");

        // Pins stay while the run that answers them works, and clear when it ends.
        session.DesignComments.Add(c1); store.Save(session);
        int pinsDuring = -1;
        await Engine((messages, step) => { if (step == 0) pinsDuring = DesignState.Load(workspace, session).Comments.Count; return Done("Shorter now."); }).Run(session, "", default, includeReview: true);
        check(pinsDuring == 1 && DesignState.Load(workspace, session).Comments.Count == 0 && session.DesignComments.Count == 0,
            "design pins stay visible during the run that answers them and clear when it ends: " + pinsDuring);

        // Inline blocks in a reply (§4.1).
        var replyText = "Here it is.\n\n```svg\n<svg viewBox=\"0 0 10 10\" onload=\"alert(1)\"><script>alert(2)</script><rect width=\"10\" height=\"10\"/></svg>\n```\n\nAnd a page:\n\n```html\n<!doctype html><title>Pricing Page</title><h1>Hi</h1>\n```\n\n```svg\n<svg viewBox=\"0 0 4 4\"><g><circle r=\"2\"/><text>Wee";
        var blocks = CodeDesign.Blocks(replyText);
        check(blocks.Count == 3 && blocks[0] is { Language: "svg", Finished: true } && blocks[1] is { Language: "html", Finished: true } && blocks[2] is { Language: "svg", Finished: false },
            "a reply's ```svg and ```html blocks are found, the streaming one marked unfinished");
        var safe = CodeDesign.SafeSvg(blocks[0].Text);
        check(safe.Contains("<rect") && !safe.Contains("alert") && !safe.Contains("onload"), "an inline SVG is a still picture: scripts and on…= handlers removed");
        var partial = CodeDesign.PartialSvg(blocks[2].Text);
        check(partial == "<svg viewBox=\"0 0 4 4\"><g><circle r=\"2\"/><text></text></g></svg>" || partial == "<svg viewBox=\"0 0 4 4\"><g><circle r=\"2\"/><text>Wee</text></g></svg>",
            "a part-written SVG is cut at its last whole tag and closed so it draws as it grows: " + partial);
        check(CodeDesign.BlockName(blocks[1].Text, 3) == "pricing-page" && CodeDesign.BlockName("<h1>x</h1>", 3) == "reply-3", "an HTML block is named from its <title>, else reply-N");
        var blockSession = store.New(workspace); store.Save(blockSession);
        var opened = CodeDesign.SaveBlock(store, blockSession, blocks[1].Text, 3);
        var openedAgain = CodeDesign.SaveBlock(store, blockSession, blocks[1].Text, 3);
        check(opened == "design/pricing-page.html" && openedAgain == "design/pricing-page-2.html" && DesignState.Load(workspace).Frame(opened) != null && blockSession.Turns.Single().Edits.Count == 2,
            "Open in Design writes the block to design/ as a new frame with a free hyphenated name, as a recorded change");
        foreach (var o in new[] { opened, openedAgain }) File.Delete(Path.Combine(workspace, o));
        // Every user design change waits for the next request in the same words macOS uses.
        check(CodeDesign.Words.KnobKept("--color-accent", "#0b7285", "design/tokens.css") == "Set --color-accent to #0b7285 in design/tokens.css"
            && CodeDesign.Words.VariantKept("design/home.v2.html", "design/home.html") == "Kept design/home.v2.html as design/home.html; the other versions moved to design/old/"
            && CodeDesign.Words.BlockSaved("design/x.html") == "Saved the page from your reply as design/x.html"
            && blockSession.DesignNotes!.SequenceEqual([CodeDesign.Words.BlockSaved("design/pricing-page.html"), CodeDesign.Words.BlockSaved("design/pricing-page-2.html")]),
            "knob Keep, Keep this one and Open in Design each leave a note for the next request");
        CodeDesign.NoteForModel(blockSession, CodeDesign.Words.KnobKept("--color-accent", "#0b7285", "design/tokens.css"));
        CodeDesign.NoteForModel(blockSession, CodeDesign.Words.VariantKept("design/home.v2.html", "design/home.html"));
        CodeDesign.NoteForModel(blockSession, CodeDesign.Words.TextChanged("home.html", "old", "new"));
        var noted = CodeDesign.WithNotes("Next.", blockSession.DesignNotes!);
        check(noted == string.Join("\n", "Next.", CodeDesign.NotesHead,
                "- Saved the page from your reply as design/pricing-page.html", "- Saved the page from your reply as design/pricing-page-2.html",
                "- Set --color-accent to #0b7285 in design/tokens.css", "- Kept design/home.v2.html as design/home.html; the other versions moved to design/old/",
                "- You changed text in home.html: \"old\" → \"new\""),
            "the next request lists every user design change under one heading, one line each");
        var svgSaved = CodeDesign.SaveSvgBlocks(workspace, replyText, 4);
        var svgAgain = CodeDesign.SaveSvgBlocks(workspace, replyText, 4);
        check(svgSaved.SequenceEqual([".mason/out/reply-4.svg"]) && svgAgain.SequenceEqual([".mason/out/reply-4-2.svg"]) && !File.ReadAllText(Path.Combine(workspace, ".mason", "out", "reply-4.svg")).Contains("script"),
            "the terminal saves each finished ```svg block as .mason/out/reply-N.svg (then reply-N-2.svg)");

        // ── knobs (§4.3) ─────────────────────────────────────────────────────────────────────
        var accent = DesignState.Load(workspace).Knobs("design/home.html").First(k => k.Variable == "--color-accent");
        check(CodeDesign.KeepKnob(workspace, accent, "#22aa66") == "design/tokens.css" && File.ReadAllText(D("tokens.css")).Contains("--color-accent: #22aa66;") && DesignState.Load(workspace).Tokens.First().Value == "#22aa66",
            "Keep on a token writes tokens.css and the state reads the new value");
        var gap = DesignState.Load(workspace).Knobs("design/home.html").First(k => k.Variable == "--hero-gap");
        CodeDesign.KeepKnob(workspace, gap, CodeDesign.WithUnit(gap.Value, 40));
        check(File.ReadAllText(D("home.html")).Contains("--hero-gap: 40px; /* knob: Hero gap, 0–64 */"), "Keep on a frame knob writes the frame and keeps the knob comment");
        bool refused = false; try { CodeDesign.KeepKnob(workspace, gap, "1px; } body { x: y"); } catch (ArgumentException) { refused = true; }
        check(refused, "a knob value cannot break out of its declaration");

        // ── view_design (§3, §7) ─────────────────────────────────────────────────────────────
        Put("wide.html", "<!doctype html><meta name=\"mason:frame\" content=\"390x844\"><style>body{margin:0}</style><div id=\"banner\" style=\"width:520px;height:40px;background:#36f\"></div>");
        Put("fetches.html", "<!doctype html><meta name=\"mason:frame\" content=\"400x300\"><img src=\"https://example.com/photo.png\"><script>console.error('boom')</script>");
        var seen = await CodeDesignRender.View(workspace, "design/home.html", null, null, default);
        check(seen.Text.StartsWith("design/home.html · 1440×900\nConsole: none\nOverflow: none") && PngSize(Convert.FromBase64String(seen.Png)) == (1440, 900),
            "view_design returns a PNG at the frame size and the spec's result text: " + seen.Text.Replace("\n", " | "));
        var wide = await CodeDesignRender.View(workspace, "design/wide.html", null, null, default);
        check(wide.Text.Contains("#banner is 130px wider than the frame") && PngSize(Convert.FromBase64String(wide.Png)) == (390, 844), "an element wider than the frame is reported: " + wide.Text.Replace("\n", " | "));
        var fetching = await CodeDesignRender.View(workspace, "design/fetches.html", null, null, default);
        check(fetching.Text.Contains("Blocked: https://example.com/photo.png (frames load only local files)") && fetching.Text.Contains("error: boom"), "a frame that fetches the network is blocked and reported, with its console errors: " + fetching.Text.Replace("\n", " | "));
        var resized = await CodeDesignRender.View(workspace, "design/home.html", "Phone", "h1", default);
        check(resized.Text.StartsWith("design/home.html · 390×844") && PngSize(Convert.FromBase64String(resized.Png)).W < 390, "size and region crop the view");
        await Engine((_, step) => step switch { 0 => Tool("view_design", new { path = "design/home.html" }), _ => Done("Looked.") }).Run(session, "Look at the home design frame.", default);
        var viewed = session.Activities.Last(a => a.Tool == "view_design");
        check(viewed.State == "Completed" && viewed.Result.StartsWith("design/home.html · 1440×900") && viewed.Result.Contains("What it shows:"), "the engine runs view_design and a model that reads no images gets a description: " + viewed.State + " " + viewed.Result.Split('\n')[0]);

        // ── capture (§3) ─────────────────────────────────────────────────────────────────────
        File.WriteAllText(Path.Combine(workspace, "live.html"), "<!doctype html><style>.card{padding:12px;border-radius:9px;background:#fafafa}</style><div class=\"card\" id=\"card\"><h2>Plan</h2><img src=\"logo.svg\"></div>");
        File.WriteAllText(Path.Combine(workspace, "logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 2 2\"><rect width=\"2\" height=\"2\"/></svg>");
        var captured = await CodePageCheck.Run(new CodeWorkspace(workspace), "live.html", CodePageCheck.ParseSteps("[{\"action\":\"capture\",\"selector\":\"#card\"}]"), default);
        var report = CodePageCheck.Report(captured, "live.html");
        check(report.Contains("Captured #card: 3 elements, 1 pictures saved to design/assets/") && File.Exists(D("assets/logo.svg")) && report.Contains("src=\"assets/logo.svg\"") && report.Contains("padding"),
            "capture returns the element's HTML with computed styles inlined and saves its pictures under design/assets/: " + report.Split('\n').FirstOrDefault(l => l.StartsWith("Captured")));

        // ── exports (§4.6) ───────────────────────────────────────────────────────────────────
        var all = DesignState.Load(workspace);
        var outDir = Path.Combine(root, "out");
        var png = await CodeDesignRender.Export(workspace, [all.Frame("design/phone.html")!], "png", outDir, null, default);
        var png2 = await CodeDesignRender.Export(workspace, [all.Frame("design/phone.html")!], "png2", outDir, null, default);
        check(png.Shown == "phone.png" && PngSize(File.ReadAllBytes(png.Files[0])) == (390, 844) && png2.Shown == "phone@2x.png" && PngSize(File.ReadAllBytes(png2.Files[0])) == (780, 1688), "PNG exports at 1× and 2× the frame size");
        var deck = all.Frames.Where(f => f.Deck == "design/pitch").ToArray();
        var pdf = await CodeDesignRender.Export(workspace, deck, "pdf", outDir, null, default);
        check(pdf.Shown == "pitch.pdf" && pdf.Pages == 2 && CodeDesignRender.PdfPages(File.ReadAllBytes(pdf.Files[0])) == 2, "a deck exports as a PDF with a page per slide: " + CodeDesignRender.PdfPages(File.ReadAllBytes(pdf.Files[0])));
        var html = await CodeDesignRender.Export(workspace, [all.Frame("design/home.html")!], "html", outDir, null, default);
        var standalone = File.ReadAllText(html.Files[0]);
        check(!CodeDesignRender.HasExternalReferences(standalone) && standalone.Contains("--color-accent") && standalone.Contains("data:image/svg+xml;base64,"), "standalone HTML is one file with tokens and pictures inlined and no external references");
        check(CodeDesignRender.HasExternalReferences("<img src=\"assets/x.png\">") && CodeDesignRender.HasExternalReferences("<link href=\"https://x\">"), "the external-reference test finds links");
        var svg = await CodeDesignRender.Export(workspace, [all.Frame("design/icons/logo.svg")!], "svg", outDir, null, default);
        bool svgRefused = false; try { await CodeDesignRender.Export(workspace, [all.Frame("design/home.html")!], "svg", outDir, null, default); } catch (ArgumentException) { svgRefused = true; }
        check(svg.Shown == "icons-logo.svg" && File.ReadAllText(svg.Files[0]).Contains("viewBox") && svgRefused, "SVG exports SVG frames as they are and refuses HTML frames");
        check(CodeDesign.Words.Saved("phone.png") == "Saved phone.png to Downloads", "the saved line's words");

        Board(check);
        Look(check);
        // ── CLI (board E) ────────────────────────────────────────────────────────────────────
        var listing = CodeDesign.Listing(DesignState.Load(workspace));
        check(listing.StartsWith("design/ · Acme design system\n") && listing.Contains("  design/pitch/  2 slides · 1920×1080") && listing.Contains("\nDesktop · ") && listing.IndexOf("Desktop · ") < listing.IndexOf("design/home.html") && listing.Contains("design/phone.html  390×844"), "/design lists the system, frames with sizes and decks as slides: " + listing.Replace("\n", " | "));
        check(CodeDesign.Words.CliDrew(all.Frame("design/home.html")!) == "Drew design/home.html · 1440×900 · picture: .mason/out/home.png" && CodeDesign.Words.CliOpened("home.html") == "Opened home.html in Mason Agent · this session, Design tab", "the CLI's Drew and Opened lines");
        check(CodeDesign.Words.CliHelp == "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html", "the CLI's help row");
        check(CodeDesign.Find(all, "home")?.Path == "design/home.html" && CodeDesign.Find(all, "logo.svg")?.Path == "design/icons/logo.svg" && CodeDesign.Find(all, "nothing") == null, "/design NAME finds a frame by stem, name or path");
        var pictures = await CodeDesignRender.Pictures(workspace, [all.Frame("design/home.html")!], default);
        check(pictures.Files.Single() == Path.Combine(workspace, ".mason", "out", "home.png") && File.Exists(pictures.Files[0]), "the CLI's picture is saved at .mason/out/{name}.png");

        // ── hand-off (§9.4) ──────────────────────────────────────────────────────────────────
        var parsed = CodeDesignHandoff.Parse(["MasonAgent.exe", "--design", "design/home.html", "--open-session", "C:\\t\\s.json"]);
        var split = CodeDesignHandoff.Parse(CodeDesignHandoff.Split("\"C:\\Program Files\\Mason\\MasonAgent.exe\" --open-session \"C:\\Users\\a b\\s.json\" --design=design/home.html"));
        check(parsed == ("C:\\t\\s.json", "design/home.html") && split == ("C:\\Users\\a b\\s.json", "design/home.html") && CodeDesignHandoff.Arguments("f.json", "design/x.html").SequenceEqual(["--open-session", "f.json", "--design", "design/x.html"]),
            "the hand-off arguments are parsed in either order, quoted or with =");
        session.DesignComments.Add(c1); store.Save(session);
        var file = CodeDesignHandoff.Export(session, Path.Combine(root, "handoff"));
        using (var app = new CodeStore(Path.Combine(root, "app")))
        {
            var imported = CodeDesignHandoff.Import(app, File.ReadAllText(file));
            var again = CodeDesignHandoff.Import(app, File.ReadAllText(file));
            check(imported.Id == session.Id && ReferenceEquals(imported, again) && app.Sessions.Count(s => s.Id == session.Id) == 1 && imported.DesignComments.Single().Note == "Make this shorter",
                "the app imports the handed-off session keeping its id, opens it again instead of duplicating, and the comments come with it");
            imported.DesignComments.Clear(); imported.Updated = DateTimeOffset.UtcNow.AddMinutes(1); app.Save(imported);
            var newer = CodeDesignHandoff.Newer(Path.Combine(root, "app"), session);
            check(newer != null && newer.DesignComments.Count == 0, "the terminal sees what the app did to the same session when it continues");
        }
        session.DesignComments.Clear(); store.Save(session);

        // ── variants (§4.5) ──────────────────────────────────────────────────────────────────
        var helperModel = new StepModel((messages, step) =>
        {
            var task = messages.First(m => m.Role == "user").Content;
            var target = System.Text.RegularExpressions.Regex.Match(task, @"as a new file (\S+?)\.(?:\s|$)").Groups[1].Value;
            return messages.Any(m => m.Role == "assistant" && m.Content.Contains("write_file")) || messages.Count(m => m.Role == "user") > 1
                ? Done("Wrote " + target + ".")
                : Tool("write_file", new { path = target, content = "<!doctype html><meta name=\"mason:frame\" content=\"1440x900\"><h1>Variant " + target + "</h1>" });
        });
        var variantSession = store.New(workspace); variantSession.Permission = CodePermission.WorkspaceEdits; variantSession.Mode = "build"; store.Save(variantSession);
        int raised = 0; void Count(string w, IReadOnlyList<string> p) { if (p.Any(x => x.Contains(".v"))) Interlocked.Increment(ref raised); }
        CodeDesign.Changed += Count;
        var made = await new CodeEngine(store, helperModel, (_, _) => Task.FromResult(true), () => { }).Variants(variantSession, "design/phone.html", 2, "bolder", default);
        CodeDesign.Changed -= Count;
        check(made.SequenceEqual(["design/phone.v2.html", "design/phone.v3.html"]) && variantSession.Helpers.Count == 2 && variantSession.Activities.Count(a => a.Tool == "delegate_task" && a.State == "Completed") == 2 && raised >= 2,
            "Variants runs one helper per variant on the same model, listed as helper steps, and the canvas hears each one: " + string.Join(",", made) + " helpers " + variantSession.Helpers.Count);
        check(variantSession.Turns.First(t => t.Role == "user").Text == "Make 2 variants of design/phone.html: bolder" && variantSession.State == "Completed" && DesignState.Load(workspace).Frames.Count(f => f.VariantOf == "design/phone.html") == 2,
            "the variants request is in the thread and the variants are frames of the original");
        check(!CodeDesignBoard.Cards(DesignState.Load(workspace).Frames, "design", null).Any(c => c.Path.Contains(".v2.") || c.Path.Contains(".v3.")) && CodeDesignCanvas.Page().Contains(":!f.variantOf)"), "variants are left out of the main canvas grid and shown in the side-by-side view");
        check(CodeDesignCanvas.SvgPage("<svg/>").Contains("background:#fff") && CodeDesignCanvas.Page().Contains(".sheet{position:absolute;left:0;top:0;background:#fff;"),
            "SVG frames sit on a white sheet, so their own colours read the same in dark mode");
        var slow = new SlowModel(messages =>
        {
            var task = messages.First(m => m.Role == "user").Content;
            var target = System.Text.RegularExpressions.Regex.Match(task, @"as a new file (\S+?)\.(?:\s|$)").Groups[1].Value;
            return messages.Any(m => m.Role == "assistant" && m.Content.Contains("write_file")) || messages.Count(m => m.Role == "user") > 1
                ? Done("Wrote " + target + ".")
                : Tool("write_file", new { path = target, content = "<!doctype html><meta name=\"mason:frame\" content=\"1440x900\"><h1>Variant " + target + "</h1>" });
        });
        var together = store.New(workspace); together.Permission = CodePermission.WorkspaceEdits; together.Mode = "build"; store.Save(together);
        var drawnTogether = await new CodeEngine(store, slow, (_, _) => Task.FromResult(true), () => { }).Variants(together, "design/home.html", 3, "calmer", default);
        check(drawnTogether.Count() == 3 && slow.Most >= 2, "variants run at the same time, one helper each: " + slow.Most + " at once");
        foreach (var v in drawnTogether) File.Delete(Path.Combine(workspace, v));
        var original = File.ReadAllText(D("phone.html"));
        var moved = CodeDesign.KeepVariant(workspace, "design/phone.v3.html");
        check(File.ReadAllText(D("phone.html")).Contains("Variant design/phone.v3.html") && !File.Exists(D("phone.v2.html")) && !File.Exists(D("phone.v3.html"))
            && File.Exists(D("old/phone.v2.html")) && File.ReadAllText(D("old/phone.html")) == original && moved.Contains("design/phone.html"),
            "Keep this one renames the chosen variant over the original and moves the rest to design/old/");
        check(CodeDesign.Words.VariantsHint("home.html") == "Keep this one replaces home.html; the others move to design/old/" && CodeDesign.Words.HowMany("home.html") == "How many variants of home.html?" && CodeDesign.Words.Helpers(3) == "3 helpers · same model",
            "the variants words");
        CodeDesign.Changed -= Heard;
        check(CodeDesign.BuildRequest("design/home.html") == "Build design/home.html into the app using the project's own components." && CodeDesign.BuiltFrame(CodeDesign.BuildRequest("design/home.html")) == "design/home.html", "Build it sends the spec's request");

        // ── the app's canvas: what its web view is served ───────────────────────────────────────────────────
        var canvasPage = CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.CanvasUrl), CodeDesignCanvas.Page());
        check(canvasPage.Status == 200 && canvasPage.Policy.Contains("connect-src 'none'") && Encoding.UTF8.GetString(canvasPage.Body).Contains("chrome.webview"), "the canvas page is served with a policy that allows no network");
        var served = CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.FrameOrigin(3) + "/design/phone.html"), "");
        var servedText = Encoding.UTF8.GetString(served.Body);
        check(served.Status == 200 && served.Type.StartsWith("text/html") && servedText.Contains("window.__mason") && servedText.IndexOf("window.__mason", StringComparison.Ordinal) < servedText.IndexOf("Variant", StringComparison.Ordinal)
            && served.Policy.Contains("default-src " + CodeDesignCanvas.FrameOrigin(3)) && served.Policy.Contains("connect-src 'none'") && !served.Policy.Contains(CodeDesignCanvas.FrameOrigin(4)),
            "a frame is served on its own origin with Mason's script first and a policy that loads only that origin");
        File.WriteAllText(Path.Combine(workspace, "secret.txt"), "not a design file");
        check(CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.FrameOrigin(1) + "/secret.txt"), "").Status == 403
            && CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.FrameOrigin(1) + "/design/../secret.txt"), "").Status == 403
            && CodeDesignCanvas.Serve(workspace, new Uri("https://example.com/design/phone.html"), "").Status == 403
            && CodeDesignCanvas.Serve(workspace, new Uri("http://f1." + CodeDesignCanvas.Domain + "/design/phone.html"), "").Status == 403,
            "frames get nothing outside design/ and nothing from other hosts");
        var drawingFrame = CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.FrameOrigin(2) + "/design/not-yet.html"), "");
        check(drawingFrame.Status == 200 && Encoding.UTF8.GetString(drawingFrame.Body).Contains("window.__mason"), "a frame still being written gets an empty page its text is patched into");
        File.WriteAllText(D("logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 120 40\"><script>alert(1)</script><rect width=\"120\" height=\"40\"/></svg>");
        var svgFrame = Encoding.UTF8.GetString(CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.FrameOrigin(5) + "/design/logo.svg"), "").Body);
        check(svgFrame.Contains("<rect") && !svgFrame.Contains("alert(1)"), "an SVG frame is shown as a still picture without its scripts");
        check(CodeDesignCanvas.FrameIndex("f12." + CodeDesignCanvas.Domain) == 12 && CodeDesignCanvas.FrameIndex("canvas." + CodeDesignCanvas.Domain) == -1 && CodeDesignCanvas.FrameIndex("f1.example.com") == -1, "frame origins are recognised only on Mason's design domain");
    }
}
