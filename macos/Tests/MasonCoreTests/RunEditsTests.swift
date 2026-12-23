import XCTest
@testable import MasonCore

/// What the user changes in a session while a request runs in it is kept, and so is what the run does
/// (docs/design/review-fixes.md §19).
final class RunEditsTests: XCTestCase {
    var folder: URL!, home: URL!, store: SessionStore!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-edits-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "one\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        store = try SessionStore(home: home)
    }
    override func tearDownWithError() throws { store.flush(); try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    /// The window: it shows a copy of its own, changes that and saves it, as AppModel does.
    private final class Window {
        let store: SessionStore
        var shown: Session
        init(_ store: SessionStore, _ session: Session) { self.store = store; shown = session }
        func start(_ request: String) { shown.comments = nil; shown.turns.append(Turn(request: request)); shown.state = "Running"; store.runStarts(shown) }
        func change(_ edit: (inout Session) -> Void) { edit(&shown); do { try store.saveShown(shown) } catch { XCTFail("\(error)") } }
    }
    private func comment(_ note: String) -> ReviewComment { ReviewComment(path: "a.txt", revision: "r", original: false, line: 1, quote: "one", note: note) }
    private func onDisk(_ id: UUID) throws -> Session {
        store.flush()
        return try store.decoder.decode(Session.self, from: Data(contentsOf: store.folder.appendingPathComponent(id.uuidString + ".json")))
    }
    private func session() throws -> Session { try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits) }

    func testWhatTheUserAndTheRunDoIsKept() async throws {
        var start = try session()
        let sent = comment("make it two")
        let old = DesignMark(frame: "design/home.html", kind: .box, points: [[0, 0], [9, 9]])
        start.comments = []; start.designState.marks = [old]
        start.references = ["a.txt", "b.txt"]
        let window = Window(store, start)
        let model = ScriptedModel([call("write_file", ["path": "b.txt", "content": "two\n"]), call("write_file", ["path": "c.txt", "content": "three\n"]), ModelReply(text: "Both are written.")])
        let plan = Milestone(title: "Ship it", files: ["a.txt"]), new = DesignMark(frame: "design/home.html", kind: .arrow, points: [[1, 1], [5, 5]])
        var middle: Session?
        model.onRequest = { number in
            if number == 1 { window.change { $0.title = "My own name"; $0.comments = [sent] } }
            if number == 2 {
                window.change { $0.milestones = [plan]; $0.designState.marks.append(new); $0.reasoning = "high"; $0.references = ["a.txt"] }
                middle = try? self.onDisk(start.id)
            }
        }
        window.start("Write both")
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        var working = start
        await agent.run(&working, request: "Write both")
        // On disk both are there while the run goes on: the step it finished, and what the user did then.
        XCTAssertEqual(middle?.activities.count, 1)
        XCTAssertEqual(middle?.title, "My own name")
        XCTAssertEqual(middle?.comments?.map(\.note), ["make it two"])
        XCTAssertEqual(middle?.milestones?.map(\.title), ["Ship it"])
        // The run saved after each step since, and nothing of it is gone.
        for ended in [store.runEnded(working), try onDisk(start.id)] {
            XCTAssertEqual(ended.title, "My own name")
            XCTAssertEqual(ended.comments?.map(\.note), ["make it two"])
            XCTAssertEqual(ended.milestones, [plan])
            XCTAssertEqual(ended.designState.marks, [old, new])
            XCTAssertEqual(ended.reasoning, "high")
            XCTAssertEqual(ended.references, ["a.txt"])
            XCTAssertEqual(ended.state, "Completed")
            XCTAssertEqual(ended.turns.count, 1); XCTAssertEqual(ended.turns[0].answer, "Both are written.")
            XCTAssertEqual(ended.turns[0].changes.map(\.path), ["b.txt", "c.txt"])
            XCTAssertEqual(ended.messages.count, working.messages.count)
        }
        // The run is over: a save is a save again.
        window.shown = store.session(start.id)!
        window.change { $0.title = "Later" }
        XCTAssertEqual(try onDisk(start.id).title, "Later")
        XCTAssertEqual(try onDisk(start.id).turns.count, 1)
    }

    func testWithNothingChangedTheRunsSessionIsUntouched() async throws {
        let start = try session(), window = Window(store, start)
        window.start("Hello there")
        var working = start
        await Agent(store: store, model: ScriptedModel([ModelReply(text: "Hi.")]), approve: { _ in true }, emit: { _ in }).run(&working, request: "Hello there")
        let ended = store.runEnded(working)
        XCTAssertEqual(ended.title, "Hello there", "named after its first request")
        XCTAssertEqual(try store.encoder.encode(ended).count, try store.encoder.encode(working).count)
        XCTAssertNil(ended.comments); XCTAssertNil(ended.design); XCTAssertNil(ended.milestones); XCTAssertNil(ended.references); XCTAssertNil(ended.pendingImages)
    }

    /// A message queued during the run becomes the next request; what the user did before and after stays.
    func testTheEditsStayWhenTheRunGoesOnWithAQueuedMessage() async throws {
        let start = try session(), window = Window(store, start)
        let model = ScriptedModel([ModelReply(text: "First."), ModelReply(text: "Second.")])
        var agent: Agent!
        agent = Agent(store: store, model: model, approve: { _ in true }, emit: { event in
            guard case .followUp(let state, _) = event else { return }
            window.shown = self.store.runFollows(state)
            XCTAssertEqual(window.shown.title, "My own name")
            XCTAssertEqual(window.shown.comments?.map(\.note), ["first"])
            XCTAssertEqual(window.shown.turns.last?.answer, "First.")
        })
        model.onRequest = { number in
            if number == 1 { window.change { $0.title = "My own name"; $0.comments = [self.comment("first")] }; try? agent.sendWhileRunning("And then", steer: false) }
            if number == 2 { window.change { $0.comments?.append(self.comment("second")) } }
        }
        window.start("One")
        var working = start
        await agent.run(&working, request: "One")
        let ended = store.runEnded(working)
        XCTAssertEqual(ended.turns.map(\.answer), ["First.", "Second."])
        XCTAssertEqual(ended.title, "My own name")
        XCTAssertEqual(ended.comments?.map(\.note), ["first", "second"])
    }

    /// Both sides changed the same thing.
    func testEachSideKeepsItsOwn() throws {
        var base = try session()
        let waiting = comment("not sent yet"), old = NoteSuggestion(text: "Old fact.", turn: nil), new = NoteSuggestion(text: "New fact.", turn: nil)
        base.suggestedNote = old; base.references = ["a.txt", "b.txt"]; base.pendingImages = ["one.png"]
        base.designState.adjustments = [DesignAdjustment(frame: "f.html", selector: "h1", label: "h1", tag: "h1", text: "", property: "color", old: "red", new: "blue")]
        base.designState.proposal = ["a": false, "b": false]
        var edits = RunEdits(base), run = base, window = base
        // The run took the picture, named the session, read another file and suggested a note; its request was refused
        // before the comment went with it.
        run.pendingImages = nil; run.title = "From the request"; run.references = ["a.txt", "b.txt", "c.txt"]; run.suggestedNote = new
        run.comments = [waiting]; run.designState.tick = 4
        edits.ran(run)
        // The user dismissed the old note, took a file off, added a picture and a comment, and answered the proposal.
        window.suggestedNote = nil; window.references = ["b.txt"]; window.pendingImages = ["one.png", "two.png"]; window.comments = [comment("mine")]
        window.designState.adjustments[0].new = "green"; window.designState.proposal = ["b": true, "c": false]
        edits.shows(window)
        let both = edits.together
        XCTAssertEqual(both.title, "From the request")
        XCTAssertEqual(both.suggestedNote, new, "a note suggested since is a new one")
        XCTAssertEqual(both.references, ["b.txt", "c.txt"])
        XCTAssertEqual(both.pendingImages, ["two.png"])
        XCTAssertEqual(both.comments?.map(\.note), ["not sent yet", "mine"])
        XCTAssertEqual(both.designState.adjustments.map(\.new), ["green"])
        XCTAssertEqual(both.designState.proposal, ["b": true, "c": false])
        XCTAssertEqual(both.designState.tick, 4)
        // Back to how it was: nothing of the change is left.
        edits.shows(base)
        XCTAssertEqual(edits.together.references, ["a.txt", "b.txt", "c.txt"])
        XCTAssertEqual(edits.together.comments?.map(\.note), ["not sent yet"])
        // The note is dismissed and the run suggested none.
        run.suggestedNote = old; edits.ran(run); edits.shows(window)
        XCTAssertNil(edits.together.suggestedNote)
    }

    func testARunningSessionIsNotDeleted() async throws {
        let running = try session(), other = try session()
        store.runStarts(running)
        XCTAssertThrowsError(try store.delete(running.id)) { XCTAssertEqual(($0 as? MasonError)?.description, "Stop the run before deleting this session.") }
        XCTAssertNotNil(store.session(running.id))
        try store.delete(other.id)
        XCTAssertNil(store.session(other.id))
        _ = store.runEnded(running)
        try store.delete(running.id)
        XCTAssertNil(store.session(running.id))
    }
}
