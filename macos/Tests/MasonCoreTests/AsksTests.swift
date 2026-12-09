import XCTest
@testable import MasonCore

/// docs/design/asks.md: short answers on the message box, access asked the same way, and the open ask kept on the
/// session until the user replies. Mirrors the Windows and Linux checks of the same names.
final class AsksTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-asks-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "def add(a, b):\n    return a - b\n".write(to: folder.appendingPathComponent("calc.py"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission, plan: Bool = false) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        var made = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission)
        made.askOnly = plan
        try store.save(made)
        return (store, made)
    }

    /// A tool call with any JSON arguments, such as an array of options.
    func rawCall(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments), as: UTF8.self)
        return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
    }

    func testOptionsMustBeTwoToFourShortDifferentAnswers() throws {
        XCTAssertNil(try Asks.options(nil, recommended: nil).options, "options are optional")
        let good = try Asks.options(["EUR", " USD "], recommended: 2)
        XCTAssertEqual(good.options, ["EUR", "USD"])
        XCTAssertEqual(good.recommended, 2)
        XCTAssertEqual(try Asks.options(["a", "b", "c", "d"], recommended: nil).recommended, nil)
        XCTAssertEqual(try Asks.options(["a", "b"], recommended: 1.0).recommended, 1)
        let invalid: [(Any?, Any?)] = [
            (["only one"], nil),
            (["a", "b", "c", "d", "e"], nil),
            (["a", "A"], nil),
            (["a", "  "], nil),
            (["a", String(repeating: "x", count: 81)], nil),
            (["a", 2] as [Any], nil),
            ("a, b", nil),
            (["a", "b"], 3),
            (["a", "b"], 0),
            (nil, 1),
        ]
        for (options, recommended) in invalid {
            XCTAssertThrowsError(try Asks.options(options, recommended: recommended), "\(String(describing: options)) \(String(describing: recommended))")
        }
        XCTAssertNoThrow(try Asks.options(["a", String(repeating: "x", count: 80)], recommended: nil), "80 characters is allowed")
        XCTAssertThrowsError(try Asks.reason("  "))
        XCTAssertEqual(try Asks.reason(String(repeating: "x", count: 301)).count, 301, "a long reason is never refused (agent-loop.md §6)")
        XCTAssertEqual(try Asks.reason(" Edit calc.py to fix add "), "Edit calc.py to fix add")
    }

    func testTheToolDescriptionsAreTheSpecsWords() throws {
        let (_, edits) = try session(.workspaceEdits)
        let workspace = try Workspace(path: folder.path)
        let ask = Agent.extraTools(session: edits, workspace: workspace).first { $0.name == "ask_user" }
        XCTAssertEqual(ask?.description, "Ask the user one question when you cannot continue without their answer (a choice only they can make, or a missing fact). Give 2–4 short answers in options when the choice has clear answers; mark the one you suggest with recommended. The request stops and their reply continues it. Do not use it for things you can find out yourself.")
        XCTAssertFalse(Agent.extraTools(session: edits, workspace: workspace).contains { $0.name == "request_access" }, "request_access is offered only at Plan")
        let (_, plan) = try session(.reviewEdits, plan: true)
        let access = Agent.extraTools(session: plan, workspace: workspace).first { $0.name == "request_access" }
        XCTAssertEqual(access?.description, "The access level is Plan, so you cannot change files or run commands. When the request needs that, call this with a short reason. The request stops; the user picks a level and their choice continues it.")
        XCTAssertNotNil(ToolCatalogue.entry("request_access"))
        XCTAssertEqual(Pose.forTool("request_access"), .awaitingApproval)
        XCTAssertEqual(AccessLevel.planWrite, "Plan doesn't change files. If the request needs changes, call request_access with the reason.")
        XCTAssertEqual(AccessLevel.planCommand, "Plan doesn't run commands. If the request needs changes, call request_access with the reason.")
    }

    func testAQuestionWithAnswersIsKeptUntilTheNextMessage() async throws {
        var (store, session) = try session(.reviewEdits)
        let model = ScriptedModel([rawCall("ask_user", ["question": "Which currency should totals use?", "options": ["EUR", "USD", "GBP"], "recommended": 2]),
                                   ModelReply(text: "Using USD.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Add totals")
        XCTAssertEqual(session.ending, RunEnding(code: "question", kept: 0))
        XCTAssertEqual(session.turns[0].answer, "Which currency should totals use?")
        let ask = try XCTUnwrap(session.ask)
        XCTAssertEqual(ask, OpenAsk(kind: .question, question: "Which currency should totals use?", options: ["EUR", "USD", "GBP"], recommended: 2))
        // Saved with the session, so it survives a restart.
        XCTAssertEqual(try SessionStore(home: home).sessions.first { $0.id == session.id }?.ask, ask)

        // The panel's words.
        XCTAssertTrue(Asks.showsPanel(ask))
        XCTAssertEqual(Asks.title(ask), "Which currency should totals use?")
        XCTAssertEqual(Asks.hint(ask), "1–3 or Enter")
        XCTAssertEqual(Asks.highlighted(ask), 1, "the recommended answer is highlighted first")
        XCTAssertEqual(Asks.pose(ask), .listening)
        XCTAssertEqual(Asks.choices(ask).map { $0.title + Asks.note($0) }, ["EUR", "USD · recommended", "GBP"])
        XCTAssertEqual(Asks.title(OpenAsk(question: String(repeating: "Why ", count: 30))), "Mason is asking")

        // A number picks that answer; anything else is sent as typed.
        XCTAssertEqual(Asks.reply("2", to: ask)?.message, "USD")
        XCTAssertNil(Asks.reply("2", to: ask)?.level)
        XCTAssertEqual(Asks.reply("7", to: ask)?.message, "7")
        XCTAssertEqual(Asks.reply("Swiss francs", to: ask)?.message, "Swiss francs")
        XCTAssertNil(Asks.reply("  ", to: ask))

        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "USD")
        XCTAssertNil(session.ask, "the next user message clears the open ask")
        XCTAssertEqual(session.turns[1].answer, "Using USD.")
    }

    func testInvalidOptionsGoBackToTheModel() async throws {
        var (store, session) = try session(.reviewEdits)
        let model = ScriptedModel([rawCall("ask_user", ["question": "Which?", "options": ["Only one"]]), ModelReply(text: "I'll pick myself.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Do it")
        XCTAssertEqual(session.activities.first?.state, .failed)
        XCTAssertTrue(session.activities.first?.result.contains("2–4") == true, session.activities.first?.result ?? "")
        XCTAssertNil(session.ask)
        XCTAssertEqual(session.ending?.code, "done")
    }

    func testAQuestionWithoutAnswersShowsNoPanel() async throws {
        var (store, session) = try session(.reviewEdits)
        await Agent(store: store, model: ScriptedModel([call("ask_user", ["question": "Which file?"])]), approve: { _ in true }, emit: { _ in }).run(&session, request: "Fix it")
        XCTAssertEqual(session.ask, OpenAsk(kind: .question, question: "Which file?"))
        XCTAssertFalse(Asks.showsPanel(session.ask))
    }

    func testRequestAccessStopsThePlanRunAndItsAnswersSetTheLevel() async throws {
        var (store, session) = try session(.reviewEdits, plan: true)
        let model = ScriptedModel([rawCall("request_access", ["reason": "Fix add in calc.py so it adds."]), ModelReply(text: "Never reached.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Fix add")
        XCTAssertTrue(model.seenTools[0].contains("request_access"), "offered at Plan")
        XCTAssertEqual(model.seen.count, 1, "the run stops like ask_user")
        XCTAssertEqual(session.state, "Needs your answer")
        XCTAssertEqual(session.ending, RunEnding(code: "question", kept: 0))
        XCTAssertEqual(session.turns[0].answer, "Fix add in calc.py so it adds.", "the reason is added to the reply")
        let ask = try XCTUnwrap(session.ask)
        XCTAssertEqual(ask.kind, .access)
        XCTAssertEqual(Asks.title(ask), "Let Mason change files?")
        XCTAssertEqual(Asks.hint(ask), "1–4 or Enter · sets the access chip")
        XCTAssertEqual(Asks.pose(ask), .awaitingApproval)
        XCTAssertEqual(Asks.highlighted(ask), 0)
        XCTAssertEqual(Asks.choices(ask).map { $0.title + Asks.note($0) },
                       ["Edit files · recommended · still asks before commands", "Ask before changes · you OK each one", "Auto · sandboxed to this project", "Stay in Plan · describe it instead"])
        XCTAssertEqual(Pose.forStatus(state: session.state, hasTurns: true, runningTool: nil, restoredRecently: false, reviewableChanges: false, ending: "question", asksAccess: true), .awaitingApproval)

        let first = try XCTUnwrap(Asks.reply("1", to: ask))
        XCTAssertEqual(first.message, "Access is now Edit files. Go ahead.")
        XCTAssertEqual(first.level, .edits)
        XCTAssertEqual(Asks.reply("3", to: ask)?.level, .auto)
        XCTAssertEqual(Asks.reply("4", to: ask)?.message, "Stay in Plan: describe it instead, without changing files.")
        XCTAssertNil(Asks.reply("4", to: ask)?.level)
        XCTAssertNil(Asks.reply("just do it", to: ask)?.level, "typed text leaves the level as it is")

        // Picking 1 sets the level as the access chip does; the next run is no longer offered request_access.
        AccessLevel.apply(first.level!, to: &session)
        XCTAssertEqual(AccessLevel.of(session), .edits)
        let next = ScriptedModel([ModelReply(text: "Fixed.")])
        await Agent(store: store, model: next, approve: { _ in true }, emit: { _ in }).run(&session, request: first.message)
        XCTAssertFalse(next.seenTools[0].contains("request_access"))
        XCTAssertNil(session.ask)
    }
}
