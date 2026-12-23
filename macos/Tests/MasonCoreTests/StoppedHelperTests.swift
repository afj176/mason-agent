import XCTest
@testable import MasonCore

/// Stopping a run while its helper works keeps the helper's edits in the card and in Undo
/// (docs/design/review-fixes.md §25).
final class StoppedHelperTests: XCTestCase {
    var folder: URL!, home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-stopped-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "def add(a, b):\n    return a - b\n".write(to: folder.appendingPathComponent("calc.py"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }
    func text() throws -> String { try String(contentsOf: folder.appendingPathComponent("calc.py"), encoding: .utf8) }

    /// Runs one request whose helper changes calc.py, and stops it at the model's third turn.
    func stopped(_ helperStep: ModelReply) async throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        let session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let model = ScriptedModel([
            tool("delegate_task", #"{"task":"Make add return the sum.","files":["calc.py"]}"#), helperStep, ModelReply(text: "never said"),
        ])
        model.delay = 50_000_000
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        let run = Task { () -> Session in var working = session; await agent.run(&working, request: "Fix add"); return working }
        model.onRequest = { if $0 == 3 { run.cancel() } }
        return (store, await run.value)
    }

    func testTheHelpersEditIsOnTheCardAndUndoTakesItBack() async throws {
        var (store, session) = try await stopped(call("edit_file", ["path": "calc.py", "old_text": "a - b", "new_text": "a + b"]))
        XCTAssertEqual(session.state, "Stopped"); XCTAssertEqual(session.ending?.code, "stopped")
        XCTAssertTrue(try text().contains("a + b"), "the edit is on disk")
        XCTAssertEqual(session.turns[0].changes.map(\.path), ["calc.py"])
        XCTAssertEqual(session.ending?.kept, 1)
        let step = session.activities[0]
        XCTAssertEqual(step.state, .failed); XCTAssertEqual(step.result, "Stopped by the user.")
        let trace = try XCTUnwrap(step.helper)
        XCTAssertFalse(trace.running, "the card no longer says the helper works")
        XCTAssertEqual(trace.steps.map(\.tool), ["edit_file"])
        XCTAssertEqual(HelperWords.line(trace), "↳ helper · Make add return the sum. · calc.py only · stopped: stopped")
        XCTAssertEqual(store.session(session.id)?.turns[0].changes.map(\.path), ["calc.py"], "and saved")
        XCTAssertNil(ModelRecords.record("scripted", home: home)?.jobs.helper.runs == 1 ? "counted" : nil, "a stop says nothing about the model")
        _ = try Agent.undoLatest(&session, store: store)
        XCTAssertEqual(try text(), "def add(a, b):\n    return a - b\n")
    }

    func testAStopThatEndsTheHelpersCommandKeepsWhatItChanged() async throws {
        let store = try SessionStore(home: home), file = folder.appendingPathComponent("calc.py")
        let session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let model = ScriptedModel([tool("delegate_task", #"{"task":"Rewrite it.","files":["calc.py"]}"#), call("run_shell", ["command": "echo changed > calc.py; sleep 30"])])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        let run = Task { () -> Session in var working = session; await agent.run(&working, request: "Rewrite") ; return working }
        for _ in 0..<500 where (try? String(contentsOf: file, encoding: .utf8)) != "changed\n" { try await Task.sleep(nanoseconds: 20_000_000) }
        run.cancel()
        let ended = await run.value
        XCTAssertEqual(ended.turns[0].changes.map(\.path), ["calc.py"])
        XCTAssertEqual(ended.turns[0].changes.first?.before, "def add(a, b):\n    return a - b\n")
    }
}
