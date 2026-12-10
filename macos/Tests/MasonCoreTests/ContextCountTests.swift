import XCTest
@testable import MasonCore

/// The request box's footer counts its context compactly (docs/design/run-screen.md §3).
final class ContextCountTests: XCTestCase {
    func testTheContextCountIsCompact() {
        XCTAssertEqual(LiveStrip.compact(5445), "5.4k")
        XCTAssertEqual(LiveStrip.compact(32768), "32k")
        XCTAssertEqual(LiveStrip.compact(812), "812")
        XCTAssertEqual(LiveStrip.compact(4000), "4k")
        var session = Session(workspace: "/tmp")
        XCTAssertEqual(LiveStrip.contextCount(session), "none yet")
        session.promptTokens = 5445; session.contextWindow = 32768; session.tokensPerSecond = 21
        XCTAssertEqual(LiveStrip.contextCount(session), "5.4k / 32k")
        XCTAssertEqual(LiveStrip.parts(session, context: false), ["21 tok/s"], "the status strip leaves the context count to the footer")
    }
}
