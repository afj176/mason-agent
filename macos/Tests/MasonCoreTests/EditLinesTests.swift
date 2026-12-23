import XCTest
@testable import MasonCore

/// edit_file and the line endings of the file it changes (docs/design/review-fixes.md §24).
final class EditLinesTests: XCTestCase {
    private func edited(_ text: String, _ old: String, _ new: String) -> String? {
        FileTools.locate(old, in: text).map { FileTools.replacing($0, in: text, with: new, old: old) }
    }

    func testAPassageThatBeginsOrEndsWithALineBreak() {
        let text = "one\r\ntwo\r\nthree\r\n"
        assertSame(edited(text, "\ntwo", "\nTWO"), "one\r\nTWO\r\nthree\r\n", "a bare line break first")
        assertSame(edited(text, "\ntwo", "\nTWO\nmore"), "one\r\nTWO\r\nmore\r\nthree\r\n", "and a new line")
        assertSame(edited(text, "\ntwo\nthree", "\nTWO\nTHREE"), "one\r\nTWO\r\nTHREE\r\n", "with a line break in it as well")
        assertSame(edited(text, "\ntwo", ""), "one\r\nthree\r\n", "the line goes with its break")
        assertSame(edited(text, "two\n", "TWO\n"), "one\r\nTWO\r\nthree\r\n", "a bare line break last")
        assertSame(edited(text, "two\n", ""), "one\r\nthree\r\n", "the line goes with its break")
        assertSame(edited(text, "\r\ntwo", "\r\nTWO"), "one\r\nTWO\r\nthree\r\n", "written as the file has it")
        assertSame(edited(text, "\ntwo", " two"), "one two\r\nthree\r\n", "two lines become one")
        assertSame(edited("one\n\ntwo\r\nthree\r\n", "\ntwo", "\nTWO"), "one\n\nTWO\r\nthree\r\n", "in a file with both kinds, at a line feed that stands alone")
        XCTAssertEqual(FileTools.locate("\nx", in: "a\nx\r\nb\r\nx\r\n")?.ranges.count, 2, "both kinds of line break count as places")
    }
}
