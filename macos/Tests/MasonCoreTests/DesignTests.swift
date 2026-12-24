import XCTest
@testable import MasonCore

/// Design in Mason (docs/design/design-tools.md §9.5): state from files, the one change event, view_design, the capture
/// step, both skills, cards, comments, text edits, knobs, variants, exports, `/design` and the hand-off.
final class DesignTests: XCTestCase {
    var folder: URL!
    var home: URL!
    var workspace: Workspace!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-design-tests-" + UUID().uuidString)
        folder = base.appendingPathComponent("shop")
        home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        workspace = try Workspace(path: folder.path)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
    }

    func write(_ path: String, _ text: String) throws { try workspace.write(path, text) }

    func makeProject() throws {
        try write("design/DESIGN.md", "# Kiln design system\n\nWarm and plain.\n\n## Components\n\n- **Button**: primary and quiet\n- Card — a panel\n- Input\n- Tabs\n")
        try write("design/tokens.css", ":root {\n  --color-accent: #e8590c;\n  --color-ink: #1f1a17;\n  --color-surface: #fffaf5;\n  --font-body: \"Inter\", sans-serif;\n  --space-4: 16px;\n  --radius-md: 8px;\n  --weight: 600;\n  --shadow: 0 1px 2px black;\n}\n")
        try write("design/home.html", "<!doctype html><html><head><meta name=\"mason:frame\" content=\"1440x900\"><link rel=\"stylesheet\" href=\"tokens.css\"><style>:root { --hero-gap: 24px; /* knob: Hero gap, 0–96 */ }</style></head><body><h1>Build faster</h1><a class=\"cta\">Sign up</a><p>Sign up</p></body></html>")
        try write("design/phone.html", "<meta content=\"390x844\" name=\"mason:frame\"><p>Phone</p>")
        try write("design/home.v2.html", "<meta name=\"mason:frame\" content=\"1440x900\"><p>Two</p>")
        try write("design/pitch/01-title.html", "<h1>Title</h1>")
        try write("design/pitch/02-plan.html", "<h1>Plan</h1>")
        try write("design/icons/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 48\"><rect width=\"64\" height=\"48\"/></svg>")
        try write("design/icons/badge.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"32px\" height=\"20\"></svg>")
        try write("design/old/home.html", "<p>old</p>")
        try write("design/assets/photo.svg", "<svg></svg>")
        try write("design/ds-brand/x.html", "<p>no</p>")
    }

    // MARK: state from files (§9.1)

    func testStateFromFilesReadsSizesDecksVariantsSystemsTokensAndKnobs() throws {
        try makeProject()
        let state = DesignState.load(workspace, home: home)
        XCTAssertTrue(state.exists)
        XCTAssertEqual(state.frames.map(\.path), ["design/home.html", "design/home.v2.html", "design/icons/badge.svg", "design/icons/logo.svg",
                                                  "design/phone.html", "design/pitch/01-title.html", "design/pitch/02-plan.html"],
                       "old/, assets/ and ds*/ are left out, and the frames are sorted by path")
        XCTAssertEqual(state.frame("design/home.html")?.size, "1440×900")
        XCTAssertEqual(state.frame("design/phone.html")?.size, "390×844", "the meta tag's attributes may come in either order")
        XCTAssertEqual(state.frame("design/icons/logo.svg")?.size, "64×48", "an SVG's viewBox")
        XCTAssertEqual(state.frame("design/icons/badge.svg")?.size, "32×20", "else its width and height")
        XCTAssertEqual(state.frame("design/icons/logo.svg")?.kind, .svg)
        XCTAssertNil(state.frame("design/icons/logo.svg")?.deck, "an SVG is not a slide")
        XCTAssertEqual(state.frame("design/pitch/01-title.html")?.size, "1920×1080", "a slide in a deck folder")
        XCTAssertEqual(state.frame("design/pitch/01-title.html")?.kind, .slide)
        XCTAssertEqual(state.frame("design/pitch/01-title.html")?.deck, "design/pitch")
        XCTAssertEqual(state.slides("design/pitch").map(\.name), ["pitch/01-title.html", "pitch/02-plan.html"], "ordered by name")
        XCTAssertEqual(state.frame("design/home.v2.html")?.variantOf, "design/home.html")
        XCTAssertEqual(DesignState.frame("design/x.html", text: "<p>").size, "1440×900", "otherwise a page is 1440×900")
        XCTAssertEqual(state.system?.name, "Kiln", "DESIGN.md's heading without 'design system' said again")
        XCTAssertEqual(state.system?.tokensFile, "design/tokens.css")
        XCTAssertEqual(state.tokens.map(\.name), ["--color-accent", "--color-ink", "--color-surface", "--font-body", "--space-4", "--radius-md", "--weight", "--shadow"])
        XCTAssertEqual(state.tokens.map(\.kind), [.color, .color, .color, .other, .length, .length, .number, .other])
        XCTAssertEqual(state.find("home")?.path, "design/home.html")
        XCTAssertEqual(state.find("pitch/02-plan.html")?.path, "design/pitch/02-plan.html")

        let knobs = state.knobs(state.frame("design/home.html")!, workspace: workspace)
        XCTAssertEqual(knobs.first, DesignKnob(label: "Hero gap", variable: "--hero-gap", value: "24px", kind: .length, min: 0, max: 96, source: .frame))
        XCTAssertEqual(knobs.dropFirst().map(\.variable), ["--color-accent", "--color-ink", "--color-surface", "--space-4", "--radius-md"], "plus colour and length tokens")
        XCTAssertEqual(knobs[1].label, "Color accent")
        XCTAssertEqual(knobs[1].source, .tokens)
    }

    func testSystemsSideBySideAreChosenPerProjectAndOpenDesignAndDoopFilesAreReadAsTheyAre() throws {
        try write("design/DESIGN.md", "# Main\n")
        try write("design/tokens.css", ":root{--color-a:#000}")
        try write("design/brand/DESIGN.md", "# Brand design system\n")
        try write("design/brand/tokens.css", ":root{--color-b:#fff}")
        try write("design/open-design.json", "{}")
        var state = DesignState.load(workspace, home: home)
        XCTAssertEqual(state.systems.map(\.folder), ["design", "design/brand"])
        XCTAssertEqual(state.system?.name, "Main")
        try DesignState.chooseSystem("design/brand", workspace: workspace, home: home)
        state = DesignState.load(workspace, home: home)
        XCTAssertEqual(state.system?.name, "Brand")
        XCTAssertEqual(state.tokens.map(\.name), ["--color-b"])
        XCTAssertEqual(try workspace.read("design/open-design.json"), "{}", "Open Design's own file is never rewritten")

        // A doop export: designs/*.html and its token CSS, with no design/.
        let doop = folder.deletingLastPathComponent().appendingPathComponent("doop")
        try FileManager.default.createDirectory(at: doop, withIntermediateDirectories: true)
        let other = try Workspace(path: doop.path)
        try other.write("designs/landing.html", "<p>")
        try other.write("designs/brand-tokens.css", ":root{--color-x:#123456}")
        let exported = DesignState.load(other, home: home)
        XCTAssertEqual(exported.root, "designs")
        XCTAssertEqual(exported.frames.map(\.path), ["designs/landing.html"])
        XCTAssertEqual(exported.tokens.first?.value, "#123456")
    }

    // MARK: watcher → one event

    func testTheWatcherRaisesOneDebouncedEventForABurstOfChanges() throws {
        try write("design/home.html", "<p>")
        let hub = DesignHub()
        let heard = expectation(description: "designChanged")
        heard.assertForOverFulfill = false
        let lock = NSLock()
        var events: [[String]] = []
        var listening = false
        hub.listen { _, paths in
            lock.lock(); defer { lock.unlock() }
            // FSEvents may still report the setup write from just before the watcher started; count only the burst.
            guard listening else { return }
            events.append(paths); heard.fulfill()
        }
        let watcher = DesignWatcher(workspace: workspace, hub: hub)
        defer { watcher.stop() }
        Thread.sleep(forTimeInterval: 0.5)
        lock.lock(); listening = true; lock.unlock()
        try write("design/home.html", "<p>one")
        try write("design/about.html", "<p>two")
        wait(for: [heard], timeout: 5)
        Thread.sleep(forTimeInterval: 0.4)
        lock.lock(); defer { lock.unlock() }
        XCTAssertEqual(events.count, 1, "one event for the burst")
        XCTAssertEqual(Set(events.first ?? []), ["design/about.html", "design/home.html"])
    }

    func testAModelWriteRaisesTheEventDirectlyAndOtherPathsDoNot() {
        let hub = DesignHub()
        var heard: [String] = []
        hub.listen { _, paths in heard += paths }
        hub.post(workspace: folder.path, paths: ["src/app.js"])
        XCTAssertTrue(heard.isEmpty)
        hub.post(workspace: folder.path, paths: ["./design/home.html", "src/app.js"])
        XCTAssertEqual(heard, ["design/home.html"])
    }

    // MARK: view_design (§9.2)

    func testViewDesignResultTextAndTheNetworkBlock() async throws {
        var view = DesignView(path: "design/home.html", width: 1440, height: 900)
        XCTAssertEqual(view.report, "design/home.html · 1440×900\nConsole: none\nOverflow: none")
        view.console = ["error: x is not defined"]
        view.overflow = ["#hero is 40px wider than the frame"]
        view.blocked = ["https://fonts.googleapis.com/css2"]
        XCTAssertEqual(view.report, "design/home.html · 1440×900\nConsole:\n  error: x is not defined\nOverflow:\n  #hero is 40px wider than the frame\nBlocked: https://fonts.googleapis.com/css2 (frames load only local files)")
        XCTAssertEqual(DesignRender.external(#"<link href="https://fonts.googleapis.com/css2"><img src="//cdn.example.com/a.png"><svg xmlns="http://www.w3.org/2000/svg"></svg><img src="assets/a.png"><style>body{background:url('https://x.test/b.jpg')}</style><script>fetch('https://api.test/v1')</script><img src="http://127.0.0.1:3000/ok.png">"#),
                       ["https://fonts.googleapis.com/css2", "https://cdn.example.com/a.png", "https://x.test/b.jpg", "https://api.test/v1"])
        XCTAssertEqual(DesignRender.size("390x844")?.0, 390)
        XCTAssertNil(DesignRender.size("huge"))

        try write("design/net.html", "<meta name=\"mason:frame\" content=\"390x844\"><img src=\"https://images.example.com/hero.jpg\">")
        let seen = try await DesignRender.view(workspace, path: "design/net.html", picture: false)
        XCTAssertEqual(seen.width, 390)
        XCTAssertEqual(seen.blocked.first, "https://images.example.com/hero.jpg", "a frame fetching the network is reported")
        XCTAssertTrue(seen.report.hasPrefix("design/net.html · 390×844\n"))
        XCTAssertTrue(seen.report.contains("Blocked: https://images.example.com/hero.jpg (frames load only local files)"))
        do { _ = try await DesignRender.view(workspace, path: "src/app.html"); XCTFail("only frames under design/") } catch {}
        XCTAssertEqual(DesignRender.description, "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame you write before you finish.")
        let spec = DesignRender.spec()
        XCTAssertEqual(spec.name, "view_design")
        XCTAssertEqual(spec.parameters["required"] as? [String], ["path"])
    }

    func testViewDesignDrawsTheFrameAtItsSizeWhenABrowserIsInstalled() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        try write("design/wide.html", "<!doctype html><meta name=\"mason:frame\" content=\"390x844\"><body style=\"margin:0\"><div id=\"hero\" style=\"width:430px;height:40px\">Hi</div><script>console.error('boom')</script></body>")
        let view = try await DesignRender.view(workspace, path: "design/wide.html")
        XCTAssertEqual(view.overflow, ["#hero is 40px wider than the frame"])
        XCTAssertTrue(view.console.contains { $0.contains("boom") }, "\(view.console)")
        let size = view.picture.flatMap(DesignRender.pngSize)
        XCTAssertEqual(size?.0, 390); XCTAssertEqual(size?.1, 844)
    }

    func testViewDesignIsInTheDesignGroupAndOfferedFromTheStartForDesignWork() throws {
        XCTAssertEqual(Agent.group(of: "view_design"), "design")
        XCTAssertEqual(ToolCatalogue.entry("view_design")?.group, "design")
        let session = Session(workspace: folder.path)
        XCTAssertTrue(Agent.extraTools(session: session, workspace: workspace, aboutPage: false).contains { $0.name == "view_design" })
        XCTAssertFalse(Agent.designOffered("Fix the parser", workspace: workspace))
        XCTAssertTrue(Agent.designOffered("Design a landing page for the shop", workspace: workspace))
        try write("design/home.html", "<p>")
        XCTAssertTrue(Agent.designOffered("Fix the parser", workspace: workspace), "the project has design/")
    }

    func testBrowsePageIsOfferedWhereverABrowserIsInstalled() throws {
        let session = Session(workspace: folder.path)
        let offered = Agent.extraTools(session: session, workspace: workspace, aboutPage: false).contains { $0.name == "browse_page" }
        XCTAssertEqual(offered, BrowserCheck.findBrowser() != nil, "no longer gated on the request being about a page")
    }

    // MARK: the capture step

    func testCaptureSavesPicturesUnderAssetsAndPointsTheHtmlAtThem() throws {
        let png = Data([0x89, 0x50, 0x4E, 0x47, 1, 2, 3])
        let html = #"<header style="color:red"><img src="__MASON_PICTURE_0__"><div style="background:url(__MASON_PICTURE_1__)"></div></header>"#
        let pictures = [["url": "http://127.0.0.1:5/img/logo.png", "data": "data:image/png;base64," + png.base64EncodedString()], ["url": "http://127.0.0.1:5/missing.png", "data": ""]]
        let saved = DesignRender.saveCapture(workspace, html: html, pictures: pictures, write: true)
        XCTAssertEqual(saved.saved, 1)
        XCTAssertEqual(try workspace.data("design/assets/logo.png"), png)
        XCTAssertTrue(saved.html.contains(#"<img src="assets/logo.png">"#), saved.html)
        XCTAssertTrue(saved.html.contains("url(http://127.0.0.1:5/missing.png)"), "a picture that could not be read keeps its address")
        XCTAssertEqual(DesignRender.capturedLine("header", elements: 3, pictures: 1), "Captured header: 3 elements, 1 pictures saved to design/assets/")
        XCTAssertTrue(BrowserCheck.harness.contains("__masonCapture"))
        XCTAssertTrue(Agent.browseDescription.contains(#"{\"action\":\"capture\",\"selector\":\"header\"}"#) || Agent.browseDescription.contains(#"{"action":"capture","selector":"header"}"#))
        XCTAssertEqual(Agent.browseSteps([["action": "capture", "selector": "header"]]).first?["action"] as? String, "capture")
    }

    // MARK: both skills

    func testTheDesignSkillsAreAddedForDesignWorkWithTheirWords() {
        func matching(_ files: [String], _ request: String) -> [String] {
            BuiltinSkills.matching(BuiltinSkills.Facts(files: files, read: { _ in nil }, request: request))
        }
        XCTAssertEqual(matching([], "Design a landing page for the bakery"), ["design"])
        XCTAssertEqual(matching([], "Mock up the settings screen"), ["design"])
        XCTAssertEqual(matching([], "Draw a logo"), ["design"])
        XCTAssertEqual(matching([], "Fix the parser's off-by-one"), [])
        XCTAssertEqual(matching(["design/home.html"], "Make the hero colours warmer"), ["design"], "design/ exists and the request concerns design")
        XCTAssertEqual(matching(["design/home.html"], "Fix the parser's off-by-one"), [])
        XCTAssertEqual(matching([], DesignWords.makeSystemRequest), ["design", "design-system"])
        let design = BuiltinSkills.all.first { $0.name == "design" }!.text
        // The ask-first words lead it (run-fixes.md §6); the frame rules follow.
        XCTAssertTrue(design.hasPrefix(BuiltinSkills.askFirst + " Design work in this project lives in design/. A frame is one self-contained .html or .svg file;"))
        XCTAssertTrue(design.contains("Look at every frame you write with view_design before you finish, and fix what it reports."))
        // design-live.md §1, §6, §8: the verdict, real links, and the questions Start a design answered.
        XCTAssertTrue(design.contains("pass verdict to view_design"))
        XCTAssertTrue(design.contains("Link screens with real links"))
        // design-canvas.md §5: what a frame is, another size of a page, and no refreshing.
        XCTAssertTrue(design.contains("also say what it is with <meta name=\"mason:kind\" content=\"Poster\">. Name another size of a page after it: mobile-home.html is home.html on a phone."))
        XCTAssertTrue(design.contains("The Design tab redraws by itself when a file changes: never ask the user to refresh it."))
        XCTAssertTrue(design.contains("Declare a knob by putting /* knob: Label, min–max */ after a CSS variable."))
        let system = BuiltinSkills.all.first { $0.name == "design-system" }!.text
        XCTAssertTrue(system.hasPrefix("Make the project's design system from what it already uses."))
        XCTAssertTrue(system.contains("Use the values the code really uses; name what you inferred as inferred."))
        XCTAssertTrue(system.contains(".mason/design-proposal/DESIGN.md"), "read from the project, it writes a proposal to review (design-live.md §4)")
        XCTAssertTrue(BuiltinSkills.context(["design"]).hasPrefix("Built-in skill design (added because"))
    }

    // MARK: cards built from a run

    func testCardsAreBuiltFromARun() throws {
        try makeProject()
        let state = DesignState.load(workspace, home: home)
        var turn = Turn(request: "Design the home page")
        turn.changes = [FileChange(path: "design/home.html", before: nil, after: "x"), FileChange(path: "design/phone.html", before: nil, after: "x")]
        var cards = DesignCard.cards(turn, state: state, workspace: workspace)
        XCTAssertEqual(cards.count, 1)
        XCTAssertEqual(cards[0].headline, "Drew 2 frames")
        XCTAssertEqual(cards[0].line, "design/ · Kiln design system")
        XCTAssertEqual(cards[0].rows.map(\.name), ["home.html", "phone.html"])
        XCTAssertEqual(cards[0].rows.map(\.size), ["1440×900", "390×844"])
        XCTAssertEqual(cards[0].action, "Open in Design")
        XCTAssertEqual(cards[0].focus, "design/home.html")
        XCTAssertFalse(DesignCard.otherChanges(turn, state: state), "only frames: no Ready to review below")
        turn.changes = [FileChange(path: "design/phone.html", before: "a", after: "b")]
        XCTAssertEqual(DesignCard.cards(turn, state: state, workspace: workspace).first?.headline, "Drew 1 frame")
        XCTAssertEqual(DesignWords.systemLine(nil), "design/")

        turn.changes = [FileChange(path: "design/DESIGN.md", before: nil, after: "x"), FileChange(path: "design/tokens.css", before: nil, after: "x")]
        cards = DesignCard.cards(turn, state: state, workspace: workspace)
        XCTAssertEqual(cards.map(\.headline), ["Made the Kiln design system"])
        XCTAssertEqual(cards[0].line, "design/DESIGN.md · design/tokens.css")
        XCTAssertEqual(cards[0].swatches.map(\.value), ["#e8590c", "#1f1a17", "#fffaf5"])
        XCTAssertEqual(cards[0].typeLine, "Display · Heading · Body · Inter")
        XCTAssertEqual(cards[0].components, ["Button", "Card", "Input"])
        XCTAssertEqual(cards[0].action, "Open")
        XCTAssertTrue(DesignCard.otherChanges(turn, state: state))
        turn.undone = true
        XCTAssertTrue(DesignCard.cards(turn, state: state, workspace: workspace).isEmpty)
    }

    // MARK: comments → one request

    func testCommentsOnElementsBecomeOneRequestNamingEachElement() throws {
        try makeProject()
        var session = Session(workspace: folder.path)
        let one = try DesignComments.make(frame: "design/home.html", selector: "h1", text: "Build faster", description: "heading", x: 120.4, y: 80, note: "Make it shorter")
        let two = try DesignComments.make(frame: "design/home.html", selector: "a.cta", text: "Sign up", description: "Sign up link", x: 300, y: 200, note: "Use the accent")
        session.comments = [one, two]
        XCTAssertEqual(DesignWords.chip(session.comments!), "2 comments · home.html")
        XCTAssertEqual(DesignWords.chip([one]), "1 comment · home.html")
        let three = try DesignComments.make(frame: "design/phone.html", selector: "p", text: "Phone", description: "paragraph", x: 1, y: 2, note: "Bigger")
        XCTAssertEqual(DesignWords.chip([one, two, three]), "3 comments on 2 frames")
        let request = Review.request("", comments: [one, two])
        XCTAssertEqual(request, "Address these comments on the design.\nOn design/home.html, the heading (selector `h1`, text “Build faster”, at 120,80): Make it shorter\nOn design/home.html, the Sign up link (selector `a.cta`, text “Sign up”, at 300,200): Use the accent")
        XCTAssertNoThrow(try Review.validate(workspace, comments: [one]), "a frame changing under its pins does not refuse the request")
        try write("design/home.html", "<p>changed</p>")
        XCTAssertNoThrow(try Review.validate(workspace, comments: [one]))
        XCTAssertEqual(one.location, "design/home.html · heading")
        DesignComments.clear(&session)
        XCTAssertNil(session.comments, "removing the chip removes the pins")
        // They ride with the session file.
        session.comments = [one]
        let data = try JSONEncoder().encode(session)
        XCTAssertEqual(try JSONDecoder().decode(Session.self, from: data).comments?.first?.selector, "h1")
    }

    // MARK: Edit text

    func testEditTextWritesBackExactlyOnceOrFallsBackToAComment() throws {
        try makeProject()
        let written = try DesignTextEdit.apply(workspace, frame: "design/home.html", old: "Build faster", new: "Ship sooner", selector: "h1", description: "heading")
        XCTAssertEqual(written, .written(#"You changed text in home.html: "Build faster" → "Ship sooner""#))
        XCTAssertTrue(try workspace.read("design/home.html").contains("<h1>Ship sooner</h1>"))
        let before = try workspace.read("design/home.html")
        let ambiguous = try DesignTextEdit.apply(workspace, frame: "design/home.html", old: "Sign up", new: "Join", selector: "a.cta", description: "link", x: 3, y: 4)
        guard case .comment(let comment, let note) = ambiguous else { return XCTFail("\(ambiguous)") }
        XCTAssertEqual(note, #"Couldn't tell which "Sign up" to change: sent as a comment"#)
        XCTAssertEqual(comment.selector, "a.cta")
        XCTAssertEqual(comment.note, "Change the text “Sign up” to “Join”.")
        XCTAssertEqual(try workspace.read("design/home.html"), before, "nothing is written when the text appears more than once")
        var session = Session(workspace: folder.path)
        session.turns = [Turn(request: "Design the home page")]
        DesignTextEdit.record(written, in: &session)
        DesignTextEdit.record(ambiguous, in: &session)
        XCTAssertEqual(session.turns[0].notes?.map(\.text), [#"You changed text in home.html: "Build faster" → "Ship sooner""#, note])
        XCTAssertEqual(session.comments?.first?.selector, "a.cta", "the ambiguous change becomes a comment chip")
        XCTAssertEqual(session.pendingNote, DesignRecord.header + "\n" + #"- You changed text in home.html: "Build faster" → "Ship sooner""#,
                       "told to the model once, with the next request; the ambiguous one goes as a comment instead")
    }

    // MARK: knobs

    func testKnobKeepWritesTokensCssAndTheFrameAndResetLeavesThem() throws {
        try makeProject()
        let state = DesignState.load(workspace, home: home)
        let frame = state.frame("design/home.html")!
        let knobs = state.knobs(frame, workspace: workspace)
        let accent = knobs.first { $0.variable == "--color-accent" }!
        XCTAssertEqual(try DesignKnobs.keep(workspace, knob: accent, value: "#0b7285", frame: frame, state: state), "design/tokens.css")
        XCTAssertTrue(try workspace.read("design/tokens.css").contains("--color-accent: #0b7285;"))
        XCTAssertEqual(DesignState.load(workspace, home: home).tokens.first?.value, "#0b7285", "the state reloads from the file")
        let gap = knobs.first { $0.variable == "--hero-gap" }!
        XCTAssertEqual(try DesignKnobs.keep(workspace, knob: gap, value: "40px", frame: frame, state: state), "design/home.html")
        XCTAssertTrue(try workspace.read("design/home.html").contains("--hero-gap: 40px; /* knob: Hero gap, 0–96 */"), "the knob comment stays")
        XCTAssertThrowsError(try DesignKnobs.replace("--x", with: "1px; }", in: "--x: 2px;"))
        XCTAssertEqual(DesignState.number("24px"), 24)
        XCTAssertEqual(DesignState.unit("1.5rem"), "rem")
    }

    // MARK: variants

    func testVariantsAreNamedSideBySideAndKeepThisOneMovesTheRest() throws {
        try makeProject()
        try write("design/home.v3.html", "<p>Three</p>")
        XCTAssertEqual(DesignVariants.files(for: "design/home.html", count: 2, existing: ["design/home.v2.html"]), ["design/home.v3.html", "design/home.v4.html"])
        XCTAssertEqual(DesignVariants.files(for: "design/home.v2.html", count: 1, existing: []), ["design/home.v2.html"], "a variant's variants are the original's")
        XCTAssertTrue(DesignVariants.task(frame: "design/home.html", file: "design/home.v2.html", index: 1, of: 3, direction: "darker").contains("as design/home.v2.html"))
        let state = DesignState.load(workspace, home: home)
        let moves = try DesignVariants.keep(workspace, chosen: "design/home.v3.html", state: state)
        XCTAssertEqual(try workspace.read("design/home.html"), "<p>Three</p>", "the chosen variant takes the original's name")
        XCTAssertFalse(workspace.exists("design/home.v2.html"))
        XCTAssertFalse(workspace.exists("design/home.v3.html"))
        XCTAssertTrue(workspace.exists("design/old/home-2.html"), "the original moves to design/old/ beside what was there")
        XCTAssertTrue(try workspace.read("design/old/home.v2.html").hasSuffix("<p>Two</p>"), "the other variants move there too")
        XCTAssertEqual(moves.last?.to, "design/home.html")
        XCTAssertEqual(DesignWords.variantsHint("home.html"), "Keep this one replaces home.html; the others move to design/old/")
    }

    // MARK: exports

    func testStandaloneHtmlHasNoExternalReferencesAndSvgExportsAsItIs() async throws {
        try makeProject()
        try workspace.write("design/assets/logo.png", data: Data([0x89, 0x50, 0x4E, 0x47]))
        try write("design/assets/font.css", "@font-face{font-family:X;src:url(font.woff2)}")
        try workspace.write("design/assets/font.woff2", data: Data([1, 2, 3]))
        try write("design/app.js", "console.log('</script>')")
        try write("design/rich.html", #"<!doctype html><link rel="stylesheet" href="tokens.css"><link rel="stylesheet" href="assets/font.css"><style>.a{background:url('assets/logo.png')}</style><img src="assets/logo.png" srcset="assets/logo.png 2x"><div style="background:url(assets/logo.png)"></div><script src="app.js"></script>"#)
        let html = try DesignExport.standalone(workspace, path: "design/rich.html")
        XCTAssertEqual(DesignExport.references(html), [], html)
        XCTAssertTrue(html.contains("--color-accent: #e8590c"), "tokens.css is inlined")
        XCTAssertTrue(html.contains("data:image/png;base64,"))
        XCTAssertTrue(html.contains("<\\/script"), "a script's closing tag is escaped")
        let out = folder.deletingLastPathComponent().appendingPathComponent("out")
        let saved = try await DesignExport.export(workspace, frames: [DesignState.load(workspace, home: home).frame("design/rich.html")!], format: .html, to: out)
        XCTAssertEqual(saved.files.map(\.lastPathComponent), ["rich.html"])
        let state = DesignState.load(workspace, home: home)
        let svg = try await DesignExport.export(workspace, frames: [state.frame("design/icons/logo.svg")!], format: .svg, to: out)
        XCTAssertEqual(svg.files.map(\.lastPathComponent), ["icons-logo.svg"])
        XCTAssertEqual(try String(contentsOf: svg.files[0], encoding: .utf8), try workspace.read("design/icons/logo.svg"))
        do { _ = try await DesignExport.export(workspace, frames: [state.frame("design/home.html")!], format: .svg, to: out); XCTFail("SVG frames only") } catch {}
        XCTAssertEqual(DesignExport.stem("design/pitch/01-title.html"), "pitch-01-title")
        XCTAssertEqual(DesignExport.format("PDF"), .pdf)
        XCTAssertNil(DesignExport.format("pptx"))
        XCTAssertEqual(DesignRender.pngSize(Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 5, 0xA0, 0, 0, 3, 0x84])).map { [$0.0, $0.1] }, [1440, 900])
        XCTAssertEqual(DesignExport.pdfPages(Data("<< /Type /Pages /Count 2 >> << /Type /Page >> << /Type/Page >>".utf8)), 2)
    }

    func testPngAndPdfExportsWhenABrowserIsInstalled() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        try makeProject()
        let state = DesignState.load(workspace, home: home)
        let out = folder.deletingLastPathComponent().appendingPathComponent("out")
        let png = try await DesignExport.export(workspace, frames: [state.frame("design/phone.html")!], format: .png2, to: out)
        let size = DesignRender.pngSize(try Data(contentsOf: png.files[0]))
        XCTAssertEqual(size?.0, 780); XCTAssertEqual(size?.1, 1688)
        let pdf = try await DesignExport.export(workspace, frames: state.slides("design/pitch"), format: .pdf, to: out)
        XCTAssertEqual(pdf.files.first?.lastPathComponent, "pitch.pdf")
        XCTAssertEqual(DesignExport.pdfPages(try Data(contentsOf: pdf.files[0])), 2, "a page per slide")
    }

    // MARK: /design

    func testDesignCommandOutputs() throws {
        try makeProject()
        let state = DesignState.load(workspace, home: home)
        XCTAssertEqual(DesignCommand.listing(state), """
            design/ · Kiln design system
            Desktop · 1 of 2 pages
              home.html · 1440×900
            Phone · 1 of 2 pages
              phone.html · 390×844
              pitch/ · 2 slides · 1920×1080
            Graphics · 2 pieces
              icons/badge.svg · 32×20
              icons/logo.svg · 64×48
            Variants
              home.v2.html · 1440×900
            """)
        XCTAssertEqual(DesignCommand.parse(""), .list)
        XCTAssertEqual(DesignCommand.parse("open home"), .open("home"))
        XCTAssertEqual(DesignCommand.parse("system"), .system)
        XCTAssertEqual(DesignCommand.parse("variants home 3"), .variants("home", 3))
        XCTAssertEqual(DesignCommand.parse("export pitch pdf"), .export("pitch", .pdf))
        XCTAssertEqual(DesignCommand.parse("export home pptx"), .help("Use /design export NAME png|pdf|svg|html."))
        XCTAssertEqual(DesignCommand.parse("whatever"), .help(DesignWords.helpRow))
        XCTAssertEqual(DesignCommand.frames("pitch", state: state).count, 2)
        XCTAssertEqual(DesignCommand.frames("home", state: state).map(\.path), ["design/home.html"])
        XCTAssertEqual(DesignCommand.frames("all", state: state).count, 7)
        XCTAssertEqual(DesignWords.drewLine(state.frame("design/home.html")!, picture: ".mason/out/home.png"), "Drew design/home.html · 1440×900 · picture: .mason/out/home.png")
        XCTAssertEqual(DesignWords.opened("home.html"), "Opened home.html in Mason Agent · this session, Design tab")
        XCTAssertEqual(DesignWords.saved("pitch.pdf", pages: 2), "Saved .mason/out/pitch.pdf · 2 pages")
        XCTAssertEqual(DesignWords.saved("home.png"), "Saved .mason/out/home.png")
        XCTAssertEqual(DesignWords.helpRow, "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html")
        XCTAssertEqual(DesignWords.buildRequest("home.html"), "Build design/home.html into the app using the project's own components.")
        let empty = DesignState.load(try Workspace(path: home.path), home: home)
        XCTAssertEqual(DesignCommand.listing(empty), "No designs yet. Ask Mason to design a page, a screen or a slide deck, and it appears here.")
    }

    // MARK: the hand-off (§9.4)

    func testHandOffArgumentsAreParsedAndAKnownSessionIsOpenedNotDuplicated() throws {
        XCTAssertEqual(DesignHandOff.arguments(file: "/tmp/s.json", frame: "home.html"), ["--open-session", "/tmp/s.json", "--design", "home.html"])
        let parsed = DesignHandOff.parse(["/Applications/Mason Agent.app/Contents/MacOS/MasonAgent", "--open-session", "/tmp/s.json", "--design", "home.html"])
        XCTAssertEqual(parsed?.file, "/tmp/s.json"); XCTAssertEqual(parsed?.frame, "home.html")
        XCTAssertNil(DesignHandOff.parse(["MasonAgent", "-NSDocumentRevisionsDebugMode", "YES"]))
        XCTAssertNil(DesignHandOff.parse(["MasonAgent", "--open-session"]))
        XCTAssertEqual(DesignHandOff.parse(["x", "--open-session", "a.json"])?.frame, nil)

        let store = try SessionStore(home: home)
        var session = try store.create(workspace: folder.path)
        session.turns = [Turn(request: "Design the home page")]
        session.comments = [try DesignComments.make(frame: "design/home.html", selector: "h1", text: "Hi", description: "heading", x: 1, y: 2, note: "Shorter")]
        try store.save(session)
        let file = try DesignHandOff.export(session, home: home)
        let adopted = try DesignHandOff.adopt(file, store: store)
        XCTAssertEqual(adopted.id, session.id, "an id the app already has is opened, not duplicated")
        XCTAssertEqual(adopted.comments?.first?.selector, "h1", "design comments travel with the session")
        XCTAssertEqual(store.sessions(in: folder.path).count, 1)

        let elsewhere = try SessionStore(home: home.appendingPathComponent("other"))
        let imported = try DesignHandOff.adopt(file, store: elsewhere)
        XCTAssertNotEqual(imported.id, session.id)
        XCTAssertEqual(imported.comments?.count, 1)
    }

    // MARK: inline blocks (§4.1)

    func testReplyBlocksAreFoundStillDrawnAndSaved() throws {
        let answer = "Here:\n```svg\n<svg viewBox=\"0 0 10 10\" onload=\"alert(1)\"><script>alert(2)</script><rect width=\"10\" height=\"10\"/></svg>\n```\n```js\nconst svg = '<svg></svg>'\n```\nand\n```html\n<html><head><title>Pricing Page!</title></head><body>Hi</body></html>\n```\n```svg\n<svg><circle r=\"4\"/><rect wid"
        let blocks = DesignInline.blocks(answer)
        XCTAssertEqual(blocks.map(\.kind), [.svg, .html, .svg])
        XCTAssertEqual(blocks.map(\.complete), [true, true, false], "the last block is still streaming")
        XCTAssertEqual(blocks.map(\.number), [1, 1, 2])
        XCTAssertEqual(DesignInline.still(blocks[0].text, complete: true), "<svg viewBox=\"0 0 10 10\"><rect width=\"10\" height=\"10\"/></svg>", "a still picture: no scripts or handlers")
        XCTAssertEqual(DesignInline.still(blocks[2].text, complete: false), "<svg><circle r=\"4\"/></svg>", "drawn so far: up to the last whole tag, closed")

        try write("design/pricing-page.html", "<p>taken</p>")
        XCTAssertEqual(DesignInline.frameName(blocks[1].text, number: 1, root: "design", workspace: workspace), "design/pricing-page-2.html")
        XCTAssertEqual(DesignInline.frameName("<p>no title</p>", number: 3, root: "design", workspace: workspace), "design/reply-3.html")
        var session = Session(workspace: folder.path)
        session.turns = [Turn(request: "Sketch a pricing page")]
        let path = try DesignInline.saveFrame(&session, workspace: workspace, block: blocks[1])
        XCTAssertEqual(path, "design/pricing-page-2.html")
        XCTAssertEqual(try workspace.read(path), blocks[1].text)
        let listed = ActivityScenes.sessionChanges(session)
        XCTAssertEqual(listed.map(\.path), [path], "Open in Design is a change of the session"); XCTAssertEqual(listed.first?.created, true)

        XCTAssertEqual(try DesignInline.saveSVG(blocks[0], workspace: workspace), ".mason/out/reply-1.svg")
        XCTAssertEqual(try DesignInline.saveSVG(blocks[0], workspace: workspace), ".mason/out/reply-1-2.svg", "never over an earlier picture")
        // Exports take free names too.
        let out = folder.appendingPathComponent(".mason/out")
        XCTAssertEqual(DesignExport.free("reply-1.svg", in: out).lastPathComponent, "reply-1 2.svg")
        XCTAssertEqual(DesignExport.free("pricing.png", in: out).lastPathComponent, "pricing.png")
        XCTAssertFalse(try String(contentsOf: folder.appendingPathComponent(".mason/out/reply-1.svg"), encoding: .utf8).contains("script"))
    }

    func testAnXmlBlockThatIsAnSvgCountsAndPicturesFitInside560By420() {
        let answer = "```xml\n<svg viewBox=\"0 0 1200 300\"></svg>\n```\n```xml\n<note>not a picture</note>\n```\n```svg\n<svg width=\"100\" height=\"80\"></svg>\n```"
        let blocks = DesignInline.blocks(answer)
        XCTAssertEqual(blocks.map(\.kind), [.svg, .svg])
        XCTAssertEqual(blocks.map(\.number), [1, 2])
        XCTAssertTrue(DesignInline.fitted(blocks[0].text) == (560, 140))
        XCTAssertTrue(DesignInline.fitted(blocks[1].text) == (100, 80), "never drawn larger than it is")
        XCTAssertTrue(DesignInline.fitted("<svg viewBox=\"0 0 400 1000\"></svg>") == (168, 420))
        XCTAssertTrue(DesignInline.fitted("<svg></svg>") == (560, 420))
        XCTAssertEqual(DesignInline.frameName("<title>Pricing page</title>", number: 1, root: "design", workspace: workspace), "design/pricing-page.html")
        XCTAssertEqual(DesignInline.frameName("<p>", number: 2, root: "design", workspace: workspace), "design/reply-2.html")
    }

    func testTheUsersDesignChangesReachTheModelOnceUnderOneLine() async throws {
        try makeProject()
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: folder.path)
        session.pendingNote = "The user undid your changes to a.txt."
        var state = DesignState.load(workspace, home: home)
        let frame = state.frame("design/home.html")!
        let accent = state.knobs(frame, workspace: workspace).first { $0.variable == "--color-accent" }!
        _ = try DesignRecord.keepKnobs(&session, workspace: workspace, values: [(accent, "#0b7285")], frame: frame, state: state)
        state = DesignState.load(workspace, home: home)
        _ = try DesignRecord.keepVariant(&session, workspace: workspace, chosen: "design/home.v2.html", state: state)
        XCTAssertEqual(session.pendingNote, """
            The user undid your changes to a.txt.

            \(DesignRecord.header)
            - Set --color-accent to #0b7285 in design/tokens.css
            - Kept design/home.v2.html as design/home.html; the other versions moved to design/old/
            """)
        try store.save(session)
        let model = ScriptedModel([ModelReply(text: "Noted."), ModelReply(text: "Again.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Make the hero bigger")
        await agent.run(&session, request: "And the footer")
        XCTAssertTrue(model.seen[0].last?.content.contains(DesignRecord.header + "\n- Set --color-accent to #0b7285 in design/tokens.css") == true)
        XCTAssertFalse(model.seen[1].last?.content.contains(DesignRecord.header) == true, "once")
        XCTAssertEqual(DesignRecord.busy, "Mason is working on this session. Change the design when the run ends.")
    }

    // MARK: redraw keeps scroll

    func testARedrawGivesTheScrollBack() {
        XCTAssertEqual(DesignFrameScript.readScroll, "[window.scrollX || 0, window.scrollY || 0]")
        XCTAssertEqual(DesignFrameScript.scroll([0, 420.6]), "window.scrollTo(0, 420);")
        XCTAssertNil(DesignFrameScript.scroll([0, 0]), "nothing to give back at the top")
        XCTAssertNil(DesignFrameScript.scroll([]))
        XCTAssertNil(DesignFrameScript.scroll([.nan, 3]))
    }

    // MARK: changes made in the Design tab are the session's

    func testEditTextKnobsAndKeepThisOneAreRecordedSoUndoCoversThem() throws {
        try makeProject()
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: folder.path)
        // The model drew home.html in the latest request.
        let drawn = try workspace.read("design/home.html")
        var turn = Turn(request: "Design the home page")
        turn.changes = [FileChange(path: "design/home.html", before: nil, after: drawn)]
        session.turns = [turn]

        let outcome = try DesignRecord.textEdit(&session, workspace: workspace, frame: "design/home.html", old: "Build faster", new: "Ship sooner", selector: "h1", description: "heading")
        XCTAssertEqual(outcome, .written(#"You changed text in home.html: "Build faster" → "Ship sooner""#))
        XCTAssertEqual(session.turns.count, 1, "joined to the latest request")
        func listed(_ path: String) -> FileChange? { ActivityScenes.sessionChanges(session).first { $0.path == path } }
        XCTAssertEqual(listed("design/home.html")?.created, true, "the change still starts where the request started")
        XCTAssertEqual(listed("design/home.html")?.after.contains("Ship sooner"), true)
        XCTAssertEqual(session.turns[0].changes.map(\.after), [drawn], "what the request itself made stays known")

        var state = DesignState.load(workspace, home: home)
        let frame = state.frame("design/home.html")!
        let accent = state.knobs(frame, workspace: workspace).first { $0.variable == "--color-accent" }!
        let changed = try DesignRecord.keepKnobs(&session, workspace: workspace, values: [(accent, "#0b7285")], frame: frame, state: state)
        XCTAssertEqual(changed, ["design/tokens.css"])
        XCTAssertEqual(listed("design/tokens.css")?.before?.contains("#e8590c"), true)

        state = DesignState.load(workspace, home: home)
        let moves = try DesignRecord.keepVariant(&session, workspace: workspace, chosen: "design/home.v2.html", state: state)
        XCTAssertEqual(moves.last?.to, "design/home.html")
        let paths = Set(ActivityScenes.sessionChanges(session).map(\.path))
        // design/old/home.html was there already, so the original moved beside it.
        XCTAssertTrue(paths.isSuperset(of: ["design/home.html", "design/home.v2.html", "design/old/home-2.html"]), "\(paths)")
        XCTAssertEqual(listed("design/home.v2.html")?.afterMissing, true)

        // Undo run leaves what you did, and Undo all puts every file back as it was before the request.
        try store.save(session)
        let undone = try Agent.undoRun(&session, turn: session.turns[0].id, store: store)
        XCTAssertEqual(undone?.skipped, ["design/home.html"]); XCTAssertEqual(undone?.restored, [])
        XCTAssertTrue(workspace.exists("design/home.html") && workspace.exists("design/old/home-2.html") && !workspace.exists("design/home.v2.html"))
        XCTAssertEqual(try Keeping.undoAll(&session, store: store).conflicts, [])
        XCTAssertFalse(workspace.exists("design/home.html"), "home.html was new in that request")
        XCTAssertTrue(workspace.exists("design/home.v2.html"))
        XCTAssertFalse(workspace.exists("design/old/home-2.html"))
        XCTAssertTrue(workspace.exists("design/old/home.html"), "what was there before is left alone")
        XCTAssertTrue(try workspace.read("design/tokens.css").contains("#e8590c"))
    }

    func testAChangeInASessionWithNoRequestGetsATurnOfItsOwn() throws {
        try makeProject()
        var session = Session(workspace: folder.path)
        _ = try DesignRecord.textEdit(&session, workspace: workspace, frame: "design/home.html", old: "Build faster", new: "Go", selector: "h1", description: "heading")
        XCTAssertEqual(session.turns.map(\.request), [#"You changed text in home.html: "Build faster" → "Go""#])
        XCTAssertEqual(session.turns[0].changes.map(\.path), ["design/home.html"])
    }

    // MARK: pins stay while the run that answers them works

    func testPinsStayWhileTheRequestAnsweringThemRunsAndClearWhenItEnds() async throws {
        try makeProject()
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: folder.path)
        let pin = try DesignComments.make(frame: "design/home.html", selector: "h1", text: "Build faster", description: "heading", x: 10, y: 20, note: "Shorter")
        session.comments = [pin]
        XCTAssertEqual(DesignState.pins(session, frame: "design/home.html", running: false), [pin], "waiting to be sent")
        var during: [ReviewComment] = []
        let model = ScriptedModel([ModelReply(text: "Done.")])
        let id = session.id
        model.onRequest = { _ in during = store.reload(id).map { DesignState.pins($0, frame: "design/home.html", running: true) } ?? [] }
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "")
        XCTAssertEqual(during.map(\.selector), ["h1"], "the pin stays on the frame while the request runs")
        XCTAssertNil(session.comments, "the chip went with the request")
        XCTAssertEqual(session.turns.last?.answering?.map(\.note), ["Shorter"], "the request records what it answered")
        XCTAssertEqual(DesignState.pins(session, frame: "design/home.html", running: false), [], "and the pins clear when it ends")
    }

    // MARK: the focused frame's script

    func testTheFrameScriptsMessagesAreReadAndItsCallsQuoteTheirValues() {
        XCTAssertEqual(DesignFrameScript.message(#"{"kind":"pick","selector":"h1","text":"Build faster","description":"heading","x":120,"y":80}"#),
                       .pick(selector: "h1", text: "Build faster", description: "heading", x: 120, y: 80))
        XCTAssertEqual(DesignFrameScript.message(#"{"kind":"text","selector":"a.cta","description":"link","old":"Sign up","new":"Join","x":1,"y":2}"#),
                       .text(selector: "a.cta", description: "link", old: "Sign up", new: "Join", x: 1, y: 2))
        XCTAssertNil(DesignFrameScript.message(#"{"kind":"pick","selector":""}"#))
        XCTAssertNil(DesignFrameScript.message("not json"))
        XCTAssertEqual(DesignFrameScript.set("--color-accent", "#0b7285\"); alert(1); (\""),
                       ##"window.__masonDesign && window.__masonDesign.set("--color-accent", "#0b7285\"); alert(1); (\"");"##)
        XCTAssertEqual(DesignFrameScript.use("comment"), #"window.__masonDesign && window.__masonDesign.use("comment");"#)
        XCTAssertTrue(DesignFrameScript.source.contains("window.webkit.messageHandlers.mason.postMessage"))
    }

    // MARK: a frame streams as it is written

    func testAFrameUnderDesignStreamsItsTextAsTheCallIsWritten() throws {
        XCTAssertEqual(DesignDraft.partialContent(#"{"path": "design/a.html", "content": "<h1>Hi\n\"x\" é😀 and mo"#), "<h1>Hi\n\"x\" é😀 and mo")
        XCTAssertNil(DesignDraft.partialContent(#"{"path": "design/a.html""#))
        XCTAssertTrue(DesignDraft.wanted(tool: "write_file", path: "design/home.html"))
        XCTAssertFalse(DesignDraft.wanted(tool: "write_file", path: "index.html"))
        XCTAssertFalse(DesignDraft.wanted(tool: "edit_file", path: "design/home.html"))
        var assembler = StreamAssembler()
        _ = try assembler.deltas(line: #"data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"write_file","arguments":""}}]}}]}"#)
        let body = String(repeating: "<p>row</p>", count: 120)
        let piece = #"{"path": "design/home.html", "content": ""# + body
        let encoded = String(decoding: try JSONSerialization.data(withJSONObject: ["choices": [["delta": ["tool_calls": [["index": 0, "function": ["arguments": piece]]]]]]]), as: UTF8.self)
        let deltas = try assembler.deltas(line: "data: " + encoded)
        guard case .toolArgs(_, _, _, let subject, let draft) = deltas.last else { return XCTFail("\(deltas)") }
        XCTAssertEqual(subject, "design/home.html")
        XCTAssertEqual(draft, body, "the frame's text so far goes with the call's size")
    }
}
