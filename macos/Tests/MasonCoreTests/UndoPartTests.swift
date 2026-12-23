import XCTest
@testable import MasonCore

/// Undoing one part of a file leaves the rest of it as it is, line endings and all.
final class UndoPartTests: XCTestCase {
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
