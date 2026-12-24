import XCTest
@testable import MasonCore

/// Full access, the fifth level, and "Allow all commands this session" (docs/design/access.md, boards A–C).
final class FullAccessTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-full-access-" + UUID().uuidString)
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

    func tool(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments), as: UTF8.self)
        return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
    }

    func testTheFifthLevelCyclesParsesAndIsStored() throws {
        XCTAssertEqual(AccessLevel.allCases.last, .full)
        XCTAssertEqual(AccessLevel.full.name, "Full access")
        XCTAssertEqual(AccessLevel.full.detail, "Edits, runs any command and opens any site without asking.")
        XCTAssertEqual(AccessLevel.full.permission, .fullAccess)
        XCTAssertEqual(Permission.fullAccess.rawValue, "full")
        XCTAssertTrue(Permission.fullAccess.allowsAuto)
        XCTAssertTrue(Permission.auto.allowsAuto)
        XCTAssertFalse(Permission.workspaceEdits.allowsAuto)

        // Shift+Tab: Plan → Ask before changes → Edit files → Auto → Full access → Plan.
        XCTAssertEqual(AccessLevel.auto.next, .full)
        XCTAssertEqual(AccessLevel.full.next, .plan)

        // /access full, and the name.
        XCTAssertEqual(Access.parse("full"), .level(.full))
        XCTAssertEqual(Access.parse("Full access"), .level(.full))
        XCTAssertEqual(Access.parse("ask-commands"), .askCommands)

        var (_, current) = try session(.reviewEdits)
        AccessLevel.apply(.full, to: &current)
        XCTAssertEqual(current.permission, .fullAccess)
        XCTAssertEqual(AccessLevel.of(current), .full)
        let data = try JSONEncoder().encode(current)
        XCTAssertEqual(try JSONDecoder().decode(Session.self, from: data).permission, .fullAccess)
        XCTAssertTrue(Access.render(current, home: home).contains(Access.fullInternet), "the internet line reads Allowed by Full access")

        // The model hears the level by name, and the list of levels names Full access.
        let line = AccessLevel.promptLine(current)
        XCTAssertTrue(line.hasPrefix("Access level: Full access. Edits, runs any command and opens any site without asking. "), line)
        XCTAssertTrue(line.contains("Auto, Full access; Shift+Tab switches"), line)

        // request_access never offers it.
        XCTAssertFalse(Asks.accessChoices.contains { $0.level == .full })
        // A background run never starts in it.
        var task = BackgroundTask(id: "x", workspace: folder.path, prompt: "p", endpoint: ModelEndpoint(url: "http://127.0.0.1:1/v1", model: "m"), auto: true, created: Date())
        task.permission = .fullAccess
        XCTAssertEqual(task.mode, .auto)
    }

    func testTheWarningIsConfirmedOncePerComputer() {
        XCTAssertFalse(AccessLevel.fullAccessConfirmed(home: home))
        AccessLevel.confirmFullAccess(home: home)
        XCTAssertTrue(AccessLevel.fullAccessConfirmed(home: home))
        XCTAssertTrue(FileManager.default.fileExists(atPath: home.appendingPathComponent("full-access-confirmed").path))
    }

    func testFullAccessAnswersAsksAndDenyRulesStillRefuse() async throws {
        var (store, full) = try session(.fullAccess)
        var asked = 0
        let agent = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "echo ran-at-full"]),
            ModelReply(text: "Done."),
        ]), approve: { _ in asked += 1; return false }, emit: { _ in })
        await agent.run(&full, request: "Run it.")
        let ran = try XCTUnwrap(full.activities.first { $0.tool == "run_command" })
        XCTAssertEqual(asked, 0, "Full access never asks")
        XCTAssertEqual(ran.state, .completed, ran.result)
        XCTAssertTrue(ran.result.contains("ran-at-full"))
        XCTAssertEqual(ran.allowedBy, AccessLevel.allowedByFull)

        // A saved "Always deny" rule still refuses.
        var (_, denied) = try session(.fullAccess)
        var rules = ApprovalRules(home: home, workspace: denied.workspace)
        try rules.add(tool: "run_shell", prefix: "echo", deny: true)
        let refusing = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "echo should-not-run"]),
            ModelReply(text: "Done."),
        ]), approve: { _ in asked += 1; return true }, emit: { _ in })
        await refusing.run(&denied, request: "Run it.")
        let refused = try XCTUnwrap(denied.activities.first { $0.tool == "run_command" })
        XCTAssertEqual(refused.state, .denied)
        XCTAssertFalse(refused.result.contains("should-not-run"))
        XCTAssertEqual(refused.refusedBy, "Denied by project rule · echo")

        // Project hooks still ask; a forked session drops to Ask before changes.
        let hooks = ApprovalRequest(tool: "hooks", title: "Run this project's hooks", detail: "", subject: "hooks:x")
        XCTAssertNil(Agent.answeredWithoutAsking(hooks, session: full))
        let fork = try SessionTransfer.fork(&full, store: store, turn: 0, restoreFiles: false)
        XCTAssertEqual(fork.session.permission, .reviewEdits)
    }

    func testAllCommandsThisSessionAnswersCommandsOnlyAndPlanClearsIt() async throws {
        var (store, asking) = try session(.reviewEdits)
        SessionAllow.allowCommands(asking.id)
        defer { SessionAllow.clear(asking.id) }
        let command = ApprovalRequest(tool: "run_shell", title: "ls", detail: "", subject: "ls")
        let edit = ApprovalRequest(tool: "edit_file", title: "Edit a", detail: "", subject: "a")
        let site = ApprovalRequest(tool: "network", title: "Allow", detail: "", subject: "example.com")
        XCTAssertEqual(Agent.answeredWithoutAsking(command, session: asking), SessionAllow.note)
        XCTAssertNil(Agent.answeredWithoutAsking(edit, session: asking), "edits under Ask before changes still ask")
        XCTAssertNil(Agent.answeredWithoutAsking(site, session: asking), "sites still ask")
        // Another session does not share it.
        let (_, other) = try session(.reviewEdits)
        XCTAssertNil(Agent.answeredWithoutAsking(command, session: other))

        // A run: the command is answered with the step note, without asking.
        var prompted = 0
        let agent = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "echo allowed-for-session"]),
            ModelReply(text: "Done."),
        ]), approve: { _ in prompted += 1; return false }, emit: { _ in })
        await agent.run(&asking, request: "Run it.")
        let ran = try XCTUnwrap(asking.activities.first { $0.tool == "run_command" })
        XCTAssertEqual(prompted, 0)
        XCTAssertTrue(ran.result.contains("allowed-for-session"), ran.result)
        XCTAssertEqual(ran.allowedBy, SessionAllow.note)

        // Deny rules still win.
        var rules = ApprovalRules(home: home, workspace: asking.workspace)
        try rules.add(tool: "run_shell", prefix: "rm", deny: true)
        let blocked = Agent(store: store, model: ScriptedModel([
            tool("run_shell", ["command": "rm -rf build"]),
            ModelReply(text: "Done."),
        ]), approve: { _ in prompted += 1; return true }, emit: { _ in })
        await blocked.run(&asking, request: "Clean.")
        XCTAssertEqual(asking.activities.last { $0.tool == "run_command" }?.state, .denied)

        // /access ask-commands and picking Plan turn it off.
        _ = Access.command("ask-commands", session: &asking, home: home)
        XCTAssertFalse(SessionAllow.commands(asking.id))
        SessionAllow.allowCommands(asking.id)
        AccessLevel.apply(.plan, to: &asking)
        XCTAssertFalse(SessionAllow.commands(asking.id), "picking Plan clears it")
    }
}
