import XCTest
@testable import MasonCore

/// The question for a long edit says how much it leaves out (docs/design/review-fixes.md §22).
final class EditRowsTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    /// What the question shows when the model asks for this step.
    private func asked(_ step: ModelReply, files: [String: String] = [:]) async throws -> [String] {
        let project = try RunProject(git: false, permission: .reviewEdits); made.append(project)
        for (path, text) in files { try project.write(path, text) }
        var shown: [String] = []
        await project.go("Do it", [step], approve: { shown = $0.detail.components(separatedBy: "\n"); return false })
        return shown
    }
    private func lines(_ count: Int, _ word: String = "line") -> String { (1...count).map { "\(word) \($0)\n" }.joined() }

    func testALongEditSaysHowMuchIsMissing() async throws {
        var shown = try await asked(call("write_file", ["path": "a.txt", "content": lines(300)]))
        XCTAssertEqual(shown.count, 61); XCTAssertEqual(shown.first, "+ line 1"); XCTAssertEqual(shown.suffix(2), ["+ line 60", "… 240 more changed lines"])
        shown = try await asked(call("write_file", ["path": "a.txt", "content": lines(61)]))
        XCTAssertEqual(shown.last, "… 1 more changed line")
        shown = try await asked(call("write_file", ["path": "a.txt", "content": lines(60)]))
        XCTAssertEqual(shown.last, "+ line 60", "nothing is missing, so nothing is said")
        shown = try await asked(call("edit_file", ["path": "a.txt", "old_text": "one\n", "new_text": lines(100)]), files: ["a.txt": "one\ntwo\n"])
        XCTAssertEqual(shown.first, "- one"); XCTAssertEqual(shown.last, "… 41 more changed lines")
        let both: [[String: String]] = [["old_text": "one\n", "new_text": lines(50)], ["old_text": "two\n", "new_text": lines(50, "more")]]
        let several = String(decoding: try JSONSerialization.data(withJSONObject: ["path": "a.txt", "edits": both] as [String: Any]), as: UTF8.self)
        shown = try await asked(ModelReply(toolCalls: [ToolCall(id: "several", name: "apply_edits", arguments: several)]), files: ["a.txt": "one\ntwo\n"])
        XCTAssertEqual(shown.last, "… 42 more changed lines")
    }

    /// Every file of a patch is named, also when there is no room left for its lines.
    func testALongPatchNamesEveryFile() async throws {
        let sections = (1...5).map { file in "*** Add File: \(file).txt\n" + (1...50).map { "+line \($0)\n" }.joined() }.joined()
        let shown = try await asked(call("apply_patch", ["input": "*** Begin Patch\n" + sections + "*** Delete File: old.txt\n*** End Patch"]), files: ["old.txt": "old\n"])
        XCTAssertEqual(shown.filter { !$0.hasPrefix("+ ") }, ["Create 1.txt", "… 10 more changed lines", "Create 2.txt", "… 10 more changed lines", "Create 3.txt", "… 12 more changed lines",
                                                             "Create 4.txt", "… 50 more changed lines", "Create 5.txt", "… 50 more changed lines", "Delete old.txt"])
    }

    /// A window with less room cuts once more.
    func testCutTwice() {
        let long = EditRows.of(before: nil, after: lines(300), most: 60)
        XCTAssertEqual(EditRows.cut(long, most: 40).suffix(2), ["+ line 40", "… 260 more changed lines"])
        XCTAssertEqual(EditRows.cut(long, most: 60), long); XCTAssertEqual(EditRows.cut(long, most: 100), long)
        let patch = EditRows.of([("Edit a.txt", "one\n", lines(3)), ("Create b.txt", nil, "x\n"), ("Delete c.txt", "c\n", nil)])
        XCTAssertEqual(patch, ["Edit a.txt", "- one", "+ line 1", "+ line 2", "+ line 3", "Create b.txt", "+ x", "Delete c.txt"])
        XCTAssertEqual(EditRows.cut(patch, most: 4), ["Edit a.txt", "- one", "+ line 1", "+ line 2", "… 2 more changed lines and 2 more files"])
        XCTAssertEqual(EditRows.cut(patch, most: 7).last, "… 1 more file")
        XCTAssertEqual(EditRows.of(before: "… 5 more changed lines\n", after: "", most: 0), ["… 1 more changed line"], "a line of the file that reads like one of Mason's counts as one line")
        let edit = ApprovalRequest(tool: "edit_file", title: "Edit 2 files", detail: patch.joined(separator: "\n"), subject: "a.txt, b.txt"), command = ApprovalRequest(tool: "run_command", title: "ls", detail: "a\nb\nc", subject: "ls")
        XCTAssertEqual(EditRows.shown(edit, most: 4).last, "… 2 more changed lines and 2 more files"); XCTAssertEqual(EditRows.shown(command, most: 1), ["a", "… 2 more lines"])
    }
}
