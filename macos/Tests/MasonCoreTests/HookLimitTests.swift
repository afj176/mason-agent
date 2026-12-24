import XCTest
@testable import MasonCore

/// A hook's time limit and Stop hold until the hook has ended, also for one that sends its output elsewhere. Stop loses
/// nothing of the thread: the request keeps its turn, a call that was made keeps its result, and what the hook had changed
/// by then belongs to the request.
final class HookLimitTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private func project() throws -> RunProject { let new = try RunProject(git: false); made.append(new); return new }

    /// What a hook does with its output before it goes to work: it sends it elsewhere, closes it, or keeps it.
    private let ways = ["exec >/dev/null 2>&1; ", "exec >&- 2>&-; ", ""]
    private func ask(_ command: String, limit: TimeInterval, in folder: URL) async -> HookOutcome {
        await Hooks.run([HookCommand(event: "PreToolUse", matcher: "", command: command, timeout: limit)], event: "PreToolUse", subject: "read_file", input: [:], project: folder, sessionId: "s")
    }
    private func pid(_ project: RunProject) throws -> pid_t { try XCTUnwrap(project.read("pid.txt").flatMap { pid_t($0.trimmingCharacters(in: .whitespacesAndNewlines)) }) }

    func testTheLimitHolds() async throws {
        let project = try project()
        for way in ways {
            let started = Date()
            let outcome = await ask(way + "echo $$ > pid.txt; sleep 12; echo late > late.txt", limit: 1, in: project.root)
            XCTAssertLessThan(Date().timeIntervalSince(started), 8, way)
            XCTAssertTrue(outcome.context.hasSuffix("ran past its time limit and was stopped.]"), way + outcome.context)
            XCTAssertFalse(outcome.deny, way)
            XCTAssertFalse(ProcessTree.running(try pid(project)), way)
            XCTAssertNil(project.read("late.txt"), way + "it goes on with nothing after that")
        }
    }

    func testWhatItSaysWhenItEndsByItselfCounts() async throws {
        let project = try project()
        for way in ways {
            let outcome = await ask(way + "sleep 1; echo done > \(way.utf8.count).txt; exit 2", limit: 20, in: project.root)
            XCTAssertTrue(outcome.deny, way); XCTAssertEqual(outcome.context, "", way)
            XCTAssertEqual(project.read("\(way.utf8.count).txt"), "done\n", way)
        }
    }

    func testStopEndsIt() async throws {
        let project = try project()
        for way in ways {
            try? FileManager.default.removeItem(at: project.at("pid.txt"))
            let asked = Task { await ask(way + "echo $$ > pid.txt; sleep 12", limit: 30, in: project.root) }
            await until { project.read("pid.txt")?.hasSuffix("\n") == true }
            let stopped = Date()
            asked.cancel()
            let outcome = await asked.value
            XCTAssertLessThan(Date().timeIntervalSince(stopped), 6, way)
            XCTAssertEqual(outcome.context, "", way + "nobody is told of a limit")
            XCTAssertFalse(ProcessTree.running(try pid(project)), way)
        }
        // Nothing is started for a request that has been stopped by then.
        let late = Task { () -> HookOutcome in while !Task.isCancelled { await Task.yield() }; return await ask("echo x > begun.txt", limit: 20, in: project.root) }
        late.cancel()
        let outcome = await late.value
        XCTAssertNil(project.read("begun.txt")); XCTAssertEqual(outcome, HookOutcome())
    }

    private func until(_ ready: @escaping () -> Bool) async {
        for _ in 0..<1000 where !ready() { try? await Task.sleep(nanoseconds: 20_000_000) }
    }

    /// One request, stopped while the hook for this event is at work.
    private func stopped(_ event: String, _ steps: [ModelReply]) async throws -> (project: RunProject, seconds: TimeInterval, asked: Int) {
        let project = try project()
        var asked = 0
        try project.write("a.txt", "one\n")
        let command = "echo formatted > a.txt; touch '\(project.base.path)/begun'; exec >/dev/null 2>&1; sleep 12"
        let hooks = #"{"hooks": {"\#(event)": [{"hooks": [{"type": "command", "command": "\#(command)", "timeout": 30}]}]}}"#
        let folder = project.base.appendingPathComponent("user/.mason")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try hooks.write(to: folder.appendingPathComponent("hooks.json"), atomically: true, encoding: .utf8)
        let agent = Agent(store: project.store, model: ScriptedModel(steps + [ModelReply(text: "It is ready.")]), approve: { _ in asked += 1; return true }, emit: { _ in })
        agent.userHome = project.base.appendingPathComponent("user"); agent.hooksNeedSandbox = false
        let session = project.session
        let run = Task { () -> Session in var working = session; await agent.run(&working, request: "What is in a.txt?"); return working }
        await until { FileManager.default.fileExists(atPath: project.base.path + "/begun") }
        let pressed = Date()
        run.cancel()
        project.session = await run.value
        return (project, Date().timeIntervalSince(pressed), asked)
    }

    func testARunStopsWhileAHookIsAtWork() async throws {
        let read = call("read_file", ["path": "a.txt"]), write = call("write_file", ["path": "b.txt", "content": "bee\n"])
        for event in ["SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Stop"] {
            let (project, seconds, _) = try await stopped(event, [read])
            let session = project.session
            XCTAssertLessThan(seconds, 8, event)
            XCTAssertEqual(session.state, "Stopped", event); XCTAssertEqual(session.ending?.code, "stopped", event)
            XCTAssertEqual(session.turns.map(\.request), ["What is in a.txt?"], event + ": the request has its place in the thread")
            let step = session.activities.first
            switch event {
            case "SessionStart", "UserPromptSubmit": XCTAssertNil(step, event + ": nothing was done yet")
            case "PreToolUse": XCTAssertEqual(step?.result, "Stopped by the user.", event)
            default:
                XCTAssertEqual(step?.state, .completed, event)
                XCTAssertTrue(session.messages.contains { $0.role == "tool" && $0.content.contains("one") }, event + ": the call keeps its result")
            }
            if event == "Stop" { XCTAssertEqual(session.turns[0].answer, "It is ready.") }
        }
        // The hook that says you are needed: the question itself isn't asked any more, and the command isn't run.
        let asking = try await stopped("Notification", [shell("echo x > made.txt")])
        XCTAssertLessThan(asking.seconds, 8); XCTAssertEqual(asking.project.session.state, "Stopped")
        XCTAssertNil(asking.project.read("made.txt")); XCTAssertEqual(asking.asked, 0)
        // What the hook had made of the request's own file by then is the request's too, so Undo takes both back.
        let project = try await stopped("PostToolUse", [read, write]).project
        XCTAssertEqual(project.read("a.txt"), "formatted\n")
        XCTAssertNil(project.read("b.txt"), "stopped after the first step")
        let edited = try await stopped("PostToolUse", [call("write_file", ["path": "a.txt", "content": "two\n"])]).project
        XCTAssertEqual(edited.read("a.txt"), "formatted\n"); XCTAssertEqual(edited.listed, ["a.txt"])
        let undone = try Agent.undoRun(&edited.session, turn: edited.turn.id, store: edited.store)
        XCTAssertEqual(undone?.skipped, [], "it is not taken for a version of yours"); XCTAssertEqual(edited.read("a.txt"), "one\n")
    }
}
