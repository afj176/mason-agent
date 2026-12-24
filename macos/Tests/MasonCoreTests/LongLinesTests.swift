import XCTest
@testable import MasonCore

/// Lines of one character repeated thousands of times, as rulers in files and stuck models write them: reading them takes
/// a moment, and ordinary lines are read as before (docs/design/review-fixes.md §10, §25).
final class LongLinesTests: XCTestCase {
    func took(_ body: () -> Void) -> TimeInterval { let start = Date(); body(); return Date().timeIntervalSince(start) }

    func testALineOfDashesIsNamedAtOnce() {
        // The same cases as on Linux.
        let dashes = String(repeating: "-", count: 100_000)
        let time = took {
            XCTAssertEqual(Keeping.whatPart(added: [dashes], removed: [], above: []), "New lines")
            XCTAssertEqual(Keeping.whatPart(added: [], removed: ["a" + dashes], above: [dashes]), "Removed lines")
            XCTAssertEqual(Keeping.whatPart(added: ["a" + String(repeating: "-b", count: 50_000) + " ;"], removed: ["x"], above: []), "Changed lines")
        }
        XCTAssertLessThan(time, 3)
        for line in ["--- title ---", "/* ---- a comment ---- */", "<!-- ---- a comment ---- -->", "-- sql comment", "# x", "an ordinary line - with a dash"] {
            XCTAssertEqual(Keeping.whatPart(added: [line], removed: [], above: []), "New lines", line)
        }
    }

    func testStyleRulesAreReadAsBefore() throws {
        XCTAssertEqual(Keeping.styleRule("  .nav a:hover > b-c {  "), ".nav a:hover > b-c")
        XCTAssertEqual(Keeping.styleRule("#main{"), "#main")
        for line in ["", "{", " {", ".nav a", ".nav a {}", ".nav a, b {", "1a {", ". a {", "a > {", "if (x) {", "- {", "@media {"] { XCTAssertNil(Keeping.styleRule(line), line) }
        // The pattern it replaces, on lines short enough for it.
        let old = try NSRegularExpression(pattern: #"^\s*([.#]?[A-Za-z][\w-]*(?:[\s>+~:.#-]+[\w-]+)*)\s*\{\s*$"#)
        let pieces = ["a", "B", "1", "_", "-", "-", " ", " ", ">", "+", "~", ":", ".", "#", "{", "{", "é", ",", "\t"]
        var state: UInt64 = 28
        func next(_ below: Int) -> Int { state = state &* 6364136223846793005 &+ 1442695040888963407; return Int((state >> 33) % UInt64(below)) }
        var rules = 0
        for _ in 0..<20_000 {
            let line = (0..<next(12)).map { _ in pieces[next(pieces.count)] }.joined() + (next(2) == 0 ? " {" : "")
            let match = old.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)).flatMap { Range($0.range(at: 1), in: line) }.map { String(line[$0]) }
            XCTAssertEqual(Keeping.styleRule(line), match, line.debugDescription)
            if match != nil { rules += 1 }
        }
        XCTAssertGreaterThan(rules, 300)
    }

    func testALongRunOfOneCharacterInAReplyIsReadInAMoment() {
        for piece in ["-", " ", "<", "(", "[", "`", "*", "_", "1", "a", "|", "#", ">", ".", "=", "~", "&", "- ", "-- ", "a-", "url("] {
            let line = String(repeating: piece, count: 20_000 / piece.count)
            let time = took {
                for block in MarkdownBlocks.split("a\n\n" + line + "\n\n```" + "html\n" + line + "\n```\n", final: true) { _ = block.shown; _ = ProseLine.parse(block.text) }
                _ = FileMentions.linkPaths(line, known: ["a.txt"])
                _ = CodeHeader.parse(info: "js " + line, lineBefore: line)
                _ = Syntax.tokens(line, language: "html")
                _ = ReplyPicture.find(line); _ = ReplyFile.rows(answer: line, changes: [])
                _ = Diagram.parse("flowchart LR\nA --" + line + "--> B")
                _ = Diagram.parse("sequenceDiagram\nA->>" + line + ": x")
                _ = DesignState.systemName(fromDesign: "# a" + line + "b")
                _ = DesignExport.references("a { background: url(" + line)
                _ = ActivityScenes.command(Activity(tool: "run_shell", subject: "x", state: .completed, result: "exit 0\n" + String(line.prefix(8000))))
            }
            XCTAssertLessThan(time, 4, "\(piece.debugDescription) took \(time) seconds")
        }
        XCTAssertEqual(DesignState.systemName(fromDesign: "# Kiln   design  system"), "Kiln")
        XCTAssertEqual(ActivityScenes.command(Activity(tool: "run_shell", subject: "x", state: .completed, result: "exit 0\n12 tests passed, 3 failed")).passed, 12)
        XCTAssertEqual(DesignExport.references("a{background:url( \"a b.png\" )} b{background:url(c.png)}"), ["a b.png", "c.png"])
        XCTAssertEqual(Syntax.tokens("a <!-- b -->", language: "html").map(\.kind), [.plain, .comment])
    }
}
