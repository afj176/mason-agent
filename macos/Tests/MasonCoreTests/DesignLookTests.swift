import XCTest
@testable import MasonCore

/// Look, Match and Stretch (docs/design/design-canvas.md §6–§8): every shared case, what Keep and Use write, Leave it,
/// and the geometry of an open page.
final class DesignLookTests: XCTestCase {
    /// A list of a token's name and its value: `["--accent", "#112233"]` or `["--fs", 72]`.
    struct Pair<Value: Decodable & Equatable>: Decodable, Equatable {
        var name: String, value: Value
        init(_ name: String, _ value: Value) { self.name = name; self.value = value }
        init(from decoder: Decoder) throws {
            var list = try decoder.unkeyedContainer()
            name = try list.decode(String.self); value = try list.decode(Value.self)
        }
    }
    struct Cases: Decodable {
        struct Look: Decodable {
            struct State: Decodable { var state: DesignLookState; var expected: [Pair<String>] }
            struct Shuffle: Decodable { var angle: Double; var set: Int; var expected: [Pair<String>] }
            struct Read: Decodable, Equatable {
                var colours: [DesignLook.Family]; var spaces: [String]; var corners: [String]; var sizes: [String]
                var corner: Double; var ownCorners: Bool; var fontSizes: [Pair<Double>]
            }
            var name: String; var css: String; var pages: [String]; var read: Read; var states: [State]; var shuffles: [Shuffle]
        }
        struct Match: Decodable {
            struct Card: Decodable { var path: String; var group: String; var size: String?; var title: String }
            var name: String; var cards: [Card]; var parts: [String: DesignParts]; var tokens: [Pair<Double>]; var linked: [String]; var expected: [DesignMatch.Finding]
        }
        struct Title: Decodable { var name: String; var html: String; var token: String; var expected: String }
        var looks: [Look]; var matches: [Match]; var titles: [Title]
    }

