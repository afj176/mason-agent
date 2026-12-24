import XCTest
@testable import MasonCore

/// What you do to a file between two requests is yours (docs/design/review-fixes.md §2).
final class BetweenRequestsTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private func project(git: Bool = false) throws -> RunProject { let new = try RunProject(git: git); made.append(new); return new }
    private func edit(_ path: String, _ old: String, _ new: String) -> [ModelReply] {
        [call("read_file", ["path": path]), call("edit_file", ["path": path, "old_text": old, "new_text": new])]
    }

    func testUndoFileGoesBackToYourLastVersion() async throws {
        let project = try project()
        for name in ["a.txt", "plain.txt", "gone.txt", "back.txt"] { try project.write(name, "one\ntwo\n") }
        try project.write("a.bin", Data([0xff, 1])); try project.write("plain.bin", Data([0xff, 1]))
        let first = "echo made > new.txt; rm gone.txt back.txt; printf '\\377\\002' > a.bin; printf '\\377\\002' > plain.bin"
        await project.run("First", edit("a.txt", "one", "ONE") + edit("plain.txt", "one", "ONE") + [shell(first)])
        // You go on in files that Mason changed, made and deleted.
        let mine = ["a.txt": "ONE\ntwo\nmine\n", "new.txt": "made\nmine\n", "back.txt": "mine\n"]
        for (path, text) in mine { try project.write(path, text) }
        try project.write("a.bin", Data([0xff, 3]))
        let second = "echo more >> new.txt; echo more >> back.txt; printf '\\377\\004' > a.bin; printf '\\377\\004' > plain.bin"
        await project.run("Second", edit("a.txt", "two", "TWO") + edit("plain.txt", "two", "TWO") + [shell(second)])
        await project.run("Third", edit("a.txt", "TWO", "2"))

        let files = Dictionary(uniqueKeysWithValues: Keeping.files(project.session, workspace: try Workspace(path: project.root.path)).map { ($0.path, $0) })
        for (path, text) in mine { assertSame(files[path]?.before, text, path + ": its change begins at your version"); XCTAssertEqual(files[path]?.created, false, path) }
        XCTAssertEqual(files["a.txt"].map { [$0.added, $0.removed] }, [1, 1], "your line is not counted as Mason's")
        assertSame(files["plain.txt"]?.before, "one\ntwo\n", "a file only Mason changed begins where the first request found it")
        XCTAssertEqual(ActivityScenes.sessionChanges(project.session).map(\.before), Keeping.files(project.session, workspace: nil).map(\.before), "every list says the same")

        for path in ["a.txt", "new.txt", "back.txt", "a.bin", "plain.txt", "plain.bin", "gone.txt"] {
            let said = try Keeping.undo(&project.session, path: path, store: project.store)
            XCTAssertEqual(said.conflicts, [], path + ": " + said.message)
        }
        for (path, text) in mine { assertSame(project.read(path), text, path + ": Undo file goes back to your version, not past it") }
        XCTAssertEqual(try Data(contentsOf: project.at("a.bin")), Data([0xff, 3]), "the same for a file that is no text")
        assertSame(project.read("plain.txt"), "one\ntwo\n", "and all the way back where nothing of yours is in between"); assertSame(project.read("gone.txt"), "one\ntwo\n", "a deleted file comes back")
        XCTAssertEqual(try Data(contentsOf: project.at("plain.bin")), Data([0xff, 1]))
    }

    /// A change you make in the Design tab joins the last request's. What you had typed in the file before that is still yours.
    func testWhatYouTypedBeforeAChangeInTheDesignTabStays() throws {
        for before in [nil, "<h1>Hi</h1>\n"] as [String?] {
            let project = try project(), page = "design/page.html", mine = "<h1>Hello</h1>\n<p>mine</p>\n"
            var drawn = Turn(request: "Draw it")
            drawn.changes = [FileChange(path: page, before: before, after: "<h1>Hello</h1>\n")]
            project.session.turns = [drawn]
            try project.write(page, mine)
            _ = try DesignRecord.textEdit(&project.session, workspace: try Workspace(path: project.root.path), frame: page, old: "Hello", new: "Welcome", selector: "h1", description: "heading")
            assertSame(project.read(page), "<h1>Welcome</h1>\n<p>mine</p>\n", "after your change in the tab")
            let undone = try Agent.undoLatest(&project.session, store: project.store)
            XCTAssertEqual(undone?.restored, [page]); XCTAssertEqual(undone?.saved, [], "you saved it after the run, not during it")
            assertSame(project.read(page), mine, before == nil ? "a page the run made" : "a page that was there before")
        }
    }

    /// A change in the Design tab is your own, made through Mason: it can be undone, and what Mason does next begins after it.
    func testWhatYouChangeInTheDesignTabIsYours() async throws {
        let project = try project(), workspace = try Workspace(path: project.root.path), page = "page.html", mine = "<h1>Hello there</h1>\n<p>text</p>\n"
        func inTab(_ old: String, _ new: String) throws {
            let before = DesignRecord.read(workspace, [page])
            try project.write(page, try XCTUnwrap(project.read(page)).replacingOccurrences(of: old, with: new))
            XCTAssertEqual(DesignRecord.record(&project.session, workspace: workspace, before: before, paths: [page], note: "Changed text"), [page])
        }
        func undoFile(goesTo version: String, _ name: String) throws {
            assertSame(Keeping.files(project.session, workspace: workspace).first?.before, version, name + ": the list begins there")
            XCTAssertEqual(try Keeping.undo(&project.session, path: page, store: project.store).conflicts, [], name)
            assertSame(project.read(page), version, name)
        }
        let start = "<h1>Hello</h1>\n<p>text</p>\n"
        try project.write(page, start)
        for _ in 1...2 {
            await project.run("Look at it", [call("read_file", ["path": page])])
            try inTab("Hello", "Hello there")
        }
        try undoFile(goesTo: start, "two of yours with a request in between that left the file alone")
        try inTab("Hello", "Hello there")
        await project.run("Change it", edit(page, "text", "text by Mason"))
        try undoFile(goesTo: mine, "an edit of Mason's after it")
        try inTab("text", "more text"); try inTab("Hello there", "Hi there")
        try undoFile(goesTo: mine, "two of yours go back together, also after Undo file")
        try inTab("text", "more text")
        let typed = try XCTUnwrap(project.read(page)) + "<footer>mine</footer>\n"
        try project.write(page, typed); try inTab("Hello there", "Hi there")
        try undoFile(goesTo: typed, "one after you typed in the file")
        try inTab("Hello there", "Hi there")
        let hi = try XCTUnwrap(project.read(page))
        await project.run("Go on", [shell("echo '<p>a command</p>' >> page.html")])
        try inTab("a command", "a command and me")
        try undoFile(goesTo: hi, "a command of Mason's after it, with what you did then")
    }

    /// Undoing a request between two others, or one file, is Mason's own doing: the change goes on from there.
    func testWhatWasUndoneInBetweenIsNotYours() async throws {
        let project = try project()
        try project.write("a.txt", "one\ntwo\n"); try project.write("b.txt", "one\ntwo\n")
        await project.run("First", edit("a.txt", "one", "ONE") + edit("b.txt", "one", "ONE"))
        await project.run("Second", edit("a.txt", "two", "TWO"))
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(try Keeping.undo(&project.session, path: "b.txt", store: project.store).conflicts, [])
        await project.run("Third", edit("a.txt", "two", "2") + edit("b.txt", "two", "2"))
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).conflicts, [])
        assertSame(project.read("a.txt"), "one\ntwo\n", "back to before the first request"); assertSame(project.read("b.txt"), "one\ntwo\n", "the same for a file undone by itself")
    }

    /// Rewind goes back one request at a time, so what you did between two of them stays.
    func testRewindLeavesWhatYouDidBetweenTwoRequests() async throws {
        for commits in [false, true] {
            let project = try project(git: true)
            for (path, text) in ["a.txt": "one\n", "b.txt": "bee\n", "c.txt": "sea\n", "gone.txt": "gone\n"] { try project.write(path, text) }
            try project.commit("start")
            project.session.commitAfterRun = commits
            await project.run("First", edit("a.txt", "one", "two") + edit("c.txt", "sea", "see") + [shell("echo made > made.txt; rm gone.txt")])
            try project.write("b.txt", "bee mine\n"); try project.write("between.txt", "mine\n"); try project.write("c.txt", "see mine\n")
            await project.run("Second", edit("a.txt", "two", "three") + edit("c.txt", "see", "saw") + [shell("echo more >> made.txt; echo hers >> between.txt")])
            let result = try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store)
            assertSame(project.read("a.txt"), "one\n", "what only Mason changed goes all the way back"); assertSame(project.read("gone.txt"), "gone\n", "a deleted file is there again"); XCTAssertNil(project.read("made.txt"))
            assertSame(project.read("b.txt"), "bee mine\n", "a file you changed stays"); assertSame(project.read("between.txt"), "mine\n", "and one you made, as you left it")
            assertSame(project.read("c.txt"), "see mine\n", "your version of a file both requests changed stays")
            XCTAssertEqual(result.skipped, ["c.txt"], "and is named"); XCTAssertEqual(result.left, [])
            XCTAssertEqual(try project.git("log", "--format=%s").components(separatedBy: "\n").last, "start", "the commits stay")
        }
    }
}
