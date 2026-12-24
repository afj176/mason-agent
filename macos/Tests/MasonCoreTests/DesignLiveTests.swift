import XCTest
@testable import MasonCore

/// Mason Design, round 2 (docs/design/design-live.md, "Checks"): live drawing, checked frames, compare, select and
/// adjust, the design system review, versions, the guided start, drawing and Play.
final class DesignLiveTests: XCTestCase {
    var folder: URL!
    var home: URL!
    var workspace: Workspace!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-design-live-" + UUID().uuidString)
        folder = base.appendingPathComponent("fresh")
        home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        workspace = try Workspace(path: folder.path)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
    }

    func write(_ path: String, _ text: String) throws { try workspace.write(path, text) }

    func session() throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: workspace.root.path, permission: .workspaceEdits))
    }

    // MARK: Live (§0)

    func testTheTabOpensOnTheFirstStreamedBytesInAProjectWithNoDesignFolder() throws {
        XCTAssertFalse(workspace.isFolder("design"), "a brand-new project")
        var assembler = StreamAssembler()
        _ = try assembler.deltas(line: #"data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"write_file","arguments":""}}]}}]}"#)
        let piece = #"{"path": "design/home.html", "content": "<!doctype html><h1>Pl"#
        let encoded = String(decoding: try JSONSerialization.data(withJSONObject: ["choices": [["delta": ["tool_calls": [["index": 0, "function": ["arguments": piece]]]]]]]), as: UTF8.self)
        let deltas = try assembler.deltas(line: "data: " + encoded)
        guard case .toolArgs(_, _, _, let subject, let draft) = deltas.last else { return XCTFail("\(deltas)") }
        XCTAssertEqual(subject, "design/home.html")
        XCTAssertEqual(draft, "<!doctype html><h1>Pl", "the first bytes go at once, well under a kilobyte")

        // The once-per-request rule.
        var opener = DesignLive.Opener()
        let request = UUID()
        XCTAssertTrue(opener.drawing(request: request), "opens on the first streamed frame")
        XCTAssertFalse(opener.drawing(request: request), "only once per request")
        let next = UUID()
        XCTAssertTrue(opener.drawing(request: next), "opens again for the next request, even after an earlier close")
        opener.userClosed(request: next)
        XCTAssertFalse(opener.drawing(request: next), "closed during the request, it stays closed")
        var other = DesignLive.Opener()
        let third = UUID()
        other.userClosed(request: third)
        XCTAssertTrue(other.drawing(request: third), "a close before this request's drawing began does not count")

        XCTAssertEqual(DesignLive.panelWidth(window: 1000, current: 380), 500, "under 1200 px the panel takes half")
        XCTAssertEqual(DesignLive.panelWidth(window: 1600, current: 560), 560)

        // The first write makes the folder; the state and the watcher's event follow.
        let expectation = expectation(description: "designChanged")
        let hub = DesignHub()
        let key = hub.listen { _, paths in if paths.contains("design/home.html") { expectation.fulfill() } }
        let watcher = DesignWatcher(workspace: workspace, hub: hub)
        // FSEvents on macOS and the poll elsewhere both need a moment to start before the write.
        Thread.sleep(forTimeInterval: 0.2)
        try write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Plan</h1>")
        wait(for: [expectation], timeout: 5)
        watcher.stop(); hub.stop(key)
        let state = DesignState.load(workspace, home: home)
        XCTAssertTrue(state.exists)
        XCTAssertEqual(state.frames.map(\.path), ["design/home.html"])
    }

    /// A model that streams a frame's first bytes before the call is done, as a real server does.
    final class StreamingFrameModel: ChatModel {
        let name = "streaming"
        var calls = 0
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            try await stream(messages: messages, tools: tools) { _ in }
        }
        func stream(messages: [ChatMessage], tools: [ToolSpec], onDelta: @escaping (ModelDelta) -> Void) async throws -> ModelReply {
            calls += 1
            if calls == 1 {
                onDelta(.toolCallStarted(index: 0, name: "write_file"))
                onDelta(.toolArgs(index: 0, bytes: 60, lines: 3, subject: "design/home.html", draft: "<!doctype html>\n<style>body{margin:0}"))
                onDelta(.toolArgs(index: 0, bytes: 90, lines: 4, subject: "design/home.html", draft: "<!doctype html>\n<style>body{margin:0}</style>\n<h1>Plan"))
                return call("write_file", ["path": "design/home.html", "content": "<!doctype html>\n<style>body{margin:0}</style>\n<h1>Plan</h1>"])
            }
            if calls == 2 { return call("view_design", ["path": "design/home.html", "verdict": "ok"]) }
            return ModelReply(text: "Drew it.")
        }
    }

    func testTheLiveEventFiresBeforeTheFileExistsInAFreshProject() async throws {
        var (store, session) = try session()
        XCTAssertFalse(workspace.isFolder("design"), "a brand-new project with no design/")
        final class Seen: @unchecked Sendable {
            var drafts: [(String, Bool, Bool)] = []
            var posted: [String] = []
            let lock = NSLock()
            func with<T>(_ body: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return body() }
        }
        let seen = Seen()
        let root = folder!
        // The app's design state listens to the change event from the start, before any design/ exists.
        let key = DesignHub.shared.listen { _, paths in seen.with { seen.posted += paths } }
        defer { DesignHub.shared.stop(key) }
        let agent = Agent(store: store, model: StreamingFrameModel(), approve: { _ in true }, emit: { event in
            if case .toolArgs(_, _, _, let subject?, let draft?) = event {
                let file = FileManager.default.fileExists(atPath: root.appendingPathComponent("design/home.html").path)
                let folder = FileManager.default.fileExists(atPath: root.appendingPathComponent("design").path)
                seen.with { seen.drafts.append((subject + "|" + draft, file, folder)) }
            }
        })
        await agent.run(&session, request: "Design a home page")
        let drafts = seen.with { seen.drafts }
        XCTAssertEqual(drafts.count, 2, "the streamed bytes reach the app as they arrive")
        XCTAssertTrue(drafts.allSatisfy { !$0.1 && !$0.2 }, "before the file, and before design/ itself, exist")
        XCTAssertTrue(drafts[0].0.hasPrefix("design/home.html|"))
        // The first bytes draw nothing yet: the note with the live count.
        let first = DesignLive.partial(String(drafts[0].0.dropFirst("design/home.html|".count)))
        XCTAssertTrue(DesignLive.nothingVisible(first))
        XCTAssertEqual(DesignWords.writingStyles(3), "Writing the styles · 3 lines")
        XCTAssertFalse(DesignLive.nothingVisible(DesignLive.partial(String(drafts[1].0.dropFirst("design/home.html|".count)))))
        // Then the write: the change event for the frame, and the frame in the state.
        XCTAssertTrue(seen.with { seen.posted }.contains("design/home.html"))
        XCTAssertEqual(DesignState.load(workspace, home: home).frames.map(\.path), ["design/home.html"])
        _ = store
    }

    func testNothingVisibleYet() {
        XCTAssertTrue(DesignLive.nothingVisible(""))
        XCTAssertTrue(DesignLive.nothingVisible("<!doctype html><html><head><title>Home</title><meta charset=\"utf-8\"><style>.a > b { color: red }"))
        XCTAssertTrue(DesignLive.nothingVisible("<html><head><script>var a = '<div>';</script></head><body>"))
        XCTAssertTrue(DesignLive.nothingVisible("<!-- a <div> comment --><body><br>"))
        XCTAssertFalse(DesignLive.nothingVisible("<head><style>p{}</style></head><body><header>"), "<header> is not <head>")
        XCTAssertFalse(DesignLive.nothingVisible("<body>Plan"), "words in the body")
        XCTAssertFalse(DesignLive.nothingVisible("<style>p{}</style><div class=\"hero\">"))
        XCTAssertEqual(DesignWords.writingStyles(1), "Writing the styles · 1 line")
        XCTAssertEqual(DesignWords.writingStyles(0), "Writing the styles")
    }

    func testAStreamingFrameRedrawsFromItsLastWholeTag() {
        XCTAssertEqual(DesignLive.partial("<html><body><h1>Plan your we"), "<html><body><h1>")
        XCTAssertEqual(DesignLive.partial("<p class=\"a>b\" data-x=\"y"), "", "a > inside an unfinished attribute is not a tag's end")
        XCTAssertEqual(DesignLive.partial("<div><p class=\"a>b\" data-x=\"y"), "<div>")
        XCTAssertEqual(DesignLive.partial("no tags yet"), "")
        XCTAssertEqual(DesignLive.redraw, 0.25)
    }

    func testTheLiveRowReadsDrawingThenDrew() {
        XCTAssertEqual(LiveWords.tool("write_file", subject: "design/home.html", lines: 212), "Drawing home.html · 212 lines")
        XCTAssertEqual(LiveWords.tool("write_file", subject: "index.html", lines: 212), "Writing index.html · 212 lines", "only frames are drawn")
        XCTAssertEqual(LiveWords.finished("write_file", subject: "design/home.html", state: .completed), "Drew home.html")
        XCTAssertNil(LiveWords.finished("write_file", subject: "design/home.html", state: .failed))
        var turn = LiveTurn()
        turn.apply(.toolCallStarted(index: 0, name: "write_file"))
        turn.apply(.toolArgs(index: 0, bytes: 4000, lines: 212, subject: "design/home.html", draft: "<h1>"))
        XCTAssertEqual(turn.items.last?.text, "Drawing home.html · 212 lines")
        let activity = Activity(tool: "write_file", subject: "design/home.html", state: .running, result: "")
        turn.apply(.activityStarted(activity))
        var done = activity; done.state = .completed
        turn.apply(.activityFinished(done))
        XCTAssertEqual(turn.items.last?.text, "Drew home.html")
        XCTAssertEqual(DesignLive.thumbnail.width, 96)
        XCTAssertEqual(DesignLive.thumbnail.height, 60)
        XCTAssertEqual(DesignWords.seeItLive("home.html"), "See it live: /design open home.html")
    }

    // MARK: Check (§1)

    func testTheHostAsksTheModelToLookOnceAtFramesItDidNotView() async throws {
        var (store, session) = try session()
        let model = ScriptedModel([
            call("write_file", ["path": "design/home.html", "content": "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Home</h1>"]),
            call("write_file", ["path": "design/shop.html", "content": "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Shop</h1>"]),
            ModelReply(text: "Drew both."),
            ModelReply(text: "Still done."),
        ])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Design a home page and a shop page")
        let asked = session.messages.filter { $0.role == "user" && $0.content.hasPrefix("Look at the frames you changed") }
        XCTAssertEqual(asked.count, 1, "given once, though the model looked at neither")
        XCTAssertEqual(asked.first?.content, "Look at the frames you changed before you finish: home.html, shop.html. Use view_design, compare each with the request and design/DESIGN.md, and fix what does not match.")
        XCTAssertEqual(session.state, "Completed")
        XCTAssertEqual(session.turns.last?.answer, "Still done.")
        XCTAssertEqual(session.design?.checks["design/home.html"]?.caption, .notChecked)
        _ = store
    }

    func testAFrameViewedAfterItsLastWriteIsNotAskedAbout() async throws {
        var (store, session) = try session()
        let model = ScriptedModel([
            call("write_file", ["path": "design/home.html", "content": "<h1>Home</h1>"]),
            call("view_design", ["path": "design/home.html", "verdict": "ok"]),
            ModelReply(text: "Drew and checked it."),
        ])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Design a home page")
        XCTAssertFalse(session.messages.contains { $0.role == "user" && $0.content.hasPrefix("Look at the frames") })
        XCTAssertEqual(session.design?.checks["design/home.html"]?.verdict, [], "the verdict ok is recorded")
        XCTAssertEqual(session.design?.checks["design/home.html"]?.caption, .checked)
        XCTAssertTrue(session.activities.contains { $0.tool == "view_design" && $0.result.contains("Verdict recorded: ok") })
        _ = store
    }

    func testLiveChecksAndUnfinishedDestinations() throws {
        var (_, session) = try session()
        let path = "design/home.html", target = "design/shop.html"
        try write(path, "<a href=\"shop.html\">Shop</a>")
        let state = DesignState.load(workspace, home: home)
        var view = DesignView(path: path, width: 1440, height: 900)
        view.missingLinks = [DesignWords.missingLink("shop.html")]
        DesignChecks.viewed(&session, view: view, verdict: "Checking card 1 text color fixed")
        XCTAssertEqual(DesignChecks.verdict("Checking hero, ticker, and product grid\n- Checking nav: still broken\n2. Footer overlaps"), ["Checking nav: still broken", "Footer overlaps"])
        session.state = "Running"
        XCTAssertTrue(DesignLinks.graph(state, workspace: workspace, generating: true).isEmpty)
        XCTAssertEqual(DesignChecks.caption(session, frame: path, workspace: workspace)?.caption, .checked)
        session.activities.append(Activity(tool: "view_design", subject: path, state: .running, result: ""))
        XCTAssertEqual(DesignChecks.caption(session, frame: path)?.captionText, "Checking…")
        session.state = "Completed"
        XCTAssertEqual(DesignChecks.caption(session, frame: path, workspace: workspace)?.caption, .issues(1))
        try write(target, "<h1>Shop</h1>")
        XCTAssertTrue(DesignLinks.graph(DesignState.load(workspace, home: home), workspace: workspace, drawing: [target]).isEmpty)
        XCTAssertEqual(DesignChecks.caption(session, frame: path, workspace: workspace)?.caption, .checked)
        DesignChecks.wrote(&session, path)
        XCTAssertEqual(DesignChecks.caption(session, frame: path)?.issues, [])
    }

    func testTheVerdictIsRecordedAndTheCaptionStates() throws {
        var (_, session) = try session()
        DesignChecks.wrote(&session, "design/pricing.html")
        XCTAssertEqual(DesignChecks.caption(session, frame: "design/pricing.html")?.captionText, "Not checked")
        var view = DesignView(path: "design/pricing.html", width: 1440, height: 900)
        view.overflow = ["span.badge is 5px wider than the frame"]
        view.console = ["warn: slow"]
        DesignChecks.viewed(&session, view: view, verdict: "- The badge sits past the frame\n- The pink is off-system")
        let check = try XCTUnwrap(DesignChecks.caption(session, frame: "design/pricing.html"))
        XCTAssertEqual(check.verdict, ["The badge sits past the frame", "The pink is off-system"])
        XCTAssertEqual(check.caption, .issues(3), "the overflow and the verdict's two; a warning is not an issue")
        XCTAssertEqual(check.captionText, "3 issues")
        var clean = DesignView(path: "design/home.html", width: 1440, height: 900)
        clean.picture = Data([1])
        DesignChecks.wrote(&session, "design/home.html")
        DesignChecks.viewed(&session, view: clean, verdict: "ok")
        XCTAssertEqual(DesignChecks.caption(session, frame: "design/home.html")?.captionText, "✓ Checked")
        XCTAssertEqual(DesignChecks.caption(session, frame: "design/home.html")?.sawPicture, true)
        DesignChecks.wrote(&session, "design/home.html")
        XCTAssertEqual(DesignChecks.caption(session, frame: "design/home.html")?.caption, .notChecked, "a write after the look needs another look")
        XCTAssertEqual(DesignWords.issues(1), "1 issue")
        XCTAssertEqual(DesignWords.issues(2), "2 issues")
        // The record survives the session being saved and read again.
        let data = try JSONEncoder().encode(session)
        let back = try JSONDecoder().decode(Session.self, from: data)
        XCTAssertEqual(back.design?.checks["design/pricing.html"]?.caption, .issues(3))
        // The Drew card lists each frame with the same state.
        try write("design/home.html", "<h1>Home</h1>")
        try write("design/pricing.html", "<h1>Pricing</h1>")
        var turn = Turn(request: "Design")
        turn.changes = [FileChange(path: "design/home.html", before: nil, after: "<h1>Home</h1>"), FileChange(path: "design/pricing.html", before: nil, after: "<h1>Pricing</h1>")]
        let card = DesignCard.cards(turn, state: DesignState.load(workspace, home: home), workspace: workspace, session: session).first
        XCTAssertEqual(card?.rows.map(\.check), ["Needs recheck", "3 issues"])
    }

    // MARK: Compare (§2)

    func testTheRegionDifferenceOfTwoKnownPictures() {
        // Two 64×64 pictures, the same but for a 20×12 block at (32, 16).
        func picture(_ block: Bool) -> DesignCompare.Picture {
            var pixels = [UInt8](repeating: 255, count: 64 * 64 * 4)
            if block { for y in 16..<28 { for x in 32..<52 { let i = (y * 64 + x) * 4; pixels[i] = 59; pixels[i + 1] = 91; pixels[i + 2] = 219 } } }
            return DesignCompare.Picture(width: 64, height: 64, pixels: pixels)
        }
        let regions = DesignCompare.regions(picture(false), picture(true), cell: 16)
        XCTAssertEqual(regions.count, 1, "neighbouring cells join into one region")
        XCTAssertEqual(regions.first?.x, 32); XCTAssertEqual(regions.first?.y, 16)
        XCTAssertEqual(regions.first?.w, 32); XCTAssertEqual(regions.first?.h, 16)
        XCTAssertTrue(DesignCompare.regions(picture(true), picture(true)).isEmpty, "the same picture has no difference")
    }

    func testTheDifferencesListWords() {
        let frame = [
            DesignCompare.Element(selector: "a.cta", tag: "a", text: "Start free", x: 40, y: 300, w: 122, h: 48, color: "rgb(255, 255, 255)", background: "rgb(59, 91, 219)"),
            DesignCompare.Element(selector: ".hero h1", tag: "h1", text: "Plan your week in minutes", x: 40, y: 120, w: 500, h: 80),
            DesignCompare.Element(selector: "div.week-card", tag: "div", text: "Monday", x: 900, y: 120, w: 584, h: 300),
            DesignCompare.Element(selector: ".features .card", tag: "h3", text: "Weekly review", x: 900, y: 500, w: 300, h: 40),
        ]
        let built = [
            DesignCompare.Element(selector: "a.cta", tag: "a", text: "Start free", x: 40, y: 300, w: 122, h: 48, color: "rgb(255, 255, 255)", background: "#6d5ce7"),
            DesignCompare.Element(selector: ".hero h1", tag: "h1", text: "Plan your week in minutes", x: 40, y: 138, w: 500, h: 80),
            DesignCompare.Element(selector: "div.week-card", tag: "div", text: "Monday", x: 900, y: 120, w: 560, h: 300),
        ]
        let found = DesignCompare.differences(frame: frame, built: built)
        XCTAssertEqual(found.map(\.kind), [.colour, .position, .size, .missing])
        XCTAssertEqual(found.map(\.detail), ["#3b5bdb in the frame, #6d5ce7 built", "18px lower than the frame", "584 wide in the frame, 560 built", "Not on the built page"])
        XCTAssertEqual(found[0].title, "a.cta “Start free”")
        XCTAssertEqual(DesignWords.compareHeader("home.html", page: "/index.html"), "Compare · home.html with /index.html")
        XCTAssertEqual([DesignWords.sideBySide, DesignWords.overlay, DesignWords.difference], ["Side by side", "Overlay", "Difference"])
        XCTAssertEqual([DesignWords.fixDifferences, DesignWords.looksRight], ["Fix the differences", "Looks right"])
        XCTAssertEqual(DesignWords.differences(4), "4 differences")
        let many = (0..<12).map { DesignCompare.Element(selector: "p", tag: "p", text: "Line \($0)", x: 0, y: Double($0 * 30), w: 100, h: 20) }
        XCTAssertEqual(DesignCompare.differences(frame: many, built: []).count, 8, "up to 8 regions")
        let comparison = DesignComparison(frame: "design/home.html", page: "/index.html", differences: found)
        XCTAssertTrue(DesignCompare.check(comparison).contains("1. a.cta “Start free”: colour, #3b5bdb in the frame, #6d5ce7 built"))
        XCTAssertTrue(DesignCompare.fixRequest(comparison).hasPrefix("Fix the differences between the approved frame design/home.html and the built page /index.html."))
    }

    func testTheEmptyStateAndTheBuiltPage() async throws {
        XCTAssertEqual(DesignWords.compareEmpty, "Mason could not open the built page. Set it in Preview, then Compare again.")
        XCTAssertTrue(DesignCompare.isBuildRequest(DesignWords.buildRequest("home.html")))
        XCTAssertEqual(DesignCompare.builtFrame(DesignWords.buildRequest("home.html")), "design/home.html")
        XCTAssertEqual(DesignCompare.page(answer: "I built it into src/pages/index.html.", changes: ["src/pages/index.html", "src/pages/about.html"], frame: "design/home.html"), "src/pages/index.html", "the page the model named")
        XCTAssertEqual(DesignCompare.page(answer: "Done.", changes: ["src/app.css", "src/pages/about.html", "src/pages/home.html"], frame: "design/home.html"), "src/pages/home.html", "else the page whose name matches the frame's")
        XCTAssertEqual(DesignCompare.route("src/pages/index.html"), "/index.html")
        try write(".claude/launch.json", #"{"version": "0.0.1", "configurations": [{"name": "web", "runtimeExecutable": "npm", "runtimeArgs": ["run", "dev"], "port": 5173}]}"#)
        XCTAssertEqual(DesignCompare.launch(workspace), DesignCompare.Launch(command: "npm run dev", port: 5173, url: nil), "the launch file, formerly in .claude/")
        try write(".mason/launch.json", #"{"configurations": [{"name": "site", "runtimeExecutable": "python3", "runtimeArgs": ["-m", "http.server", "8123"], "port": 8123}]}"#)
        XCTAssertEqual(DesignCompare.launch(workspace)?.port, 8123, ".mason/launch.json comes first")
        if BrowserCheck.findBrowser() == nil {
            // Without a browser the built page cannot be opened: the empty state.
            let frame = DesignFrame(path: "design/home.html", width: 1440, height: 900, kind: .page)
            let result = await DesignCompare.run(workspace, frame: frame, page: "src/pages/index.html")
            XCTAssertTrue(result.failed)
        }
    }

    // MARK: Select (§3)

    func testAPendingAdjustmentBeforeAfterAndTheSendText() throws {
        var list: [DesignAdjustment] = []
        let size = DesignAdjustment(frame: "design/home.html", selector: "body > a", label: "a.cta", tag: "a", text: "Start free", property: "font-size", old: "16px", new: "17px")
        DesignAdjust.set(&list, size)
        var bigger = size; bigger.new = "18px"
        DesignAdjust.set(&list, bigger)
        XCTAssertEqual(list.count, 1, "the same property again changes the one adjustment")
        XCTAssertEqual(list[0].old, "16px", "and keeps the value from before")
        DesignAdjust.set(&list, DesignAdjustment(frame: "design/home.html", selector: "body > a", label: "a.cta", tag: "a", text: "Start free", property: "height", old: "48px", new: "56px"))
        DesignAdjust.set(&list, DesignAdjustment(frame: "design/home.html", selector: "body > a", label: "a.cta", tag: "a", text: "Start free", property: "background-color", old: "#3b5bdb", new: "#3b5bdb", token: "--color-accent"))
        XCTAssertEqual(DesignAdjust.bar(list), "3 adjustments · home.html")
        XCTAssertEqual(list[2].written, "var(--color-accent)", "a token is written as var()")
        var back = bigger; back.new = "16px"
        var undoable = list
        DesignAdjust.set(&undoable, back)
        XCTAssertEqual(undoable.count, 2, "back to the value from before, the adjustment goes")
        XCTAssertEqual(DesignAdjust.undo(&undoable)?.property, "background-color")
        let text = DesignAdjust.request(list)
        XCTAssertTrue(text.contains("On design/home.html:"))
        XCTAssertTrue(text.contains("- a.cta “Start free” (selector `body > a`): font-size 16px → 18px; height 48px → 56px; background-color #3b5bdb → --color-accent"), text)
        XCTAssertEqual([DesignWords.beforeAfter, DesignWords.undo, DesignWords.clear, DesignWords.sendToMason, DesignWords.applyMyself], ["Before/After", "Undo", "Clear", "Send to Mason", "Apply myself"])
        XCTAssertEqual(DesignAdjust.groups.map(\.title), ["TEXT", "BOX", "LAYOUT"])
        // The frame script's select message: computed values and the tokens behind them.
        let json = #"{"kind":"select","items":[{"selector":"body > a","label":"a.cta","tag":"a","id":"","text":"Start free","styles":{"font-size":"16px","background-color":"rgb(59, 91, 219)","made-up":"x"},"tokens":{"background-color":"--color-accent"},"x":40,"y":300,"w":122,"h":48}]}"#
        guard case .select(let items)? = DesignFrameScript.message(json) else { return XCTFail() }
        XCTAssertEqual(items.first?.title, "a.cta · 122×48")
        XCTAssertEqual(items.first?.styles, ["font-size": "16px", "background-color": "rgb(59, 91, 219)"], "only the column's properties")
        XCTAssertEqual(items.first?.tokens["background-color"], "--color-accent")
        XCTAssertEqual(items.first?.adjustment(frame: "design/home.html", property: "font-size", new: "18px").old, "16px")
        XCTAssertEqual(DesignFrameScript.message(#"{"kind":"follow","href":"shop.html"}"#), .follow(href: "shop.html"))
        XCTAssertTrue(DesignFrameScript.source.contains("accent: function"), "Select's outline takes the theme's light-mode accent")
        XCTAssertEqual(DesignFrameScript.accent("#3B5BDB"), "window.__masonDesign && window.__masonDesign.accent(\"#3B5BDB\");")
    }

    func testApplyMyselfIsAUserChange() throws {
        try write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><body><a class=\"cta\" style=\"color: white\">Start free</a><p>Start free trial</p></body>")
        var (_, session) = try session()
        var state = session.designState
        DesignAdjust.set(&state.adjustments, DesignAdjustment(frame: "design/home.html", selector: "body > a", label: "a.cta", tag: "a", text: "Start free", property: "font-size", old: "16px", new: "18px"))
        DesignAdjust.set(&state.adjustments, DesignAdjustment(frame: "design/home.html", selector: "body > p", label: "p", tag: "p", text: "Nowhere to be found", property: "color", old: "#000", new: "#333"))
        session.designState = state
        let left = try DesignAdjust.applyMyself(&session, workspace: workspace)
        XCTAssertEqual(left.map(\.property), ["color"], "what cannot be placed stays pending")
        XCTAssertTrue(try workspace.read("design/home.html").contains("<a class=\"cta\" style=\"color: white; font-size: 18px\">Start free</a>"))
        XCTAssertEqual(session.turns.last?.changes.first?.path, "design/home.html", "Changes and Undo cover it")
        XCTAssertTrue(session.pendingNote?.contains("Set font-size of a.cta “Start free” in design/home.html to 18px (was 16px)") == true, "the model is told")
        XCTAssertEqual(DesignVersions.list(workspace, frame: "design/home.html").first?.who, "you", "a version of the user's change")
    }

    // MARK: System (§4)

    func testKeepAndDropWriteOnlyTheKeptItems() throws {
        try write(".mason/design-proposal/tokens.css", ":root {\n  --color-accent: #3b5bdb; /* 38 uses */\n  --color-pink: #ff4d9d;\n  --font-body: \"Segoe UI Variable\", sans-serif;\n  --space-4: 16px;\n  --radius-md: 8px;\n}\n")
        try write(".mason/design-proposal/DESIGN.md", "# Weekly design system\n\n## Purpose\n\nCalm planning.\n\n## Colours\n\n- Accent `--color-accent`: buttons\n- Pink `--color-pink`: sale badges\n\n## Components\n\n### Button\nPrimary and secondary.\n\n### Card\nA panel.\n\n## Do and don't\n\n- Do use tokens.\n")
        var (_, session) = try session()
        var turn = Turn(request: DesignWords.readSystemRequest)
        turn.changes = [FileChange(path: ".mason/design-proposal/tokens.css", before: nil, after: "x")]
        session.turns.append(turn)
        let items = DesignProposal.items(workspace)
        XCTAssertEqual(items.map(\.name), ["Color accent", "Color pink", "Font body", "Space 4", "Radius md", "Button", "Card"])
        XCTAssertEqual(items.map(\.group), [.colours, .colours, .type, .spacing, .radius, .components, .components])
        var state = session.designState
        state.proposal["token:--color-pink"] = false
        state.proposal["component:Card"] = false
        session.designState = state
        let card = DesignCard.cards(session.turns.last!, state: DesignState.load(workspace, home: home), workspace: workspace, session: session).first { $0.kind == .review }
        XCTAssertEqual(card?.line, "7 items · 5 kept, 2 dropped")
        // Read back from disk when the app or the command line starts, in any session of the project.
        XCTAssertEqual(DesignProposal.reviewCard(workspace, session: Session(workspace: workspace.root.path))?.line, "7 items · 7 kept, 0 dropped")
        XCTAssertEqual(DesignProposal.reviewCard(workspace, session: session)?.headline, "Design system to review")
        // The command line's /design review.
        XCTAssertEqual(DesignCommand.parse("review keep 2"), .review("keep 2"))
        XCTAssertTrue(DesignProposal.choose("keep 2", session: &session, workspace: workspace))
        XCTAssertTrue(DesignProposal.listing(workspace, session: session).contains("2. [Keep] Color pink"))
        XCTAssertTrue(DesignProposal.choose("drop 2", session: &session, workspace: workspace))
        XCTAssertTrue(DesignProposal.listing(workspace, session: session).contains("2. [Drop] Color pink"))
        XCTAssertFalse(DesignProposal.choose("drop 99", session: &session, workspace: workspace))
        try DesignProposal.finish(&session, workspace: workspace)
        let tokens = try workspace.read("design/tokens.css"), design = try workspace.read("design/DESIGN.md")
        XCTAssertTrue(tokens.contains("--color-accent: #3b5bdb;"))
        XCTAssertFalse(tokens.contains("--color-pink"), "a dropped token is not written")
        XCTAssertFalse(design.contains("--color-pink"))
        XCTAssertFalse(design.contains("### Card"), "a dropped component is not written")
        XCTAssertTrue(design.contains("### Button"))
        XCTAssertFalse(DesignProposal.exists(workspace), "the proposal goes once it is done")
        XCTAssertTrue(session.pendingNote?.contains("Kept 5 of 7 design system items") == true)
        XCTAssertEqual(DesignWords.keptOf(14, 15), "14 of 15 kept")
    }

    func testOffSystemColoursAndFonts() {
        let tokens = DesignState.tokens(in: ":root { --color-accent: #3b5bdb; --color-ink: rgb(17, 24, 39); --color-surface: var(--white); --white: #fff; --font-body: \"Segoe UI Variable\", system-ui, sans-serif; }")
        let found = DesignSystemCheck.offSystem(colors: ["rgb(59, 91, 219)": 4, "rgb(255, 77, 157)": 2, "rgb(17, 24, 39)": 8, "rgb(255, 255, 255)": 3, "rgba(0, 0, 0, 0)": 9],
                                                fonts: ["\"Segoe UI Variable\", system-ui": 10, "\"Comic Sans MS\", cursive": 1, "system-ui": 2], tokens: tokens)
        XCTAssertEqual(found, ["#ff4d9d (2 elements)", "font Comic Sans MS"])
        XCTAssertEqual(DesignWords.offSystem(["#ff4d9d (2 elements)", "font Comic Sans"]), "Off-system: #ff4d9d (2 elements), font Comic Sans")
        XCTAssertTrue(DesignSystemCheck.offSystem(colors: ["#ff4d9d": 2], fonts: [:], tokens: []).isEmpty, "nothing without a design system")
        XCTAssertEqual(DesignSystemCheck.offSystem(source: "<style>.badge{background:#ff4d9d} :root{--x:#123456}</style>", tokens: tokens), ["#ff4d9d (1 element)"], "from the source without a browser")
        // Plain white is a choice like any other colour; only black text, transparent fills and generic families are not.
        let noWhite = DesignState.tokens(in: ":root { --color-accent: #3b5bdb; --font-body: Inter, sans-serif; }")
        XCTAssertEqual(DesignSystemCheck.offSystem(colors: ["rgb(255, 255, 255)": 3, "rgba(0, 0, 0, 0)": 5, "transparent": 2], fonts: ["sans-serif": 4], tokens: noWhite),
                       ["#ffffff (3 elements)"])
        XCTAssertTrue(DesignRender.viewHarness.contains("cs.color !== 'rgb(0, 0, 0)'"), "the browser's default black text is not counted")
        XCTAssertFalse(DesignRender.viewHarness.contains("255, 255, 255"), "white is counted")
        var check = DesignFrameCheck()
        check.written = 1; check.viewed = 2; check.offSystem = found
        XCTAssertEqual(check.caption, .issues(2), "frame captions count them as issues")
    }

    // MARK: Versions (§5)

    /// A repository can bring its own list of versions. What it names besides Mason's versions is neither opened nor
    /// deleted, and nothing is read or written where a link leads out of the project.
    func testAListOfVersionsThatCameWithTheProjectLeadsNowhereElse() throws {
        let files = FileManager.default, outside = folder.deletingLastPathComponent().appendingPathComponent("outside")
        func there(_ name: String) -> Bool { files.fileExists(atPath: outside.appendingPathComponent(name).path) }
        try files.createDirectory(at: outside.appendingPathComponent("years"), withIntermediateDirectories: true)
        try "the only copy".write(to: outside.appendingPathComponent("years/thesis.txt"), atomically: true, encoding: .utf8)
        try "mine".write(to: outside.appendingPathComponent("notes.txt"), atomically: true, encoding: .utf8)
        let own = "20250101-000000-000-you.html", up = "../../../../outside/"
        let named = [up + "years", up + "notes.txt", outside.appendingPathComponent("notes.txt").path, up + own] + (0..<51).map { "x\($0).html" } + [own]
        let list = try JSONSerialization.data(withJSONObject: named.enumerated().map { ["file": $1, "at": String(format: "2025-01-01T00:00:%02d.000Z", $0), "who": "you", "request": ""] })
        try write(".mason/design-versions/design__own.html/" + own, "theirs")
        try write(".mason/design-versions/design__own.html/index.json", String(decoding: list, as: UTF8.self))
        XCTAssertEqual(DesignVersions.list(workspace, frame: "design/own.html").map(\.file), [own], "only Mason's own names count")
        XCTAssertEqual(DesignVersions.content(workspace, frame: "design/own.html", file: own), "theirs")
        XCTAssertNil(DesignVersions.content(workspace, frame: "design/own.html", file: "x0.html"))
        XCTAssertNotNil(DesignVersions.save(workspace, frame: "design/own.html", content: "new", who: "mason", request: "New"))
        XCTAssertEqual(DesignVersions.list(workspace, frame: "design/own.html").count, 2)
        XCTAssertTrue(there("years/thesis.txt") && there("notes.txt"), "nothing outside the project is deleted")

        // The folder of the versions is a link that leads out.
        try list.write(to: outside.appendingPathComponent("index.json"))
        try "a file of the user's".write(to: outside.appendingPathComponent(own), atomically: true, encoding: .utf8)
        try files.createSymbolicLink(at: folder.appendingPathComponent(".mason/design-versions/design__led.html"), withDestinationURL: outside)
        XCTAssertNil(DesignVersions.save(workspace, frame: "design/led.html", content: "new", who: "mason", request: "New"))
        XCTAssertEqual(DesignVersions.list(workspace, frame: "design/led.html").count, 0)
        XCTAssertNil(DesignVersions.content(workspace, frame: "design/led.html", file: own))
        XCTAssertEqual(try files.contentsOfDirectory(atPath: outside.path).count, 4)
        // Neither a single file that is such a link, nor a picture saved.
        let link = "20250102-000000-000-you.html"
        try files.createSymbolicLink(at: folder.appendingPathComponent(".mason/design-versions/design__own.html/" + link), withDestinationURL: outside.appendingPathComponent("notes.txt"))
        XCTAssertNil(DesignVersions.content(workspace, frame: "design/own.html", file: link))
        try files.createSymbolicLink(at: folder.appendingPathComponent(".mason/out"), withDestinationURL: outside)
        XCTAssertThrowsError(try DesignInline.saveSVG(.init(kind: .svg, text: "<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0\"/></svg>", complete: true, number: 1), workspace: workspace))
        XCTAssertEqual(try files.contentsOfDirectory(atPath: outside.path).count, 4)
    }

    func testVersionsAreSavedOnWritePrunedTo50AndRestoredAsAUserChange() async throws {
        var (store, session) = try session()
        let model = ScriptedModel([call("write_file", ["path": "design/home.html", "content": "<h1>One</h1>"]), call("view_design", ["path": "design/home.html"]), ModelReply(text: "Drew it.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Design the home page")
        var versions = DesignVersions.list(workspace, frame: "design/home.html")
        XCTAssertEqual(versions.count, 1)
        XCTAssertEqual(versions[0].who, "mason")
        XCTAssertEqual(versions[0].request, "Design the home page")
        XCTAssertNil(versions[0].name)
        XCTAssertTrue(versions[0].file.hasSuffix("-mason.html"))
        XCTAssertNotNil(versions[0].file.range(of: #"^\d{8}-\d{6}-\d{3}-mason\.html$"#, options: .regularExpression), versions[0].file)
        // The index is the shared format: an array of {file, at, who, request, name} with name null.
        let index = try String(contentsOf: folder.appendingPathComponent(".mason/design-versions/design__home.html/index.json"), encoding: .utf8)
        XCTAssertTrue(index.contains("\"name\" : null"), index)
        XCTAssertTrue(index.contains("\"at\" : \"20"), index)
        XCTAssertFalse(workspace.exists("design/.versions"), "versions are not in design/")

        // Pruned to the 50 newest, named ones kept.
        // Older than the run's own version, which stays the newest.
        let start = Date(timeIntervalSince1970: 1_700_000_000)
        let oldest = DesignVersions.save(workspace, frame: "design/home.html", content: "<h1>named</h1>", who: "you", request: "", at: start)!
        try DesignVersions.name(workspace, frame: "design/home.html", file: oldest.file, name: "Before pricing change")
        for number in 0..<60 { DesignVersions.save(workspace, frame: "design/home.html", content: "<h1>\(number)</h1>", who: "mason", request: "Step \(number)", at: start.addingTimeInterval(Double(number + 1))) }
        versions = DesignVersions.list(workspace, frame: "design/home.html")
        XCTAssertEqual(versions.count, 51, "the 50 newest and the named one")
        XCTAssertTrue(versions.contains { $0.name == "Before pricing change" })
        let files = try FileManager.default.contentsOfDirectory(atPath: folder.appendingPathComponent(".mason/design-versions/design__home.html").path)
        XCTAssertEqual(files.count, 52, "the pruned files are removed; index.json stays")
        XCTAssertNil(DesignVersions.save(workspace, frame: "design/home.html", content: "<h1>One</h1>", who: "mason", request: ""), "the same text is not saved twice")

        // Restore writes it back as the user's change.
        try DesignVersions.restore(&session, workspace: workspace, frame: "design/home.html", file: oldest.file)
        XCTAssertEqual(try workspace.read("design/home.html"), "<h1>named</h1>")
        XCTAssertEqual(ActivityScenes.sessionChanges(session).first { $0.path == "design/home.html" }?.after, "<h1>named</h1>", "the list of changes covers it")
        XCTAssertTrue(session.pendingNote?.contains("Restored design/home.html to an earlier version (Before pricing change)") == true, "the model is told")
        XCTAssertEqual(DesignVersions.list(workspace, frame: "design/home.html").first?.who, "you")
        XCTAssertEqual(DesignVersions.folder(for: "design/pitch/01.html"), ".mason/design-versions/design__pitch__01.html")
        XCTAssertEqual([DesignWords.history, DesignWords.restore, DesignWords.nameVersion], ["History", "Restore", "Name this version"])
    }

    func testKeepThisOneSavesTheVersionsItReplaced() throws {
        try write("design/home.html", "<p>One</p>")
        try write("design/home.v2.html", "<p>Two</p>")
        var (_, session) = try session()
        _ = try DesignRecord.keepVariant(&session, workspace: workspace, chosen: "design/home.v2.html", state: DesignState.load(workspace, home: home))
        let versions = DesignVersions.list(workspace, frame: "design/home.html")
        XCTAssertTrue(versions.contains { DesignVersions.content(workspace, frame: "design/home.html", file: $0.file) == "<p>One</p>" }, "the replaced original is kept")
        XCTAssertEqual(DesignVersions.content(workspace, frame: "design/home.html", file: versions[0].file), "<p>Two</p>")
    }

    /// What is in a file that isn't UTF-8 text, or is too large to read, can't be kept for Undo. So nothing in the tab writes
    /// over such a file or moves it.
    func testAFileThatCantBeReadStaysAsItIs() throws {
        let page = "design/home.html", variant = "design/home.v2.html", rules = "design/DESIGN.md", tokens = "design/tokens.css", home = home!
        let frame = DesignFrame(path: page, width: 1440, height: 900, kind: .page), both = ["DESIGN.md", "tokens.css"]
        func knob(_ variable: String, _ source: DesignKnob.Source) -> DesignKnob { DesignKnob(label: variable, variable: variable, value: "", kind: .other, source: source) }
        func recorded(_ session: Session) throws -> String {
            let encoder = JSONEncoder(); encoder.outputFormatting = .sortedKeys
            return String(decoding: try encoder.encode(session), as: UTF8.self)
        }
        for (why, more) in [("is not UTF-8 text.", Data([0xFC])), ("is larger than 2 MiB.", Data(repeating: 0x20, count: Workspace.maxFileBytes))] {
            /// A project with a page, a variant of it and a design system, of which Mason can't read `unread`.
            func made(_ unread: String, proposed: [String]) throws -> (RunProject, Workspace) {
                let project = try RunProject(git: false), workspace = try Workspace(path: project.root.path)
                for (path, text) in [(page, "<style>:root { --gap: 8px; }</style><h1>Hi</h1>"), (variant, "<h1>Hi there</h1>"), (rules, "# Shop\n"), (tokens, ":root { --accent: #2563eb; }\n")] {
                    try project.write(path, Data(text.utf8) + (path == unread ? more : Data()))
                }
                for file in proposed { try project.write(DesignProposal.folder + "/" + file, file == "tokens.css" ? ":root { --accent: #112233; }\n" : "# Shop\n\n## Components\n\n### Button\n") }
                DesignVersions.save(workspace, frame: page, content: "<h1>Old</h1>", who: "mason", request: "Draw it")
                return (project, workspace)
            }
            func refused(_ name: String, _ unread: String, proposed: [String] = [], _ act: (inout Session, Workspace) throws -> Void) throws {
                let (project, workspace) = try made(unread, proposed: proposed), files = try project.files(), session = try recorded(project.session)
                defer { project.remove() }
                XCTAssertThrowsError(try act(&project.session, workspace), name) { XCTAssertEqual(($0 as? MasonError)?.description, unread + " " + why, name) }
                XCTAssertEqual(RunProject.differences(files, try project.files()), "", name + ", " + unread + " " + why)
                XCTAssertEqual(try recorded(project.session), session, name + ": nothing is recorded")
            }
            try refused("Restore", page) { try DesignVersions.restore(&$0, workspace: $1, frame: page, file: DesignVersions.list($1, frame: page)[0].file) }
            for unread in [page, variant] { try refused("Keep this one", unread) { _ = try DesignRecord.keepVariant(&$0, workspace: $1, chosen: variant, state: DesignState.load($1, home: home)) } }
            for unread in [rules, tokens] { try refused("Done in the review", unread, proposed: both) { _ = try DesignProposal.finish(&$0, workspace: $1) } }
            try refused("Keep on two knobs", tokens) {
                _ = try DesignRecord.keepKnobs(&$0, workspace: $1, values: [(knob("--gap", .frame), "9px"), (knob("--accent", .tokens), "#112233")], frame: frame, state: DesignState.load($1, home: home))
            }
            try refused("Keep on Look", tokens) { _ = try DesignRecord.keepLook(&$0, workspace: $1, file: tokens, values: [DesignLook.Value(name: "--accent", value: "#112233")]) }
            try refused("Use 72 px", page) { try DesignRecord.useTitle(&$0, workspace: $1, use: DesignMatch.Use(label: "72 px", token: "--big", px: 72, paths: [variant, page])) }
            try refused("Edit text", page) { _ = try DesignRecord.textEdit(&$0, workspace: $1, frame: page, old: "Hi", new: "Hello", selector: "h1", description: "heading") }
            try refused("Link to…", page) { try DesignSource.link(&$0, workspace: $1, frame: page, tag: "h1", id: nil, text: "Hi", label: "heading", to: variant) }

            // Only what is changed has to be readable.
            let (one, inOne) = try made(tokens, proposed: []); defer { one.remove() }
            XCTAssertEqual(try DesignRecord.keepKnobs(&one.session, workspace: inOne, values: [(knob("--gap", .frame), "9px")], frame: frame, state: DesignState.load(inOne, home: home)), [page])
            XCTAssertEqual(one.read(page), "<style>:root { --gap: 9px; }</style><h1>Hi</h1>")
            let (two, inTwo) = try made(rules, proposed: ["tokens.css"]); defer { two.remove() }
            XCTAssertEqual(try DesignProposal.finish(&two.session, workspace: inTwo), [tokens]); XCTAssertEqual(two.read(tokens)?.contains("#112233"), true)
            // What Apply myself can't place stays pending.
            let (three, inThree) = try made(page, proposed: []), files = try three.files(); defer { three.remove() }
            three.session.designState.adjustments = [DesignAdjustment(frame: page, selector: "h1", label: "h1", tag: "h1", text: "Hi", property: "color", old: "#000", new: "#333")]
            XCTAssertEqual(try DesignAdjust.applyMyself(&three.session, workspace: inThree).count, 1)
            XCTAssertEqual(RunProject.differences(files, try three.files()), ""); XCTAssertTrue(three.session.turns.isEmpty)
        }
    }

    // MARK: Start (§6)

    func testThePanelsChoicesEndUpInTheRequestAndTheCLIPrompt() throws {
        let choices = DesignStartChoices(what: "A page", look: "Sketch", system: "Bubblegum", references: ["design/assets/pricing-capture.png"])
        let request = DesignStart.request(choices, describe: "A pricing page for teams.")
        XCTAssertEqual(request, "Design a page.\nLook: Sketch (a rough wireframe in greys).\nDesign system: Bubblegum.\nReferences: design/assets/pricing-capture.png.\n\nA pricing page for teams.")
        XCTAssertTrue(DesignWords.stillDesign(request), "it stays marked as design work")
        XCTAssertTrue(BuiltinSkills.asksForDesign(request))
        XCTAssertTrue(DesignStart.request(DesignStartChoices(what: "An app screen", look: "Finished"), describe: "").hasSuffix("Design system: none yet."))
        try write("design/DESIGN.md", "# Weekly design system\n")
        let questions = DesignStart.questions(DesignState.load(workspace, home: home))
        XCTAssertEqual(DesignStart.line(questions[0]), "What: 1 A page · 2 An app screen · 3 Slides · 4 A logo or icon · 5 Something else")
        XCTAssertEqual(DesignStart.line(questions[1]), "Look: 1 Sketch · 2 Finished")
        XCTAssertEqual(DesignStart.line(questions[2]), "Design system: 1 Weekly · 2 None yet")
        XCTAssertEqual(DesignStart.line(DesignStart.questions(DesignState())[2]), "Design system: 1 None yet · 2 Make one first")
        XCTAssertEqual(DesignStart.pick("3", from: questions[0].options), "Slides")
        XCTAssertEqual(DesignStart.pick("", from: questions[1].options), "Sketch", "Enter takes the first")
        XCTAssertEqual(DesignStart.pick("fin", from: questions[1].options), "Finished")
        XCTAssertNil(DesignStart.pick("9", from: questions[1].options))
        XCTAssertEqual(DesignWords.describePlaceholder, "What should it be for, and who will use it?")
        let skill = BuiltinSkills.all.first { $0.name == "design" }!.text
        XCTAssertTrue(skill.contains("When the request already gives What, Look, Design system or References"), "the skill skips what the panel answered")
    }

    // MARK: Draw (§7)

    /// The frame the mark-naming cases draw on (frame CSS pixels).
    let markElements = [
        DesignMarkElement(selector: ".page", x: 0, y: 0, w: 1440, h: 900),
        DesignMarkElement(selector: ".hero", x: 0, y: 0, w: 1440, h: 400),
        DesignMarkElement(selector: ".hero h1", text: "Plan your week", x: 40, y: 100, w: 600, h: 80),
        DesignMarkElement(selector: ".hero p", text: "In minutes", x: 40, y: 200, w: 500, h: 40),
        DesignMarkElement(selector: "a.cta", text: "Start free", x: 40, y: 300, w: 122, h: 48),
        DesignMarkElement(selector: ".card", x: 700, y: 100, w: 300, h: 200),
        DesignMarkElement(selector: ".card h3", text: "Weekly review", x: 720, y: 120, w: 100, h: 30),
        DesignMarkElement(selector: "", x: 1100, y: 100, w: 40, h: 20),
        DesignMarkElement(selector: ".row .one", text: "One", x: 100, y: 600, w: 100, h: 20),
        DesignMarkElement(selector: ".row .two", text: "Two", x: 250, y: 600, w: 200, h: 20),
        DesignMarkElement(selector: ".footer", text: "Footer", x: 0, y: 800, w: 1440, h: 100),
    ]

    func mark(_ kind: DesignMark.Kind, _ points: [[Double]]) -> String {
        DesignMarks.describe(DesignMark(frame: "design/home.html", kind: kind, points: points), elements: markElements)
    }

    func loop(_ cx: Double, _ cy: Double, _ rx: Double, _ ry: Double, steps: Int = 24) -> [[Double]] {
        (0..<steps).map { step in
            let angle = Double(step) / Double(steps - 1) * 2 * Double.pi
            return [cx + rx * cos(angle), cy + ry * sin(angle)]
        }
    }

    func testTheMarkNamingRule() {
        // Pen, closed: more than 4 points, ending within 35% of the box's diagonal.
        XCTAssertEqual(mark(.pen, loop(340, 140, 320, 50)), "circle around .hero h1", "the element the loop encloses")
        XCTAssertEqual(mark(.pen, loop(1600, 1000, 50, 30)), "circle at 1550,970", "nothing there: the box's top-left")
        XCTAssertEqual(mark(.pen, [[0, 0], [100, 0], [100, 100], [0, 100], [0, 5]]).hasPrefix("circle"), true, "five points that come back are closed")
        XCTAssertEqual(mark(.pen, [[45, 105], [600, 105], [600, 170], [45, 106]]), "line over .hero h1", "four points are never closed")
        // Pen, open: the element at the box's centre.
        XCTAssertEqual(mark(.pen, [[50, 320], [100, 325], [150, 322]]), "line over a.cta")
        XCTAssertEqual(mark(.pen, [[1500, 950], [1600, 960]]), "line at 1500,950")
        // Box: the enclosed element; one with text beats a larger one without; among equals the largest.
        XCTAssertEqual(mark(.box, [[690, 90], [1010, 310]]), "box around .card h3", "text beats the larger card without words")
        XCTAssertEqual(mark(.box, [[90, 590], [460, 630]]), "box around .row .two", "both have text: the largest wins")
        XCTAssertEqual(mark(.box, [[680, 90], [1020, 310]]), "box around .card h3")
        XCTAssertEqual(mark(.box, [[45, 105], [55, 115]]), "box around .hero h1", "too small to enclose anything: the element at its centre")
        XCTAssertEqual(mark(.box, [[1500, 950], [1600, 1000]]), "box at 1500,950")
        // Arrow: the elements at its first and last points.
        XCTAssertEqual(mark(.arrow, [[60, 320], [50, 850]]), "arrow from a.cta to .footer")
        XCTAssertEqual(mark(.arrow, [[1500, 950], [50, 850]]), "arrow pointing at .footer", "nothing at the start")
        XCTAssertEqual(mark(.arrow, [[45, 105], [50, 110]]), "arrow pointing at .hero h1", "the same element at both ends")
        XCTAssertEqual(mark(.arrow, [[1500, 950], [1600, 1000]]), "arrow to 1600,1000")
        // An element with no selector.
        XCTAssertEqual(mark(.arrow, [[1500, 950], [1110, 105]]), "arrow pointing at an element")
        // The smallest element holding a point; the right and bottom edges are outside.
        XCTAssertEqual(DesignMarks.element(at: 162, 320, in: markElements)?.selector, ".hero")
        XCTAssertEqual(DesignMarks.element(at: 161, 320, in: markElements)?.selector, "a.cta")
    }

    func testTheMarksGoWithTheMessage() {
        let circle = DesignMark(frame: "design/home.html", kind: .pen, points: loop(340, 140, 320, 50),
                                described: DesignMarks.describe(DesignMark(frame: "design/home.html", kind: .pen, points: loop(340, 140, 320, 50)), elements: markElements))
        let arrow = DesignMark(frame: "design/home.html", kind: .arrow, points: [[60, 320], [50, 850]], described: "arrow from a.cta to .footer")
        XCTAssertTrue(circle.closed)
        XCTAssertEqual(DesignMarks.describe(circle), "circle around .hero h1", "the words kept from when it was drawn")
        XCTAssertEqual(DesignMarks.request([circle, arrow]), "The user drew on design/home.html: circle around .hero h1; arrow from a.cta to .footer.")
        XCTAssertEqual(DesignMarks.chip([circle, arrow]), "Drawing · home.html")
        // The frame script's element list, as WebKit hands it back.
        let listed = DesignMarkElement.list([["selector": ".hero h1", "text": "Plan", "x": 40, "y": 100, "w": 600, "h": 80] as [String: Any]])
        XCTAssertEqual(listed, [DesignMarkElement(selector: ".hero h1", text: "Plan", x: 40, y: 100, w: 600, h: 80)])
        XCTAssertTrue(DesignFrameScript.source.contains("elements: function"))
        var marks = [circle, arrow]
        DesignMarks.erase(&marks, frame: "design/home.html", at: (51, 849))
        XCTAssertEqual(marks.map(\.kind), [.pen], "the eraser takes the mark it touches")
        // Marks belong to the session: they are stored in its design state and saved with it.
        var session = Session(workspace: workspace.root.path)
        var state = session.designState
        state.marks = [circle]
        session.designState = state
        let other = Session(workspace: workspace.root.path)
        XCTAssertEqual(session.designState.marks.count, 1)
        XCTAssertTrue(other.designState.marks.isEmpty, "another session of the same project has none")
    }

    // MARK: Play (§8)

    func testLinkArrowsAMissingLinkReportAndNavigation() async throws {
        try write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><nav><a href=\"shop.html\">Shop</a> <a href=\"signin.html#top\">Sign in</a> <a href=\"https://example.com\">Out</a></nav>")
        try write("design/shop.html", "<meta name=\"mason:frame\" content=\"1440x900\"><button onclick=\"location.href='checkout.html'\">Checkout</button><a href=\"home.html\">Home</a>")
        try write("design/signin.html", "<meta name=\"mason:frame\" content=\"390x844\"><p>Welcome back</p>")
        let state = DesignState.load(workspace, home: home)
        let links = DesignLinks.graph(state, workspace: workspace)
        XCTAssertEqual(links.map { "\($0.from)→\($0.to):\($0.label):\($0.missing)" }, [
            "design/home.html→design/shop.html:Shop:false", "design/home.html→design/signin.html:Sign in:false",
            "design/shop.html→design/home.html:Home:false", "design/shop.html→design/checkout.html:Checkout:true",
        ])
        XCTAssertEqual(DesignLinks.missing(try workspace.read("design/shop.html"), from: "design/shop.html", workspace: workspace), ["Link to checkout.html: no such frame"])
        let view = try await DesignRender.view(workspace, path: "design/shop.html", picture: false)
        XCTAssertTrue(view.report.contains("Link to checkout.html: no such frame"), view.report)
        // Play: home first, links move between frames, Back leaves at the start.
        XCTAssertEqual(DesignPlay.start(state)?.path, "design/home.html")
        XCTAssertEqual(DesignPlay.follow("shop.html", from: "design/home.html", state: state), "design/shop.html")
        XCTAssertNil(DesignPlay.follow("checkout.html", from: "design/shop.html", state: state), "no such frame")
        var trail = DesignPlay.Trail(start: "design/home.html")
        trail.go("design/shop.html"); trail.go("design/signin.html")
        XCTAssertEqual(trail.line, "home → shop → signin")
        XCTAssertEqual(trail.back(), "design/shop.html")
        XCTAssertEqual(trail.back(), "design/home.html")
        XCTAssertNil(trail.back(), "Back at the start leaves Play")
    }

    func testLinkToWritesTheHrefAsAUserChange() throws {
        try write("design/home.html", "<body><a class=\"cta\">Start free</a><button class=\"go\">Go on</button></body>")
        try write("design/shop.html", "<p>Shop</p>")
        var (_, session) = try session()
        try DesignSource.link(&session, workspace: workspace, frame: "design/home.html", tag: "a", id: nil, text: "Start free", label: "a.cta", to: "design/shop.html")
        try DesignSource.link(&session, workspace: workspace, frame: "design/home.html", tag: "button", id: nil, text: "Go on", label: "button.go", to: "design/shop.html")
        let source = try workspace.read("design/home.html")
        XCTAssertTrue(source.contains("<a class=\"cta\" href=\"shop.html\">Start free</a>"), source)
        XCTAssertTrue(source.contains("<button class=\"go\" onclick=\"location.href='shop.html'\">Go on</button>"), source)
        XCTAssertEqual(session.turns.last?.changes.map(\.path), ["design/home.html"])
        XCTAssertTrue(session.pendingNote?.contains("Linked a.cta “Start free” in design/home.html to design/shop.html") == true)
        XCTAssertEqual(DesignLinks.graph(DesignState.load(workspace, home: home), workspace: workspace).map(\.to), ["design/shop.html"], "the same target once")
        XCTAssertEqual(DesignWords.linkTo, "Link to…")
        XCTAssertEqual(DesignWords.play, "Play")
    }
}
