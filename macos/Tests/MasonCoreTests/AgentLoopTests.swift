import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// docs/design/agent-loop.md: the model decides, Mason stays out of the way.
final class AgentLoopTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-loop-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws {
        Agent.overwriteNeedsSeen = false
        try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
    }

    func write(_ path: String, _ text: String) throws {
        let url = folder.appendingPathComponent(path)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: url, atomically: true, encoding: .utf8)
    }

    func newSession(_ permission: Permission = .workspaceEdits) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }

    // MARK: §1 finishing

    func testAFailedCommandIsInformationAndNoChecksArePlannedUnasked() async throws {
        var (autoStore, auto) = try newSession(.auto)
        let answering = ScriptedModel([ModelReply(text: "It is a parser.")])
        await Agent(store: autoStore, model: answering, approve: { _ in true }, emit: { _ in }).run(&auto, request: "What is this project?")
        XCTAssertEqual(answering.seen.count, 1, "no model call plans acceptance checks before the request")
        XCTAssertEqual(auto.ending?.code, "done", "a question gets an answer in every mode")
        var (store, session) = try newSession()
        let model = ScriptedModel([call("run_shell", ["command": "exit 3"]), ModelReply(text: "The command fails; nothing else to do.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Run it and tell me")
        XCTAssertEqual(model.seen.count, 2, "no extra round after the answer")
        XCTAssertTrue(model.seen[1].last!.content.hasPrefix("exit 3"), model.seen[1].last!.content)
        XCTAssertEqual(session.state, "Completed")
        XCTAssertEqual(session.turns.last?.answer, "The command fails; nothing else to do.")
        let workspace = try Workspace(path: folder.path)
        XCTAssertFalse(Agent.wantsAcceptance("Make the button blue", workspace: workspace))
        XCTAssertTrue(Agent.wantsAcceptance("Make the button blue and run acceptance checks", workspace: workspace))
        try write("mason.acceptance.json", "{}")
        XCTAssertTrue(Agent.wantsAcceptance("Make the button blue", workspace: workspace), "the project defines them")
    }

    // MARK: §2 after the model is done

    func testProveChangesWithTestsIsOffByDefaultAndChecksHandBackAtMostOnce() async throws {
        XCTAssertEqual(Agent.proveSettingTitle, "Prove changes with tests")
        // Two findings in a row: only the first hands the work back; the second answer is final.
        var (store, session) = try newSession()
        let model = ScriptedModel([call("write_file", ["path": "a.txt", "content": "one"]), ModelReply(text: "Done."),
                                   call("write_file", ["path": "a.txt", "content": "two"]), ModelReply(text: "Done again.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.reviewer = ScriptedModel([ModelReply(text: #"{"comments": [{"path": "a.txt", "line": 1, "quote": "one", "note": "Should say two."}]}"#)])
        await agent.run(&session, request: "Write a.txt")
        let handed = session.messages.filter { $0.role == "user" && $0.content.hasPrefix("Mason checked your work") }
        XCTAssertLessThanOrEqual(handed.count, 1, "all checks together hand back at most once")
        XCTAssertFalse(session.activities.contains { $0.tool == "test_proof" }, "the test proof is off unless the user turns it on")
        XCTAssertEqual(session.state, "Completed")
        XCTAssertTrue(Agent.handBack(["x"]).hasSuffix("Fix what is real, then answer again."))
        XCTAssertTrue(Agent.isTestCommand("swift test --filter X") && Agent.isTestCommand("npm test") && Agent.isTestCommand("python -m pytest -q"))
        XCTAssertFalse(Agent.isTestCommand("ls tests"))
    }

    func testTheBeforeRunIsInATemporaryWorktreeAndTheUsersFilesAreUntouched() async throws {
        let workspace = try Workspace(path: folder.path)
        let unittest = try XCTUnwrap(TestFrameworks.catalog.first { $0.key == "unittest" })
        try XCTSkipIf(TestFrameworks.findProgram(unittest, folder: workspace.root.path) == nil, "no Python on this computer")
        try write("calc.py", "def total(xs):\n    return sum(xs) - 1\n")
        try write("test_calc.py", "import unittest\nfrom calc import total\n\nclass T(unittest.TestCase):\n    def test_one(self):\n        self.assertEqual(total([1]), 0)\n")
        let made = try await Shell.run("git init -q && git add -A && git -c user.name=t -c user.email=t@t.invalid commit -qm start", in: workspace, sandboxed: false)
        try XCTSkipIf(made.exitCode != 0, "git is not available")
        let start = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write("calc.py", "def total(xs):\n    return sum(xs)\n")
        try write("test_calc.py", "import unittest\nfrom calc import total\n\nclass T(unittest.TestCase):\n    def test_total(self):\n        self.assertEqual(total([1, 2]), 3)\n")
        let folders = Folders()
        var context = TestProofContext(workspace: workspace, home: home, startSnapshot: start.id) { line, folder, limit in
            folders.add(folder)
            // While the before run goes on, the user's own file still holds the change.
            if folder.contains("/before") { folders.userFile = try? workspace.read("calc.py") }
            let r = try await Shell.run(line, in: workspace, sandboxed: false, timeout: limit, folder: URL(fileURLWithPath: folder))
            return TestCommandResult(exitCode: Int(r.exitCode), output: r.output, timedOut: r.timedOut, truncated: r.truncated)
        }
        context.git = { arguments in try await Experiments.git(workspace, arguments, identity: false) }
        let proof = try await TestProof.prove(context)
        XCTAssertTrue(proof?.tests.contains { $0.id.hasSuffix("test_total") && $0.verdict == TestVerdicts.proven } == true, "\(String(describing: proof))")
        XCTAssertTrue(folders.list.contains { $0.contains(".mason-sandbox/test-proof-") && $0.hasSuffix("/before") }, "\(folders.list)")
        XCTAssertEqual(folders.userFile, "def total(xs):\n    return sum(xs)\n", "the before run never puts the old code in the user's files")
        let trees = try await Experiments.git(workspace, ["worktree", "list"], identity: false)
        XCTAssertEqual(trees.split(separator: "\n").count, 1, "the temporary worktree is gone: \(trees)")
    }

    // MARK: §3 a system message that doesn't change

    func testTheSystemMessageStaysTheSameAndPerRequestContextLeadsTheUserMessage() async throws {
        var (store, session) = try newSession()
        let first = ScriptedModel([call("update_plan", ["plan": "x"]), ModelReply(text: "One.")])
        first.replies[0] = ModelReply(toolCalls: [ToolCall(id: "p", name: "update_plan", arguments: #"{"plan": [{"step": "Read", "status": "in_progress"}]}"#)])
        await Agent(store: store, model: first, approve: { _ in true }, emit: { _ in }).run(&session, request: "First")
        let second = ScriptedModel([ModelReply(text: "Two.")])
        await Agent(store: store, model: second, approve: { _ in true }, emit: { _ in }).run(&session, request: "Second")
        XCTAssertEqual(first.seen[0][0].content, second.seen[0][0].content, "the same system message for the whole session")
        let asked = second.seen[0].last!.content
        XCTAssertTrue(asked.hasPrefix("[Context for this request]"), asked)
        XCTAssertTrue(asked.contains("Your plan so far") && asked.contains("Access level:") && asked.hasSuffix("Second"), asked)
    }

    // MARK: §4 native tools everywhere

    func testAServerThatRejectsToolsGetsThemAsJsonInTheSystemMessage() async throws {
        let refused = #"{"error":{"message":"tools are not supported by this model"}}"#
        let server = try CannedHTTPServer([
            "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\nContent-Length: \(refused.utf8.count)\r\nConnection: close\r\n\r\n" + refused,
            CannedHTTPServer.stream([#"{"name": "read_file", "arguments": {"path": "a.txt"}}"#]),
        ])
        defer { server.stop() }
        let model = try OpenAIClient(ModelEndpoint(url: server.url, model: "canned"))
        let tools = [ToolSpec(name: "read_file", description: "Read a file.", parameters: ["type": "object", "properties": ["path": ["type": "string"]]])]
        let reply = try await model.stream(messages: [ChatMessage(role: "system", content: "sys"), ChatMessage(role: "user", content: "hi")], tools: tools) { _ in }
        XCTAssertTrue(model.toolsRejected)
        XCTAssertEqual(server.count, 2)
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: reply.text, tools: tools).calls.first?.name, "read_file")
        let body = model.requestBody(messages: [ChatMessage(role: "user", content: "x")], tools: tools)
        XCTAssertNotNil(body["tools"], "every server gets tools[] until it refuses them")
        XCTAssertNil(body["temperature"], "sampling is the model's and the server's own")
        let converted = OpenAIClient.jsonToolMessages([ChatMessage(role: "system", content: "sys"), ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: "1", name: "read_file", arguments: #"{"path":"a"}"#)]),
                                                       ChatMessage(role: "tool", content: "text", toolCallId: "1")], tools: tools)
        XCTAssertTrue(converted[0].content.contains("- read_file: Read a file."))
        XCTAssertEqual(converted.map(\.role), ["system", "assistant", "user"])
    }

    // MARK: §5 a lean prompt

    func testSandboxTextOnlyAtAutoAndTheBrowserCheckOnlyForPages() throws {
        var session = Session(workspace: folder.path)
        session.permission = .workspaceEdits
        XCTAssertFalse(Agent.levelContext(session).contains("macOS sandbox"))
        XCTAssertFalse(Agent.systemPrompt(session).contains("macOS sandbox"))
        session.permission = .auto
        XCTAssertTrue(Agent.levelContext(session).contains("macOS sandbox"))
        XCTAssertFalse(Agent.aboutAPage("Fix the parser's off-by-one", session: session))
        XCTAssertTrue(Agent.aboutAPage("Make index.html show the total", session: session))
        let workspace = try Workspace(path: folder.path)
        XCTAssertFalse(Agent.extraTools(session: session, workspace: workspace, aboutPage: false).contains { $0.name == "check_page" })
    }

    // MARK: §6 no hidden limits

    func testLongTextBesideACallIsNeverRefused() async throws {
        let long = String(repeating: "Why is this needed? ", count: 300)
        XCTAssertTrue(try StepOut.wanted(["outside_sandbox": true, "reason": long], permission: .auto))
        XCTAssertTrue(StepOut.detail(long, directory: "/p").count < 1200, "shortened for display only")
        var (store, session) = try newSession()
        let model = ScriptedModel([call("ask_user", ["question": long])])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Ask me")
        XCTAssertEqual(session.ask?.question, long.trimmingCharacters(in: .whitespaces))
    }

    // MARK: §7 steering

    func testASteeringMessageGoesInBeforeTheNextCallWithoutCancelling() async throws {
        var (store, session) = try newSession()
        try write("a.txt", "alpha")
        let model = ScriptedModel([call("read_file", ["path": "a.txt"]), ModelReply(text: "Done, with tabs.")])
        model.delay = 200_000_000
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        model.onRequest = { number in if number == 1 { try? agent.sendWhileRunning("Use tabs, please.", steer: true) } }
        await agent.run(&session, request: "Read a.txt")
        XCTAssertEqual(model.seen.count, 2)
        XCTAssertTrue(model.seen[1].map(\.content).joined().contains("Use tabs, please."), "added before the next model call")
        XCTAssertTrue(model.seen[1].map(\.content).joined().contains(Agent.steerLead + "Use tabs, please."), "with the same lead as Linux and Windows")
        XCTAssertEqual(Agent.steerLead, "The user added this while you were working:" + String(UnicodeScalar(10)))
        XCTAssertEqual(Agent.steeredCaption, "Steered while working")
        XCTAssertEqual(session.turns.last?.steering, ["Use tabs, please."], "the thread shows it under the request")
        XCTAssertEqual(session.activities.first?.state, .completed, "what was running was not cancelled")
        XCTAssertEqual(session.ending?.code, "done")
    }

    // MARK: §8 time

    func testTimeWaitingForTheUserNeverCounts() async throws {
        var (store, session) = try newSession(.reviewEdits)
        let model = ScriptedModel([call("write_file", ["path": "a.txt", "content": "x"]), ModelReply(text: "Written.")])
        let agent = Agent(store: store, model: model, approve: { _ in try? await Task.sleep(nanoseconds: 1_500_000_000); return true }, emit: { _ in })
        agent.timeLimit = 1
        await agent.run(&session, request: "Write a.txt")
        XCTAssertEqual(session.ending?.code, "done", "the approval wait is longer than the limit but does not count")
        XCTAssertEqual(Agent.timeLimitWords(nil), "No time limit")
    }

    // MARK: §9 cheap bookkeeping

    func testWhatTheModelReadCarriesAcrossRequestsUntilTheFileChangesOutside() async throws {
        try write("a.txt", "alpha\n")
        var (store, session) = try newSession()
        let first = ScriptedModel([call("read_file", ["path": "a.txt"]), ModelReply(text: "Read.")])
        Agent.overwriteNeedsSeen = true
        await Agent(store: store, model: first, approve: { _ in true }, emit: { _ in }).run(&session, request: "Read a.txt")
        XCTAssertNotNil(session.seenFiles?["a.txt"])
        let second = ScriptedModel([call("write_file", ["path": "a.txt", "content": "beta\n"]), ModelReply(text: "Replaced.")])
        Agent.overwriteNeedsSeen = true
        await Agent(store: store, model: second, approve: { _ in true }, emit: { _ in }).run(&session, request: "Replace it")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("a.txt"), encoding: .utf8), "beta\n", "the earlier read still counts")
        try write("a.txt", "changed by the user\n")
        let third = ScriptedModel([call("write_file", ["path": "a.txt", "content": "gamma\n"]), ModelReply(text: "Tried.")])
        Agent.overwriteNeedsSeen = true
        await Agent(store: store, model: third, approve: { _ in true }, emit: { _ in }).run(&session, request: "Replace it again")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("a.txt"), encoding: .utf8), "changed by the user\n", "a file changed outside must be read again")
    }

    // MARK: §10 commits

    func testTheCommitMessageComesFromTheAnswerAndOnlyTheRunsFilesAreCommitted() throws {
        let message = Keeping.commitMessage(answer: "**Fixed** the total so it sums every item. Also tidied names.", request: "fix it", paths: ["b.py", "a.py"])
        XCTAssertEqual(message, "Fixed the total so it sums every item\n\n- a.py\n- b.py")
        XCTAssertEqual(Keeping.commitMessage(answer: "", request: "Add a README", paths: ["README.md"]).components(separatedBy: "\n").first, "Add a README")
        try write("a.txt", "run's text")
        try write("b.txt", "the user's edit")
        let workspace = try Workspace(path: folder.path)
        var turn = Turn(request: "x")
        turn.changes = [FileChange(path: "a.txt", before: nil, after: "run's text"), FileChange(path: "b.txt", before: nil, after: "run's text", byCommand: true)]
        let kept = Keeping.stillAsRunLeft(turn, workspace: workspace)
        XCTAssertEqual(kept.paths, ["a.txt"])
        XCTAssertEqual(kept.skipped, ["b.txt"], "a file the user changed meanwhile is left out")
    }

    // MARK: §11 commands

    func testRunShellNeedsOnlyCommandAndTheApprovalShowsTheRealLimit() async throws {
        let spec = try XCTUnwrap(Agent.tools.first { $0.name == "run_shell" })
        XCTAssertEqual(spec.parameters["required"] as? [String], ["command"])
        var (store, session) = try newSession(.reviewEdits)
        var details: [String] = []
        let model = ScriptedModel([ModelReply(toolCalls: [ToolCall(id: "1", name: "run_shell", arguments: #"{"command": "true", "timeout_seconds": 300}"#)]), ModelReply(text: "Ran.")])
        await Agent(store: store, model: model, approve: { details.append($0.detail); return true }, emit: { _ in }).run(&session, request: "Run it")
        XCTAssertTrue(details.first?.contains("Limit: 300 seconds.") == true, "\(details)")
        XCTAssertTrue(StepOut.detail("r", directory: "/p", limit: 45).contains("Deadline: 45 seconds."))
    }
}

/// The folders test commands ran in, safe to fill from the proof's task.
final class Folders: @unchecked Sendable {
    private let lock = NSLock()
    private var items: [String] = []
    var userFile: String?
    func add(_ folder: String) { lock.lock(); items.append(folder); lock.unlock() }
    var list: [String] { lock.lock(); defer { lock.unlock() }; return items }
}
