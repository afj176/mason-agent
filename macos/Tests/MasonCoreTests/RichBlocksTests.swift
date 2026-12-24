import XCTest
@testable import MasonCore

/// Rich replies (docs/design/rich-replies.md): tables, chart JSON, mermaid, bad blocks, code headers, the CLI's output.
final class RichBlocksTests: XCTestCase {
    let revenue = """
        | Product | Orders | Revenue | Share |
        |---|---:|---:|---:|
        | Mugs | 1,102 | $19,836 | 41% |
        | Prints | 604 | $15,100 | 31% |
        | Tote bags | 488 | $8,784 | 18% |
        | Stickers | 224 | $4,704 | 10% |
        """

    func testATableCopiesAndChartsWithoutAnAutomaticChart() throws {
        let table = try XCTUnwrap(Tables.find(in: revenue).first)
        XCTAssertEqual(table.label, "Table · 4 rows")
        XCTAssertEqual(table.numericColumns, [1, 2, 3])
        XCTAssertTrue(table.markdown.hasPrefix("| Product | Orders | Revenue | Share |\n| --- | ---: | ---: | ---: |"))
        XCTAssertEqual(table.csv.split(separator: "\n")[1], "Mugs,\"1,102\",\"$19,836\",41%")
        XCTAssertEqual(table.sorted(by: 1, ascending: true).map { $0[0] }, ["Stickers", "Tote bags", "Prints", "Mugs"])
        let chart = try XCTUnwrap(ChartSpec.from(table))
        XCTAssertEqual(chart.kind, .bar, "bars when the first column is not dates")
        XCTAssertEqual(chart.x, ["Mugs", "Prints", "Tote bags", "Stickers"])
        XCTAssertEqual(chart.title, "Orders and Revenue by product")

        let monthly = try XCTUnwrap(Tables.find(in: "| Month | Revenue |\n|---|---|\n| Jan | 4200 |\n| Feb | 5100 |").first)
        XCTAssertEqual(ChartSpec.from(monthly)?.kind, .line, "a line when the first column looks like dates")
        XCTAssertNil(ChartSpec.from(try XCTUnwrap(Tables.find(in: "| a | b |\n|---|---|\n| x | y |").first)))

        // Long tables are no longer cut at 40 rows.
        let long = "| n | v |\n|---|---|\n" + (1...250).map { "| \($0) | \($0 * 2) |" }.joined(separator: "\n")
        XCTAssertEqual(Tables.find(in: long).first?.rows.count, 250)
    }

