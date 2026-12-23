import XCTest
import Foundation
@testable import MasonCore

/// A session is open in one program at a time (docs/design/review-fixes.md §14). Another program is a second open file
/// here: an flock belongs to the open file, so it keeps this program out the way another process does.
final class SessionLockTests: XCTestCase {
    var base: URL!, home: URL!, folder: String!
    let sentence = "That session is open in another mason. Close it there, or start a new one with mason."

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-open-" + UUID().uuidString)
        home = base.appendingPathComponent("home")
        let project = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        folder = try Workspace(path: project.path).root.path
    }
    override func tearDown() { try? FileManager.default.removeItem(at: base) }

    /// Another mason that has a session open, until it ends. However it ends, the system closes its files.
    private final class OtherMason {
        private var descriptor: Int32
        init(_ store: SessionStore, _ id: UUID) {
            descriptor = open(store.folder.appendingPathComponent(id.uuidString + ".lock").path, O_RDWR | O_CREAT, 0o600)
            XCTAssertEqual(flock(descriptor, LOCK_EX | LOCK_NB), 0, "nobody has it yet")
        }
        func ends() { if descriptor >= 0 { close(descriptor) }; descriptor = -1 }
        deinit { ends() }
    }

    /// What the other program saved: the session's file with one more request in it.
    private func addRequestThere(_ store: SessionStore, _ id: UUID, _ request: String) throws {
        let file = store.folder.appendingPathComponent(id.uuidString + ".json")
        var saved = try store.decoder.decode(Session.self, from: Data(contentsOf: file))
        saved.turns.append(Turn(request: request, firstActivity: 0))
        saved.messages.append(ChatMessage(role: "user", content: request))
        saved.updated = Date().addingTimeInterval(1)
        try store.encoder.encode(saved).write(to: file, options: .atomic)
    }

    private func used(_ store: SessionStore, _ title: String, _ request: String) throws -> UUID {
        var session = Session(workspace: folder)
        session.title = title
        session.turns = [Turn(request: request, firstActivity: 0)]
        session.messages = [ChatMessage(role: "user", content: request)]
        try store.save(session)
        return session.id
    }

    func testOnlyOneProgramChangesASession() throws {
        let store = try SessionStore(home: home)
        let id = try used(store, "The cart", "Fix the cart")
        XCTAssertTrue(store.has(id), "saved here, so it is open here")
        XCTAssertFalse(store.elsewhere(id))
        XCTAssertEqual(store.leave(), [id])
        XCTAssertFalse(store.has(id))
        XCTAssertFalse(FileManager.default.fileExists(atPath: store.folder.appendingPathComponent(id.uuidString + ".lock").path))

        let other = OtherMason(store, id)
        XCTAssertTrue(store.elsewhere(id))
        XCTAssertFalse(store.take(id))
        try addRequestThere(store, id, "Asked there")
        // Nothing here can write over what the other program saved, or delete it.
        let file = store.folder.appendingPathComponent(id.uuidString + ".json"), there = try Data(contentsOf: file)
        var stale = try XCTUnwrap(store.session(id))
        stale.title = "Changed here"
        XCTAssertThrowsError(try store.save(stale)) { XCTAssertEqual(($0 as? MasonError)?.description, self.sentence) }
        XCTAssertThrowsError(try store.delete(id)) { XCTAssertEqual(($0 as? MasonError)?.description, self.sentence) }
        XCTAssertThrowsError(try store.open(id)) { XCTAssertEqual(($0 as? MasonError)?.description, self.sentence) }
        store.saveSoon(stale)
        store.flush()
        XCTAssertThrowsError(try store.flush(id)) { XCTAssertEqual(($0 as? MasonError)?.description, self.sentence) }
        XCTAssertEqual(try Data(contentsOf: file), there)
        XCTAssertEqual(store.reload(id)?.turns.count, 2, "it can still be read")

        other.ends()
        XCTAssertFalse(store.elsewhere(id))
        let opened = try XCTUnwrap(store.open(id))
        XCTAssertEqual(opened.turns.map(\.request), ["Fix the cart", "Asked there"])
        XCTAssertEqual(opened.title, "The cart")
        XCTAssertTrue(store.has(id))
        // The same folder by another path is still this program.
        let linked = base.appendingPathComponent("linked")
        try FileManager.default.createSymbolicLink(at: linked, withDestinationURL: home)
        let second = try SessionStore(home: linked)
        XCTAssertTrue(second.take(id))
        XCTAssertFalse(second.elsewhere(id))
    }

    func testTheNewestSessionThatIsFree() throws {
        let first: UUID, last: UUID, waiting: UUID
        do {
            let store = try SessionStore(home: home)
            first = try used(store, "The first", "First")
            Thread.sleep(forTimeInterval: 1.1)  // saved times are whole seconds
            last = try used(store, "The second", "Second")
            Thread.sleep(forTimeInterval: 1.1)
            waiting = try store.create(workspace: folder).id
            store.leave()
        }
        for lazily in [false, true] {
            var skipped: [String] = []
            let alone = try SessionStore(home: home, lazily: lazily)
            XCTAssertEqual(alone.openNewest(in: folder, used: false, skipped: &skipped)?.id, waiting)
            XCTAssertEqual(alone.openNewest(in: folder, used: true, skipped: &skipped)?.id, last)
            XCTAssertEqual(skipped, [])
            XCTAssertNil(SessionLock.skippedWords(skipped))
            alone.leave()
            // A second mason in the folder starts a new session, and --resume takes the one before.
            let store = try SessionStore(home: home, lazily: lazily)
            let others = [OtherMason(store, waiting), OtherMason(store, last)]
            XCTAssertNil(store.openNewest(in: folder, used: false, skipped: &skipped))
            skipped = []
            let resumed = store.openNewest(in: folder, used: true, skipped: &skipped)
            XCTAssertEqual(resumed?.id, first)
            XCTAssertEqual(resumed?.turns.count, 1)
            XCTAssertEqual(SessionLock.skippedWords(skipped), "“The second” is open in another mason. This is the newest session that is free.")
            XCTAssertEqual(SessionLock.skippedWords(["a", "b"]), "2 newer sessions are open in another mason. This is the newest one that is free.")
            store.leave()
            let third = OtherMason(store, first)
            skipped = []
            XCTAssertNil(store.openNewest(in: folder, used: true, skipped: &skipped))
            XCTAssertEqual(skipped.count, 2)
            others.forEach { $0.ends() }
            third.ends()
        }
        // Used by another mason since the list was read: it is no longer an unused one.
        var skipped: [String] = []
        let store = try SessionStore(home: home, lazily: true)
        try addRequestThere(store, waiting, "Asked there")
        XCTAssertNil(store.openNewest(in: folder, used: false, skipped: &skipped))
        XCTAssertFalse(store.has(waiting))
        // A background run that ended before its first request is not taken for a new session.
        var run = Session(workspace: folder)
        run.background = "bg-1"
        try store.save(run)
        XCTAssertNil(store.openNewest(in: folder, used: false, skipped: &skipped))
    }

    func testARunInAnotherProgramIsNotAnInterruptedOne() throws {
        for lazily in [false, true] {
            let home = base.appendingPathComponent("home-\(lazily)")
            let first = try SessionStore(home: home)
            let id = try used(first, "The cart", "Fix the cart")
            var session = try XCTUnwrap(first.session(id))
            session.state = "Running"
            try first.save(session)
            first.leave()
            let other = OtherMason(first, id)
            let during = try SessionStore(home: home, lazily: lazily)
            XCTAssertEqual(during.summaries.first?.state, "Running")
            XCTAssertEqual(during.session(id)?.state, "Running")
            other.ends()
            XCTAssertEqual(try during.open(id)?.state, "Interrupted")
            during.leave()
            XCTAssertEqual(try SessionStore(home: home, lazily: lazily).summaries.first?.state, "Interrupted")
        }
    }

    func testTheWindowOpensWhatItShows() throws {
        let store = try SessionStore(home: home)
        let a = try used(store, "A", "One"), b = try used(store, "B", "Two"), c = try used(store, "C", "Three")
        store.leave()
        let window = OpenSessions(store)
        XCTAssertFalse(window.show(a, running: nil).elsewhere)
        XCTAssertTrue(store.has(a))
        // Another one in view: the first is free, unless a request runs in it.
        XCTAssertFalse(window.show(b, running: nil).elsewhere)
        XCTAssertTrue(store.has(b) && !store.has(a))
        _ = window.show(c, running: b)
        XCTAssertTrue(store.has(c) && store.has(b))
        _ = window.show(c, running: nil)
        XCTAssertTrue(store.has(c) && !store.has(b))

        // Open in a terminal: shown for reading, as it goes.
        var other = OtherMason(store, a)
        var view = window.show(a, running: nil)
        XCTAssertTrue(view.elsewhere && !store.has(a) && !store.has(c))
        var changed: Session?
        XCTAssertFalse(window.claim(a, changed: &changed))
        try addRequestThere(store, a, "Asked there")
        view = window.show(a, running: nil)
        XCTAssertTrue(view.elsewhere)
        XCTAssertEqual(view.changed?.turns.count, 2)
        XCTAssertNil(window.show(a, running: nil).changed, "read once")
        try addRequestThere(store, a, "And more")
        other.ends()
        // It ended: the session opens here with what was done there.
        view = window.show(a, running: nil)
        XCTAssertFalse(view.elsewhere)
        XCTAssertEqual(view.changed?.turns.count, 3)
        XCTAssertTrue(store.has(a))
        // Coming back to a session that nobody else touched reads nothing again.
        _ = window.show(b, running: nil)
        XCTAssertNil(window.show(a, running: nil).changed)

        // One that a terminal handed over: free while nothing is done in it here, and read again when the terminal went on.
        window.share(c)
        XCTAssertFalse(window.show(c, running: nil).elsewhere)
        XCTAssertFalse(store.has(c))
        XCTAssertTrue(window.claim(c, changed: &changed) && store.has(c))
        _ = window.show(c, running: nil)
        XCTAssertFalse(store.has(c))
        other = OtherMason(store, c)
        try addRequestThere(store, c, "From the terminal")
        view = window.show(c, running: nil)
        XCTAssertTrue(view.elsewhere)
        XCTAssertEqual(view.changed?.turns.count, 2)
        XCTAssertFalse(window.claim(c, changed: &changed))
        other.ends()
        try addRequestThere(store, c, "Once more")
        changed = nil
        XCTAssertTrue(window.claim(c, changed: &changed))
        XCTAssertEqual(changed?.turns.count, 3)
    }

    /// While Mason Agent works in the session /design open handed over, a command that changes it or the project is
    /// refused before it does anything. What only shows something, or goes on in another session, is not.
    func testCommandsThatLeaveASessionAlone() {
        let changing = [
            "/undo", "/redo", "/UNDO", "/undo calc.py 2", "/keep all", "/rewind", "/rewind 1", "/rewind 1 files", "\u{1B}\u{1B}", "/changes review", "/changes commit on",
            "/fork 1 files", "/ask", "/build", "/read", "/auto", "/permission auto", "/access full", "/access internet off", "/network off", "/thinking high", "/compact",
            "/compact auto off", "/agent reviewer", "/agent new reviewer", "/commands new tidy", "/skills new tidy", "/tools add skill tidy", "/comment calc.py:1 Why?",
            "/milestone check 1", "/review changes", "/queue", "/continue", "/skill tidy Go on.", "/bg apply 1", "/experiment apply try calc.py all",
            "/deliver draft main all Fix it", "/deliver feedback send", "/export copy.json", "/design new", "/design open home", "/design system", "/design variants home 3",
            "/design review done", "/one-of-the-projects-own", "Go on.", "",
        ]
        XCTAssertEqual(changing.filter(SessionLock.leavesAlone), [])
        let showing = [
            "/help", "/exit", "/status", "/diff", "/diff calc.py", "/files show calc.py", "/sessions", "/resume 2", "/new", "/new Go on.", "/import copy.json", "/fork", "/fork 1",
            "/access", "/permission", "/changes", "/changes calc.py", "/network", "/network computer off", "/thinking", "/agent", "/commands", "/comment", "/comment help",
            "/milestone", "/design", "/design list", "/design review", "/design export home png", "/skills", "/skills show tidy", "/tools", "/tools off web", "/bg", "/bg Tidy up",
            "/bg open 1", "/experiment diff try", "/deliver review main", "/rules", "/models", "/model 2", "/theme", "/steps 20",
        ]
        XCTAssertEqual(showing.filter { !SessionLock.leavesAlone($0) }, [])
    }

    func testExecOnASessionThatIsOpenElsewhere() async throws {
        let profile = base.appendingPathComponent("runs")
        let store = try SessionStore(home: profile)
        let id = try used(store, "The cart", "Fix the cart")
        store.leave()
        let arguments = ["exec", "--workspace", folder!, "--prompt", "Go on", "--profile", profile.path, "--resume", id.uuidString]
        let lines = LineBox()
        let other = OtherMason(store, id)
        var code = await ScriptOperations.run(arguments, model: ScriptedModel([ModelReply(text: "Hello.")])) { lines.add($0) }
        XCTAssertEqual(code, 1)
        XCTAssertTrue(lines.all.last?.contains(sentence) == true, lines.all.last ?? "")
        other.ends()
        code = await ScriptOperations.run(arguments, model: ScriptedModel([ModelReply(text: "Hello.")])) { lines.add($0) }
        XCTAssertEqual(code, 0)
        XCTAssertEqual(store.reload(id)?.turns.map(\.request), ["Fix the cart", "Go on"])
    }

    private final class LineBox: @unchecked Sendable {
        private let lock = NSLock()
        private var lines: [String] = []
        func add(_ line: String) { lock.lock(); lines.append(line); lock.unlock() }
        var all: [String] { lock.lock(); defer { lock.unlock() }; return lines }
    }
}
