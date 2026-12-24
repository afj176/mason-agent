import XCTest
@testable import MasonCore

/// A mason.workflows.json that can't be read leaves the workflows out, and the run says which file and why
/// (docs/design/review-fixes.md §7). Fields Mason doesn't know are ignored.
final class WorkflowFileTests: XCTestCase {
    private var area: URL!, store: SessionStore!, said: [String] = []
    private let leftOut = "This project's workflows were left out. ", good = #"{"executable": "sh", "arguments": ["-c", "echo hello"]}"#

    override func setUpWithError() throws {
        area = URL(fileURLWithPath: realPath(FileManager.default.temporaryDirectory.path)).appendingPathComponent("mason-workflows-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: area.appendingPathComponent("home"), withIntermediateDirectories: true)
        store = try SessionStore(home: area.appendingPathComponent("home"))
    }
    override func tearDown() { try? FileManager.default.removeItem(at: area) }

    /// A session in a project of its own with this workflows file.
    private func fresh(_ file: String?, _ permission: Permission = .fullAccess) throws -> Session {
        let project = area.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        try "alpha\n".write(to: project.appendingPathComponent("notes.txt"), atomically: true, encoding: .utf8)
        try file.map { try Data($0.utf8).write(to: project.appendingPathComponent("mason.workflows.json")) }
        return try store.create(workspace: project.path, permission: permission)
    }
    private func run(_ session: inout Session, _ replies: ModelReply...) async {
        said = []
        let agent = Agent(store: store, model: ScriptedModel(replies + [ModelReply(text: "Done.")]), approve: { _ in true }, emit: { [unowned self] in if case .rulesUnread(let words) = $0 { said.append(words) } })
        agent.userHome = area.appendingPathComponent("home"); agent.hooksNeedSandbox = false
        await agent.run(&session, request: "Do it.")
    }
    private func manifest(_ flow: String, _ name: String = "hi") -> String { #"{"version": 1, "workflows": {""# + name + "\": " + flow + "}}" }

    func testFieldsMasonDoesNotKnowAreIgnored() async throws {
        for file in [#"{"$schema": "x", "version": 1, "workflows": {"hi": {"executable": "sh", "arguments": ["-c", "echo hello"], "description": "Says hello", "timeout": {"seconds": 5}, "directory": null, "events": null}}}"#,
                     "\u{FEFF}" + manifest(good)] {
            var session = try fresh(file)
            await run(&session, call("run_workflow", ["name": "hi"]))
            XCTAssertEqual(session.activities.first?.state, .completed, "\(file): \(session.activities)")
            XCTAssertTrue(session.activities.first?.result.contains("hello") == true)
            XCTAssertEqual(said, [], file)
        }
    }

    func testAFileThatCannotBeReadIsNamedAndTheRunGoesOn() async throws {
        let version = "mason.workflows.json must be version 1 with at most 24 workflows.", bad = "The workflow hi in mason.workflows.json is not valid."
        for (file, words) in [
            ("{\n  \"version\": 1\n  \"workflows\": {}\n}", "Line 3 of mason.workflows.json is not valid JSON."), ("", "Line 1 of mason.workflows.json is not valid JSON."),
            ("{\"version\": 1,\n\"workflows\": {\"a\n", "Line 2 of mason.workflows.json is not valid JSON."),
            ("[]", version), (#"{"version": 1}"#, version), (#"{"version": 2, "workflows": {}}"#, version), (#"{"version": "one", "workflows": {}}"#, version),
            (manifest(#"{"executable": "", "arguments": []}"#), bad), (manifest(#"{"executable": "sh", "arguments": "-c ls"}"#), bad), (manifest("null"), bad), (manifest(#"{"executable": "sh", "directory": 5}"#), bad),
            // A check the project asks for is not skipped without a word.
            (manifest(#"{"executable": "sh", "events": "beforeVerify"}"#), bad), (manifest(#"{"executable": "sh", "beforeVerify": "yes"}"#), bad),
            (manifest(good, "say hi"), "The workflow say hi in mason.workflows.json is not valid."), (manifest(good, String(repeating: "a", count: 90)), "The workflow \(String(repeating: "a", count: 60))… in mason.workflows.json is not valid."),
            (manifest(#"{"executable": "sh", "events": ["onSave"]}"#), "The workflow hi in mason.workflows.json names an event other than afterPlan, afterEdit or beforeVerify."),
            (manifest(#"{"executable": "sh", "directory": "../.."}"#), "The workflow hi in mason.workflows.json runs in a folder that is not in this project.")
        ] {
            var session = try fresh(file)
            await run(&session)
            XCTAssertEqual(session.state, "Completed", session.detail)
            XCTAssertEqual(said, [leftOut + words], file)
            XCTAssertEqual(try store.open(session.id)?.turns.last?.rulesUnread, leftOut + words, "the thread still says so later")
        }
    }

    func testItIsSaidOnceAndTheModelReadsWhy() async throws {
        var session = try fresh("[")
        await run(&session, call("run_workflow", ["name": "hi"]), ModelReply(text: "", toolCalls: [ToolCall(id: "helper", name: "delegate_task", arguments: #"{"task": "Look.", "files": ["notes.txt"]}"#)]), ModelReply(text: "Looked."))
        XCTAssertEqual(session.activities.first?.state, .failed)
        XCTAssertTrue(session.activities.first?.result.contains("mason.workflows.json is not valid JSON.") == true, "\(session.activities)")
        XCTAssertEqual(said.count, 1, "\(said)")
        XCTAssertEqual(session.verification, "Project verification unavailable or changed", "a check that can't be read isn't waived")

        // Beside rules that can't be read either, each has a line; and Plan says it too.
        var both = try fresh("[]", .readOnly)
        let rules = ApprovalRules(home: area.appendingPathComponent("home"), workspace: both.listedProject).file
        try FileManager.default.createDirectory(at: rules.deletingLastPathComponent(), withIntermediateDirectories: true)
        try "[".write(to: rules, atomically: true, encoding: .utf8)
        await run(&both)
        XCTAssertEqual(said.count, 2, "\(said)")
        XCTAssertEqual(both.turns.last?.rulesUnread, said.joined(separator: "\n"))

        var none = try fresh(nil)
        await run(&none)
        XCTAssertEqual(said, [])
        XCTAssertNil(none.turns.last?.rulesUnread)
    }
}
