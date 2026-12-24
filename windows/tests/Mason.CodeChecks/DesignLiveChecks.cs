using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/design-live.md "Checks": live drawing in a project with no design/, checked frames, Compare,
/// Select and adjust, the system read from code, versions, the guided start, Draw, and linked screens with Play.</summary>
static class DesignLiveChecks
{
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

    const string Page = "<!doctype html><html><head><meta name=\"mason:frame\" content=\"800x600\"><title>Home</title></head><body>\n<header class=\"hero\"><h1>Plan your week</h1>\n<a class=\"cta\" href=\"shop.html\">Shop</a> <a href=\"checkout.html\">Checkout</a></header>\n<footer class=\"footer\">Made with care</footer>\n</body></html>";

    /// <summary>A repository can bring its own list of versions. What it names besides Mason's versions is neither opened nor
    /// deleted, and a folder that leads out of the project gets nothing.</summary>
    static void BroughtVersions(string root, Action<bool, string> check)
    {
        string project = Path.Combine(root, "brought"), outside = Path.Combine(root, "outside");
        string versions = Path.Combine(project, ".mason", "design-versions"), own = Path.Combine(versions, "design__own.html");
        Directory.CreateDirectory(own); Directory.CreateDirectory(Path.Combine(outside, "years"));
        File.WriteAllText(Path.Combine(outside, "years", "thesis.txt"), "the only copy"); File.WriteAllText(Path.Combine(outside, "notes.txt"), "mine");
        File.WriteAllText(Path.Combine(own, "20250101-000000-000-you.html"), "theirs");
        var named = new[] { "../../../../outside/years", "../../../../outside/notes.txt", Path.Combine(outside, "notes.txt"), "../../../../outside/20250101-000000-000-you.html" }
            .Concat(Enumerable.Range(0, 51).Select(n => "x" + n + ".html")).Append("20250101-000000-000-you.html");
        File.WriteAllText(Path.Combine(own, "index.json"), JsonSerializer.Serialize(named.Select((file, n) => new { file, at = DateTimeOffset.UnixEpoch.AddDays(n), who = "you", request = "" })));
        var listed = DesignVersions.List(project, "design/own.html");
        check(listed.Count == 1 && DesignVersions.Read(project, "design/own.html", listed[0].File) == "theirs", "versions: of a list that came with the project only Mason's own names count (" + listed.Count + ")");
        bool refused = false;
        try { DesignVersions.Read(project, "design/own.html", "x0.html"); } catch (ArgumentException) { refused = true; }
        check(refused && DesignVersions.Save(project, "design/own.html", "new", "mason", "New") != null && DesignVersions.List(project, "design/own.html").Count == 2
            && File.Exists(Path.Combine(outside, "years", "thesis.txt")) && File.Exists(Path.Combine(outside, "notes.txt")), "versions: saving one deletes nothing that such a list names outside the project");

        TrustChecks.Junction(Path.Combine(versions, "design__led.html"), outside);
        check(DesignVersions.Save(project, "design/led.html", "new", "mason", "New") == null && DesignVersions.List(project, "design/led.html").Count == 0
            && Directory.GetFileSystemEntries(outside).Length == 2, "versions: nothing is written where a link leads out of the project");
        Directory.Delete(Path.Combine(versions, "design__led.html"));
        TrustChecks.Junction(Path.Combine(project, ".mason", "out"), outside);
        string? problem = null;
        try { CodeDesign.SaveSvgBlocks(project, "```svg\n<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0\"/></svg>\n```", 1); } catch (IOException e) { problem = e.Message; }
        check(problem == ".mason/out is a link that leads out of the project, so Mason doesn't use it." && Directory.GetFileSystemEntries(outside).Length == 2
            && CodeDesign.SaveSvgBlocks(project, "No picture.", 1).Count == 0, "versions: a picture isn't saved through a link either (" + problem + ")");
        Directory.Delete(Path.Combine(project, ".mason", "out"));
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "design-live");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var workspace = Directory.CreateDirectory(Path.Combine(root, "fresh")).FullName;
        using var store = new CodeStore(Path.Combine(root, "profile"));