    func testAChartBlockParsesOrSaysWhyNot() throws {
        let good = #"{"kind":"line","title":"Revenue by month","x":["Jan","Feb","Mar"],"series":[{"name":"Revenue","values":[4200,5100,6100]}],"unit":"$"}"#
        let spec = try ChartSpec.parse(good).get()
        XCTAssertEqual(spec.kind, .line)
        XCTAssertEqual(spec.series[0].values, [4200, 5100, 6100])
        XCTAssertEqual(spec.label(6000), "$6k")
        XCTAssertEqual(spec.ticks, [0, 2000, 4000, 6000, 8000])
        XCTAssertEqual(spec.table.rows[1], ["Feb", "5100"])
        XCTAssertEqual(try ChartSpec.parse(spec.source).get(), spec, "Copy gives a block that reads back the same")

        func reason(_ text: String) -> String? { if case .failure(let problem) = ChartSpec.parse(text) { return problem.reason }; return nil }
        XCTAssertEqual(reason("{not json"), "it is not valid JSON")
        XCTAssertEqual(reason(#"{"kind":"pie","x":["a"],"series":[{"name":"n","values":[1]}]}"#), "“pie” is not a kind of chart (bar, line, area, donut or number)")
        XCTAssertEqual(reason(#"{"kind":"bar","x":["a","b"],"series":[{"name":"n","values":[1]}]}"#), "“n” has 1 values for 2 labels")
        XCTAssertEqual(reason(#"{"kind":"bar","x":["a"],"series":[]}"#), "it has no values")
        XCTAssertNotNil(try? ChartSpec.parse(#"{"kind":"number","title":"Orders","series":[{"name":"Orders","values":[2418]}]}"#).get())
    }

    func testAMermaidFlowchartBecomesBoxesAndArrows() {
        let source = """
            flowchart LR
              cart[cart.js] -->|order| checkout[checkout.js]
              checkout -- charge --> payments[payments.js]
              payments -.->|paid or declined| checkout
              %% a comment
              classDef hot fill:#f00
            """
        guard case .flowchart(let chart) = Diagram.parse(source) else { return XCTFail("a flowchart is drawn") }
        XCTAssertEqual(chart.direction, .leftRight)
        XCTAssertEqual(chart.nodes.map(\.label), ["cart.js", "checkout.js", "payments.js"])
        XCTAssertEqual(chart.edges.map(\.label), ["order", "charge", "paid or declined"])
        XCTAssertEqual(chart.edges.map(\.dashed), [false, false, true])
        XCTAssertEqual(chart.nodes.map(\.rank), [0, 1, 2], "layers follow the arrows; the loop back does not climb")
        let frames = chart.frames()
        XCTAssertLessThan(frames.centres["cart"]!.x, frames.centres["checkout"]!.x)
        XCTAssertEqual(frames.centres["cart"]!.y, frames.centres["payments"]!.y)

        guard case .flowchart(let down) = Diagram.parse("graph TD\nA{Ready?} --> B & C\nB --> D((End))") else { return XCTFail() }
        XCTAssertEqual(down.nodes.first?.shape, .diamond)
        XCTAssertEqual(down.edges.count, 3)
        XCTAssertEqual(down.nodes.first { $0.id == "D" }?.shape, .circle)
        XCTAssertEqual(down.nodes.first { $0.id == "D" }?.rank, 2)
        XCTAssertEqual(down.widest, 2)
    }

    /// The ways models write arrows: also without spaces, and between names with a hyphen or in any script.
    func testArrowsWithAndWithoutSpaces() {
        // A line, its boxes and its arrows.
        let forms = [
            "A-->B; A,B; A>B", "A-->B-->C; A,B,C; A>B,B>C", "A---B; A,B; A>B", "A-.->B; A,B; A>B", "A==>B; A,B; A>B",
            "A-->|yes|B; A,B; A>B:yes", "A[x]-->B(y); A,B; A>B", "A & B-->C; A,B,C; A>C,B>C",
            "a-b-->c-1; a-b,c-1; a-b>c-1", "a-b --> c.d; a-b,c.d; a-b>c.d", "始め-->終わり; 始め,終わり; 始め>終わり",
            "A -- yes --> B; A,B; A>B:yes", "A -. no .-> B; A,B; A>B:no", "A == so ==> B; A,B; A>B:so",
        ]
        for form in forms {
            let parts = form.components(separatedBy: "; "), line = parts[0]
            guard case .flowchart(let chart) = Diagram.parse("flowchart TD\n" + line) else { XCTFail(line); continue }
            XCTAssertEqual(chart.nodes.map(\.id).joined(separator: ","), parts[1], line)
            let arrows = chart.edges.map { $0.label.isEmpty ? "\($0.from)>\($0.to)" : "\($0.from)>\($0.to):\($0.label)" }
            XCTAssertEqual(arrows.joined(separator: ","), parts[2], line)
            XCTAssertEqual(chart.edges.first?.dashed, line.contains(".-"), line)
        }
    }

    func testASequenceDiagramAndUnsupportedKinds() {
        let source = """
            sequenceDiagram
              participant C as Cart
              C->>Checkout: placeOrder(cart)
              Checkout-->>C: receipt
              Note over C: ignored
            """
        guard case .sequence(let sequence) = Diagram.parse(source) else { return XCTFail() }
        XCTAssertEqual(sequence.participants.map(\.label), ["Cart", "Checkout"])
        XCTAssertEqual(sequence.messages.map(\.text), ["placeOrder(cart)", "receipt"])
        XCTAssertEqual(sequence.messages.map(\.dashed), [false, true])
        XCTAssertEqual(Diagram.parse("pie title Pets\n\"Dogs\" : 3"), .unsupported(kind: "pie"))
        XCTAssertFalse(Diagram.parse("pie title Pets\n\"Dogs\" : 3").drawable)
    }

    func testTheCodeHeaderNamesTheFileAndLines() {
        let header = CodeHeader.parse(info: "js path=src/checkout.js:18-22")
        XCTAssertEqual(header.language, "js")
        XCTAssertEqual(header.path, "src/checkout.js")
        XCTAssertEqual(header.lines, 18...22)
        XCTAssertEqual(header.label, "src/checkout.js · lines 18–22")
        let before = CodeHeader.parse(info: "javascript", lineBefore: "In `src/checkout.js` (lines 18-22):")
        XCTAssertEqual(before.path, "src/checkout.js")
        XCTAssertEqual(before.lines, 18...22)
        XCTAssertEqual(CodeHeader.parse(info: "swift").label, "swift")
        XCTAssertEqual(CodeHeader.parse(info: "").label, "Code")
        XCTAssertNil(CodeHeader.parse(info: "bash", lineBefore: "Run this:").path)
        XCTAssertNil(CodeHeader.parse(info: "bash", lineBefore: "Use version 1.2.3:").path)
        XCTAssertEqual(CodeHeader.parse(info: "py app/main.py").path, "app/main.py")
    }

    func testCodeIsColouredByLanguage() {
        let tokens = Syntax.tokens(#"  const total = cart.reduce(0); // sum"#, language: "js")
        XCTAssertEqual(tokens.first { $0.kind == .keyword }?.text, "const")
        XCTAssertEqual(tokens.first { $0.kind == .number }?.text, "0")
        XCTAssertEqual(tokens.last?.kind, .comment)
        XCTAssertEqual(tokens.map(\.text).joined(), #"  const total = cart.reduce(0); // sum"#, "nothing is lost")
        XCTAssertEqual(Syntax.tokens("x = 'a' # note", language: "python").map(\.kind), [.plain, .string, .plain, .comment])
        XCTAssertEqual(Syntax.tokens("if x", language: "text"), [Syntax.Token(text: "if x", kind: .plain)])
    }

    func testPicturesFilesAndPreviewItemsInReplyOrder() {
        XCTAssertEqual(ReplyPicture.only("![Revenue](out/revenue.png)"), ReplyPicture(alt: "Revenue", source: "out/revenue.png"))
        XCTAssertNil(ReplyPicture.only("See ![x](y.png) here"))
        let changes = [FileChange(path: "reports/revenue.html", before: nil, after: String(repeating: "<p></p>\n", count: 84)), FileChange(path: "src/a.js", before: "a", after: "b")]
        let files = ReplyFile.rows(answer: "Also see `docs/plan.pdf`.", changes: changes)
        XCTAssertEqual(files.map(\.path), ["reports/revenue.html", "docs/plan.pdf"])
        XCTAssertEqual(files[0].detail, "new file · 84 lines")
        XCTAssertEqual(files[0].badge, "html")

        let answer = revenue + "\n\n```chart\n{\"kind\":\"bar\",\"title\":\"Revenue by month\",\"x\":[\"Jan\"],\"series\":[{\"name\":\"R\",\"values\":[1]}]}\n```\n\n```mermaid\nflowchart LR\nA[cart.js] --> B[checkout.js]\n```\n\n```mermaid\npie\n```\n"
        let items = PreviewItem.items(in: answer, changes: changes)
        XCTAssertEqual(items.map(\.kind), [.table, .chart, .diagram, .page])
        XCTAssertEqual(items.map(\.title), ["Table · 4 rows", "Revenue by month", "Diagram · cart.js → checkout.js", "reports/revenue.html"])
        XCTAssertEqual(PreviewItem.projectPages(["about/team.html", "index.html", "node_modules/x/a.html", "a.css"]).map(\.title), ["index.html", "about/team.html"])
    }

    func testTheCommandLinePrintsTablesAndSavesChartsAsSVG() throws {
        let table = try XCTUnwrap(Tables.find(in: revenue).first)
        let piped = ReplyPrint.table(table, tty: false)
        XCTAssertEqual(piped[0], "Product    Orders  Revenue  Share")
        XCTAssertEqual(piped[1], "Mugs        1,102  $19,836    41%")
        let boxed = ReplyPrint.table(table, tty: true)
        XCTAssertTrue(boxed[0].hasPrefix("┌"))
        XCTAssertTrue(boxed.last!.hasPrefix("└"))

        let root = FileManager.default.temporaryDirectory.appendingPathComponent("mason-svg-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let chart = MarkdownBlock(kind: .code, text: #"{"kind":"bar","title":"Revenue by month","x":["Jan","Feb"],"series":[{"name":"R","values":[1,2]}]}"#, language: "chart", closed: true)
        XCTAssertEqual(ReplyPrint.save(chart, in: root), "▸ Chart “Revenue by month” saved to .mason/out/revenue-by-month.svg")
        let svg = try String(contentsOf: root.appendingPathComponent(".mason/out/revenue-by-month.svg"), encoding: .utf8)
        XCTAssertTrue(svg.hasPrefix("<svg"))
        XCTAssertEqual(svg.components(separatedBy: "<rect x=").count - 1, 2, "one bar per value")
        let diagram = MarkdownBlock(kind: .code, text: "flowchart LR\nA[cart.js] --> B[checkout.js]", language: "mermaid", closed: true)
        XCTAssertEqual(ReplyPrint.save(diagram, in: root), "▸ Diagram “cart.js checkout.js” saved to .mason/out/cart-js-checkout-js.svg")
        let bad = MarkdownBlock(kind: .code, text: "{", language: "chart", closed: true)
        XCTAssertNil(ReplyPrint.save(bad, in: root), "nothing is saved for a block that cannot be drawn: it is printed as its source")
        XCTAssertNil(ReplyPrint.save(MarkdownBlock(kind: .code, text: "x", language: "swift", closed: true), in: root))
        for kind in ChartSpec.Kind.allCases {
            let spec = ChartSpec(kind: kind, title: "T", x: ["a", "b"], series: [.init(name: "n", values: [1, 3])])
            XCTAssertTrue(ReplySVG.chart(spec).hasSuffix("</svg>\n"))
        }
        XCTAssertEqual(RichBlocks.slug("Revenue by month!"), "revenue-by-month")
    }

    func testTheChatPromptsTeachTheChartBlock() {
        XCTAssertTrue(Chat.systemPrompt.contains("```chart"))
        var session = Session(workspace: "/tmp/p")
        session.askOnly = true
        XCTAssertTrue(Agent.levelContext(session).contains("```chart"))
        session.askOnly = false
        session.permission = .auto
        XCTAssertFalse(Agent.levelContext(session).contains("```chart"))
    }
}
