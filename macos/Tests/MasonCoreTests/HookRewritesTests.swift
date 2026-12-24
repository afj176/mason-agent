import XCTest
@testable import MasonCore

/// What a hook makes of a file after an edit, as a formatter does, is Mason's own work (docs/design/review-fixes.md §2).
final class HookRewritesTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private let format = "tr a-z A-Z < a.txt > t && cat t > a.txt && rm t"
    private func hook(_ event: String, _ matcher: String = "") -> [String: String] {
        [".mason/hooks.json": #"{"hooks": {"\#(event)": [{\#(matcher)"hooks": [{"type": "command", "command": "\#(format)"}]}]}}"#]
    }

    private func project(_ files: [String: String], _ steps: [ModelReply], permission: Permission = .auto, onRequest: ((RunProject, Int) -> Void)? = nil) async throws -> RunProject {
        let project = try RunProject(git: false, permission: permission); made.append(project)
        for (path, text) in files { try project.write(path, text) }
        try project.write("a.txt", "one\ntwo\n")
        let workspace = try Workspace(path: project.root.path)
        Trust.trust(project.root.path, home: project.home)
        for setting in ["hooks on", "workflows format"] { _ = try Policies.command(setting, workspace: workspace, home: project.home) }
        let model = ScriptedModel(steps + [ModelReply(text: "It is ready.")])
        model.onRequest = { onRequest?(project, $0) }
        let agent = Agent(store: project.store, model: model, approve: { _ in true }, emit: { _ in })
        agent.userHome = project.home; agent.hooksNeedSandbox = false
        await agent.run(&project.session, request: "Change it")
        XCTAssertEqual(project.session.state, "Completed", project.session.detail)
        return project
    }

    func testUndoTakesItBackWithTheEdit() async throws {
        let ways: [(name: String, files: [String: String])] = [
            ("after the tool", hook("PostToolUse", #""matcher": "Edit|Write", "#)), ("before the answer", hook("Stop")),
            ("a workflow after an edit", ["mason.workflows.json": #"{"version": 1, "workflows": {"format": {"executable": "sh", "arguments": ["-c", "\#(format)"], "events": ["afterEdit"]}}}"#])]
        for (name, files) in ways {
            let project = try await project(files, [call("read_file", ["path": "a.txt"]), call("edit_file", ["path": "a.txt", "old_text": "two", "new_text": "three"])])
            XCTAssertEqual(project.read("a.txt"), "ONE\nTHREE\n", name); XCTAssertEqual(project.listed, ["a.txt"], name)
            let undone = try Agent.undoRun(&project.session, turn: project.turn.id, store: project.store)
            XCTAssertEqual(project.read("a.txt"), "one\ntwo\n", name); XCTAssertEqual(undone?.skipped, [], name)
            _ = try Agent.undoRun(&project.session, turn: project.turn.id, store: project.store, redo: true)
            XCTAssertEqual(project.read("a.txt"), "ONE\nTHREE\n", name + ", and done again")
        }
    }

    /// The same for a file that a command changed: what the hook made of it is not taken for a version you saved.
    func testAfterACommand() async throws {
        for (name, files) in [("after a step", hook("PostToolUse", #""matcher": "Bash|Edit|Write", "#)), ("before a step", hook("PreToolUse", #""matcher": "Edit|Write", "#))] {
            let project = try await project(files, [shell("echo three >> a.txt"), call("edit_file", ["path": "a.txt", "old_text": "THREE", "new_text": "four"]), shell("echo five >> a.txt")], permission: .workspaceEdits)
            XCTAssertEqual(project.read("a.txt"), name == "after a step" ? "ONE\nTWO\nFOUR\nFIVE\n" : "ONE\nTWO\nfour\nfive\n", name)
            XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 1 file.", name)
            XCTAssertEqual(project.read("a.txt"), "one\ntwo\n", name)
        }
    }

    /// A version of your own stays yours, also when a hook goes over it.
    func testYourOwnVersionStays() async throws {
        let project = try await project(hook("PostToolUse", #""matcher": "Edit|Write", "#), [
            call("read_file", ["path": "a.txt"]), call("edit_file", ["path": "a.txt", "old_text": "two", "new_text": "three"]), call("write_file", ["path": "b.txt", "content": "bee\n"])
        ], onRequest: { if $1 == 3 { try? $0.write("a.txt", "mine\n") } })
        XCTAssertEqual(project.read("a.txt"), "MINE\n")
        let undone = try Agent.undoRun(&project.session, turn: project.turn.id, store: project.store)
        XCTAssertEqual(project.read("a.txt"), "MINE\n"); XCTAssertEqual(undone?.skipped, ["a.txt"]); XCTAssertNil(project.read("b.txt"))
    }
}