        // ── §0 live: the first streamed bytes, in a project with no design/ ───────────────────────────────────
        var events = new List<(string[] Paths, bool FolderExisted, bool Drawing)>();
        CodeSession session = store.New(workspace); session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
        Action<string, IReadOnlyList<string>> listen = (w, paths) =>
        {
            if (!string.Equals(w, Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase)) return;
            lock (events) events.Add((paths.ToArray(), Directory.Exists(Path.Combine(workspace, "design")), DesignState.Load(workspace, session).Drawing.Count > 0));
        };
        CodeDesign.Changed += listen;
        int streamedEvents = 0; bool partialShown = false;
        var lines = string.Join("\n", Enumerable.Range(0, 120).Select(i => $"<p class=\"row\">Row {i} of the plan for this week</p>"));
        var frameText = Page.Replace("</footer>", "</footer>\n" + lines);
        var live = new StepModel((messages, step) =>
        {
            if (step == 0)
            {
                // The model streams the write: its first bytes reach the design state before any file exists.
                var stream = new CodeActionStream(session.Live!);
                var json = JsonSerializer.Serialize(new { version = 2, message = "", tools = new[] { new { name = "write_file", arguments = new { path = "design/home.html", content = frameText } } } });
                foreach (var chunk in json.Chunk(40)) stream.Feed(new string(chunk));
                lock (events) streamedEvents = events.Count;
                var drawing = DesignState.Load(workspace, session).Drawing;
                partialShown = drawing.TryGetValue("design/home.html", out var partial) && partial.Length > 0;
                return Tool("write_file", new { path = "design/home.html", content = frameText });
            }
            if (step == 1) return Done("Drew it.");
            // The host's extra step (§1) asks to look; the model looks and gives its verdict.
            var last = messages.LastOrDefault(m => m.Role == "user")?.Content ?? "";
            if (step == 2 && last.Contains("Look at the frames you changed before you finish: home.html", StringComparison.Ordinal)) return Tool("view_design", new { path = "design/home.html", verdict = "ok" });
            return Done("Checked it.");
        });
        await new CodeEngine(store, live, (_, _) => Task.FromResult(true), () => { }).Run(session, "Design a home page.", default);
        CodeDesign.Changed -= listen;
        (string[] Paths, bool FolderExisted, bool Drawing) firstEvent;
        lock (events) firstEvent = events.FirstOrDefault();
        check(firstEvent.Paths != null && firstEvent.Paths.Contains("design/home.html") && !firstEvent.FolderExisted && firstEvent.Drawing,
            "live: the first streamed bytes raise the design event for design/home.html while the project has no design/ yet (the tab opens on it)");
        check(partialShown, "live: the part written so far is in the design state while it streams");
        check(streamedEvents >= 1 && streamedEvents <= 4, "live: streaming " + frameText.Length + " bytes in one burst raises the event at once and then at most every 250 ms / 512 bytes (" + streamedEvents + " events)");
        check(File.Exists(Path.Combine(workspace, "design", "home.html")) && DesignState.Load(workspace, session).Drawing.Count == 0, "live: the finished frame is on disk and no longer drawing");
        check(CodeDesign.PartialHtml("<h1>Hi</h1><p cla") == "<h1>Hi</h1>" && CodeDesign.PartialHtml("<p>a</p><!-- note <b>") == "<p>a</p>" && CodeDesign.PartialHtml("no tag yet") == "",
            "live: a partial frame is cut at its last whole tag, and an open comment is dropped");
        check(CodeDesign.Words.WritingStyles(CodeDesign.Words.LinesOf("<head>\n<style>\nbody{}")) == "Writing the styles · 3 lines" && CodeDesign.Words.WritingStyles(1) == "Writing the styles · 1 line"
            && CodeDesignCanvas.Page().Contains("className='writing'") && CodeDesignCanvas.Page().Contains("!(grown[f.path]>0)&&writing[f.path]"),
            "live: while the part written shows nothing yet, the frame (and the thumbnail) shows Writing the styles · N lines");
        check(CodeDesignCanvas.Page().Contains("getPropertyValue('--mark')"), "draw: marks use the light-theme accent (--mark) in both app themes");
        // The app follows the one design event: subscribed before the session page returns (a subscription after the
        // page's `return` never ran, so the tab did not open or redraw while Mason wrote).
        var source = AppContext.BaseDirectory;
        while (source != null && !Directory.Exists(Path.Combine(source, "src", "MasonAgent"))) source = Path.GetDirectoryName(source);
        if (source != null)
        {
            var code = File.ReadAllText(Path.Combine(source, "src", "MasonAgent", "MainWindow.Code.cs"));
            int subscribe = code.IndexOf("        ListenToDesign();", StringComparison.Ordinal), ret = code.IndexOf("\n        return page;", StringComparison.Ordinal);
            check(subscribe > 0 && ret > subscribe && code.Contains("void ListenToDesign() => CodeDesign.Changed +="), "live: the app subscribes to the design event before the session page returns");
        }
        var once = new DesignLive();
        check(once.OpenForDrawing(1) && !once.OpenForDrawing(1) && once.OpenForDrawing(2), "live: the tab opens once per request (closed again, it stays closed until the next request)");
        check(CodeLiveLabels.For("write_file", "design/home.html", null, 212) == "Drawing home.html · 212 lines" && CodeLiveLabels.For("create_file", "src/app.js", null, 3) != "Drawing app.js · 3 lines",
            "live: the row reads Drawing home.html · 212 lines (frames only)");
        var row = new CodeLiveTurn(); row.ToolCallStarted("write_file"); row.ToolArgs(Path.Combine(workspace, "design", "home.html"), 10, 2);
        check(row.Snapshot().LastOrDefault()?.Frame == "design/home.html", "live: the thread row names its frame for the live thumbnail, also from an absolute path");
        var drewActivity = session.Activities.LastOrDefault(a => a.Tool == "write_file");
        check(drewActivity != null && CodeLiveLabels.Done(drewActivity, "") == "Drew home.html", "live: when the frame is done the row reads Drew home.html");

