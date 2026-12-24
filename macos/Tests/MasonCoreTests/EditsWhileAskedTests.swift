import XCTest
@testable import MasonCore

/// A file that is saved while the card of an edit to it is open (docs/design/review-fixes.md §13).
final class EditsWhileAskedTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private let words = "a.txt changed while the edit was waiting for approval, so nothing was written."

    /// Someone saves `saved` while the first card is open, and then says yes to it and to every later one.
    private func project(_ steps: [ModelReply], saved: @escaping (RunProject) throws -> Void, first: (RunProject) throws -> Void = { _ in }) async throws -> (project: RunProject, model: ScriptedModel) {
        let project = try RunProject(git: false, permission: .reviewEdits); made.append(project)
        try project.write("a.txt", "one\ntwo\n"); try project.write("b.txt", "bee\n"); try first(project)
        var cards = 0
        let model = await project.go("Change a.txt", steps, approve: { _ in
            cards += 1
            if cards == 1 { do { try saved(project) } catch { XCTFail("\(error)") } }
            return true
        })
        XCTAssertGreaterThan(cards, 0); XCTAssertEqual(project.session.state, "Completed", project.session.detail)
        return (project, model)
    }
    private func tools(_ name: String, _ arguments: String) -> ModelReply { ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: arguments)]) }
    private let read = call("read_file", ["path": "a.txt"])

    func testYourVersionStaysAndTheModelIsShownIt() async throws {
        let ways: [(name: String, step: ModelReply)] = [
            ("edit_file", call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "ONE"])),
            ("edits", tools("edit_file", #"{"path":"a.txt","edits":[{"old_text":"one","new_text":"ONE"},{"old_text":"two","new_text":"TWO"}]}"#)),
            ("write_file", call("write_file", ["path": "a.txt", "content": "ONE\n"])),
            ("apply_patch", call("apply_patch", ["input": "*** Begin Patch\n*** Update File: b.txt\n-bee\n+BEE\n*** Update File: a.txt\n-one\n+ONE\n*** End Patch"]))]
        for (name, step) in ways {
            let (project, model) = try await project([read, step, call("edit_file", ["path": "a.txt", "old_text": "mine", "new_text": "mine too"])], saved: { try $0.write("a.txt", "one\ntwo\nmine\n") })
            let told = project.session.activities[1].result
            XCTAssertTrue(told.contains(words + " Its current text:\n") && told.contains("3\tmine"), name + ": " + told)
            XCTAssertEqual(project.session.activities[1].state, .failed, name)
            XCTAssertTrue(model.seen[2].last?.content.contains(words) == true, name + ": the model is told")
            // Nothing else is written, and the next edit works on that text.
            XCTAssertEqual(project.read("a.txt"), "one\ntwo\nmine too\n", name); XCTAssertEqual(project.read("b.txt"), "bee\n", name); XCTAssertEqual(project.listed, ["a.txt"], name)
            XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store)?.saved, ["a.txt"], name)
            XCTAssertEqual(project.read("a.txt"), "one\ntwo\nmine\n", name + ": Undo brings back your version, not the older text")
        }
    }

    func testAFileThatAppearedOrWentAway() async throws {
        let appeared = try await project([call("write_file", ["path": "new.txt", "content": "model\n"])], saved: { try $0.write("new.txt", "yours\n") }).project
        XCTAssertEqual(appeared.read("new.txt"), "yours\n"); XCTAssertEqual(appeared.listed, [])
        let told = appeared.session.activities[0].result
        XCTAssertTrue(told.contains("new.txt changed while the edit was waiting for approval, so nothing was written. Its current text:\n") && told.contains("yours"), told)
        let gone = try await project([read, call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "ONE"])], saved: { try FileManager.default.removeItem(at: $0.at("a.txt")) }).project
        XCTAssertNil(gone.read("a.txt")); XCTAssertEqual(gone.session.activities[1].result, words); XCTAssertEqual(gone.listed, [])
        let deleting = try await project([call("apply_patch", ["input": "*** Begin Patch\n*** Delete File: a.txt\n*** End Patch"])], saved: { try $0.write("a.txt", "mine\n") }).project
        XCTAssertEqual(deleting.read("a.txt"), "mine\n", "a file you saved meanwhile is not deleted either")
        let untouched = try await project([read, call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "ONE"])], saved: { try $0.write("b.txt", "mine\n") }).project
        XCTAssertEqual(untouched.read("a.txt"), "ONE\ntwo\n"); XCTAssertEqual(untouched.session.activities[1].state, .completed)
    }

    func testALongFileShowsWhereItChanged() async throws {
        let lines = (1...400).map { "line \($0)" }
        let (project, _) = try await project([call("read_file", ["path": "long.txt"]), call("edit_file", ["path": "long.txt", "old_text": "line 7\n", "new_text": "seven\n"])], saved: {
            var mine = lines; mine[349] = "my line 350"
            try $0.write("long.txt", mine.joined(separator: "\n") + "\n")
        }, first: { try $0.write("long.txt", lines.joined(separator: "\n") + "\n") })
        let told = project.session.activities[1].result
        XCTAssertTrue(told.hasPrefix("long.txt changed while the edit was waiting for approval, so nothing was written. The current text where it changed:\n347\tline 347\n"), told)
        XCTAssertTrue(told.contains("\n350\tmy line 350\n") && !told.contains("\tline 100\n"), told)
        XCTAssertTrue(told.hasSuffix("\nMake your change against this text."), told)
        XCTAssertTrue(project.read("long.txt")!.contains("line 7\n"))
    }

    /// The request had changed the file before, and the next change is a command's: Undo still goes back to your version.
    func testUndoAfterAnEarlierChangeOfTheSameFile() async throws {
        for next in [call("edit_file", ["path": "a.txt", "old_text": "mine", "new_text": "mine too"]), shell("echo more >> a.txt")] {
            let project = try RunProject(git: false, permission: .reviewEdits); made.append(project)
            try project.write("a.txt", "one\ntwo\n")
            var cards = 0
            await project.go("Change it twice", [read, call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "ONE"]), call("edit_file", ["path": "a.txt", "old_text": "two", "new_text": "TWO"]), next], approve: { _ in
                cards += 1
                if cards == 2 { try? project.write("a.txt", "ONE\ntwo\nmine\n") }
                return true
            })
            XCTAssertNotEqual(project.read("a.txt"), "ONE\ntwo\nmine\n"); XCTAssertEqual(project.listed, ["a.txt"])
            let undone = project.session
            _ = try Agent.undoLatest(&project.session, store: project.store)
            XCTAssertEqual(project.read("a.txt"), "ONE\ntwo\nmine\n")
            _ = try Agent.undoLatest(&project.session, store: project.store, redo: true)
            project.session = undone
            XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 1 file. a.txt went back to the version you saved during the run.")
            XCTAssertEqual(project.read("a.txt"), "ONE\ntwo\nmine\n", "Undo all goes there too")
        }
    }

    /// The same when the earlier change belongs to an earlier request.
    func testUndoFileAcrossTwoRequests() async throws {
        let project = try RunProject(git: false, permission: .reviewEdits); made.append(project)
        try project.write("a.txt", "one\ntwo\n")
        await project.run("Change it", [read, call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "ONE"])])
        var cards = 0
        await project.go("Change it again", [read, call("edit_file", ["path": "a.txt", "old_text": "two", "new_text": "TWO"]), call("edit_file", ["path": "a.txt", "old_text": "two", "new_text": "TWO"])], approve: { _ in
            cards += 1
            if cards == 1 { try? project.write("a.txt", "ONE\ntwo\nmine\n") }
            return true
        })
        XCTAssertEqual(project.read("a.txt"), "ONE\nTWO\nmine\n")
        _ = try Keeping.undo(&project.session, path: "a.txt", store: project.store)
        XCTAssertEqual(project.read("a.txt"), "ONE\ntwo\nmine\n")
    }
}
