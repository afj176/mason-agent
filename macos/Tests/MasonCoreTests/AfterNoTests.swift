import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §8: within a run a "no" is remembered for that host, for exactly that command and for exactly that
/// edit, until the user writes a message or answers a question. The model hears the same words again; the user is asked once.
final class AfterNoTests: XCTestCase {
    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-after-no-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// One session in a project with a.txt and the folder web, and every question the user was asked in it.
    final class Desk {
        var session: Session
        let store: SessionStore, home: URL
        var asked: [ApprovalRequest] = []
        init(_ base: URL, _ permission: Permission) throws {
            let folder = base.appendingPathComponent("project-" + UUID().uuidString)
            home = base.appendingPathComponent("home-" + UUID().uuidString)
            try FileManager.default.createDirectory(at: folder.appendingPathComponent("web"), withIntermediateDirectories: true)
            try "one\ntwo\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
            store = try SessionStore(home: home)
            session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission)
        }
        /// An agent whose user answers with `answer`, given the question and how many were asked so far.
        func agent(_ model: ScriptedModel, _ answer: @escaping (ApprovalRequest, Int) -> Bool) -> Agent {
            Agent(store: store, model: model, approve: { [unowned self] request in asked.append(request); return answer(request, asked.count) }, emit: { _ in })
        }
        func text(_ path: String) -> String? { try? String(contentsOfFile: session.workspace + "/" + path, encoding: .utf8) }
        func steps(_ tool: String) -> [Activity] { session.activities.filter { $0.tool == tool } }
        func states(_ tool: String) -> [Activity.State] { steps(tool).map(\.state) }
    }
    /// A run in which the model makes the calls one after another, one a reply, and then answers.
    func work(_ calls: [ModelReply], _ permission: Permission = .reviewEdits, _ answer: @escaping (ApprovalRequest) -> Bool) async throws -> Desk {
        let desk = try Desk(base, permission)
        await desk.agent(ScriptedModel(calls + [ModelReply(text: "Done.")])) { request, _ in answer(request) }.run(&desk.session, request: "Do it.")
        return desk
    }
    func call(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: CutOffReplyTests.json(arguments))])
    }
    func edit(_ from: String, _ to: String) -> ModelReply { call("edit_file", ["path": "a.txt", "old_text": from, "new_text": to]) }
    func page(_ name: String) -> ModelReply { call("web_fetch", ["url": "https://docs.example.org/" + name]) }

    // MARK: exactly that edit

    func testADifferentEditOfTheSameFileIsANewQuestion() async throws {
        let desk = try await work([edit("one", "ONE"), edit("one", "ONE"), edit("two", "ZWEI")]) { $0.detail.contains("ZWEI") }
        XCTAssertEqual(desk.asked.count, 2, "\(desk.asked.map(\.detail))")
        XCTAssertEqual(desk.states("edit_file"), [.denied, .denied, .completed])
        XCTAssertEqual(desk.steps("edit_file").first?.result, desk.steps("edit_file").dropFirst().first?.result, "the model hears the same words again")
        XCTAssertEqual(desk.text("a.txt"), "one\nZWEI\n")
        XCTAssertEqual(desk.session.state, "Completed", desk.session.detail)
    }

    func testANewFileIsRememberedByItsTextAndItsPlace() async throws {
        func write(_ path: String, _ text: String) -> ModelReply { call("write_file", ["path": path, "content": text]) }
        let desk = try await work([write("new.txt", "first"), write("./new.txt", "first"), write("new.txt", "second"), write("other.txt", "first")]) { $0.detail.contains("second") }
        XCTAssertEqual(desk.asked.map(\.title), ["Create new.txt", "Create new.txt", "Create other.txt"], "the same file written another way is the same question")
        XCTAssertEqual(desk.states("write_file"), [.denied, .denied, .completed, .denied])
        XCTAssertEqual(desk.text("new.txt"), "second")
        XCTAssertNil(desk.text("other.txt"))
    }

    func testSeveralChangesAndAPatchAreRememberedByTheirText() async throws {
        func changes(_ to: String) -> ModelReply {
            call("edit_file", ["path": "a.txt", "edits": [["old_text": "one", "new_text": to], ["old_text": "two", "new_text": to + " again"]]])
        }
        let several = try await work([changes("1"), changes("1"), changes("uno")]) { $0.detail.contains("uno") }
        XCTAssertEqual(several.asked.count, 2)
        XCTAssertEqual(several.text("a.txt"), "uno\nuno again\n")

        func patch(_ to: String, _ end: String = "") -> String { "*** Begin Patch\n*** Update File: a.txt\n@@\n-one\n+" + to + "\n*** End Patch" + end }
        let patched = try await work([call("apply_patch", ["input": patch("ONE")]), call("apply_patch", ["patch": patch("ONE", "\n")]), call("apply_patch", ["input": patch("uno")])]) { $0.detail.contains("uno") }
        XCTAssertEqual(patched.asked.count, 2)
        XCTAssertEqual(patched.text("a.txt"), "uno\ntwo\n")
    }

    func testSayingNoToDifferentEditsOfOneFileIsNotAModelThatIsStuck() async throws {
        let desk = try await work([edit("one", "1"), edit("one", "2"), edit("one", "3"), edit("one", "4")]) { _ in false }
        XCTAssertEqual(desk.asked.count, 4)
        XCTAssertEqual(desk.session.state, "Completed", desk.session.detail)
        XCTAssertEqual(desk.session.turns.last?.answer, "Done.")
    }

    func testAModelThatOnlyRepeatsWhatWasDeclinedIsStoppedAfterOneQuestion() async throws {
        let desk = try await work([edit("one", "1"), edit("one", "1"), edit("one", "1"), edit("one", "1")]) { _ in false }
        XCTAssertEqual(desk.asked.count, 1)
        XCTAssertNotEqual(desk.session.state, "Completed")
        XCTAssertEqual(desk.session.ending?.code, "model_stuck")
    }

    // MARK: exactly that command

    func testACommandIsRememberedWithItsFolder() async throws {
        func run(_ command: String, _ more: [String: Any] = [:]) -> ModelReply { call("run_command", more.merging(["command": command]) { a, _ in a }) }
        let desk = try await work([run("echo a"), run("echo a", ["timeout_seconds": 20]), run("echo a", ["directory": "web"]), run("echo a", ["directory": "./web/"]), run("echo b")], .workspaceEdits) { $0.title == "echo b" }
        XCTAssertEqual(desk.asked.map(\.title), ["echo a", "echo a", "echo b"], "another time limit is the same command, another folder is not")
        XCTAssertEqual(desk.states("run_command"), [.denied, .denied, .denied, .denied, .completed])
        XCTAssertEqual(desk.session.state, "Completed", desk.session.detail)

        func program(_ folder: String) -> ModelReply { call("run_command", ["program": "echo", "arguments": ["a"], "directory": folder]) }
        let programs = try await work([program("."), program("web"), program("web")], .workspaceEdits) { _ in false }
        XCTAssertEqual(programs.asked.count, 2)
    }

    // MARK: that host

    func testAHostIsAskedAboutOnceWhateverThePageOrTheCommand() async throws {
        let desk = try Desk(base, .auto)
        let model = ScriptedModel([page("one"), page("two"), call("web_fetch", ["url": "https://other.example.org/"]), ModelReply(text: "Done.")])
        let agent = desk.agent(model) { _, _ in false }
        agent.webTransport = FakeWeb(); agent.webResolve = { _ in [[93, 184, 216, 34]] }
        // A command that asks for the host after the page was refused.
        var reached: String?
        let session = desk.session
        model.onRequest = { [unowned agent] number in
            guard number == 4, let relay = agent.relay(session) else { return }
            reached = try? RelayClient.connect("docs.example.org:443", through: relay)
        }
        await agent.run(&desk.session, request: "Do it.")
        XCTAssertEqual(desk.asked.map(\.subject), ["docs.example.org", "other.example.org"])
        XCTAssertEqual(desk.states("web_fetch"), [.denied, .denied, .denied])
        XCTAssertEqual(reached?.contains("403"), true, "a command does not reach it either: \(reached ?? "no relay")")
    }

    // MARK: a call of an MCP server

    func testACallOfAServerIsRememberedWithItsArguments() async throws {
        let desk = try Desk(base, .auto)
        try Mcp.save([McpServer(name: "notes", endpoint: "http://127.0.0.1:9/mcp", tools: ["find"])], home: desk.home)
        func find(_ words: String) -> ModelReply { call("mcp_call", ["server": "notes", "tool": "find", "arguments_json": "{\"words\": \"\(words)\"}"]) }
        let agent = desk.agent(ScriptedModel([find("a"), find("b"), find("a"), ModelReply(text: "Done.")])) { _, _ in false }
        agent.userHome = desk.home
        await agent.run(&desk.session, request: "Do it.")
        XCTAssertEqual(desk.asked.map(\.subject), ["notes/find", "notes/find"])
        XCTAssertEqual(desk.states("mcp_call"), [.denied, .denied, .denied])
    }

    // MARK: what clears it

    func testAMessageWhileTheModelWorksClearsIt() async throws {
        let desk = try Desk(base, .reviewEdits)
        let model = ScriptedModel([edit("one", "ONE"), edit("one", "ONE"), edit("one", "ONE"), ModelReply(text: "Done.")])
        let agent = desk.agent(model) { _, count in count > 1 }
        model.onRequest = { [unowned agent] number in if number == 2 { try? agent.sendWhileRunning("Do make that edit after all.", steer: true) } }
        await agent.run(&desk.session, request: "Do it.")
        XCTAssertEqual(desk.asked.count, 2)
        XCTAssertEqual(desk.states("edit_file"), [.denied, .denied, .completed], "from the step that reads the message")
        XCTAssertEqual(desk.text("a.txt"), "ONE\ntwo\n")

        let hosts = try Desk(base, .workspaceEdits)
        let reader = ScriptedModel([page("1"), page("2"), page("3"), ModelReply(text: "Done.")])
        let other = hosts.agent(reader) { _, _ in false }
        other.webTransport = FakeWeb(); other.webResolve = { _ in [[93, 184, 216, 34]] }
        reader.onRequest = { [unowned other] number in if number == 2 { try? other.sendWhileRunning("You may read it.", steer: true) } }
        await other.run(&hosts.session, request: "Do it.")
        XCTAssertEqual(hosts.asked.count, 2, "a declined host is asked about again too")
        XCTAssertEqual(hosts.session.state, "Completed", hosts.session.detail)
    }

    func testAnAnswerToAQuestionAndANewRequestClearIt() async throws {
        let desk = try Desk(base, .reviewEdits)
        let model = ScriptedModel([edit("one", "ONE"), call("ask_user", ["question": "Shall I make the edit?"]), edit("one", "ONE"), ModelReply(text: "Done."), edit("two", "TWO"), ModelReply(text: "Done.")])
        let agent = desk.agent(model) { _, count in count == 2 }
        await agent.run(&desk.session, request: "Do it.")
        XCTAssertEqual(desk.asked.count, 1)
        await agent.run(&desk.session, request: "Yes")
        XCTAssertEqual(desk.asked.count, 2)
        XCTAssertEqual(desk.text("a.txt"), "ONE\ntwo\n")
        await agent.run(&desk.session, request: "Now the other one.")
        XCTAssertEqual(desk.asked.count, 3)
    }

    // MARK: helpers

    func testAHelperSharesWhatWasDeclined() async throws {
        let desk = try Desk(base, .reviewEdits)
        let helper = call("delegate_task", ["task": "Change one to ONE in a.txt.", "files": ["a.txt"]])
        let model = ScriptedModel([edit("one", "ONE"), helper,
                                   edit("one", "ONE"), edit("two", "TWO"), ModelReply(text: "I could not."), // the helper
                                   edit("two", "TWO"), ModelReply(text: "Done.")])
        await desk.agent(model) { _, _ in false }.run(&desk.session, request: "Do it.")
        XCTAssertEqual(desk.asked.map { $0.detail.contains("TWO") }, [false, true],
                       "a helper knows what was declined before it started, and the run knows what was declined while it worked: \(desk.asked.map(\.detail))")
        XCTAssertEqual(desk.states("edit_file"), [.denied, .denied])
        XCTAssertEqual(desk.session.state, "Completed", desk.session.detail)
    }

    // MARK: a repeat is quiet

    func testARepeatNeverSaysTheUserIsNeeded() async throws {
        let desk = try Desk(base, .workspaceEdits)
        try FileManager.default.createDirectory(at: desk.home.appendingPathComponent(".mason"), withIntermediateDirectories: true)
        try #"{"hooks": {"Notification": [{"hooks": [{"type": "command", "command": "echo asked >> notified"}]}]}}"#
            .write(to: desk.home.appendingPathComponent(".mason/hooks.json"), atomically: true, encoding: .utf8)
        let agent = desk.agent(ScriptedModel([call("run_command", ["command": "echo a"]), call("run_command", ["command": "echo a", "timeout_seconds": 9]), ModelReply(text: "Done.")])) { _, _ in false }
        agent.userHome = desk.home
        await agent.run(&desk.session, request: "Do it.")
        XCTAssertEqual(desk.asked.count, 1)
        XCTAssertEqual(desk.text("notified"), "asked\n", "the hook that tells the user they are needed runs once")
    }
}

/// Asks a relay for a host the way a command does, and returns the first line of its answer.
enum RelayClient {
    static func connect(_ target: String, through relay: NetworkRelay) throws -> String {
        let process = Process(), output = Pipe()
        process.executableURL = URL(fileURLWithPath: "/bin/bash")
        process.arguments = ["-c", "exec 3<>/dev/tcp/127.0.0.1/\(relay.port); printf 'CONNECT \(target) HTTP/1.1\\r\\n\\r\\n' >&3; head -n 1 <&3"]
        process.standardOutput = output; process.standardError = FileHandle.nullDevice
        try process.run()
        process.waitUntilExit()
        return String(decoding: output.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
    }
}
