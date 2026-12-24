import XCTest
@testable import MasonCore

/// Undoing one part of a file leaves the rest of it as it is, line endings and all.
final class UndoPartTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    /// What you type after the run is yours: no part of the file goes back then, and no later Undo takes your line away.
    func testAFileYouChangedSinceIsLeftAlone() async throws {
        let mine = "ONE\ntwo\nthree\nmy own line\nfour\nfive\nsix\nSEVEN\n"
        for next in ["Undo file", "Undo run", "Undo all"] {
            let project = try RunProject(git: false); made.append(project)
            try project.write("a.txt", "one\ntwo\nthree\nfour\nfive\nsix\nseven\n")
            await project.run("Change it", [call("read_file", ["path": "a.txt"]), call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "ONE"]), call("edit_file", ["path": "a.txt", "old_text": "seven", "new_text": "SEVEN"])])
            let left = try XCTUnwrap(project.read("a.txt")), workspace = try Workspace(path: project.root.path)
            func parts() -> [Keeping.Hunk] { Keeping.files(project.session, workspace: workspace).first.map { Keeping.hunks(before: $0.before, current: $0.current ?? "") } ?? [] }
            try project.write("a.txt", mine)
            XCTAssertEqual(parts().count, 3)
            for part in parts() {
                let said = try Keeping.undoPart(&project.session, path: "a.txt", hunk: part, store: project.store)
                XCTAssertEqual(said, Keeping.Outcome(conflicts: ["a.txt"], message: Keeping.conflictWords(["a.txt"])), part.label + ": the words Undo file uses")
            }
            switch next {
            case "Undo file": XCTAssertEqual(try Keeping.undo(&project.session, path: "a.txt", store: project.store).conflicts, ["a.txt"])
            case "Undo run": XCTAssertEqual(try Agent.undoRun(&project.session, turn: project.turn.id, store: project.store)?.skipped, ["a.txt"])
            default: XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).conflicts, ["a.txt"])
            }
            assertSame(project.read("a.txt"), mine, next + " afterwards")
            guard next == "Undo file" else { continue }
            // Without your line it is as the run left it, and a part can go back.
            try project.write("a.txt", left)
            XCTAssertEqual(try Keeping.undoPart(&project.session, path: "a.txt", hunk: parts()[0], store: project.store).done, ["a.txt"])
            assertSame(project.read("a.txt"), "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n", "one part")
        }
    }

    func testUndoOfOnePartKeepsTheOtherLinesAsTheyAre() {
        let before = "one\r\ntwo\nthree\r\nfour\nfive\n", now = "ONE\r\ntwo\nthree\r\nFOUR\nfive\n"
        assertSame(Keeping.revert(before: before, current: now, hunk: 0), "one\r\ntwo\nthree\r\nFOUR\nfive\n", "a file with both kinds of line ending")
        assertSame(Keeping.revert(before: before, current: now, hunk: 1), "ONE\r\ntwo\nthree\r\nfour\nfive\n", "the line that comes back has its own ending")
        assertSame(Keeping.revert(before: "one\ntwo\n", current: "ONE\r\ntwo\r\n", hunk: 0), "one\r\ntwo\r\n", "in a file that has only one kind now, it takes that")
        assertSame(Keeping.revert(before: "one\ntwo", current: "one\nTWO\nmore", hunk: 0), "one\ntwo", "a last line without an ending")
        assertSame(Keeping.revert(before: "one\ntwo\nthree\n", current: "one\n", hunk: 0), "one\ntwo\nthree\n", "lines that were deleted at the end")
        assertSame(Keeping.revert(before: "one\ntwo\n", current: "one", hunk: 0), "one\ntwo", "the end of the file stays as it is now")
        assertSame(Keeping.revert(before: "one\r\ntwo\r\n", current: "", hunk: 0), "one\r\ntwo\r\n", "everything was deleted")
        assertSame(Keeping.revert(before: "a\r\r\nb\nc\n", current: "a\r\r\nB\nc\n", hunk: 0), "a\r\r\nb\nc\n", "a CR that stands alone")
        assertSame(Keeping.revert(before: nil, current: "one\n", hunk: 0), "", "a file that was new")
    }
}
