import XCTest
@testable import MasonCore

/// The aligned canvas (docs/design/design-canvas.md §1–§5): the shared grouping and layout cases, reserved places and
/// the draw request.
final class DesignBoardTests: XCTestCase {
    struct Cases: Decodable {
        struct Group: Decodable {
            struct Frame: Decodable { var path: String; var w: Int; var h: Int; var kind: String?; var declared: String? }
            struct Expected: Decodable, Equatable { var path: String; var group: String; var page: String?; var size: String?; var title: String; var unit: String }
            var name: String; var start: String?; var frames: [Frame]; var expected: [Expected]
        }
        struct Layout: Decodable {
            struct Card: Decodable { var path: String; var w: Int; var h: Int; var group: String; var unit: String; var page: String?; var size: String?; var title: String; var waiting: Bool? }
            struct Placed: Decodable {
                var path: String; var box: [Double]
                init(from decoder: Decoder) throws {
                    var list = try decoder.unkeyedContainer()
                    path = try list.decode(String.self)
                    box = []
                    while !list.isAtEnd { box.append(try list.decode(Double.self)) }
                }
            }
            struct Head: Decodable { var title: String; var x: Double; var y: Double; var count: Int; var unit: String; var of: Int; var draw: String? }
            struct Slot: Decodable { var page: String; var size: String; var box: [Double] }
            struct Expected: Decodable { var zoom: Double; var height: Double; var boxes: [Placed]; var heads: [Head]; var slots: [Slot] }
            var name: String; var view: String; var width: Double; var height: Double; var zoom: Double?; var cards: [Card]; var expected: Expected
        }
        var groups: [Group]; var layouts: [Layout]
    }

