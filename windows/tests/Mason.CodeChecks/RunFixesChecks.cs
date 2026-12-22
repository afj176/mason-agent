using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/run-fixes.md, Checks: folded thoughts, steering shown at once, the context suggestion and the KV
/// estimate from header fields, clearing old tool results, the projector one folder up, view_design (clipping, region,
/// local files), the design skill's ask-first text, Start a design and /design new. No model and no GPU.</summary>
static class RunFixesChecks
{
    const double GiB = 1073741824;
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    sealed class StepModel(Func<IReadOnlyList<CodeMessage>, int, CodeAction> next) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step > 20) throw new InvalidOperationException("The scripted run did not finish.");
            return Task.FromResult(next(messages, step++));
        }
    }
    sealed class Window(int window) : ICodeContextModel
    {
        public int Summaries;
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct)
        {
            int tokens = messages.Sum(m => m.Content.Length) / 4;
            return Task.FromResult(new CodeContextUsage(tokens, window, Math.Max(0, window - tokens), "fixture"));
        }
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct)
        {
            Summaries++;
            return Task.FromResult(new CodeDigest("Goals: read the design. Decisions: none. Completed work: reading. Open work: finish. Caveats: none."));
        }
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(Done("ok"));
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "run-fixes"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        CodeSession Fresh(string name, Dictionary<string, string> files)
        {
            var workspace = Path.Combine(root, name); Directory.CreateDirectory(workspace);
            foreach (var (path, text) in files) { var full = Path.Combine(workspace, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllText(full, text); }
            var session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build"; return session;
        }

        // ── §1 thoughts start folded ─────────────────────────────────────────────────────────
        var thinking = new CodeLiveTurn();
        thinking.ModelCallStarted("reply"); thinking.Reasoning("Let me look at the files first.");
        var liveThought = thinking.Snapshot().First(i => i.Kind == CodeLiveKind.Thinking);
        thinking.Text("Done."); thinking.ModelCallEnded("reply");
        var endedThought = thinking.Snapshot().First(i => i.Kind == CodeLiveKind.Thinking);
        check(!CodeReasoning.StartsOpen && liveThought.Caption.StartsWith("Thinking · ", StringComparison.Ordinal) && endedThought.Caption.StartsWith("Thought for ", StringComparison.Ordinal),
            "§1 a thought starts folded with a one-line header: live \"" + liveThought.Caption + "\", ended \"" + endedThought.Caption + "\"");
        check(CodeReasoning.Header(true, 12) == "Thinking · 12s" && CodeReasoning.Header(false, 12) == "Thought for 12s" && CodeReasoning.Header(false, null) == "Thought",
            "§1 the header reads Thinking · 12s, Thought for 12s, or Thought when the time was not recorded");
        var source = Source();
        if (source != null)
        {
            string Read(string file) => File.ReadAllText(Path.Combine(source, file));
            var liveTurn = Read("MasonAgent/MainWindow.LiveTurn.cs"); var code = Read("MasonAgent/MainWindow.Code.cs");
            check(liveTurn.Contains("words.Visibility = CodeReasoning.StartsOpen ? Visibility.Visible : Visibility.Collapsed;") && liveTurn.Contains("chevron.Glyph = CodeReasoning.StartsOpen ? \"\uE70D\" : \"\uE76C\";") &&
                  code.Contains("CodeReasoning.Header(false, turn.ThoughtSeconds)"),
                "§1 the thought row (live and finished, Code and Chat) is built folded with the chevron pointing right, and a finished reply says how long it thought");
            check(liveTurn.Contains("CodeLiveKind.Steer => SteerRow(item.Text)") && liveTurn.Contains("CodeSteer.Caption") && liveTurn.Contains("MasonCaptionTertiary") && code.Contains("GivenSteer(steering[s])"),
                "§2 the app shows a steer as the user's bubble with the caption, and a given steer stays in the thread without it");
            var thread = Read("MasonAgent/MainWindow.Thread.cs"); var tab = Read("MasonAgent/MainWindow.DesignTab.cs");
            check(thread.Contains("Words.StartDesign") && thread.Contains("fill(Mason.Code.CodeDesign.Words.StartText)") && code.Contains("CodeDesign.Words.StartPlaceholder") &&
                  tab.Contains("Words.StartDesign, Style = Token(\"MasonPrimaryButton\")") && tab.Contains("Words.MakeSystem") && tab.Contains("host.SendRequest(CodeDesign.SystemRequest)"),
                "§6 the new session has a Start a design row that fills the box, and the empty Design tab shows Start a design (primary) beside Make a design system");
            var cli = Read("Mason.Cli/Interactive.cs"); var cliDesign = Read("Mason.Cli/Interactive.Design.cs"); var printer = Read("Mason.Cli/Interactive.Live.cs");
            check(cli.Contains("engine.SendWhileRunning(session, line, steer: true)") && cli.Contains("CodeSteer.CliLine(line)") && cli.Contains("CodeSteer.CliNote") && printer.Contains("case CodeLiveKind.Steer:"),
                "§2 the CLI sends a line typed during a run as steering and prints it at once with the dimmed note");
            // design-live.md §6 replaces the prefilled "Design " line with the same choices as the app's start panel.
            check(cliDesign.Contains("case \"new\":") && cliDesign.Contains("DesignStartPrompt.Ask("), "§6 /design new asks the start choices as a numbered prompt (design-live.md §6)");
        }
        else check(false, "the source folder was found for the wiring checks");

        // ── §2 steering shows at once; the caption goes once the model was given it ──────────
        var steer = Fresh("steer", new() { ["a.txt"] = "a\n" });

        CodeEngine? engine = null;
        CodeLiveView? waiting = null, given = null;
        engine = new CodeEngine(store, new StepModel((messages, step) =>
        {
            if (step == 0)
            {
                engine!.SendWhileRunning(steer, "Also mention b.", true);
                waiting = steer.Live!.Snapshot().FirstOrDefault(i => i.Kind == CodeLiveKind.Steer);
                return Tool("read_file", new { path = "a.txt" });
            }
            given = steer.Live!.Snapshot().FirstOrDefault(i => i.Kind == CodeLiveKind.Steer);
            return Done(messages.Any(m => m.Content == CodeEngine.SteerLead + "Also mention b.") ? "a.txt says a; and b." : "a.txt says a.");
        }), (_, _) => Task.FromResult(true), () => { });
        await engine.Run(steer, "What does a.txt say?", default);
        check(CodeSteer.Caption == "Mason reads this at its next step" && waiting is { Done: false, Text: "Also mention b." } && waiting.Caption == CodeSteer.Caption,
            "§2 a steer shows at once as the user's message with \"Mason reads this at its next step\"");
        check(given is { Done: true } && given.Caption == "" && steer.Turns.Last().Text == "a.txt says a; and b." && steer.Turns.First(t => t.Role == "user").SteeringAt is { Count: 1 },
            "§2 the caption goes once the model was given the steer, and the thread records where it was given");
        check(CodeSteer.CliLine("also b") == "› also b" && CodeSteer.CliNote == "(Mason reads this at its next step)", "§2 the CLI prints › text with (Mason reads this at its next step)");
        var plainLive = new CodeLiveTurn(); plainLive.Steer("x"); plainLive.SteerTaken("x");
        check(plainLive.Snapshot().All(i => i.Kind != CodeLiveKind.Steer), "§2 a steer that becomes the next request leaves the live panel (it is the next request's bubble)");

        // ── §3 context suggestion and the KV estimate from header fields ────────────────────
        var hybrid = WriteHybrid(Path.Combine(root, "hybrid-qwen4exp.gguf"));
        var profile = ModelMemory.Read(new LocalModel("hybrid", hybrid, "", "GGUF", "Chat", new FileInfo(hybrid).Length, ""));
        check(profile.Unknown == null && profile.KvBytesPerToken == 11 * 2 * (256 + 256) * 2 && profile.MaxContext == 1048576 && profile.Basis.Contains("11 layers with a per-token cache, 30 recurrent layers without one"),
            "§3 an architecture with no formula is estimated from its header: 11 cached layers × 2 KV heads × (256+256) × 2 bytes per token: " + (profile.Unknown ?? profile.Basis));
        var roomy = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 5090", 5, 32768, 1024, 31 * 1024)], [], null, null);
        (int Tokens, BestFitKind Kind) BestOf(ModelMemoryProfile p, GpuSample s, ModelRecord? r = null) { var whole = new LaunchPreset(0, true, new()); return ModelsCard.Best(ModelsCard.Tiles(p, p, s, t => ModelsCard.Past(r, null, whole, t)), r); }
        var recommended = BestOf(profile, roomy);
        check(recommended.Tokens > 131072 && recommended.Kind == BestFitKind.Coding, "§3 that model on a large card is offered more than 128K, not 32K: " + recommended);
        var noEstimate = new ModelMemoryProfile(3 * GiB, 0, 0, 262144, "", "The GGUF header does not give the attention sizes, so context memory is measured when it starts.");
        var sample = new GpuSample(DateTimeOffset.Now, [new GpuReading("0", "NVIDIA GeForce RTX 4070", 10, 12288, 12288 - 8.2 * 1024, 8.2 * 1024)], [], null, null);
        int floor = ContextSizes.CodingFloor();
        var guess = BestOf(noEstimate, sample);
        check(guess == (65536, BestFitKind.Coding) && ModelsCard.Place(noEstimate, sample, guess.Tokens) is { Asks: false, Setup.Gpu: true } && BestOf(noEstimate, null) == (floor, BestFitKind.Overflows),
            "§3 with no estimate of its own a file is judged by the rough estimate from its size; with no memory reading the best fit is the coding floor: " + guess);
        var record = new ModelRecord(); record.Contexts["131072"] = new() { Starts = 1, MemoryGiB = 6.5 };
        check(BestOf(noEstimate, sample, record).Tokens == 131072, "§3 a size that started here counts as fitting, so a model with no estimate is offered more than 32K");
        record.Contexts["131072"] = new() { Runs = 2, RanOutOfRoom = 2, Starts = 2, MemoryGiB = 6.5 };
        check(BestOf(noEstimate, sample, record) == (65536, BestFitKind.Coding) && !ContextSizes.Enough(131072, record), "§3 a size whose runs all ran out of room is not enough for coding");
        check(ModelLadder.StepDown(floor * 4) == floor * 2 && ModelLadder.StepDown(floor * 2) == floor && ModelLadder.StepDown(floor) == null && ModelLadder.StepDown(floor + floor / 2) == floor &&
              ModelLadder.StartedNote(65536, 131072) == "Started at 64K: 128K did not fit in the graphics card's memory." &&
              ModelLadder.OutOfMemory("ggml_backend_cuda_buffer_type_alloc_buffer: allocating 2048.00 MiB on device 0: cudaMalloc failed: out of memory") && !ModelLadder.OutOfMemory("unknown model architecture"),
            "§3 a start that fails for memory restarts at half the size, down to the coding floor, and says so");

        // ── §3 clearing old tool results ─────────────────────────────────────────────────────
        string Big(int lines) => string.Join("\n", Enumerable.Range(1, lines).Select(i => $"line {i:000} of the frame markup"));
        CodeSession Long(string name)
        {
            var s = Fresh(name, new() { ["design/home.html"] = "<h1>hi</h1>\n" });
            s.Messages.Add(new("user", "Look at the home design and tidy it."));
            void Call(string tool, object args, string result)
            {
                s.Messages.Add(new("assistant", JsonSerializer.Serialize(new { version = 1, message = "", tool = new { name = tool, arguments = args } }, CodeProtocol.ModelJson)));
                s.Messages.Add(new("user", JsonSerializer.Serialize(new { tool_result = tool, activity_id = Guid.NewGuid().ToString(), state = "Completed", result })));
            }
            Call(CodePlanStep.Tool, new { plan = "1. read" }, "Plan updated.\n" + Big(20));
            Call("ask_user", new { question = "Which colour?" }, "The user answered: blue.\n" + Big(20));
            Call("write_file", new { path = "design/home.html" }, "Wrote design/home.html (12 lines).\n" + Big(20));
            for (int i = 0; i < 20; i++) Call("read_file", new { path = "design/home.html" }, Big(412));
            s.Messages.Add(new("assistant", JsonSerializer.Serialize(new { version = 1, message = "Reading done.", tool = (object?)null }, CodeProtocol.ModelJson)));
            return s;
        }
        var system = new CodeMessage("system", "You are Mason.");
        var clearing = Long("clearing"); var room = new Window(70000);
        var sent = await CodeContext.Prepare(clearing, system, room, () => store.Save(clearing), _ => { }, default);
        var line = CodeContext.ClearedNote("read_file", "design/home.html", 412);
        check(line == "[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need it.]" && sent.Count(m => m.Content.Contains(line)) == 12 &&
              sent.Count(m => m.Content.Contains("line 412 of the frame markup")) == 8,
            "§3 tool results older than the last 8 and longer than 300 characters are cleared with the spec's line: " + sent.Count(m => m.Content.Contains(line)) + " cleared");
        check(sent.Any(m => m.Content.Contains("line 020 of the frame markup") && m.Content.Contains("Plan updated.")) && sent.Any(m => m.Content.Contains("The user answered: blue.") && m.Content.Contains("line 020")) &&
              sent.Any(m => m.Content.Contains("\"result\":\"Wrote design/home.html (12 lines).\"")) && sent.Any(m => m.Content == "Look at the home design and tidy it.") && sent.Any(m => m.Content.Contains("Reading done.")),
            "§3 the plan, the user's answers and words, and the model's words are never cleared; an edit keeps its one-line result");
        check(room.Summaries == 0 && clearing.Activities.Any(a => a.Tool == CodeCompactionLine.ClearedTool && a.State == "Completed") && !clearing.Activities.Any(a => a.Tool == "context_compaction") &&
              CodeCompactionLine.Cleared == "Cleared old tool results to make room" && clearing.Messages.Count(m => m.Content.Contains("line 412 of the frame markup")) == 20,
            "§3 under 60% after clearing there is no summary, the thread says \"Cleared old tool results to make room\", and the journal keeps every original");
        var tight = Long("tight"); var tightRoom = new Window(30000);
        try { await CodeContext.Prepare(tight, system, tightRoom, () => store.Save(tight), _ => { }, default); } catch (InvalidOperationException) { }
        check(!tight.Activities.Any(a => a.Tool == CodeCompactionLine.ClearedTool) && (tightRoom.Summaries > 0 || tight.Activities.Any(a => a.Tool == "context_compaction")),
            "§3 when clearing leaves 60% or more, Mason compacts with a summary as before");
        string? Compacted(string result) => CodeCompactionLine.For(new CodeActivity { Tool = "context_compaction", State = "Completed", Result = result });
        check(Compacted("{\"BeforeTokens\":null,\"AfterTokens\":13336}") == CodeCompactionLine.Label && Compacted("{\"BeforeTokens\":26000,\"AfterTokens\":null}") == CodeCompactionLine.Label &&
              Compacted("{\"BeforeTokens\":26000,\"AfterTokens\":14000}")!.StartsWith(CodeCompactionLine.Label + " · "),
            "a compaction whose size was not measured shows the label alone, and does not stop the thread from drawing");
        var delta = ModelRecords.FromRun(clearing, 0); var tally = new ModelRecord(); clearing.ContextTokens = 70000;
        ModelRecords.Apply(tally, ModelRecords.FromRun(clearing, 0) with { Outcome = "completed", ContextTokens = 70000 });
        check(delta.Cleared == 1 && delta.Compactions == 0 && tally.At(70000) is { Cleared: 1, Compactions: 0 }, "§3 the model record counts cleared-only and summary compactions apart");

        // ── §4 projector one folder up ───────────────────────────────────────────────────────
        string Touch(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, [0x47, 0x47, 0x55, 0x46]); return path; }
        var snapshot = Path.Combine(root, "hub", "models--unsloth--Pic-GGUF", "snapshots", "85a5");
        var projector = Touch(Path.Combine(snapshot, "mmproj-F16.gguf"));
        var weights = Touch(Path.Combine(snapshot, "UD-IQ1_S", "Pic-UD-IQ1_S-00001-of-00002.gguf")); Touch(Path.Combine(snapshot, "UD-IQ1_S", "Pic-UD-IQ1_S-00002-of-00002.gguf"));
        check(ModelProjector.Find(weights) == projector, "§4 weights in a Hugging Face snapshot subfolder use the projector at the snapshot's root");
        var quants = Path.Combine(root, "quants", "Pic");
        var bf16 = Touch(Path.Combine(quants, "mmproj-BF16.gguf"));
        var q4 = Touch(Path.Combine(quants, "Q4_K_M", "Pic-Q4_K_M.gguf"));
        check(ModelProjector.Find(q4) == bf16, "§4 weights in a quant-named folder use the generic projector one folder up");
        var other = Path.Combine(root, "other");
        Touch(Path.Combine(other, "mmproj-SomethingElse-F16.gguf"));
        var nested = Touch(Path.Combine(other, "Q8_0", "Pic-Q8_0.gguf"));
        var plainFolder = Touch(Path.Combine(root, "plain", "projects", "Pic-Q4_K_M.gguf")); Touch(Path.Combine(root, "plain", "mmproj-F16.gguf"));
        check(ModelProjector.Find(nested) == null && ModelProjector.Find(plainFolder) == null,
            "§4 one folder up, only generic names or names sharing the model's stem count, and only from a snapshot or quant folder");
        var beside = Path.Combine(root, "beside"); var besideWeights = Touch(Path.Combine(beside, "Picturebook-Q4_K_M.gguf")); var besideProjector = Touch(Path.Combine(beside, "mmproj-Picturebook-F16.gguf"));
        check(ModelProjector.Find(besideWeights) == besideProjector, "§4 a projector beside the weights is still found first");

        // ── §6 the design skill asks first; Start a design ───────────────────────────────────
        check(CodeBuiltInSkills.DesignText.StartsWith("When the request is a new design and does not already say who it is for, how it should feel, and which pages or screens to draw, ask first: one short message with two or three questions, each with offered answers (use the ask tool).", StringComparison.Ordinal) &&
              CodeBuiltInSkills.DesignText.Contains("\"bright and playful\", \"clean and calm\", \"bold and editorial\"") && CodeBuiltInSkills.DesignText.Contains("Draw the first frame early so the user sees it in the Design tab."),
            "§6 the design skill begins with the ask-first text, word for word");
        check(CodeDesign.Words.StartDesign == "Start a design" && CodeDesign.Words.StartText == "Design " && CodeDesign.Words.StartPlaceholder == "a page, a screen, an app or a logo" &&
              CodeDesign.Words.MakeSystem == "Make a design system" && CodeDesign.AsksToDesign("Design a recipe app") && CodeDesign.AsksToDesign("Design ") && !CodeDesign.AsksToDesign("Designate the owner of parser.cs"),
            "§6 Start a design fills \"Design \" with its placeholder, and a request begun that way is design work from the first step");
        check(CodeDesign.Words.CliHelp == "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html", "§6 the CLI help row lists /design new");

        // ── §5 view_design: clipping, region, local files (headless browser) ─────────────────
        var design = Fresh("view", new()
        {
            ["styles/base.css"] = "h1{background:rgb(10, 20, 30)}",
            ["design/clip.html"] = "<!doctype html><meta name=\"mason:frame\" content=\"400x300\"><style>@import url(\"../styles/base.css\");body{margin:0}.hero{width:400px;height:200px;overflow:hidden;position:relative;background:#eee}.hero__machine{position:absolute;left:300px;width:300px;height:80px;background:#36f}.inset{width:400px;clip-path:inset(0 0 0 0)}.inset div{width:600px;height:10px}.gone{display:none;width:900px}.ghost{opacity:0;width:900px;height:5px}.hidden{visibility:hidden;width:900px;height:5px}.wide{width:520px;height:10px}</style>" +
                "<section class=\"hero\"><div class=\"hero__machine\" aria-hidden=\"true\"></div><h1>Hi</h1><p>Short words</p></section><div class=\"inset\"><div></div></div><div class=\"gone\"></div><div class=\"ghost\"></div><div class=\"hidden\"></div><div class=\"wide\" id=\"wide\"></div>" +
                "<img src=\"https://example.com/photo.png\"><img src=\"../pictures/missing.png\">",
        });
        try
        {
            var whole = await CodeDesignRender.View(design.Workspace, "design/clip.html", null, null, default);
            check(whole.Overflow.Count == 1 && whole.Overflow[0] == "#wide is 120px wider than the frame",
                "§5 overflow counts only what shows: clipped by overflow and clip-path, hidden, display none and opacity 0 never count: " + string.Join("; ", whole.Overflow));
            check(whole.Blocked.Count == 1 && whole.Blocked[0].StartsWith("https://example.com/photo.png", StringComparison.Ordinal) && !whole.Text.Contains(CodeDesignRender.FrameOrigin),
                "§5 only other origins are blocked and listed; the frame's own origin is never listed: " + string.Join("; ", whole.Blocked));
            check(whole.Described.Contains("h1") && whole.Described.Contains("(decoration)"), "§5 aria-hidden decoration with a visible box is described and marked (decoration)");
            var colour = await CodeDesignRender.View(design.Workspace, "design/clip.html", null, "h1", default);
            check(colour.Described.StartsWith("h1 (h1) at ", StringComparison.Ordinal) && !colour.Described.Contains("p at"),
                "§5 a region lists only that element and its contents, its own size and position first: " + colour.Described.Split('\n')[0]);
            var hero = await CodeDesignRender.View(design.Workspace, "design/clip.html", null, ".hero", default);
            check(PngSize(Convert.FromBase64String(hero.Png)) == (400, 200) && hero.Described.StartsWith(".hero (section.hero) at 0,0 400×200", StringComparison.Ordinal) && hero.Described.Contains("h1") && !hero.Described.Contains("#wide"),
                "§5 a region crops the picture to the element: " + PngSize(Convert.FromBase64String(hero.Png)));
            var missing = await CodeDesignRender.View(design.Workspace, "design/clip.html", null, ".hero__nothing", default);
            check(missing.Missed == "No element matches .hero__nothing. Looked at the whole frame." && missing.Text.Contains(missing.Missed) && PngSize(Convert.FromBase64String(missing.Png)) == (400, 300),
                "§5 a region that matches nothing looks at the whole frame and says so");
            var styled = await CodeDesignRender.Describe(design.Workspace, "design/clip.html", default, "h1");
            check(styled.StartsWith("h1 (h1) at ", StringComparison.Ordinal) && styled.Contains("on rgb(10, 20, 30)"), "§5 a stylesheet one folder up loads through @import from the frame's own origin: " + styled.Split('\n')[0]);
        }
        catch (Exception e) when (e is Microsoft.Playwright.PlaywrightException or InvalidOperationException)
        {
            check(false, "§5 the headless browser ran view_design: " + e.Message.Split('\n')[0]);
        }
    }

    static (int W, int H) PngSize(byte[] png) => ((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19], (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);

    /// <summary>The windows/src folder, found from the checks' own folder.</summary>
    static string? Source()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "MasonAgent", "MainWindow.LiveTurn.cs");
            if (File.Exists(candidate)) return Path.Combine(dir.FullName, "src");
        }
        return null;
    }

    /// <summary>A GGUF v3 header shaped like a hybrid model with no formula of its own (qwen4exp): 41 layers, 10 with
    /// attention plus the prediction layer, the rest recurrent, flagged in attention.recurrent_layers.</summary>
    static string WriteHybrid(string path)
    {
        const string arch = "qwen4exp";
        using var output = new BinaryWriter(File.Create(path), Encoding.UTF8);
        void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); output.Write((ulong)bytes.Length); output.Write(bytes); }
        var numbers = new (string Key, uint Value)[]
        {
            ("block_count", 41), ("context_length", 1048576), ("embedding_length", 2048), ("attention.head_count", 16), ("attention.head_count_kv", 2),
            ("attention.key_length", 256), ("attention.value_length", 256), ("nextn_predict_layers", 1), ("full_attention_interval", 4),
            ("ssm.conv_kernel", 4), ("ssm.state_size", 128), ("ssm.group_count", 16), ("ssm.time_step_rank", 32), ("ssm.inner_size", 4096),
        };
        output.Write(0x46554747u); output.Write(3u); output.Write(1ul); output.Write((ulong)(numbers.Length + 2));
        Text("general.architecture"); output.Write(8u); Text(arch);
        foreach (var (key, value) in numbers) { Text(arch + "." + key); output.Write(4u); output.Write(value); }
        Text(arch + ".attention.recurrent_layers"); output.Write(9u); output.Write(7u); output.Write(41ul);
        for (int i = 0; i < 41; i++) output.Write((byte)(i == 40 || (i + 1) % 4 == 0 ? 0 : 1));
        output.Write(new byte[4096]);
        return path;
    }
}
