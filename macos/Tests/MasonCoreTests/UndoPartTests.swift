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

    /// With the only part everything goes back, as Undo file does it: the file is undone then, not a change of nothing.
    func testTheOnlyPartIsTheWholeFile() async throws {
        let project = try RunProject(git: false); made.append(project)
        for (path, text) in ["change.txt": "one\ntwo\n", "end.txt": "one\ntwo", "gone.txt": "to\r\ndelete\n", "both.txt": "one\ntwo\nthree\nfour\nfive\nsix\nseven\n"] { try project.write(path, text) }
        let before = try project.files(), workspace = try Workspace(path: project.root.path)
        await project.run("Change them", [call("write_file", ["path": "made.txt", "content": "made\n"]), shell("mkdir new; echo made > new/by.txt"),
                                          shell("printf 'one\\nTWO\\n' > change.txt; printf 'one\\nTWO\\n' > end.txt; rm gone.txt; printf 'ONE\\ntwo\\nthree\\nfour\\nfive\\nsix\\nSEVEN\\n' > both.txt")])
        func file(_ path: String) -> Keeping.File? { Keeping.files(project.session, workspace: workspace).first { $0.path == path } }
        func parts(_ path: String) -> [Keeping.Hunk] { file(path).map { Keeping.hunks(before: $0.before, current: $0.current ?? "") } ?? [] }
        func undo(_ path: String) throws -> Keeping.Outcome { try Keeping.undoPart(&project.session, path: path, hunk: try XCTUnwrap(parts(path).first, path), store: project.store) }

        // What you make yourself where the run deleted a file is yours.
        try project.write("gone.txt", "my own\n")
        XCTAssertEqual(try undo("gone.txt"), Keeping.Outcome(conflicts: ["gone.txt"], message: Keeping.conflictWords(["gone.txt"])))
        assertSame(project.read("gone.txt"), "my own\n", "your own file")
        try FileManager.default.removeItem(at: project.at("gone.txt"))

        XCTAssertEqual(parts("both.txt").count, 2)
        XCTAssertEqual(try undo("both.txt").done, ["both.txt"])
        XCTAssertEqual(file("both.txt")?.state, .open, "one of its two parts is still changed")
        for (path, said) in ["made.txt": "Removed made.txt, which Mason created.", "new/by.txt": "Removed new/by.txt, which Mason created.", "change.txt": "Put change.txt back as it was.",
                             "end.txt": "Put end.txt back as it was.", "gone.txt": "Put gone.txt back as it was.", "both.txt": "Put both.txt back as it was."] {
            XCTAssertEqual(parts(path).count, 1, path)
            XCTAssertEqual(try undo(path), Keeping.Outcome(done: [path], message: said), path)
            XCTAssertEqual(file(path)?.state, .undone, path)
        }
        XCTAssertEqual(RunProject.differences(before, try project.files()), "", "every file is as it was, to the last byte")
        XCTAssertEqual(try Agent.undoRun(&project.session, turn: project.turn.id, store: project.store)?.skipped, [], "and nothing of it is taken for a change of yours")
        XCTAssertEqual(RunProject.differences(before, try project.files()), "", "after Undo run too")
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
