import XCTest
@testable import MasonCore

/// Stepping out of the Auto sandbox for one command (StepOut), the network default that asks, the model's thinking
/// kept with each reply, the Needs you pill and the no-model words. Mirrors the Windows StepOutChecks.
final class StepOutTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-step-out-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try "# Avixar\n".write(to: folder.appendingPathComponent("README.md"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }

    /// A tool call with any JSON arguments (booleans included).
    func tool(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments), as: UTF8.self)
        return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
    }

    func parsed(_ json: String) -> [String: Any] {
        (try? JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any]) ?? [:]
    }

    func rejects(_ json: String) -> Bool {
        do { _ = try StepOut.wanted(parsed(json), permission: .auto); return false } catch { return true }
    }

    func testTheTwoFieldsComeTogetherAndStepOutInAutoOnly() throws {
        let asked = parsed(#"{"outside_sandbox":true,"reason":"NuGet restore needs the internet."}"#)
        XCTAssertTrue(StepOut.asked(asked))
        XCTAssertTrue(try StepOut.wanted(asked, permission: .auto), "outside_sandbox with a reason steps out in Auto")
        XCTAssertFalse(try StepOut.wanted(asked, permission: .reviewEdits), "outside Auto the fields change nothing")
        XCTAssertFalse(try StepOut.wanted(parsed(#"{"outside_sandbox":false,"reason":""}"#), permission: .auto))
        XCTAssertFalse(StepOut.asked(parsed(#"{"command":"ls"}"#)))
        XCTAssertTrue(rejects(#"{"outside_sandbox":true,"reason":" "}"#), "a blank reason")
        XCTAssertTrue(rejects(#"{"outside_sandbox":true}"#), "no reason")
        XCTAssertTrue(rejects(#"{"reason":"why"}"#), "a reason alone")
        XCTAssertTrue(rejects(#"{"outside_sandbox":"yes","reason":"why"}"#), "not a boolean")
        XCTAssertFalse(rejects(#"{"outside_sandbox":true,"reason":"\#(String(repeating: "x", count: 301))"}"#), "a long reason is never refused (agent-loop.md §6)")

        let hinted = StepOut.withHint("exit 1\nerror NU1301: Unable to load the service index")
        XCTAssertTrue(hinted.hasPrefix("exit 1\n"), "the result keeps its exit line")
        XCTAssertTrue(hinted.contains("[sandbox: ") && hinted.contains("outside_sandbox true"), "a sandboxed failure adds the way out")
        XCTAssertTrue(StepOut.detail("The restore needs nuget.org.", directory: "/p").hasPrefix("Why: The restore needs nuget.org.\n\nWorking directory: /p"))
        XCTAssertTrue(StepOut.detail("x", directory: "/p").contains("with your macOS account, internet and environment"))
        XCTAssertEqual(StepOut.receipt(), "Outside the sandbox · Review required")
    }

    func testTheToolsOfferTheFieldsAsOptionalAndTheInstructionsPointAtThem() throws {
        let (_, made) = try session(.auto)
        let workspace = try Workspace(path: folder.path)
        let tools = (Agent.tools + Agent.extraTools(session: made, workspace: workspace, home: home)).filter { ["run_shell", "run_command"].contains($0.name) }
        XCTAssertEqual(Set(tools.map(\.name)), ["run_command"], "one command tool (harness-like-codex-claude.md §3)")
        for spec in tools {
            let properties = spec.parameters["properties"] as? [String: Any] ?? [:]
            let required = spec.parameters["required"] as? [String] ?? []
            XCTAssertNotNil(properties["outside_sandbox"], spec.name)
            XCTAssertNotNil(properties["reason"], spec.name)
            XCTAssertFalse(required.contains("outside_sandbox") || required.contains("reason"), spec.name + " does not require them")
            XCTAssertTrue(spec.description.contains("outside_sandbox"), spec.name + " says when to use them")
        }
        let prompt = Agent.systemPrompt(made) + Agent.levelContext(made)
        XCTAssertTrue(prompt.contains("outside_sandbox"))
        XCTAssertFalse(prompt.contains("Microsoft.WindowsAppSDK"), "the WinUI note is the winui-project built-in skill now")
        XCTAssertTrue(BuiltinSkills.all.first { $0.name == "winui-project" }?.text.contains("Microsoft.WindowsAppSDK") == true, "a framework is a package, not a workload")
        XCTAssertTrue(prompt.contains("never offer that as the way forward"))
        XCTAssertTrue(prompt.contains("macOS sandbox"))
    }

    func testInAutoTheUserIsAskedFirstAndTheAllowedCommandRunsOutsideTheSandbox() async throws {
        var (store, auto) = try session(.auto)
        auto.network = "off"
        var asked: [ApprovalRequest] = []
        let agent = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "echo stepped-out", "outside_sandbox": true, "reason": "The restore needs nuget.org."]),
            ModelReply(text: "Done."),
        ]), approve: { asked.append($0); return true }, emit: { _ in })
        await agent.run(&auto, request: "Restore the packages.")
        let ran = try XCTUnwrap(auto.activities.first { $0.tool == "run_command" })
        XCTAssertEqual(asked.count, 1)
        XCTAssertTrue(asked.first?.title.hasPrefix(StepOut.title) ?? false)
        XCTAssertTrue(asked.first?.detail.contains("Why: The restore needs nuget.org.") ?? false)
        XCTAssertEqual(ran.state, .completed, ran.result)
        XCTAssertTrue(ran.result.contains("stepped-out"))
        XCTAssertTrue(ran.result.contains("Outside the sandbox"), "the step says it ran outside the sandbox")

        // run_command takes the same two fields.
        var (_, again) = try session(.auto)
        var askedAgain: [ApprovalRequest] = []
        let other = Agent(store: store, model: ScriptedModel([
            tool("run_command", ["program": "echo", "arguments": ["exact-args"], "directory": ".", "outside_sandbox": true, "reason": "The compiler is refused in the sandbox."]),
            ModelReply(text: "Done."),
        ]), approve: { askedAgain.append($0); return true }, emit: { _ in })
        await other.run(&again, request: "Build it.")
        let exact = try XCTUnwrap(again.activities.first { $0.tool == "run_command" })
        XCTAssertTrue(askedAgain.first?.title.hasPrefix(StepOut.title) ?? false)
        XCTAssertEqual(exact.state, .completed, exact.result)
        XCTAssertTrue(exact.result.contains("exact-args") && exact.result.contains("Outside the sandbox"))
    }

    func testADeclinedStepOutRunsNothingAndASavedRuleAnswersForTheUser() async throws {
        var (store, declined) = try session(.auto)
        let agent = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "echo should-not-run", "outside_sandbox": true, "reason": "Needs the internet."]),
            ModelReply(text: "Done."),
        ]), approve: { _ in false }, emit: { _ in })
        await agent.run(&declined, request: "Restore the packages.")
        let refused = try XCTUnwrap(declined.activities.first { $0.tool == "run_command" })
        XCTAssertEqual(refused.state, .denied)
        XCTAssertFalse(refused.result.contains("should-not-run"), "a declined step-out runs nothing")

        // A saved approval rule for the command applies, as it does for a reviewed command.
        var (_, ruled) = try session(.auto)
        var rules = ApprovalRules(home: home, workspace: ruled.workspace)
        try rules.add(tool: "run_shell", prefix: "echo")
        var prompted = 0
        let trusted = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "echo allowed-by-rule", "outside_sandbox": true, "reason": "Needs the internet."]),
            ModelReply(text: "Done."),
        ]), approve: { _ in prompted += 1; return false }, emit: { _ in })
        await trusted.run(&ruled, request: "Restore the packages.")
        let allowed = try XCTUnwrap(ruled.activities.first { $0.tool == "run_command" })
        XCTAssertEqual(prompted, 0, "the saved rule answers")
        XCTAssertTrue(allowed.result.contains("allowed-by-rule"))
    }

    func testASandboxedFailureOrRefusalTellsTheModelTheWayOut() async throws {
        var (store, auto) = try session(.auto)
        auto.network = "off"
        let agent = Agent(store: store, model: ScriptedModel([tool("run_shell", ["command": "exit 3"]), ModelReply(text: "Done.")]), approve: { _ in true }, emit: { _ in })
        await agent.run(&auto, request: "Run it.")
        let ran = try XCTUnwrap(auto.activities.first { $0.tool == "run_command" })
        if Shell.sandboxAvailable {
            // Inside the sandbox a nonzero exit is a normal result: exit N first, and nothing the sandbox caused to ask about.
            XCTAssertEqual(ran.state, .completed)
            XCTAssertTrue(ran.result.hasPrefix("exit 3"), ran.result)
        } else {
            // Without a sandbox Auto refuses the command and says the way out.
            XCTAssertEqual(ran.state, .failed)
            XCTAssertTrue(ran.result.contains(StepOut.hint), ran.result)
        }
    }

    func testTheInternetAsksByDefaultTheThinkingStaysAndTheWordsMatch() async throws {
        XCTAssertEqual(NetworkSettings.mode(home: home), "ask", "with nothing set, commands in Auto ask before each new site")
        XCTAssertEqual(NetworkSettings.modeLabels, ["Default: commands and web ask", "Web only: commands offline, web asks", "Off: no internet"])
        XCTAssertEqual(NetworkSettings.modes, ["ask", "web", "off"])

        var (store, thinking) = try session(.readOnly)
        var reply = ModelReply(text: "The README names the app.")
        reply.reasoning = "  The user asks what the app is called; README.md says Avixar.  "
        let agent = Agent(store: store, model: ScriptedModel([reply]), approve: { _ in false }, emit: { _ in })
        await agent.run(&thinking, request: "What is the app called?")
        XCTAssertEqual(thinking.turns.last?.reasoning, "The user asks what the app is called; README.md says Avixar.", "a reply keeps the model's thinking, trimmed")
        XCTAssertEqual(store.reload(thinking.id)?.turns.last?.reasoning, thinking.turns.last?.reasoning, "and it is saved")

        let long = String(repeating: "a", count: Reasoning.limit) + "the end"
        XCTAssertTrue(Reasoning.keep(long).hasSuffix("the end"))
        XCTAssertTrue(Reasoning.keep(long).hasPrefix("…"))
        XCTAssertEqual(Reasoning.keep(long).count, Reasoning.limit + 1, "long thinking keeps its end")
        XCTAssertEqual(Reasoning.keep(nil), "")
        XCTAssertEqual(Reasoning.caption, "Thought")

        // Chat keeps the thinking with its reply too.
        let chats = try ChatStore(home: home)
        var conversation = ChatConversation()
        var answer = ModelReply(text: "Hello.")
        answer.reasoning = "Greet back."
        try await Chat.send(&conversation, text: "Hi", model: ScriptedModel([answer]), store: chats, onText: { _ in })
        XCTAssertEqual(conversation.messages.last?.reasoning, "Greet back.")

        // The terminal prints the thinking after its Thought line, before the reply.
        var transcript = LiveTranscript(straight: true)
        let start = Date()
        _ = transcript.take([.modelCallStarted("step"), .reasoning("Checking the README.")], now: start)
        let printed = transcript.take([.text("Avixar.")], now: start.addingTimeInterval(2))
        XCTAssertTrue(printed.contains(.reasoning("Checking the README.")), "\(printed)")

        XCTAssertEqual(Asks.pill, "Needs you")
        XCTAssertEqual(ModelWords.picked("Qwen4", why: ModelWords.pickRunning),
                       "Using Qwen4 · this session had no model, so Mason picked it because it is the model running now. Change it under ⋯ › More › Model.")
        XCTAssertEqual(ModelWords.noModelTitle, "Choose a model first")
    }
}