        // ── §1 checked frames ────────────────────────────────────────────────────────────────────────────────
        int asked = session.Messages.Count(m => m.Role == "user" && m.Content.StartsWith("Look at the frames you changed before you finish:", StringComparison.Ordinal));
        check(asked == 1, "check: the host gives one more step to look at the written frame, once (" + asked + ")");
        var recorded = CodeDesign.Live(session.Id).Check("design/home.html");
        // The model said ok, but view_design found the links to frames that do not exist: those stay open issues.
        check(recorded is { Looked: true, State: "issues" } && recorded.Verdict.Count == 0 && recorded.Issues.SequenceEqual(["Link to shop.html: no such frame", "Link to checkout.html: no such frame"]),
            "check: the look is recorded per frame; the verdict ok is kept and view_design's own findings stay open (" + string.Join(" | ", recorded?.Issues ?? []) + ")");
        var state = new DesignLive();
        state.Wrote("design/b.html");
        state.Viewed("design/b.html", new DesignView("", "", [], [], [], 100, 100), "ok", true);
        check(state.Check("design/b.html") is { State: "checked", Caption: "✓ Checked", Picture: true }, "check: viewed after the last write with nothing open reads ✓ Checked");
        state.Wrote("design/a.html");
        check(state.Check("design/a.html")?.Caption == "Not checked", "check: a frame written and never viewed reads Not checked");
        state.Viewed("design/a.html", new DesignView("", "", [], ["h1 overflows"], [], 100, 100), "the button is cut off\nthe footer overlaps", true);
        check(state.Check("design/a.html") is { State: "issues" } c2 && c2.Caption == "3 issues" && c2.Issues.Contains("the button is cut off"), "check: overflow and verdict issues count, 3 issues");
        state.Wrote("design/a.html");
        check(state.NotLooked(["design/a.html"]).Count == 1 && state.Check("design/a.html")?.State == "stale", "check: a write invalidates the prior inspection");

        check(state.Check("design/a.html") is { Caption: "Needs recheck", Issues.Count: 0 }, "check: stale findings disappear after an edit");
        check(DesignCheck.ParseVerdict("Checking card 1 text color fixed\nChecking hero, ticker, and product grid\nChecking orb now renders in hero right column").Count == 0,
            "check: inspection intent is not a finding");
        var mixed = state.Viewed("design/a.html", new DesignView("", "", ["error: bad script"], [], [], 100, 100),
            "1. Checking spacing\n- No issues found.\n- Checking nav: still broken\n- Footer overlaps", false);
        check(mixed.Issues.SequenceEqual(["error: bad script", "Checking nav: still broken", "Footer overlaps"]), "check: keep measured errors and individual findings");
        state.Checking("design/a.html", true);
        check(state.Checks()["design/a.html"].Caption == "Checking…", "check: active inspection temporarily replaces the previous badge");
        state.Checking("design/a.html", false);
        check(state.Checks()["design/a.html"].Caption == "3 issues", "check: cancellation restores findings");
        var runState = session.State;
        session.State = "Running";
        var priorLive = session.Live;
        session.Live = new CodeLiveTurn();
        session.Live.ToolCallStarted("edit_file");
        session.Live.ToolArgs("design/home.html", 18, 1);
        check(DesignState.Load(workspace, session).CheckOf("design/home.html")?.Caption == "Updating…",
            "check: a streaming edit replaces the old badge and keeps the render");
        session.Live = priorLive;
        var pendingLinks = DesignState.Load(workspace, session);
        check(DesignLinks.All(pendingLinks).Count == 0 && pendingLinks.CheckOf("design/home.html")?.Issues.Count == 0,
            "flow: no premature missing destinations between writes");
        var shopFile = Path.Combine(workspace, "design", "shop.html");
        File.WriteAllText(shopFile, "<h1>Shop</h1>");
        CodeDesign.Live(session.Id).Draw("design/shop.html", "<h1>");
        check(DesignLinks.All(DesignState.Load(workspace, session)).Count == 0, "flow: unfinished destinations stay out of the graph");
        CodeDesign.Live(session.Id).Done("design/shop.html");
        check(DesignLinks.All(DesignState.Load(workspace, session)).Count == 1, "flow: completed destinations appear during generation");
        session.State = runState;
        var finished = DesignState.Load(workspace, session);
        check(DesignLinks.All(finished).Count(l => l.Missing) == 1 && finished.CheckOf("design/home.html")?.Issues.SequenceEqual(["Link to checkout.html: no such frame"]) == true,
            "flow: only unresolved targets remain, without a second look at the source");
        File.Delete(shopFile);

