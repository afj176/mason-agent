import XCTest
@testable import MasonCore

/// Blocks a model wrote badly, and numbers that do not fit (docs/design/review-fixes.md §10): each is drawn or shown as
/// its source, and none ends the program.
final class UnreadableBlocksTests: XCTestCase {
    struct Shared: Decodable {
        struct Block: Decodable { let language: String; let source: String }
        struct Text: Decodable { let lines: [String] }
        let blocks: [Block]
        let text: Text
    }

    static func shared() throws -> Shared {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        return try JSONDecoder().decode(Shared.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/rich-blocks.json")))
    }

    /// Everything the app and the command line do with a reply that holds `source`.
    func use(_ source: String, _ language: String) {
        let reply = "Before.\n\n" + (language == "text" ? source : "```" + language + "\n" + source + "\n```") + "\n\nAfter."
        let blocks = MarkdownBlocks.split(reply, final: true)
        XCTAssertEqual(blocks.first?.text, "Before."); XCTAssertEqual(blocks.last?.text, "After.")
        for block in blocks {
            switch block.shown {
            case .chart(let spec): draw(spec)
            case .diagram(let diagram): draw(diagram)
            case .table(let table): draw(table)
            case .notDrawn, .code, .text: break
            }
            for line in block.text.components(separatedBy: "\n") {
                _ = Syntax.tokens(line, language: "js"); _ = Syntax.tokens(line, language: "html")
                _ = CodeHeader.parse(info: line, lineBefore: line).label
                _ = FileMentions.target(line, known: ["logs/app.log", "src/app.ts"])
                _ = FileMentions.linkPaths(line, known: ["logs/app.log", "src/app.ts"])
                _ = ProseLine.parse(line); _ = ReplyPicture.only(line)
            }
        }
        _ = PreviewItem.items(in: reply)
        _ = ActivityScenes.command(Activity(tool: "run_shell", subject: "x", state: .completed, result: reply))
    }

    func draw(_ spec: ChartSpec) {
        XCTAssertTrue(spec.series.allSatisfy { $0.values.allSatisfy { $0.isFinite && abs($0) <= 1e15 } })
        for kind in ChartSpec.Kind.allCases {
            let svg = ReplySVG.chart(spec.with(kind: kind))
            XCTAssertFalse(svg.contains("nan") || svg.contains("inf"), "\(kind): \(spec.source.prefix(200))")
        }
        _ = spec.table; _ = spec.ticks.map(spec.label); _ = spec.source
    }

    func draw(_ diagram: Diagram) {
        XCTAssertNotNil(ReplySVG.diagram(diagram))
        if case .flowchart(let chart) = diagram {
            let frames = chart.frames()
            XCTAssertTrue(frames.width.isFinite && frames.height.isFinite && frames.width < 20_000 && frames.height < 20_000)
        }
    }

    func draw(_ table: TableData) {
        _ = table.markdown; _ = table.csv; _ = table.numericColumns
        for column in table.headers.indices { _ = table.sorted(by: column, ascending: true) }
        _ = ReplyPrint.table(table, tty: true, width: 40)
        if let chart = ChartSpec.from(table) { draw(chart) }
    }

    func testTheSharedCasesAreDrawnOrShownAsTheirSource() throws {
        let cases = try Self.shared(), blocks = cases.blocks
        XCTAssertGreaterThan(blocks.count, 20); XCTAssertGreaterThan(cases.text.lines.count, 2)
        for block in blocks { use(block.source, block.language) }
        for line in cases.text.lines { use(line, "text") }
        // A chain of 400 boxes and a chart with nothing in it are shown as their source.
        for block in blocks where block.language == "chart" || block.source.contains("N399") || block.source == "flowchart" || block.source.isEmpty {
            let shown = MarkdownBlock(kind: .code, text: block.source, language: block.language, closed: true).shown
            if block.language != "text" { XCTAssertEqual(shown, .notDrawn, String(block.source.prefix(60))) }
        }
        XCTAssertEqual(RichBlocks.notDrawn, "This block could not be drawn.")
        // A kind Mason doesn't draw says so; the others are blocks that can't be read.
        for (source, line) in [("pie title Pets\n\"Dogs\" : 386", "This kind of diagram isn't drawn yet"), ("gantt\ntitle A", "This kind of diagram isn't drawn yet"),
                               ("", RichBlocks.notDrawn), ("flowchart LR", RichBlocks.notDrawn)] {
            let block = MarkdownBlock(kind: .code, text: source, language: "mermaid", closed: true)
            XCTAssertEqual(block.shown, .notDrawn, source)
            XCTAssertEqual(block.undrawn, line, source)
        }
    }

    func testNumbersThatCannotBeDrawnShowTheSource() {
        func shown(_ values: String, kind: String = "line", x: String = #"["a","b"]"#) -> MarkdownBlock.Shown {
            MarkdownBlock(kind: .code, text: #"{"kind":"\#(kind)","x":\#(x),"series":[{"name":"n","values":[\#(values)]}]}"#, language: "chart", closed: true).shown
        }
        for values in ["1e300,1", "-1e300,1", "1,99999999999999999999999999", "1.1e15,2", "1e999,1", "-5,1e16"] {
            for kind in ["bar", "line", "area", "donut", "number"] { XCTAssertEqual(shown(values, kind: kind), .notDrawn, "\(kind) \(values)") }
        }
        for values in ["1e15,-1e15", "0,0", "0.0001,3"] {
            guard case .chart(let spec) = shown(values) else { XCTFail(values); continue }
            draw(spec)
        }
        // A label may be any number: it is only written.
        guard case .chart(let spec) = shown("1,2", x: "[1e300,2026]") else { return XCTFail("labels") }
        XCTAssertEqual(spec.x, ["1e+300", "2026"])
        XCTAssertEqual(shown("-1,2", kind: "donut"), .notDrawn, "a part of a circle is not negative")
        XCTAssertEqual(shown("0,0", kind: "donut"), .notDrawn, "nor are all of them nothing")

        // A table with such a number is a table, and offers no chart.
        let table = "| a | b |\n|---|---|\n| x | 99999999999999999999999999999 |"
        guard case .table(let read) = MarkdownBlock(kind: .table, text: table, language: "", closed: true).shown else { return XCTFail("a table") }
        XCTAssertNil(ChartSpec.from(read))
        XCTAssertNotNil(ChartSpec.from(Tables.find(in: "| a | b |\n|---|---|\n| x | 9 |").first!))
    }

    func testATableThatCannotBeReadShowsItsSourceAndALineWithABarIsText() {
        func shown(_ text: String) -> MarkdownBlock.Shown { MarkdownBlock(kind: .table, text: text, language: "", closed: true).shown }
        XCTAssertEqual(shown("| a | b |\n|---|---|\n| 1 | 2 | 3 |"), .notDrawn)
        XCTAssertEqual(shown("| a | b |\n|---|"), .notDrawn)
        XCTAssertEqual(shown("|x| is never negative"), .text)
    }

    /// A small fuzz test with a fixed seed: pieces that charts, diagrams and tables are made of, put together at random.
    func testRandomBlocksNeverEndTheProgram() {
        var state: UInt64 = 20261223
        func next(_ below: Int) -> Int { state = state &* 6364136223846793005 &+ 1442695040888963407; return Int((state >> 33) % UInt64(below)) }
        let numbers = ["0", "-1", "1e300", "-1e300", "1e999", "5e-324", "1e15", "99999999999999999999999999", "0.1", "null", "true", "\"7\"", "[1]", "{}", "-0", "123456789012345678"]
        let words = ["\"a\"", "\"\"", "1e300", "null", "2026", "\"x\\ny\"", "\"\\u0000\"", "\"é\""]
        let kinds = ["\"bar\"", "\"line\"", "\"area\"", "\"donut\"", "\"number\"", "\"pie\"", "5", "null"]
        for _ in 0..<1500 {
            let count = next(5)
            let values = (0..<count).map { _ in numbers[next(numbers.count)] }.joined(separator: ",")
            let labels = (0..<(next(4) == 0 ? next(6) : count)).map { _ in words[next(words.count)] }.joined(separator: ",")
            var json = "{\"kind\":\(kinds[next(kinds.count)]),\"title\":\(words[next(words.count)]),\"x\":[\(labels)],\"series\":[{\"name\":\"n\",\"values\":[\(values)]}],\"unit\":\(words[next(words.count)])}"
            if next(5) == 0 { json = String(json.prefix(next(json.count + 1))) }
            use(json, "chart")
        }
        let pieces = ["A", "B", "Cé", "N1", "[", "]", "(", ")", "((", "))", "{", "}", "[[", "]]", "-->", "---", "-.->", "==>", "--x", "|", "|a|", "&", ";", " ", "\n", "\"", "--", "<br>", ":", "->>", "-->>", "+", "subgraph", "end", "%%", "participant ", " as ", "\u{301}", "\u{FE0F}"]
        for round in 0..<1500 {
            let source = (round % 3 == 0 ? "sequenceDiagram\n" : round % 3 == 1 ? "flowchart LR\n" : "graph TD\n") + (0..<next(40)).map { _ in pieces[next(pieces.count)] }.joined()
            use(source, "mermaid")
        }
        let cells = ["|", "|", "|", "---", ":-", " ", "1", "-5", "$9", "99999999999999999999999999", "**a**", "\n", "\n", "`", "[x](", ")", "1,000%", "."]
        for _ in 0..<1500 { use((0..<next(40)).map { _ in cells[next(cells.count)] }.joined(), "text") }
    }

    /// An accent, or another mark that joins the letter before it, right after a box or an arrow: what stands before it is drawn.
    func testAMarkRightAfterABoxOrAnArrowEndsTheLine() {
        for mark in ["\u{301}", "\u{FE0F}", "\u{200D}", "\u{20E3}"] {
            for line in ["A[x]\(mark) --> B", "A -->\(mark)B", "A -->|yes|\(mark) B", "A[x] &\(mark)B", "A[x]\(mark)"] {
                use("flowchart TD\n" + line, "mermaid")
                guard case .flowchart(let chart) = Diagram.parse("flowchart TD\n" + line + "\nC --> D") else { XCTFail(line); continue }
                XCTAssertEqual(chart.nodes.map(\.id), ["A", "C", "D"], line)
                XCTAssertEqual(chart.edges.map(\.to), ["D"], line)
            }
        }
    }

    func testNumbersFromAModelAServerOrAFileAreNeverTooLarge() async throws {
        XCTAssertEqual(Int(given: 3.9), 3); XCTAssertNil(Int(given: 1e300)); XCTAssertNil(Int(given: .infinity)); XCTAssertNil(Int(given: .nan)); XCTAssertEqual(Int(given: -1e15), -1_000_000_000_000_000)
        XCTAssertEqual(Int(bounded: 1e300), Int.largestGiven); XCTAssertEqual(Int(bounded: -.infinity), -Int.largestGiven); XCTAssertEqual(Int(bounded: Double.nan), 0); XCTAssertEqual(Int(bounded: Int.min), -Int.largestGiven)
        for huge: Any in [1e300, -1e300, "9223372036854775807", Int.max, Int.min] {
            let number = try XCTUnwrap(Agent.integer(huge))
            XCTAssertLessThanOrEqual(number.magnitude, Int.largestGiven.magnitude, "room is left to add to it")
        }
        XCTAssertNil(Agent.integer(Double.nan)); XCTAssertEqual(Agent.integer(12.0), 12); XCTAssertEqual(Agent.integer(" 12 "), 12)
        XCTAssertEqual(WebReader.offset(1e300), Int.largestGiven)

        // read_file with such numbers says what the file has; search_next with one finds no more.
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("mason-numbers-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        try "one\ntwo\nthree\n".write(to: root.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        let workspace = try Workspace(path: root.path)
        XCTAssertTrue(try Agent.readPart("a.txt", offset: 1, limit: Agent.integer(1e300)!, workspace: workspace).result.contains("[lines 1–3 of 3]"))
        XCTAssertThrowsError(try Agent.readPart("a.txt", offset: Agent.integer("9223372036854775807")!, limit: 1, workspace: workspace))

        // What a server, a page or a file can say about sizes, speeds and places.
        XCTAssertEqual(ModelsWords.speed(1e300), "1000000000000000 tok/s")
        XCTAssertEqual(DesignSystemCheck.hex("rgb(99999999999999999999999, 0, 0)"), "#ff0000")
        XCTAssertFalse(SitePreview.listening(99_999)); XCTAssertFalse(SitePreview.listening(-1))
        let summary = ActivityScenes.command(Activity(tool: "run_shell", subject: "t", state: .completed, result: "exit 1\nRan 5 tests in 1s\nFAILED (failures=9223372036854775807, errors=9223372036854775807)"))
        XCTAssertEqual(summary.exitCode, 1)
        XCTAssertEqual(WorkLine.duration(1e300), WorkLine.duration(1e15))
    }
}