    func cases() throws -> Cases {
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<4 { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Cases.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/design-board.json")))
    }

    func frame(_ path: String, _ w: Int = 1440, _ h: Int = 900, declared: String? = nil) -> DesignFrame {
        DesignState.frame(path, text: "<meta name=\"mason:frame\" content=\"\(w)x\(h)\">" + (declared.map { "<meta name=\"mason:kind\" content=\"\($0)\">" } ?? ""))
    }

    func testSharedGroups() throws {
        let groups = try cases().groups
        XCTAssertGreaterThan(groups.count, 5)
        for test in groups {
            let frames = test.frames.map { $0.kind == "svg" ? DesignState.frame($0.path, text: "<svg viewBox=\"0 0 \($0.w) \($0.h)\"></svg>") : frame($0.path, $0.w, $0.h, declared: $0.declared) }
            let got = DesignBoard.cards(frames, start: test.start).map { Cases.Group.Expected(path: $0.path, group: $0.group, page: $0.page, size: $0.size, title: $0.title, unit: $0.unit) }
            XCTAssertEqual(got, test.expected, test.name)
        }
    }

    func testSharedLayouts() throws {
        let layouts = try cases().layouts
        XCTAssertGreaterThan(layouts.count, 40)
        for test in layouts {
            let cards = test.cards.map { card in
                DesignBoard.Card(path: card.path, width: card.w, height: card.h, group: card.group, rank: card.unit == "slide" ? 3 : 4, page: card.page, size: card.size, title: card.title, waiting: card.waiting ?? false)
            }
            let got = DesignBoard.layout(cards, view: test.view == "page" ? .page : .size, width: test.width, height: test.height, zoom: test.zoom)
            func same(_ box: DesignBoard.Box?, _ want: [Double], _ what: String) {
                guard let box else { return XCTFail("\(test.name): no \(what)") }
                for (a, b) in zip([box.x, box.y, box.w, box.h], want) { XCTAssertEqual(a, b, accuracy: 0.5, "\(test.name): \(what)") }
            }
            XCTAssertEqual(got.zoom, test.expected.zoom, test.name)
            XCTAssertEqual(got.height, test.expected.height, accuracy: 0.5, test.name)
            XCTAssertEqual(got.boxes.count, test.expected.boxes.count, test.name)
            for want in test.expected.boxes { same(got.boxes[want.path], want.box, want.path) }
            XCTAssertEqual(got.heads.map { [$0.title, "\($0.count)", $0.unit, "\($0.of)", $0.draw ?? ""] }, test.expected.heads.map { [$0.title, "\($0.count)", $0.unit, "\($0.of)", $0.draw ?? ""] }, test.name)
            for (head, want) in zip(got.heads, test.expected.heads) {
                XCTAssertEqual(head.x, want.x, accuracy: 0.5, "\(test.name): \(want.title)")
                XCTAssertEqual(head.y, want.y, accuracy: 0.5, "\(test.name): \(want.title)")
            }
            XCTAssertEqual(got.slots.map { $0.page + $0.size }, test.expected.slots.map { $0.page + $0.size }, test.name)
            for (slot, want) in zip(got.slots, test.expected.slots) { same(slot.box, want.box, "the empty \(want.size) of \(want.page)") }
        }
    }

    func testDeclaredKinds() {
        XCTAssertEqual(DesignBoard.declared("<meta content='  Trade \n show ' name=\"mason:kind\">"), "Trade show", "either order, trimmed")
        XCTAssertEqual(DesignBoard.declared("<meta name=\"mason:kind\" content=\"Q&amp;A\">"), "Q&A")
        XCTAssertEqual(DesignBoard.declared("<meta name=\"mason:kind\" content=\"TABLET\">"), "Tablet")
        XCTAssertEqual(DesignBoard.declared("<meta name=\"mason:kind\" content=\"\(String(repeating: "a", count: 30))\">")?.count, 24)
        XCTAssertNil(DesignBoard.declared("<meta name=\"mason:kind\" content=\" \">"))
        XCTAssertNil(DesignBoard.declared("<meta name=\"mason:frame\" content=\"1440x900\">"))
    }

    func testDrawRequest() {
        func ask(_ size: String, _ frames: DesignFrame...) -> String? {
            let cards = DesignBoard.cards(frames)
            return DesignBoard.drawRequest(cards, size: size, pages: DesignBoard.missing(cards, size: size))
        }
        XCTAssertEqual(ask("Phone", frame("design/home.html"), frame("design/faq.html"), frame("design/food.html"), frame("design/mobile-home.html", 390, 844)),
                       "Draw the phone version of these pages: design/faq.html, design/food.html. Save them as design/mobile-faq.html, design/mobile-food.html at 390x844. Match design/mobile-home.html.")
        XCTAssertEqual(ask("Phone", frame("design/home.html"), frame("design/faq.html"), frame("design/home.phone.html", 375, 812)),
                       "Draw the phone version of design/faq.html. Save it as design/faq.phone.html at 375x812. Match design/home.phone.html.", "new names follow the project's own pattern")
        XCTAssertEqual(ask("Phone", frame("design/home.html"), frame("design/faq.html"), frame("design/phone/home.html", 390, 844)),
                       "Draw the phone version of design/faq.html. Save it as design/phone/faq.html at 390x844. Match design/phone/home.html.")
        XCTAssertEqual(ask("Desktop", frame("design/home.html"), frame("design/phone/home.html", 390, 844), frame("design/phone/faq.html", 390, 844)),
                       "Draw the desktop version of design/phone/faq.html. Save it as design/desktop-faq.html at 1440x900. Match design/home.html.")
        XCTAssertNil(ask("Phone", frame("design/a.html"), frame("design/b.html")), "with one size nothing is missing")
    }

    func testCountsAndWords() {
        XCTAssertEqual(DesignWords.count(2, "page", of: 9), "2 of 9 pages")
        XCTAssertEqual(DesignWords.count(9, "page", of: 9), "9 pages")
        XCTAssertEqual(DesignWords.count(1, "piece"), "1 piece")
        XCTAssertEqual(DesignWords.count(3, "slide"), "3 slides")
        XCTAssertEqual(DesignWords.drawOther(7), "Draw the other 7")
        XCTAssertEqual(DesignWords.drawSize("Phone"), "Draw phone")
        XCTAssertEqual(DesignWords.boardHint, "Point at a page to scroll it · Click to open it · F to fit")
    }

    /// §4: a link to a frame that does not exist is a place during a run and a missing link after it.
    func testReservedPlaces() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-board-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let workspace = try Workspace(path: folder.path)
        try workspace.write("design/home.html", "<meta name=\"mason:frame\" content=\"390x844\"><a href=\"shop.html\">Shop</a><a href=\"home.html\">Home</a><a href=\"../readme.html\">No</a>")
        let state = DesignState.load(workspace, home: folder)

        let after = DesignBoard.content(state, workspace: workspace)
        XCTAssertEqual(after.cards.map(\.path), ["design/home.html"])
        XCTAssertTrue(after.links.contains { $0.to == "design/shop.html" && $0.missing })

        let during = DesignBoard.content(state, workspace: workspace, generating: true)
        let places = during.cards.filter(\.waiting)
        XCTAssertEqual(places.map(\.path), ["design/shop.html"])
        XCTAssertEqual(places.first?.size, "Phone")
        XCTAssertEqual(places.first?.width, 390, "at the size of the page that links to it")
        XCTAssertEqual(places.first?.title, "Shop")
        XCTAssertEqual(during.frames.count, 1, "a place is not a frame")
        XCTAssertFalse(during.links.contains(where: \.missing), "nor a missing link")

        // The frame takes the place, at its size, before its text says one; then its own size counts.
        func drawing(_ text: String) -> DesignBoard.Content {
            let drafts = ["design/shop.html": text]
            return DesignBoard.content(state, workspace: workspace, drafting: DesignBoard.drafting(drafts, state: state), drawing: Set(drafts.keys), generating: true)
        }
        XCTAssertEqual(drawing("<!doctype html>").cards.map { "\($0.path) \($0.width) \($0.waiting)" }, ["design/home.html 390 false", "design/shop.html 390 false"])
        XCTAssertEqual(drawing("<meta name=\"mason:frame\" content=\"1440x900\">").cards.first?.path, "design/shop.html")
    }
}