        var repair = store.New(Directory.CreateDirectory(Path.Combine(root, "repair")).FullName);
        repair.Permission = CodePermission.WorkspaceEdits;
        repair.Mode = "build";
        var repairModel = new StepModel((_, step) => step switch
        {
            0 => Tool("write_file", new { path = "design/home.html", content = "<h1>Before</h1>" }),
            2 => Tool("view_design", new { path = "design/home.html", verdict = "Wrong title" }),
            3 => Tool("edit_file", new { path = "design/home.html", old_text = "Before", new_text = "After" }),
            5 => Tool("view_design", new { path = "design/home.html", verdict = "Checking title fixed" }),
            _ => Done("Finished.")
        });
        await new CodeEngine(store, repairModel, (_, _) => Task.FromResult(true), () => { }).Run(repair, "Design a home page.", default);
        check(repair.Messages.Count(m => m.Role == "user" && m.Content.StartsWith("Look at the frames you changed")) == 2
            && CodeDesign.Live(repair.Id).Check("design/home.html")?.State == "checked",
            "check: a repair after the first prompted inspection earns a fresh inspection and clears the old finding");

        // ── §5 versions ──────────────────────────────────────────────────────────────────────────────────────
        var saved = DesignVersions.List(workspace, "design/home.html");
        check(saved.Count >= 1 && saved[0].Who == "mason" && saved[0].Request == "Design a home page." && Directory.Exists(Path.Combine(workspace, ".mason", "design-versions", "design__home.html")),
            "versions: a run's write saves a version (Mason, the request) in .mason/design-versions/design__home.html/");
        var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(workspace, ".mason", "design-versions", "design__home.html", "index.json"))).RootElement;
        check(index.ValueKind == JsonValueKind.Array && index[0].TryGetProperty("file", out var vf) && System.Text.RegularExpressions.Regex.IsMatch(vf.GetString()!, @"^\d{8}-\d{6}-\d{3}-mason\.html$")
            && index[0].TryGetProperty("at", out _) && index[0].TryGetProperty("who", out _) && index[0].TryGetProperty("request", out _) && index[0].TryGetProperty("name", out _),
            "versions: index.json is an array of {file, at, who, request, name}; files are yyyyMMdd-HHmmss-fff-who.html");
        var t0 = DateTimeOffset.UtcNow.AddHours(-2);
        var first = DesignVersions.Save(workspace, "design/v.html", "v0", "mason", "First", t0);
        DesignVersions.Name(workspace, "design/v.html", first!.File, "The first one");
        for (int i = 1; i <= 60; i++) DesignVersions.Save(workspace, "design/v.html", "v" + i, i % 2 == 0 ? "you" : "mason", "Step " + i, t0.AddSeconds(i));
        var kept = DesignVersions.List(workspace, "design/v.html");
        check(kept.Count == 51 && kept.Any(v => v.Name == "The first one") && kept[0].Request == "Step 60", "versions: pruned to the 50 newest, and a named one is never pruned (" + kept.Count + ")");
        check(DesignVersions.Save(workspace, "design/v.html", "v60", "mason", "Again") == null, "versions: content identical to the newest is not saved again");
        BroughtVersions(root, check);
        var before = File.ReadAllText(Path.Combine(workspace, "design", "home.html"));
        var older = "<!doctype html><p>Older</p>";
        var oldVersion = DesignVersions.Save(workspace, "design/home.html", older, "mason", "Older", DateTimeOffset.UtcNow.AddDays(-1))!;
        File.WriteAllText(Path.Combine(workspace, "design", "home.html"), DesignVersions.Read(workspace, "design/home.html", oldVersion.File));
        CodeDesign.Record(store, session, "design/home.html", before, older, CodeDesign.Words.Restored("design/home.html", oldVersion));
        check(session.Changes.Any(c => c.Path == "design/home.html" && c.After == older && !c.Restored) && DesignVersions.List(workspace, "design/home.html")[0].Who == "you",
            "versions: Restore is a user change (Changes and Undo) and saves a version by you");
        var served = CodeDesignCanvas.Serve(workspace, new Uri(CodeDesignCanvas.FrameOrigin(1) + "/design/home.html?version=" + oldVersion.File), "");
        check(served.Status == 200 && System.Text.Encoding.UTF8.GetString(served.Body).Contains("Older"), "versions: the canvas serves a version at the frame's own path (?version=)");
        File.WriteAllText(Path.Combine(workspace, "design", "home.html"), frameText);

        // ── §2 compare ───────────────────────────────────────────────────────────────────────────────────────
        var white = new byte[160 * 160 * 4]; Array.Fill(white, (byte)255);
        var red = (byte[])white.Clone();
        for (int y = 64; y < 96; y++) for (int x = 64; x < 96; x++) { int at = (y * 160 + x) * 4; red[at + 1] = 0; red[at + 2] = 0; }
        var a = DesignPng.Decode(DesignPng.Encode(new(160, 160, white))); var b = DesignPng.Decode(DesignPng.Encode(new(160, 160, red)));
        var regions = DesignCompare.Regions(a, b);
        check(regions.Count == 1 && regions[0].X <= 64 && regions[0].Y <= 64 && regions[0].X + regions[0].W >= 96 && regions[0].Y + regions[0].H >= 96 && regions[0].W <= 48,
            "compare: two known pictures differ in exactly one region, around the changed square");
        var diffs = DesignCompare.Differences(regions, [new DesignElement("a.cta", "Start", 64, 64, 32, 32, "rgb(0, 0, 0)", "rgb(255, 255, 255)")], [new DesignElement("a.cta", "Start", 64, 64, 32, 32, "rgb(0, 0, 0)", "rgb(255, 0, 0)")]);
        check(diffs.Count == 1 && diffs[0].Kind == "colour" && diffs[0].Number == 1 && diffs[0].Element == "a.cta “Start”", "compare: the region is named by its element and kind (colour)");
        var moved = DesignCompare.Differences(regions, [new DesignElement("h1", "", 60, 60, 40, 20, "", "")], [new DesignElement("h1", "", 60, 80, 40, 20, "", "")]);
        var missing = DesignCompare.Differences(regions, [new DesignElement("img.logo", "", 60, 60, 40, 40, "", "")], []);
        check(moved.FirstOrDefault()?.Kind == "position" && missing.FirstOrDefault()?.Kind == "missing", "compare: position and missing differences");
        check(CodeDesign.Words.CompareHeader("home.html", "/index.html") == "Compare · home.html with /index.html" && CodeDesign.Words.Differences(4) == "4 differences"
            && CodeDesign.Words.SideBySide == "Side by side" && CodeDesign.Words.FixDifferences == "Fix the differences" && CodeDesign.Words.LooksRight == "Looks right", "compare: the words");
        string empty = "";
        try { await CodeDesignRender.Compare(workspace, "design/home.html", null, default); } catch (InvalidOperationException e) { empty = e.Message; }
        check(empty == "Mason could not open the built page. Set it in Preview, then Compare again.", "compare: with no preview and no matching page, the empty state");
        var silent = Directory.CreateDirectory(Path.Combine(root, "design-silent")).FullName; Directory.CreateDirectory(Path.Combine(silent, "design")); Directory.CreateDirectory(Path.Combine(silent, ".mason"));
        File.WriteAllText(Path.Combine(silent, "design", "home.html"), "<!doctype html><title>Home</title><h1>Home</h1>");
        using (var preview = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            preview.Start(); File.WriteAllText(Path.Combine(silent, ".mason", "launch.json"), "{\"configurations\":[{\"port\":" + ((System.Net.IPEndPoint)preview.LocalEndpoint).Port + "}]}");
            var patience = CodeDesignRender.Patience; CodeDesignRender.Patience = TimeSpan.FromSeconds(2); string said = "";
            try { await CodeDesignRender.Compare(silent, "design/home.html", null, default); }
            catch (Exception e) { said = e is InvalidOperationException ? e.Message : e.GetType().Name + ": " + e.Message; }
            finally { CodeDesignRender.Patience = patience; }
            check(said == CodeDesign.Words.CompareEmpty, "compare: a preview that takes the request and never answers can't be opened either: " + said);
        }
        var withFix = new DesignCompareResult("design/home.html", "/index.html", "index.html", 160, 160, [], [], [], diffs);
        check(withFix.FixRequest(".mason/out/design/home-frame.png", ".mason/out/design/home-built.png").Contains("@.mason/out/design/home-built.png") && withFix.Check().Contains("1. a.cta “Start” (colour)"),
            "compare: Fix the differences sends the list with both pictures; the run's check lists them");

        // ── §3 select and adjust ─────────────────────────────────────────────────────────────────────────────
        var pending = CodeDesign.Live(session.Id);
        pending.Adjust(new("design/home.html", "a.cta", "Shop", "a", 0, "padding", "8px 12px", "12px 20px"));
        pending.Adjust(new("design/home.html", "a.cta", "Shop", "a", 0, "background-color", "rgb(51, 102, 255)", "var(--color-accent)"));
        pending.Adjust(new("design/home.html", "a.cta", "Shop", "a", 0, "padding", "8px 12px", "14px 24px"));
        var list = pending.Adjustments();
        check(list.Count == 2 && list.First(x => x.Property == "padding").New == "14px 24px" && list.First(x => x.Property == "padding").Old == "8px 12px", "select: adjustments stay pending, one per property, keeping the first old value");
        check(CodeDesign.Words.Adjustments(list.Count, "design/home.html") == "2 adjustments · home.html", "select: the bar reads 2 adjustments · home.html");
        pending.ShowAdjustments = false; check(DesignState.Load(workspace, session).Adjustments.Count == 2 && !pending.ShowAdjustments, "select: Before/After shows the frame without them, still pending");
        pending.ShowAdjustments = true;
        var request = DesignAdjust.Request(list, new Dictionary<string, (string, string)> { ["design/home.html|a.cta|0"] = (".mason/out/design/home-adjust-1-before.png", ".mason/out/design/home-adjust-1-after.png") });
        check(request.StartsWith("Make these adjustments to design/home.html in its source, using the design tokens where they exist:\n- a.cta “Shop”: ") && request.Contains("padding 8px 12px → 14px 24px")
            && request.Contains("background-color rgb(51, 102, 255) → var(--color-accent)") && request.Contains("@.mason/out/design/home-adjust-1-after.png"),
            "select: Send to Mason lists each element and property old → new, with before and after pictures:\n" + request);
        var html = File.ReadAllText(Path.Combine(workspace, "design", "home.html"));
        var applied = DesignAdjust.ApplyMyself(html, list);
        var ctaTag = System.Text.RegularExpressions.Regex.Match(applied, "<a class=\"cta\"[^>]*>").Value;
        check(ctaTag.Contains("padding: 14px 24px") && ctaTag.Contains("background-color: var(--color-accent)") && ctaTag.Contains("href=\"shop.html\""),
            "select: Apply myself writes an inline style on that element (" + ctaTag + ")");
        File.WriteAllText(Path.Combine(workspace, "design", "home.html"), applied);
        CodeDesign.Record(store, session, "design/home.html", html, applied, CodeDesign.Words.Applied("design/home.html", list.Count));
        check(session.Changes.Any(c => c.Path == "design/home.html" && c.After == applied) && DesignVersions.List(workspace, "design/home.html")[0].Request.StartsWith("You adjusted"),
            "select: Apply myself is a user change in Changes and Undo, with a version");
        pending.UndoAdjustment(); check(pending.Adjustments().Count == 1, "select: Undo takes back the last adjustment");
        pending.ClearAdjustments(); check(pending.Adjustments().Count == 0, "select: Clear drops them");
        var linked = DesignAdjust.LinkTo("<body><h1>Hi</h1><button>Go</button></body>", "button", 0, "shop.html");
        check(linked.Contains("<button onclick=\"location.href='shop.html'\">") && DesignAdjust.LinkTo("<a>Shop</a>", "a", 0, "shop.html").Contains("<a href=\"shop.html\">"),
            "select: Link to… writes href on a link and onclick location.href on anything else");
        File.WriteAllText(Path.Combine(workspace, "design", "home.html"), frameText);

        // ── §4 the system read from code ─────────────────────────────────────────────────────────────────────
        var proposalDir = Directory.CreateDirectory(Path.Combine(workspace, ".mason", "design-proposal")).FullName;
        File.WriteAllText(Path.Combine(proposalDir, "tokens.css"), ":root {\n  --color-accent: #3b5bdb;\n  --color-pink: #ff4d9d;\n  --space-4: 16px;\n  --radius-card: 8px;\n}\n");
        File.WriteAllText(Path.Combine(proposalDir, "DESIGN.md"), "# Acme design system\n\nSource: src/styles/*.css, tailwind.config.js\n\n## Colours\n\n- `--color-accent`: buttons and links\n- `--color-pink`: one promo badge\n\n## Components\n\n- Button: accent fill, 8px radius\n- Card: white, soft shadow\n");
        var proposal = DesignProposal.Load(workspace)!;
        check(proposal != null && proposal.Items.Count == 6 && proposal.Source.StartsWith("src/styles") && proposal.Items.Count(i => i.Group == "colours") == 2 && proposal.Items.Count(i => i.Group == "components") == 2,
            "system: the proposal in .mason/design-proposal/ lists each token and component as an item");
        proposal.Items.First(i => i.Token == "--color-pink").Kept = false;
        proposal.Items.First(i => i.Name == "Card").Kept = false;
        proposal.Save(workspace);
        var again = DesignProposal.Load(workspace)!;
        check(again.Items.Count(i => !i.Kept) == 2, "system: Keep and Drop are part of the design state");
        var written = again.Finish(workspace);
        var tokensCss = File.ReadAllText(Path.Combine(workspace, "design", "tokens.css")); var designMd = File.ReadAllText(Path.Combine(workspace, "design", "DESIGN.md"));
        check(written.Length == 2 && tokensCss.Contains("--color-accent: #3b5bdb") && !tokensCss.Contains("--color-pink") && designMd.Contains("Button") && !designMd.Contains("Card") && !designMd.Contains("--color-pink")
            && !Directory.Exists(proposalDir), "system: Done writes only the kept items to DESIGN.md and tokens.css and removes the proposal");
        var tokens = new[] { new DesignToken("--color-accent", "#3b5bdb", "color"), new DesignToken("--font-body", "\"Inter\", sans-serif", "font") };
        var off = DesignOffSystem.Line(new Dictionary<string, int> { ["rgb(59, 91, 219)"] = 4, ["rgb(255, 77, 157)"] = 2, ["rgb(0, 0, 0)"] = 9, ["rgba(0, 0, 0, 0)"] = 3 },
            new Dictionary<string, int> { ["Inter, sans-serif"] = 5, ["\"Comic Sans MS\", cursive"] = 1 }, tokens);
        check(off == "Off-system: #ff4d9d (2 elements), font Comic Sans MS", "system: off-system colours and fonts are reported (" + off + ")");
        check(DesignOffSystem.Line(new Dictionary<string, int> { ["rgb(255, 77, 157)"] = 2 }, new Dictionary<string, int>(), []) == "", "system: with no design system, nothing is off-system");
        check(DesignOffSystem.Line(new Dictionary<string, int> { ["rgb(255, 255, 255)"] = 1, ["rgb(0, 0, 0)"] = 3 }, new Dictionary<string, int>(), tokens) == "Off-system: #ffffff (1 element)"
            && DesignOffSystem.Line(new Dictionary<string, int> { ["#fff"] = 1 }, new Dictionary<string, int>(), [.. tokens, new DesignToken("--color-surface", "#ffffff", "color")]) == "",
            "system: white is off-system in a system without white (black text stays ignored), and in the system with it");

        // ── §6 the guided start ──────────────────────────────────────────────────────────────────────────────
        var start = new DesignStart("An app screen", CodeDesign.Words.Sketch, "Acme", ["design/assets/pricing-capture.png"], "A pricing page for small teams");
        var startText = start.Request();
        check(startText == "Design an app screen: A pricing page for small teams\nLook: sketch (a rough wireframe in greys)\nDesign system: Acme\nReferences: @design/assets/pricing-capture.png",
            "start: the panel's choices end up in the request");
        check(DesignStart.CaptureName("http://localhost:5173/pricing") == "pricing-capture", "start: a captured page is saved as design/assets/pricing-capture.png");
        var typed = new Queue<string?>(["2", "1", "1", "", "A pricing page for small teams"]);
        var shown = new List<string>();
        var asked2 = DesignStartPrompt.Ask(() => typed.Count > 0 ? typed.Dequeue() : null, shown.Add, ["Acme"]);
        check(asked2 is { What: "An app screen", Look: "Sketch", System: "Acme" } && asked2.Describe == "A pricing page for small teams" && shown[0].StartsWith("What  1 A page  2 An app screen"),
            "start: the CLI's /design new asks the same choices as a numbered prompt");

        // ── §7 draw ──────────────────────────────────────────────────────────────────────────────────────────
        var circle = Enumerable.Range(0, 24).Select(i => new[] { 100 + 60 * Math.Cos(i * Math.PI / 12), 100 + 30 * Math.Sin(i * Math.PI / 12) }).Append([160, 101]).ToList();
        var marks = new Dictionary<string, IReadOnlyList<DesignMark>>
        {
            ["design/home.html"] = [new DesignMark("design/home.html", "pen", circle, ".hero h1", null, null), new DesignMark("design/home.html", "arrow", [[10, 10], [200, 300]], null, ".cta", ".footer"),
                new DesignMark("design/home.html", "box", [[0, 0], [50, 50]], ".hero", null, null)]
        };
        var drawText = DesignMarks.Text(marks, new Dictionary<string, string> { ["design/home.html"] = ".mason/out/design/home-drawing.png" });
        check(drawText == "The user drew on design/home.html: circle around .hero h1; arrow from .cta to .footer; box around .hero (the frame with the marks: @.mason/out/design/home-drawing.png)",
            "draw: the marks join with \"; \" after \"The user drew on FRAME:\", with the picture of the frame and its marks");

        // The mark-naming rule shared by the three platforms (mark-rule.md).
        MarkElement El(string s, string t, double x, double y, double w, double h) => new(s, t, x, y, w, h);
        var page = new List<MarkElement> { El("main", "", 0, 0, 1000, 800), El(".hero", "", 0, 0, 1000, 300), El(".hero h1", "Plan your week", 40, 40, 400, 60),
            El(".hero img", "", 500, 40, 420, 220), El(".cta", "Start free", 40, 200, 120, 40), El(".footer", "", 0, 700, 1000, 100), El("", "", 600, 500, 50, 50) };
        string Say(string kind, params double[][] pts) => DesignMarks.Describe(new DesignMark("design/home.html", kind, pts, null, null, null) { Elements = page });
        double[][] Ring(double cx, double cy, double rx, double ry, int n = 24) => Enumerable.Range(0, n).Select(i => new[] { cx + rx * Math.Cos(i * 2 * Math.PI / n), cy + ry * Math.Sin(i * 2 * Math.PI / n) }).ToArray();
        check(Say("arrow", [100, 220], [100, 750]) == "arrow from .cta to .footer", "marks: an arrow names the smallest elements at its first and last points");
        check(Say("arrow", [1500, 900], [100, 220]) == "arrow pointing at .cta", "marks: an arrow from nothing points at the element at its end");
        check(Say("arrow", [100, 220], [130, 230]) == "arrow pointing at .cta", "marks: an arrow that starts and ends on one element points at it");
        check(Say("arrow", [100, 220], [1500.7, 900.2]) == "arrow to 1500,900", "marks: an arrow ending on nothing gives its end as X,Y");
        check(Say("box", [30, 30], [450, 110]) == "box around .hero h1", "marks: a box names the element 70% inside it");
        check(Say("box", [490, 30], [930, 270]) == "box around .hero img", "marks: a box around an element without words still names it when nothing has words");
        check(Say("box", [30, 30], [930, 270]) == "box around .hero h1", "marks: an element with words beats a larger one without");
        check(Say("box", [610, 510], [640, 540]) == "box around an element", "marks: no element inside falls back to the one at the centre, named \"an element\" without a selector");
        check(Say("box", [1100, 900], [1200, 950]) == "box at 1100,900", "marks: a box on nothing gives its top-left");
        check(Say("pen", Ring(240, 70, 230, 45)) == "circle around .hero h1", "marks: a closed pen stroke is a circle around the enclosed element");
        check(Say("pen", Ring(1300.5, 1000.5, 50, 30)) == "circle at 1250,970", "marks: a circle on nothing gives its top-left");
        check(Say("pen", [50, 220], [80, 225], [110, 222], [140, 228], [150, 230]) == "line over .cta", "marks: an open stroke is a line over the element at its centre");
        check(Say("pen", [1100, 900], [1200, 950]) == "line at 1100,900", "marks: a line on nothing gives its top-left");
        check(!DesignMarks.Closed([[0, 0], [100, 0], [100, 100], [0, 1]]) && DesignMarks.Closed([[0, 0], [100, 0], [100, 100], [0, 100], [0, 5]]),
            "marks: closed needs more than 4 points and ends within 35% of the diagonal");
        check(!DesignMarks.Closed([[0, 0], [100, 0], [100, 100], [0, 100], [60, 60]]), "marks: ends further apart than 35% of the diagonal are a line");
        check(CodeDesign.Words.DrawingChip("design/home.html") == "Drawing · home.html ×", "draw: the chip reads Drawing · home.html ×");
        pending.SetMarks("design/home.html", marks["design/home.html"]); pending.MarksSent = true;
        check(DesignState.Load(workspace, session).Marks.Count == 1, "draw: the marks are in the design state");
        pending.ClearMarks(); check(DesignState.Load(workspace, session).Marks.Count == 0, "draw: they clear when the answering run ends");

        // ── §8 links and Play ────────────────────────────────────────────────────────────────────────────────
        File.WriteAllText(Path.Combine(workspace, "design", "shop.html"), "<!doctype html><p>Shop</p><a href=\"home.html\">Home</a>");
        var all = DesignLinks.All(DesignState.Load(workspace, session));
        check(all.Any(l => l.From == "design/home.html" && l.To == "design/shop.html" && l.Text == "Shop" && !l.Missing) && all.Any(l => l.From == "design/shop.html" && l.To == "design/home.html"),
            "play: links between frames become arrows, labelled with the link's words");
        check(all.Any(l => l.To == "design/checkout.html" && l.Missing) && CodeDesign.Words.MissingLink("design/checkout.html") == "Link to checkout.html: no such frame",
            "play: a link to a missing frame is reported: Link to checkout.html: no such frame");
        var view = DesignLinks.Missing(workspace, "design/home.html", File.ReadAllText(Path.Combine(workspace, "design", "home.html")));
        check(view.SequenceEqual(["Link to checkout.html: no such frame"]), "play: view_design lists the missing link");
        check(DesignLinks.Start(DesignState.Load(workspace, session))?.Path == "design/home.html", "play: Play opens home.html first");
        check(DesignLinks.Target("design/home.html", "shop.html?x=1#top") == "design/shop.html" && DesignLinks.Target("design/home.html", "https://example.com/a.html") == null,
            "play: links move between frames (relative targets), never to the web");
        var canvas = CodeDesignCanvas.Page();
        check(canvas.Contains("playNav") && canvas.Contains("drawLinks") && CodeDesignCanvas.FrameScript.Contains("nav:"), "play: the canvas navigates links in Play and renders connections in Flow");
    }
}
