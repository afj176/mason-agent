import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §7: whatever a tool runs into is that tool's result, with the output so far, and the run goes
/// on. Only Stop, a limit or a problem in Mason itself ends a run, and nothing but Stop looks like the user's stop.
final class ToolFailureTests: XCTestCase {
    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-failure-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// A new session in a project with one file, a.txt.
    func session(_ permission: Permission = .workspaceEdits) throws -> (store: SessionStore, session: Session) {
        let folder = base.appendingPathComponent("project-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "alpha\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }
    func agent(_ store: SessionStore, _ model: ChatModel) -> Agent { Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }) }
    func call(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: CutOffReplyTests.json(arguments))])
    }

    func testACommandOverItsLimitIsAFailedStepWithItsOutput() async throws {
        var (store, session) = try session()
        let model = ScriptedModel([call("run_command", ["command": "echo started; sleep 30", "timeout_seconds": 1]), ModelReply(text: "Done.")])
        await agent(store, model).run(&session, request: "Do it.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.turns.last?.answer, "Done.")
        let step = try XCTUnwrap(session.activities.last)
        XCTAssertEqual(step.state, .failed)
        XCTAssertTrue(step.result.contains("started") && step.result.contains("[Stopped: the command exceeded 1 seconds.]"), step.result)
        XCTAssertTrue(model.seen[1].last?.content.contains("started") == true, "the model reads what it printed until then")
    }

    /// A command asks for a host: the time the user thinks about it is not the command's.
    func testAQuestionThatWaitsDoesNotUseUpACommandsLimit() async throws {
        let relay = try NetworkRelay(approve: { _ in Thread.sleep(forTimeInterval: 2); return false }, resolve: { _ in [] })
        defer { relay.stop() }
        let folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let ask = "exec 3<>/dev/tcp/127.0.0.1/\(relay.port); printf 'CONNECT docs.example.org:443 HTTP/1.1\\r\\n\\r\\n' >&3; head -n 1 <&3"
        let answered = try await Shell.run("/bin/bash -c " + Shell.quote(ask), in: try Workspace(path: folder.path), sandboxed: false, timeout: 1, network: relay)
        XCTAssertFalse(answered.timedOut, answered.output)
        XCTAssertTrue(answered.output.contains("403"), answered.output)
        // Once it is answered, the limit counts again.
        let slow = try await Shell.run("/bin/bash -c " + Shell.quote(ask + "; sleep 30"), in: try Workspace(path: folder.path), sandboxed: false, timeout: 1, network: relay)
        XCTAssertTrue(slow.timedOut)
    }

    func testAQuestionAboutAPageDoesNotUseUpTheRequestsTime() async throws {
        var (store, session) = try session()
        let web = FakeWeb()
        web.page("https://docs.example.org/a", "Read it.", type: "text/plain")
        let agent = Agent(store: store, model: ScriptedModel([call("web_fetch", ["url": "https://docs.example.org/a"]), ModelReply(text: "Done.")]), approve: { _ in
            try? await Task.sleep(nanoseconds: 1_600_000_000)
            return true
        }, emit: { _ in })
        agent.webTransport = web; agent.webResolve = { _ in [[93, 184, 216, 34]] }
        agent.timeLimit = 1
        await agent.run(&session, request: "Read the page.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertTrue(session.activities.last?.result.contains("Read it.") == true, session.activities.last?.result ?? "")
    }

    /// A model whose helper is given up by itself: a request that ends as cancelled although nobody pressed Stop.
    final class GivenUp: ChatModel {
        let name = "given up"
        var steps: [ModelReply?]
        init(_ steps: [ModelReply?]) { self.steps = steps; Agent.checksAlongside = false }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            guard let reply = steps.removeFirst() else { throw CancellationError() }
            return reply
        }
    }

    func testAStepThatWasGivenUpIsNotTheUsersStop() async throws {
        var (store, session) = try session()
        let ask = call("delegate_readonly", ["question": "What is in it?", "paths": ["a.txt"]])
        await agent(store, GivenUp([call("enable_tools", ["group": "code"]), ask, nil, ModelReply(text: "Done.")])).run(&session, request: "Look into it.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        let step = try XCTUnwrap(session.activities.last { $0.tool == "delegate_readonly" })
        XCTAssertEqual(step.state, .failed)
        XCTAssertEqual(step.result, "This did not finish in the time Mason gives it, so it was stopped. Try something smaller, or another way.")
    }

    func testAModelThatGaveUpIsNotTheUsersStop() async throws {
        var (store, session) = try session()
        await agent(store, GivenUp([nil])).run(&session, request: "Look into it.")
        XCTAssertEqual(session.state, "Failed")
        XCTAssertEqual(session.ending?.code, "model_unavailable")
        XCTAssertEqual(session.detail, "The model stopped answering before it finished its response.")
    }

    func testAChatStepThatWasGivenUpIsNotTheUsersStop() async throws {
        let home = base.appendingPathComponent("home"), chats = try ChatStore(home: home), web = FakeWeb()
        web.failing = CancellationError()
        var conversation = try chats.create()
        let tools = ChatTools(home: home, approve: { _ in .once })
        tools.webTransport = web; tools.webResolve = { _ in [[93, 184, 216, 34]] }
        let model = ScriptedModel([call("web_search", ["query": "tide tables"]), ModelReply(text: "I could not look it up.")])
        try await Chat.send(&conversation, text: "When is high tide?", model: model, store: chats, tools: tools) { _ in }
        XCTAssertEqual(conversation.messages.last?.content, "I could not look it up.")
        XCTAssertFalse(conversation.messages.contains { $0.content.contains("Stopped by the user") }, conversation.messages.map(\.content).joined(separator: "\n"))
    }

    func testTheRequestsLimitDoesNotLookLikeTheUsersStop() async throws {
        var (store, session) = try session()
        let agent = agent(store, ScriptedModel([call("run_command", ["command": "sleep 30"]), ModelReply(text: "Done.")]))
        agent.timeLimit = 1
        await agent.run(&session, request: "Do it.")
        XCTAssertEqual(session.ending?.code, "time_limit")
        XCTAssertEqual(session.activities.last?.result, "Stopped at the request's time limit.")
    }

    func testStopStillEndsTheRunAtOnce() async throws {
        let (store, made) = try session()
        let agent = agent(store, ScriptedModel([call("run_command", ["command": "sleep 30"]), ModelReply(text: "Done.")]))
        let running = Task { () -> Session in var session = made; await agent.run(&session, request: "Do it."); return session }
        try await Task.sleep(nanoseconds: 700_000_000)
        let pressed = Date()
        running.cancel()
        let session = await running.value
        XCTAssertLessThan(Date().timeIntervalSince(pressed), 5)
        XCTAssertEqual(session.ending?.code, "stopped")
        XCTAssertEqual(session.activities.last?.result, "Stopped by the user.")
    }

    /// What the model does wrong goes back to it, one step at a time.
    func testWhatTheModelAsksWronglyGoesBackToIt() async throws {
        for (how, calls, said) in [
            ("a question without its words", [call("ask_user", ["options": ["A", "B"]])], "ask_user needs a question."),
            ("a question whose answers cannot be read", [call("ask_user", ["question": "Which?", "options": [1, 2]])], "2–4 different short answers"),
            ("two finishes in one reply", [ModelReply(toolCalls: [ToolCall(id: "1", name: "finish", arguments: "{}"), ToolCall(id: "2", name: "finish", arguments: "{}")])], "Unknown tool finish."),
            ("folders that are not there", ["src/one", "src/two", "lib"].map { call("list_files", ["path": $0]) }, "src/one does not exist."),
        ] {
            var (store, session) = try session()
            await agent(store, ScriptedModel(calls + [ModelReply(text: "Done.")])).run(&session, request: "Look into it.")
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertEqual(session.turns.last?.answer, "Done.", how)
            XCTAssertTrue(session.activities.first?.state == .failed && session.activities.first?.result.contains(said) == true, how + ": " + (session.activities.first?.result ?? ""))
        }
        var (store, session) = try session()
        await agent(store, ScriptedModel(["../one", "../two", "../three"].map { call("read_file", ["path": $0]) } + [ModelReply(text: "Done.")])).run(&session, request: "Look into it.")
        XCTAssertEqual(session.ending?.code, "model_stuck", "paths outside the project, one after another, still stop the run")
    }
}
