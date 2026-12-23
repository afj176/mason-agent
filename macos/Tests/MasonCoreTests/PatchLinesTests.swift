import XCTest
@testable import MasonCore

/// apply_patch: a hunk without context, line endings, and several sections for one file (docs/design/review-fixes.md §24).
final class PatchLinesTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    private func patched(_ text: String, _ hunks: String) throws -> String { try ApplyPatch.apply(ApplyPatch.parse("*** Begin Patch\n*** Update File: f\n" + hunks + "\n*** End Patch")[0], to: text) }

    func testAHunkWithoutContext() throws {
        assertSame(try patched("one\ntwo\n", "+three"), "one\ntwo\nthree\n", "added lines alone go to the end of the file")
        assertSame(try patched("one\ntwo\n", "@@\n+three\n+four"), "one\ntwo\nthree\nfour\n", "the same after an empty @@ line")
        assertSame(try patched("one\ntwo\n", "-one\n+ONE\n@@\n+three"), "ONE\ntwo\nthree\n", "the same when another hunk comes first")
        assertSame(try patched("one\r\ntwo\r\n", "+three"), "one\r\ntwo\r\nthree\r\n", "the same in a file with CRLF")
        assertSame(try patched("one\ntwo", "+three"), "one\ntwo\nthree", "a file without a final newline stays without one")
        assertSame(try patched("", "+one\n+two"), "one\ntwo\n", "an empty file")
        assertSame(try patched("def a():\n  1\ndef b():\n  2\n", "@@ def a():\n+  0"), "def a():\n  0\n  1\ndef b():\n  2\n", "an added line goes below the place its @@ line names")
        assertSame(try patched("def a():\n  1\ndef b():\n  2\n", "@@ def a():\n+  3\n*** End of File"), "def a():\n  1\ndef b():\n  2\n  3\n", "unless it says it ends the file")
        XCTAssertThrowsError(try patched("one\n", "@@ def zzz():\n+two"), "an @@ line that is nowhere in the file is an error, not a guess") { XCTAssertEqual("\($0)", "In f, the @@ line was not found: def zzz():") }
    }

    func testLineEndingsStayAsTheyAre() throws {
        assertSame(try patched("one\r\ntwo\nthree\nfour\n", "-two\n+TWO"), "one\r\nTWO\nthree\nfour\n", "one stray CRLF does not convert the file")
        assertSame(try patched("one\r\ntwo\r\nthree\r\n", " one\n-two\n+TWO\n+more"), "one\r\nTWO\r\nmore\r\nthree\r\n", "a CRLF file stays CRLF")
        assertSame(try patched("one\r\ntwo\r\nthree\nfour\r\n", " two\n three\n+more\n four"), "one\r\ntwo\r\nthree\nmore\r\nfour\r\n", "every line keeps its own ending, and an added one takes the usual one")
        assertSame(try patched("one  \ntwo\n", " one\n-two\n+TWO"), "one  \nTWO\n", "a kept line keeps its trailing spaces")
        assertSame(try patched("one\r\ntwo\r\n", " one\n-two\n+TWO\n*** End of File"), "one\r\nTWO\r\n", "the end of a CRLF file is found")
        assertSame(try patched("one\r\ntwo", "-two\n+TWO"), "one\r\nTWO", "a last line without a newline stays without one")
        assertSame(try patched("one\ntwo\nthree\n", " two\n-three"), "one\ntwo\n", "the last line can go")
        assertSame(try patched("café\r\nü\r\n", "-u\u{308}\n+u"), "café\r\nu\r\n", "a line spelled with other code points is still found")
        // The patch itself may come with CRLF.
        assertSame(try patched("one\ntwo\n", " one\r\n-two\r\n+TWO\r"), "one\nTWO\n", "a patch that arrives with CRLF")
    }

    /// A line that is found only without its indentation takes the patch's: Python and YAML mean something by it.
    func testALineFoundWithoutItsIndentationTakesThePatchs() throws {
        assertSame(try patched("\tif a:\n\t\tb\n", " if a:\n-  b\n+  c"), "if a:\n  c\n", "both lines keep one kind of indentation")
    }

    // MARK: through the engine

    private func project(git: Bool = false) throws -> RunProject { let new = try RunProject(git: git); made.append(new); return new }
    private func patch(_ project: RunProject, _ sections: String) async -> String {
        await project.go("Apply the patch", [call("apply_patch", ["input": "*** Begin Patch\n" + sections + "\n*** End Patch"])])
        return project.session.activities.last?.result ?? ""
    }

    func testTwoSectionsForOneFile() async throws {
        let project = try project(), text = "one\r\ntwo\r\nthree\r\nfour\r\n"
        try project.write("a.txt", text)
        var said = await patch(project, "*** Update File: a.txt\n-one\n+ONE\n*** Add File: n.txt\n+first\n*** Update File: a.txt\n ONE\n-two\n+TWO\n*** Update File: n.txt\n first\n+second")
        assertSame(project.read("a.txt"), "ONE\r\nTWO\r\nthree\r\nfour\r\n", "the second section works on what the first left (" + said + ")")
        assertSame(project.read("n.txt"), "first\nsecond\n", "also for a file the patch adds")
        XCTAssertEqual(project.listed, ["a.txt", "n.txt"], "and it counts as one change to the file"); XCTAssertEqual(project.turn.changes.count, 2)
        _ = try Agent.undoLatest(&project.session, store: project.store)
        assertSame(project.read("a.txt"), text, "Undo puts back what was there before both"); XCTAssertNil(project.read("n.txt"))

        said = await patch(project, "*** Update File: a.txt\n-one\n+ONE\n*** Update File: a.txt\n-nowhere\n+x")
        assertSame(project.read("a.txt"), text, "when a later section does not fit, the file stays as it was"); XCTAssertTrue(said.hasPrefix("In a.txt, these lines were not found:\nnowhere"), said)

        said = await patch(project, "*** Update File: a.txt\n*** Move to: b.txt\n-one\n+ONE\n*** Update File: b.txt\n-two\n+TWO\n*** Add File: a.txt\n+new")
        assertSame(project.read("b.txt") ?? said, "ONE\r\nTWO\r\nthree\r\nfour\r\n", "a section may follow a moved file"); assertSame(project.read("a.txt") ?? said, "new\n", "and a new one take its place")
        _ = try Agent.undoLatest(&project.session, store: project.store)
        assertSame(project.read("a.txt"), text, "Undo after a move"); XCTAssertNil(project.read("b.txt"))

        said = await patch(project, "*** Delete File: a.txt\n*** Add File: a.txt\n+fresh")
        assertSame(project.read("a.txt") ?? said, "fresh\n", "a file may be replaced")
        said = await patch(project, "*** Add File: a.txt\n+again")
        assertSame(project.read("a.txt"), "fresh\n", "but a new one never takes the place of one that is there"); XCTAssertEqual(said, "a.txt already exists; change it with *** Update File. Nothing was changed.")
    }

    func testALaterFileThatCannotBeWritten() async throws {
        let project = try project()
        try project.write("a.txt", "one\n"); try project.write("move.txt", "kept\n"); try project.write("old", "file\n")
        var said = await patch(project, "*** Update File: a.txt\n-one\n+ONE\n*** Add File: a.txt/in.txt\n+x\n*** Add File: c.txt\n+c")
        assertSame(project.read("a.txt"), "ONE\n", "the first file is written"); XCTAssertNil(project.read("c.txt"), "the one after it is not")
        XCTAssertTrue(said.hasPrefix("a.txt/in.txt could not be written: ") && said.contains("\nNot changed: a.txt/in.txt, c.txt.\nChanged before that:\nEdited a.txt"), "the model hears which is which: " + said)
        XCTAssertEqual(project.listed, ["a.txt"], "only what was written is on the card")
        _ = try Agent.undoLatest(&project.session, store: project.store)
        assertSame(project.read("a.txt"), "one\n", "and Undo takes that back")

        said = await patch(project, "*** Update File: move.txt\n*** Move to: a.txt/moved.txt\n-kept\n+KEPT")
        assertSame(project.read("move.txt"), "kept\n", "a file that can't be written at its new place stays at the old one (" + said + ")"); XCTAssertEqual(project.listed, [])
        said = await patch(project, "*** Update File: a.txt\n-one\n+ONE\n*** Add File: big.txt\n+" + String(repeating: "x", count: Workspace.maxFileBytes))
        assertSame(project.read("a.txt"), "one\n", "a file that would be too large is known before the first is written"); XCTAssertEqual(said, "big.txt would be larger than 2 MiB. Nothing was changed.")
        said = await patch(project, "*** Add File: old/in.txt\n+x\n*** Delete File: old")
        assertSame(project.read("old/in.txt"), "x\n", "a folder takes the place of a file the patch deletes (" + said + ")")
    }
}
