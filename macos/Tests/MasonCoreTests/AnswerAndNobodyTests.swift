import XCTest
@testable import MasonCore

/// docs/design/agent-loop.md §11–13 and docs/design/sandbox.md §1a: the answer is the model's final message, nobody
/// to ask in unattended runs, run-scoped refusals, sandbox hints only for refusals the sandbox reported, and the
/// user's own programs in the sandbox.
final class AnswerAndNobodyTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-nobody-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try "# Avixar\n".write(to: folder.appendingPathComponent("README.md"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        var made = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission)
        made.askOnly = permission == .readOnly
        return (store, made)
    }

    func tool(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments), as: UTF8.self)
        return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
    }

    // §12 nobody to ask

    func testAnUnattendedRunAnswersItsOwnQuestionAndCarriesOn() async throws {
        var (store, run) = try session(.workspaceEdits)
        let model = ScriptedModel([
            tool("ask_user", ["question": "Which colour?", "options": ["Red", "Blue"]]),
            ModelReply(text: "I assumed blue and used it."),
        ])
        let agent = Agent(store: store, model: model, approve: { _ in false }, emit: { _ in })
        agent.derivesChecks = false
        agent.unattended = true
        await agent.run(&run, request: "Pick a colour.")
        let asked = try XCTUnwrap(run.activities.first { $0.tool == "ask_user" })
        XCTAssertEqual(asked.result, Asks.nobodyToAsk)
        XCTAssertEqual(asked.result, "No one can answer during this run; decide yourself and say what you assumed.")
        XCTAssertNil(run.ask, "no ask is left waiting")
        XCTAssertEqual(run.state, "Completed", "the run carries on instead of waiting for input")
        XCTAssertEqual(run.turns.last?.answer, "I assumed blue and used it.")
    }

    func testAnUnattendedPlanRunGetsTheSameReplyForAccess() async throws {
        var (store, run) = try session(.readOnly)
        let model = ScriptedModel([
            tool("request_access", ["reason": "The fix needs an edit to README.md."]),
            ModelReply(text: "I stayed in Plan and described the edit."),
        ])
        let agent = Agent(store: store, model: model, approve: { _ in false }, emit: { _ in })
        agent.derivesChecks = false
        agent.unattended = true
        await agent.run(&run, request: "Fix the README.")
        XCTAssertEqual(run.activities.first { $0.tool == "request_access" }?.result, Asks.nobodyToAsk)
        XCTAssertNil(run.ask)
        XCTAssertEqual(run.turns.last?.answer, "I stayed in Plan and described the edit.")
    }

    func testAWatchedRunStillStopsOnAQuestion() async throws {
        var (store, run) = try session(.workspaceEdits)
        let agent = Agent(store: store, model: ScriptedModel([tool("ask_user", ["question": "Which colour?"])]), approve: { _ in false }, emit: { _ in })
        agent.derivesChecks = false
        await agent.run(&run, request: "Pick a colour.")
        XCTAssertEqual(run.ask?.question, "Which colour?")
        XCTAssertEqual(run.state, "Needs your answer")
    }

    func testARefusedCommandIsNotAskedAboutAgainInTheSameRun() async throws {
        var (store, run) = try session(.workspaceEdits)
        var asked = 0
        let model = ScriptedModel([
            tool("run_shell", ["command": "echo refused-once"]),
            tool("run_shell", ["command": "echo refused-once"]),
            ModelReply(text: "The command was refused, so I left it."),
        ])
        let agent = Agent(store: store, model: model, approve: { _ in asked += 1; return false }, emit: { _ in })
        agent.derivesChecks = false
        await agent.run(&run, request: "Run it.")
        XCTAssertEqual(asked, 1, "the refusal is remembered for the run")
        XCTAssertEqual(run.activities.filter { $0.tool == "run_shell" }.map(\.state), [.denied, .denied])

        // A new run asks again.
        let next = Agent(store: store, model: ScriptedModel([tool("run_shell", ["command": "echo refused-once"]), ModelReply(text: "Done.")]),
                         approve: { _ in asked += 1; return false }, emit: { _ in })
        next.derivesChecks = false
        await next.run(&run, request: "Try once more.")
        XCTAssertEqual(asked, 2)
    }

    func testAnUnattendedRunRemembersAnApprovalToo() async throws {
        var (store, run) = try session(.workspaceEdits)
        var asked = 0
        let model = ScriptedModel([
            tool("run_shell", ["command": "echo allowed-once"]),
            tool("run_shell", ["command": "echo allowed-once"]),
            ModelReply(text: "Ran it twice."),
        ])
        let agent = Agent(store: store, model: model, approve: { _ in asked += 1; return true }, emit: { _ in })
        agent.derivesChecks = false
        agent.unattended = true
        await agent.run(&run, request: "Run it twice.")
        XCTAssertEqual(asked, 1)
        XCTAssertEqual(run.activities.filter { $0.tool == "run_shell" }.count, 2)
        XCTAssertTrue(run.activities.filter { $0.tool == "run_shell" }.allSatisfy { $0.result.contains("allowed-once") })
    }

    func testOnlyPlainApprovalsWithASubjectAreRemembered() {
        XCTAssertEqual(Agent.RunAnswers.key(ApprovalRequest(tool: "network", title: "t", detail: "d", subject: "example.com")), "network\nexample.com")
        XCTAssertNil(Agent.RunAnswers.key(ApprovalRequest(tool: "network", title: "t", detail: "d", subject: "")))
        var question = ApprovalRequest(tool: "sandbox", title: "t", detail: "d", subject: "npm ci")
        question.choices = [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
        XCTAssertNil(Agent.RunAnswers.key(question), "a question with named answers is not a yes/no")
    }

    // §11 the answer is the answer

    func testTheAnswerStaysAndTheStatusGoesBesideIt() {
        XCTAssertEqual(BackgroundTasks.finishedLine(["state": "Done", "answer": "Fixed the README."]), "Fixed the README.")
        XCTAssertEqual(BackgroundTasks.finishedLine(["state": "Stopped", "answer": "Fixed the README."]), "[Stopped] Fixed the README.")
        XCTAssertEqual(BackgroundTasks.finishedLine(["state": "Failed", "answer": ""]), "finished: Failed")
    }

    func testAStopAfterTheAnswerKeepsTheModelsAnswer() async throws {
        var (store, run) = try session(.workspaceEdits)
        let agent = Agent(store: store, model: ScriptedModel([ModelReply(text: "Needs verification: I could not run the tests, but the edit is in.")]),
                          approve: { _ in false }, emit: { _ in })
        agent.derivesChecks = false
        await agent.run(&run, request: "Fix it.")
        XCTAssertEqual(run.turns.last?.answer, "Needs verification: I could not run the tests, but the edit is in.", "even an answer that reads like a status is shown as the answer")
    }

    func testTheOneHandbackEndsLikeLinux() {
        XCTAssertTrue(Agent.handBack(["The verify workflow fails."]).hasSuffix("\n\nFix what is real, then answer again."))
    }

    func testATimeLimitOfZeroIsNone() throws {
        let decoded = try JSONDecoder().decode(Preferences.self, from: Data(#"{"timeLimitMinutes":0}"#.utf8))
        XCTAssertEqual(decoded.timeLimitMinutes, 0, "the same key Linux writes")
        XCTAssertNil(Agent.timeLimit(minutes: decoded.timeLimitMinutes))
        XCTAssertNil(Agent.timeLimit(minutes: nil))
        XCTAssertEqual(Agent.timeLimit(minutes: 30), 1800)
    }

    // §13 sandbox hints only for real sandbox refusals

    func testAnOrdinaryFailureIsNotTakenForASandboxRefusal() {
        let workspace = "/Users/me/shop"
        func ran(_ output: String, _ denials: [SandboxDenial] = []) -> CommandResult {
            CommandResult(exitCode: 1, output: output, truncated: false, timedOut: false, denials: denials, logged: true)
        }
        // The log was read and reported nothing: failing tests and missing hosts or commands are the command's own.
        XCTAssertNil(SandboxBlock.find(ran("FAIL test_write: /etc/x: Operation not permitted"), output: "FAIL test_write: /etc/x: Operation not permitted", workspace: workspace))
        XCTAssertNil(SandboxBlock.find(ran("Error: getaddrinfo ENOTFOUND api.example.com"), output: "Error: getaddrinfo ENOTFOUND api.example.com", workspace: workspace))
        XCTAssertNil(SandboxBlock.find(ran("sh: cargo: command not found"), output: "sh: cargo: command not found", workspace: workspace))
        // A refusal the sandbox reported asks, with the host the output names.
        let network = SandboxBlock.find(ran("curl: (6) Could not resolve host: example.com", [SandboxDenial(process: "curl", operation: "network-outbound", target: "/private/var/run/mDNSResponder")]),
                                        output: "curl: (6) Could not resolve host: example.com", workspace: workspace)
        XCTAssertEqual(network, .internet(host: "example.com"))
        // Without the log (it could not be read), the words are all there is.
        XCTAssertNotNil(SandboxBlock.find(CommandResult(exitCode: 1, output: "touch: /etc/x: Operation not permitted", truncated: false, timedOut: false),
                                          output: "touch: /etc/x: Operation not permitted", workspace: workspace))
    }

    func testAFailingCommandGetsNoSandboxNote() async throws {
        var (store, run) = try session(.auto)
        let agent = Agent(store: store, model: ScriptedModel([tool("run_shell", ["command": "echo '1 test failed'; exit 1"]), ModelReply(text: "One test fails.")]),
                          approve: { _ in true }, emit: { _ in })
        agent.derivesChecks = false
        await agent.run(&run, request: "Run the tests.")
        let ran = try XCTUnwrap(run.activities.first { $0.tool == "run_shell" })
        if Shell.sandboxAvailable {
            XCTAssertTrue(ran.result.hasPrefix("exit 1"), ran.result)
            XCTAssertFalse(ran.result.contains(StepOut.hint), "a failing test is not the sandbox's doing")
            XCTAssertFalse(ran.result.contains("outside_sandbox"))
        } else {
            // Without a sandbox on this computer Auto refuses every command: that refusal is the sandbox's, and says the way out.
            XCTAssertTrue(ran.result.contains(StepOut.hint), ran.result)
        }
    }

    // sandbox.md §1a the user's own programs

    func testTheSandboxRunsTheUsersOwnProgramsFromPath() {
        let profile = SandboxProfile.profile(SandboxPolicy(workspace: "/Users/me/shop", scratch: "/private/tmp/mason-1"))
        XCTAssertTrue(profile.contains("(allow process-exec)\n"), "any program may start")
        XCTAssertTrue(profile.contains("(allow file-map-executable)"), "native modules (user-site extensions, Node addons) load")
        XCTAssertTrue(profile.contains("(allow file-read*)\n"))
        // The only programs refused are the launchers that hand work outside the sandbox; no list of admitted programs.
        let execRules = profile.split(separator: "\n").filter { $0.contains("process-exec") }
        XCTAssertEqual(execRules.count, 2, execRules.joined(separator: "\n"))
        for program in ["git", "python3", "node", "dotnet", "cargo", "go"] { XCTAssertFalse(profile.contains("/" + program + "\""), program) }
        // The user's PATH, home and Python user site come through.
        let environment = SandboxEnvironment.filtered(["PATH": "/Users/me/.cargo/bin:/opt/homebrew/bin:/usr/bin", "HOME": "/Users/me", "PYTHONUSERBASE": "/Users/me/.local",
                                                       "DOTNET_ROOT": "/usr/local/share/dotnet", "NVM_DIR": "/Users/me/.nvm", "GITHUB_TOKEN": "x"])
        XCTAssertEqual(environment["PATH"], "/Users/me/.cargo/bin:/opt/homebrew/bin:/usr/bin")
        XCTAssertEqual(environment["PYTHONUSERBASE"], "/Users/me/.local")
        XCTAssertNotNil(environment["HOME"]); XCTAssertNotNil(environment["DOTNET_ROOT"]); XCTAssertNotNil(environment["NVM_DIR"])
        XCTAssertNil(environment["GITHUB_TOKEN"])
        XCTAssertNil(Shell.environment(passing: [], scratch: "/tmp/x", network: nil, localServers: false)["PYTHONNOUSERSITE"], "the user site is never switched off")
    }
}
