import XCTest
@testable import MasonCore

/// Exporting a design never replaces a file that is already in the folder (docs/design/review-fixes.md §25).
final class DesignExportTests: XCTestCase {
    var folder: URL!, workspace: Workspace!, out: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-export-" + UUID().uuidString)
        out = folder.appendingPathComponent("Downloads")
        try FileManager.default.createDirectory(at: folder.appendingPathComponent("site"), withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: out, withIntermediateDirectories: true)
        workspace = try Workspace(path: folder.appendingPathComponent("site").path)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: folder) }

    func frame(_ path: String) throws -> DesignFrame {
        try XCTUnwrap(DesignState.load(workspace, home: folder.appendingPathComponent("home")).frame(path))
    }
    func text(_ name: String) throws -> String { try String(contentsOf: out.appendingPathComponent(name), encoding: .utf8) }

    func testAFileOfTheSameNameStaysAndTheExportGetsANumber() async throws {
        try workspace.write("design/home.html", "<!doctype html><title>Home</title><p>new</p>")
        try workspace.write("design/icons/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"9\" height=\"9\"/>")
        try Data("the person's own page".utf8).write(to: out.appendingPathComponent("home.html"))
        try Data("the person's own picture".utf8).write(to: out.appendingPathComponent("icons-logo.svg"))

        let first = try await DesignExport.export(workspace, frames: [frame("design/home.html")], format: .html, to: out)
        let second = try await DesignExport.export(workspace, frames: [frame("design/home.html")], format: .html, to: out)
        XCTAssertEqual((first.files + second.files).map(\.lastPathComponent), ["home 2.html", "home 3.html"])
        XCTAssertEqual(first.shown, "home 2.html", "what the person is told is the file that was written")
        let svg = try await DesignExport.export(workspace, frames: [frame("design/icons/logo.svg")], format: .svg, to: out)
        XCTAssertEqual(svg.files.map(\.lastPathComponent), ["icons-logo 2.svg"])

        XCTAssertEqual(try text("home.html"), "the person's own page")
        XCTAssertEqual(try text("icons-logo.svg"), "the person's own picture")
        XCTAssertTrue(try text("home 2.html").contains("<p>new</p>"))
    }

    func testTwoFramesWithOneNameAreBothSaved() async throws {
        // design/pitch/home.html and design/pitch-home.html both export as pitch-home.
        try workspace.write("design/pitch/home.html", "<!doctype html><p>one</p>")
        try workspace.write("design/pitch-home.html", "<!doctype html><p>two</p>")
        let saved = try await DesignExport.export(workspace, frames: [frame("design/pitch/home.html"), frame("design/pitch-home.html")], format: .html, to: out)
        XCTAssertEqual(saved.files.map(\.lastPathComponent), ["pitch-home.html", "pitch-home 2.html"])
        XCTAssertTrue(try text("pitch-home.html").contains("one"))
        XCTAssertTrue(try text("pitch-home 2.html").contains("two"))
    }

    func testPicturesAndPrintsGetANumberToo() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        try workspace.write("design/home.html", "<!doctype html><p>x</p>")
        for name in ["home.png", "home@2x.png", "home.pdf"] { try Data("mine".utf8).write(to: out.appendingPathComponent(name)) }
        var names: [String] = []
        for format in [DesignExport.Format.png, .png2, .pdf] {
            names += try await DesignExport.export(workspace, frames: [frame("design/home.html")], format: format, to: out).files.map(\.lastPathComponent)
        }
        XCTAssertEqual(names, ["home 2.png", "home@2x 2.png", "home 2.pdf"])
        for name in ["home.png", "home@2x.png", "home.pdf"] { XCTAssertEqual(try text(name), "mine") }
    }
}
