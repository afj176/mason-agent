import XCTest
@testable import MasonCore

/// A name that starts with a dot keeps it wherever a file is named: in the steps, in a reply and in the rewind list.
final class DotNamesTests: XCTestCase {
    func testTheFirstDotBelongsToTheName() {
        for (given, wanted) in [(".gitignore", ".gitignore"), ("./.github/x.yml", ".github/x.yml"), (".\\src\\a.cs", "src/a.cs"), ("..data/a", "..data/a"), ("/src/a.swift", "src/a.swift"),
                                ("././a", "a"), ("../a", "a"), (".", "."), ("..", "..")] {
            XCTAssertEqual(ActivityScenes.normalize(given), wanted)
        }
    }

    func testStepsRepliesAndTheRewindList() {
        var turn = Turn(request: "Ignore more")
        turn.changes = [FileChange(path: "gitignore", before: "a\n", after: "b\n"), FileChange(path: ".gitignore", before: "a\n", after: "a\nb\n"), FileChange(path: ".site/index.html", before: nil, after: "b\n")]
        var session = Session(workspace: "/p"); session.turns = [turn]
        XCTAssertEqual(Rewind.plan(session, turn: 0)?.files.map(\.path), ["gitignore", ".gitignore", ".site/index.html"])
        let step = Activity(tool: "edit_file", subject: "./.gitignore", state: .completed, result: "")
        XCTAssertEqual(ActivityScenes.path(of: step), ".gitignore")
        XCTAssertEqual(ActivityScenes.change(for: ".gitignore", in: turn.changes)?.after, "a\nb\n"); XCTAssertEqual(ActivityScenes.change(for: "gitignore", in: turn.changes)?.after, "b\n")
        XCTAssertEqual(ReplyFile.rows(answer: "Open `./.site/index.html`.", changes: turn.changes).map(\.path), [".site/index.html"], "one file, not two")
    }
}
