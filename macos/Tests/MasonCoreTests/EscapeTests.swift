import XCTest
@testable import MasonCore

/// "Esc to stop" holds for as long as it is shown (docs/design/review-fixes.md §25), and one session at a time uses the
/// computer, whichever tool it uses it with.
final class EscapeTests: XCTestCase {
    var base: URL!
    var home: URL { base.appendingPathComponent("home") }

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-esc-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base.appendingPathComponent("project"), withIntermediateDirectories: true)
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func start(_ replies: [ModelReply], _ fake: FakeComputer, answers: [Int] = [], asked: Box2<[ApprovalRequest]> = Box2([])) throws -> (Agent, ScriptedModel, Session) {
        let store = try SessionStore(home: home), model = ScriptedModel(replies)
        let session = try store.create(workspace: try Workspace(path: base.appendingPathComponent("project").path).root.path, permission: .workspaceEdits)
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        var picks = answers
        agent.choose = { request in asked.value.append(request); return picks.isEmpty ? 2 : picks.removeFirst() }
        agent.computer = fake; agent.visionPinned = true
        return (agent, model, session)
    }
    let look = actions([["action": "screenshot"]]), find = callJSON("app_find", ["app": "Paint"]), press = callJSON("app_act", ["id": "c1", "operation": "press"])

    func testEscWhileTheModelThinksStopsTheRun() async throws {
        let fake = FakeComputer()
        var (agent, model, session) = try start([look, look, ModelReply(text: "never said")], fake)
        // The model takes ten seconds over its second step; Esc comes at its start.
        model.onRequest = { if $0 == 2 { model.delay = 10_000_000_000; fake.escape?() } }
        let started = Date()
        await agent.run(&session, request: "Look at Paint")
        XCTAssertLessThan(Date().timeIntervalSince(started), 5)
        XCTAssertEqual(session.state, "Stopped"); XCTAssertEqual(session.ending?.code, "stopped")
        XCTAssertEqual(model.seen.count, 2)
        XCTAssertFalse(fake.watching)
        XCTAssertNil(ComputerLock.owner(home: home))
    }

    func testEscDuringAnotherStepStopsItAndNothingWaitingIsStarted() async throws {
        let fake = FakeComputer()
        var (agent, model, session) = try start([look, call("run_shell", ["command": "touch running; sleep 30"]), ModelReply(text: "never said")], fake)
        let running = base.appendingPathComponent("project/running").path, asking = agent
        let pressing = Task {
            for _ in 0..<500 where !FileManager.default.fileExists(atPath: running) { try await Task.sleep(nanoseconds: 20_000_000) }
            try asking.sendWhileRunning("And then this", steer: true)
            fake.escape?()
        }
        let started = Date()
        await agent.run(&session, request: "Look at Paint")
        try await pressing.value
        XCTAssertLessThan(Date().timeIntervalSince(started), 15)
        XCTAssertEqual(session.state, "Stopped")
        XCTAssertEqual(model.seen.count, 2, "a message sent before Esc does not start another turn, as with Stop")
        XCTAssertEqual(session.pendingInput?.map(\.text), ["And then this"], "it waits in the session")
    }

    func testAnAppsControlTakesTheComputerLikeEveryOtherAction() async throws {
        // Another session has the computer: nothing is pressed until the user says so.
        XCTAssertTrue(ComputerLock.acquire(home: home, session: UUID()))
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        var (agent, _, session) = try start([find, press, press, ModelReply(text: "ok")], fake, answers: [2, 0], asked: asked)
        let mine = session.id, home = home
        final class Holder: @unchecked Sendable { var held: Bool? }
        let holder = Holder()
        fake.onAct = { holder.held = ComputerLock.holds(home: home, session: mine) }
        await agent.run(&session, request: "Press Save")
        XCTAssertEqual(asked.value.map(\.title), [ComputerWords.busy, ComputerWords.busy])
        XCTAssertEqual(session.activities[1].result, ComputerWords.busy)
        XCTAssertTrue(session.activities[2].result.hasPrefix("Pressed Save in Paint."), session.activities[2].result)
        XCTAssertEqual(fake.done, ["press c1 "])
        XCTAssertEqual(holder.held, true)
        XCTAssertNil(ComputerLock.owner(home: home), "the lock is free again at the end")
    }

    func testEscBeforeAnAppsControlIsUsedLeavesItAlone() async throws {
        let fake = FakeComputer()
        var (agent, model, session) = try start([find, press, press, ModelReply(text: "never said")], fake)
        // Esc comes as the first press is done: the second is never reached.
        fake.onAct = { fake.escape?() }
        await agent.run(&session, request: "Press Save twice")
        XCTAssertEqual(fake.done, ["press c1 "])
        XCTAssertEqual(session.state, "Stopped")
        XCTAssertEqual(model.seen.count, 2)
    }
}