    func cases() throws -> Cases {
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<4 { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Cases.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/design-look.json")))
    }

    func testSharedLooks() throws {
        let looks = try cases().looks
        XCTAssertGreaterThan(looks.count, 5)
        for test in looks {
            let look = DesignLook(css: test.css, pages: test.pages)
            let read = Cases.Look.Read(colours: look.colours, spaces: look.spaces, corners: look.corners, sizes: look.sizes, corner: look.corner,
                                       ownCorners: look.ownCorners, fontSizes: look.fontSizes.map { Pair($0.name, $0.px) })
            XCTAssertEqual(read, test.read, test.name)
            for state in test.states { XCTAssertEqual(look.changes(state.state).map { Pair($0.name, $0.value) }, state.expected, "\(test.name): \(state.state)") }
            for shuffle in test.shuffles {
                let next = look.shuffled(DesignLookState(), angle: shuffle.angle, set: shuffle.set)
                XCTAssertEqual(look.colours.map { Pair($0.base, next.colours[$0.base] ?? "") }, shuffle.expected, "\(test.name): shuffle")
            }
        }
    }

    func testSharedMatches() throws {
        let matches = try cases().matches
        XCTAssertGreaterThan(matches.count, 10)
        for test in matches {
            let cards = test.cards.map { DesignBoard.Card(path: $0.path, width: 1440, height: 900, group: $0.group, rank: 0, page: nil, size: $0.size, title: $0.title) }
            let got = DesignMatch.find(cards, parts: test.parts, tokens: test.tokens.map { DesignLook.FontSize(name: $0.name, px: $0.value) }, linked: Set(test.linked))
            XCTAssertEqual(got, test.expected, test.name)
        }
    }

    func testSharedTitles() throws {
        let titles = try cases().titles
        XCTAssertGreaterThan(titles.count, 4)
        for test in titles { XCTAssertEqual(try DesignMatch.useTitle(test.html, token: test.token), test.expected, test.name) }
        XCTAssertThrowsError(try DesignMatch.useTitle("<!-- <h1>Old</h1> --><p>No title</p>", token: "--a"))
        XCTAssertEqual(try DesignMatch.useTitle("<!-- <h1> --><h1 title=\"a > b\" style='font-size:9px;color:red'>Hi</h1>\r\n", token: "--a"),
                       "<!-- <h1> --><h1 title=\"a > b\" style=\"color:red; font-size: var(--a)\">Hi</h1>\r\n")
    }

    func project() throws -> (workspace: Workspace, folder: URL) {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-look-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return (try Workspace(path: folder.path), folder)
    }

    func testKeep() throws {
        let (workspace, folder) = try project()
        defer { try? FileManager.default.removeItem(at: folder) }
        let mark = Data([0xEF, 0xBB, 0xBF]), file = "design/tokens.css"
        try workspace.write(file, data: mark + Data("/* --accent: old é */\r\n:root { --accent: #2563eb; --accent-2:#1d4ed8 /* hover */; --x--accent: 1px }\r\n@media print { :root { --accent: #000 } }".utf8))
        var session = Session(workspace: folder.path)
        func value(_ name: String, _ value: String) -> DesignLook.Value { DesignLook.Value(name: name, value: value) }
        XCTAssertEqual(try DesignRecord.keepLook(&session, workspace: workspace, file: file, values: [value("--accent", "#112233"), value("--accent-2", "#445566"), value("--gone", "1px")]), 2)
        let kept = "/* --accent: old é */\r\n:root { --accent: #112233; --accent-2:#445566 /* hover */; --x--accent: 1px }\r\n@media print { :root { --accent: #000 } }"
        XCTAssertEqual(try workspace.data(file), mark + Data(kept.utf8), "each value where it is declared, with the file's line ends and byte order mark")
        XCTAssertEqual(session.turns.last?.changes.map(\.path), [file], "one change, which Undo covers")
        XCTAssertTrue(session.pendingNote?.contains("- The user changed the look in design/tokens.css: --accent: #112233; --accent-2: #445566") == true, session.pendingNote ?? "nothing")
        XCTAssertThrowsError(try DesignRecord.keepLook(&session, workspace: workspace, file: file, values: [value("--accent", "red; } body { color: red")]), "a value cannot leave its declaration")
        XCTAssertEqual(try workspace.data(file), mark + Data(kept.utf8))
        XCTAssertEqual(DesignLook.kept(14, file: "tokens.css"), "Kept the look: 14 values in tokens.css.")
        XCTAssertEqual(DesignLook.kept(1, file: "tokens.css"), "Kept the look: 1 value in tokens.css.")
    }

    func testFindingsInAProject() throws {
        let (workspace, folder) = try project()
        defer { try? FileManager.default.removeItem(at: folder) }
        for (page, token) in [("a", "big"), ("b", "big"), ("c", "small")] {
            try workspace.write("design/\(page).html", "<meta name=\"mason:frame\" content=\"1440x900\"><link rel=\"stylesheet\" href=\"tokens.css\"><style>h1{font-size:var(--\(token))}</style><h1>\(page)</h1>")
        }
        try workspace.write("design/tokens.css", ":root{--big:60px;--small:40px}")
        let state = DesignState.load(workspace, home: folder), cards = DesignBoard.cards(state.frames)
        let look = try XCTUnwrap(DesignLook.of(state, workspace: workspace))
        var parts = ["design/a.html": DesignParts(title: 60), "design/b.html": DesignParts(title: 60)]
        XCTAssertFalse(DesignMatch.ready(cards, parts: parts), "a page is not measured yet")
        parts["design/c.html"] = DesignParts(title: 40)
        XCTAssertTrue(DesignMatch.ready(cards, parts: parts))
        func found() -> [DesignMatch.Finding] { DesignMatch.of(state, workspace: workspace, cards: cards, parts: parts, look: look) }
        let first = try XCTUnwrap(found().first)
        XCTAssertEqual(found().count, 1)
        XCTAssertEqual(first.uses.map(\.token), ["--big", "--small"])
        XCTAssertEqual(first.uses.first?.paths, ["design/c.html"])

        var session = Session(workspace: folder.path)
        try DesignRecord.useTitle(&session, workspace: workspace, use: first.uses[1])
        XCTAssertTrue(try workspace.read("design/a.html").contains("<style>h1{font-size:var(--small)}</style>"))
        XCTAssertEqual(session.turns.last?.changes.map(\.path), ["design/a.html", "design/b.html"])
        XCTAssertTrue(session.pendingNote?.contains("- Titles use 40 px on 2 more pages. design/a.html, design/b.html now use --small.") == true, session.pendingNote ?? "nothing")

        try DesignMatch.leaveIt(workspace, key: first.key)
        XCTAssertEqual(found(), [], "Leave it is remembered")
        parts["design/c.html"] = DesignParts(title: 30)
        XCTAssertEqual(found(), [], "another size on the same page stays left")
        parts["design/b.html"] = DesignParts(title: 40); parts["design/c.html"] = DesignParts(title: 40)
        XCTAssertEqual(found().count, 1, "a different finding is said")
        XCTAssertEqual(DesignMatch.count(2), "2 to match")
        XCTAssertEqual(DesignMatch.matched(72, pages: 4), "Titles use 72 px on 4 more pages.")
    }

    func testBar() {
        XCTAssertEqual([1000, 960, 959, 560, 559].map { DesignLook.rows(width: $0) }, [1, 1, 2, 2, 3])
        XCTAssertEqual(DesignLook.waveDelay(0, 0), 0)
        XCTAssertEqual(DesignLook.waveDelay(300, 400), 0.4, accuracy: 0.001)
        XCTAssertEqual(DesignLook.waveDelay(3000, 0), 0.7, "the last page changes after 0.7 s")
        XCTAssertEqual(DesignLook.step(1.0049, by: 0.02), 1, "a slider put back changes nothing")
        XCTAssertEqual(DesignLook.step(1.31, by: 0.02), 1.32)
        XCTAssertFalse(DesignLookState().changed)
    }

    func testStretch() {
        XCTAssertEqual([100, 377, 403, 405, 820.6, 1430, 2000].map { DesignStretch.width($0, own: 1440) }, [320, 390, 390, 405, 834, 1440, 1440])
        XCTAssertEqual(DesignStretch.width(1700, own: 1680), 1680, "a wide page reaches its own width")
        XCTAssertEqual(DesignStretch.note(over: 116, stretched: true), "runs 116 px off the edge")
        XCTAssertEqual(DesignStretch.note(over: 1, stretched: true), "fits")
        XCTAssertNil(DesignStretch.note(over: 0, stretched: false))
    }

    func testRowUnderAnOpenPage() {
        func frame(_ name: String, _ w: Int = 1440, _ h: Int = 900) -> DesignFrame { DesignState.frame("design/" + name, text: "<meta name=\"mason:frame\" content=\"\(w)x\(h)\">") }
        let cards = DesignBoard.cards(["a", "b", "c", "d", "e"].map { frame($0 + ".html") } + [frame("mobile-a.html", 390, 844), frame("mobile-b.html", 390, 844), frame("poster.html", 1080, 1620)])
        // A desktop page is 102.4 wide in the row, so two and a gap need 214.8 beside the margins of 48.
        XCTAssertEqual(DesignStretch.row(cards, of: "design/c.html", width: 262).map(\.id), ["design/d.html"])
        XCTAssertEqual(DesignStretch.row(cards, of: "design/c.html", width: 263).map(\.id), ["design/b.html", "design/d.html"], "nearest first, in canvas order")
        XCTAssertEqual(DesignStretch.row(cards, of: "design/c.html", width: 2000).map(\.id), ["a", "b", "d", "e"].map { "design/\($0).html" })
        XCTAssertEqual(DesignStretch.row(cards, of: "design/mobile-a.html", width: 600).map(\.id), ["design/mobile-b.html"], "only pages of its group")
        XCTAssertEqual(DesignStretch.row(cards, of: "design/poster.html", width: 600), [], "a page alone has no row")
        XCTAssertEqual(DesignStretch.neighbour(cards, of: "design/a.html", by: 1), "design/b.html")
        XCTAssertNil(DesignStretch.neighbour(cards, of: "design/a.html", by: -1))
        XCTAssertEqual(DesignStretch.sizes(cards, of: "design/mobile-a.html").map(\.size), ["Desktop", "Phone"])
        XCTAssertEqual(DesignStretch.sizes(cards, of: "design/c.html"), [], "a page with one size has no switch")
        XCTAssertTrue(DesignStretch.stretches(cards.first { $0.path == "design/a.html" }, frame("a.html")))
        XCTAssertFalse(DesignStretch.stretches(cards.first { $0.path == "design/poster.html" }, frame("poster.html", 1080, 1620)), "a piece has no handle")
        // The open page, its caption and the row fit in the tab.
        let scale = DesignStretch.scale(width: 1440, height: 900, tab: (900, 700), row: true)
        XCTAssertEqual(scale, 804.0 / 1440, accuracy: 0.0001)
        XCTAssertTrue(DesignStretch.clear(height: 900 * scale, tab: 700))
        XCTAssertFalse(DesignStretch.clear(height: 900, tab: 700))
        XCTAssertEqual(DesignStretch.scale(width: 390, height: 300, tab: (900, 700), row: false), 1, "never larger than it is")
    }

    func testScripts() {
        XCTAssertEqual(DesignLookScript.show([DesignLook.Value(name: "--b", value: "clamp(1rem, 2vw, \"x\")"), DesignLook.Value(name: "--a", value: "#fff")], ease: true),
                       ##"window.__masonLook && window.__masonLook.show({"--a":"#fff","--b":"clamp(1rem, 2vw, \"x\")"}, true);"##)
        XCTAssertEqual(DesignLookScript.message(["parts": ["title": NSNumber(value: 72), "header": NSNull(), "headerLinks": NSNumber(value: 0), "footer": NSNumber(value: 190.5), "footerLinks": NSNumber(value: 8)] as [String: Any]]),
                       .parts(DesignParts(title: 72, footer: 190.5, footerLinks: 8)))
        XCTAssertEqual(DesignLookScript.message(["over": NSNumber(value: 116), "wide": NSNumber(value: 390)]), .over(116, width: 390))
        XCTAssertNil(DesignLookScript.message(["over": "far"]))
        XCTAssertNil(DesignLookScript.message(NSNumber(value: 1200)), "a page's height is another message")
    }
}
