import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §7: a page may open another one while it is checked. The steps go on with the page that is
/// there then, the result names it, and what the page before it reported is kept.
final class PageMovesOnTests: XCTestCase {
    var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-page-moves-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for (name, text) in [
            "index.html": "<!doctype html><title>Home</title><h1>Home</h1><a href='about.html'>About</a> <a href='https://elsewhere.example/'>Away</a><script>throw new Error('home is broken')</script>",
            "about.html": "<!doctype html><title>About us</title><h1>About us</h1><p>Since 1998</p>",
            "soon.html": "<!doctype html><title>Soon</title><p>On the way</p><script>console.log('on the way');setTimeout(() => location.href = 'about.html', 400)</script>",
        ] { try text.write(to: folder.appendingPathComponent(name), atomically: true, encoding: .utf8) }
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    func testTheReportNamesThePageAStepLedTo() {
        var result = BrowserCheck.Result()
        result.title = "About us"
        result.steps = [.init(action: "click", ok: true, detail: "the page is now about.html"), .init(action: "expect_text", ok: true, detail: ""), .init(action: "hover", ok: false, detail: "nothing on the page matches")]
        XCTAssertEqual(BrowserCheck.report(result, page: "index.html").components(separatedBy: "\n").prefix(4),
                       ["FAILED: index.html  ·  title: About us", "1. click: ok (the page is now about.html)", "2. expect_text: ok", "3. hover: FAILED (nothing on the page matches)"])
    }

    func testStepsGoOnWithThePageThatIsThere() async throws {
        try XCTSkipIf(BrowserCheck.findBrowser() == nil, "no Chromium-family browser on this machine")
        let workspace = try Workspace(path: folder.path)

        let followed = try await BrowserCheck.run(workspace, page: "index.html", steps: [["action": "click", "text": "About"], ["action": "expect_text", "text": "Since 1998"]])
        XCTAssertEqual(followed.steps, [.init(action: "click", ok: true, detail: "the page is now about.html"), .init(action: "expect_text", ok: true, detail: "")])
        XCTAssertEqual(followed.title, "About us")
        XCTAssertTrue(followed.errors.contains { $0.contains("home is broken") }, "the first page's script error is still reported: \(followed.errors)")

        let moved = try await BrowserCheck.run(workspace, page: "soon.html", steps: [["action": "wait", "ms": 900], ["action": "expect_heading", "text": "About us"]])
        XCTAssertTrue(moved.passed, BrowserCheck.report(moved, page: "soon.html"))
        XCTAssertEqual(moved.steps.first?.detail, "the page is now about.html")
        XCTAssertEqual(moved.console, ["log: on the way"])

        // A page outside the project is not followed, and the step says so in plain words.
        let left = try await BrowserCheck.run(workspace, page: "index.html", steps: [["action": "click", "text": "Away"], ["action": "expect_text", "text": "Home"]])
        XCTAssertEqual(left.steps, [.init(action: "click", ok: false, detail: "The page navigated away from the project.")])
        XCTAssertFalse(left.errors.contains { $0.contains("could not run") }, "\(left.errors)")
    }
}
