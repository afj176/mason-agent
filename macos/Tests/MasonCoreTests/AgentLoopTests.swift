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

    // MARK: §13 sandbox hints only for refusals the failure can be tied to

    func testOnlyRefusalsTheFailureCanBeTiedToCount() {
        let workspace = "/Users/me/shop", data = "/Users/me/Library/Application Support/MasonAgent"
        func ran(_ output: String, _ denials: [SandboxDenial], relay: Int? = nil) -> CommandResult {
            CommandResult(exitCode: 1, output: output, truncated: false, timedOut: false, denials: denials, logged: true, relay: relay)
        }
        // A system service's own probe, a lookup, and Mason's own data are not the command's refusal.
        let background = [SandboxDenial(process: "sandboxd", operation: "file-write-create", target: "/Users/me/x"),
                          SandboxDenial(process: "node", operation: "mach-lookup", target: "com.apple.lsd.mapdb"),
                          SandboxDenial(process: "node", operation: "file-read-data", target: data + "/sessions.json")]
        XCTAssertNil(SandboxBlock.find(ran("1 test failed", background), output: "1 test failed", workspace: workspace, data: data))
        // A file refusal the output never mentions, with no sign of a refusal, is not tied to the failure.
        let unrelated = [SandboxDenial(process: "zsh", operation: "file-write-create", target: "/Users/me/.zsh_history")]
        XCTAssertNil(SandboxBlock.find(ran("AssertionError: 2 != 3", unrelated), output: "AssertionError: 2 != 3", workspace: workspace, data: data))
        // The one it names is.
        let named = "touch: /Users/me/out/x: Operation not permitted"
        if case .write(let path, _)? = SandboxBlock.find(ran(named, unrelated + [SandboxDenial(process: "touch", operation: "file-write-create", target: "/Users/me/out/x")]), output: named, workspace: workspace, data: data) {
            XCTAssertEqual(path, "/Users/me/out/x")
        } else { XCTFail("the named write is the refusal") }
    }

    func testARequestTheRelayCouldNotPassOffersTheInternet() {
        let workspace = "/Users/me/shop"
        func ran(_ output: String, relay: Int?) -> CommandResult {
            CommandResult(exitCode: 1, output: output, truncated: false, timedOut: false, denials: [], logged: true, relay: relay)
        }
        let npm = "npm error code ECONNREFUSED\nnpm error errno ECONNREFUSED\nnpm error FetchError: request to https://registry.npmjs.org/left-pad failed, reason: connect ECONNREFUSED 127.0.0.1:50123"
        XCTAssertEqual(SandboxBlock.find(ran(npm, relay: 50123), output: npm, workspace: workspace), .internet(host: "registry.npmjs.org"))
        let pip = "WARNING: Retrying (Retry(total=4)) after connection broken by 'ProxyError('Cannot connect to proxy.', TimeoutError('timed out'))': /simple/requests/"
        XCTAssertNotNil(SandboxBlock.find(ran(pip, relay: 50123), output: pip, workspace: workspace))
        // A refused connection to the project's own server is not the relay's.
        let db = "psycopg2.OperationalError: connection to server at \"127.0.0.1\", port 5432 failed: Connection refused"
        XCTAssertNil(SandboxBlock.find(ran(db, relay: 50123), output: db, workspace: workspace))
        XCTAssertNil(SandboxBlock.find(ran(npm, relay: nil), output: npm, workspace: workspace), "without the relay there is nothing to tie it to")
    }

    // MARK: §15 tools that don't change

    func testTheToolsAreTheSameOnEveryStepWhateverTheProjectBecomes() async throws {
        var (store, session) = try newSession()
        let model = ScriptedModel([call("write_file", ["path": "sub/deep/a.txt", "content": "x"]), call("list_files", ["path": "."]),
                                   call("enable_tools", ["group": "jobs"]), ModelReply(text: "Done.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Make a folder")
        XCTAssertEqual(model.seenTools.count, 4)
        XCTAssertEqual(Set(model.seenTools.map { $0.joined(separator: ",") }).count, 1, "the same tools on every step: \(model.seenTools)")
        // The definitions, not only the names, are fixed for the run: the request body's tools are byte-identical.
        let client = try OpenAIClient(ModelEndpoint(url: "http://127.0.0.1:1", model: "m"))
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        let before = Agent.offered(Agent.tools + Agent.extraTools(session: session, workspace: try Workspace(path: folder.path), home: home), enabled: [])
        try write("another/folder/b.txt", "y")
        let after = Agent.offered(Agent.tools + Agent.extraTools(session: session, workspace: try Workspace(path: folder.path), home: home), enabled: [])
        func bytes(_ tools: [ToolSpec]) throws -> Data {
            try JSONSerialization.data(withJSONObject: client.requestBody(messages: [], tools: tools)["tools"] ?? [], options: [.sortedKeys])
        }
        XCTAssertEqual(try bytes(before), try bytes(after), "no schema field depends on the project's folders")
        _ = agent
    }

    // MARK: §16 reasoning is not sent back

    func testTheModelsReasoningIsShownButNotSentBack() async throws {
        var (store, session) = try newSession()
        var first = call("list_files", ["path": "."])
        first.reasoning = "THOUGHT-ONE " + String(repeating: "x", count: 2_000)
        var second = ModelReply(text: "Done.")
        second.reasoning = "THOUGHT-TWO"
        let model = ScriptedModel([first, second])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Look")
        XCTAssertEqual(model.seen.count, 2)
        XCTAssertFalse(model.seen.last?.contains { $0.content.contains("THOUGHT-ONE") || ($0.reasoning ?? "").contains("THOUGHT-ONE") } ?? true, "the next step never carries the reasoning")
        let wire = try JSONSerialization.data(withJSONObject: try OpenAIClient(ModelEndpoint(url: "http://127.0.0.1:1", model: "m")).requestBody(messages: session.messages, tools: []))
        XCTAssertFalse(String(decoding: wire, as: UTF8.self).contains("THOUGHT"), "nor does any request body")
        XCTAssertTrue(session.turns.last?.reasoning?.contains("THOUGHT-ONE") == true, "it is kept for the thread to show")
    }

    // MARK: §17 when compaction fails

    func testAFailedCompactionRetriesSmallerThenKeepsTheNewestStepsAndGoesOn() async throws {
        var (store, session) = try newSession()
        var full = call("write_file", ["path": "d.txt", "content": "4"])
        full.promptTokens = 950
        let model = ScriptedModel([call("write_file", ["path": "a.txt", "content": "1"]), call("write_file", ["path": "b.txt", "content": "2"]),
                                   call("write_file", ["path": "c.txt", "content": "3"]), full,
                                   ModelReply(text: ""), ModelReply(text: ""),   // the summary fails, then the smaller one
                                   ModelReply(text: "All four files are written.")])
        model.window = 1_000
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Write four files")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.turns.last?.answer, "All four files are written.", "the run goes on to the model's own answer")
        XCTAssertEqual(session.compactions, 1)
        XCTAssertFalse((session.archived ?? []).isEmpty, "the older steps are archived, not lost")
        XCTAssertTrue(session.messages.contains { $0.role == "user" && $0.content.contains("Write four files") }, "the request stays")
        XCTAssertTrue(session.caught?.contains { $0.kind == "compaction" } == true)
    }

    func testACutShortClosingSummaryKeepsTheWorkAndDoesNotFail() async throws {
        var (store, session) = try newSession()
        var cut = ModelReply(text: "I wrote a.txt and then I")
        cut.finishReason = "length"
        let model = ScriptedModel([call("write_file", ["path": "a.txt", "content": "1"]), cut])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Write a file")
        XCTAssertEqual(session.state, "Completed")
        XCTAssertEqual(session.detail, Agent.cutShortNote)
        XCTAssertTrue(session.turns.last?.answer.hasSuffix(Agent.cutShortNote) == true, session.turns.last?.answer ?? "")
        XCTAssertEqual(try Workspace(path: folder.path).read("a.txt"), "1", "the work is kept")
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
