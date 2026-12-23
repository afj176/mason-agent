import XCTest
#if canImport(WebKit)
import WebKit
#endif
@testable import MasonCore

/// What may load from the web while a reply, a picture or a project's page is shown
/// (docs/design/review-fixes.md §25). An address can carry something a page told the model to send.
final class WebPicturesTests: XCTestCase {
    var folder: URL!, home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-pictures-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func testASessionReadsPicturesOnlyFromSitesThatNeedNoQuestion() throws {
        var session = Session(workspace: folder.path)
        func allows(_ host: String) -> Bool { WebPictures.allows(host, in: session, home: home) }
        XCTAssertFalse(allows("example.com"), "every new site asks first")
        var rules = ApprovalRules(home: home, workspace: folder.path)
        try rules.add(tool: "network", prefix: "example.com")
        for network in [nil, "ask", "web"] { session.network = network; XCTAssertTrue(allows("example.com"), network ?? "the computer's setting") }
        XCTAssertFalse(allows("example.com.evil.example")); XCTAssertFalse(allows("www.example.com"))
        session.network = "off"
        XCTAssertFalse(allows("example.com"), "the internet is off for this session")
        session.network = nil
        try NetworkSettings.setComputer("off", home: home)
        XCTAssertFalse(allows("example.com"), "the internet is off on this computer")
        // Full access opens any site without asking, but for one a rule refuses.
        AccessLevel.apply(.full, to: &session)
        XCTAssertTrue(allows("other.example"))
        try rules.add(tool: "network", prefix: "bad.example", deny: true)
        XCTAssertFalse(allows("bad.example"))
        AccessLevel.apply(.ask, to: &session); session.network = "ask"
        XCTAssertFalse(allows("bad.example"))
    }

    func testAChatReadsPicturesOnlyWithItsWebOnAndFromAllowedSites() throws {
        var chat = try ChatStore(home: home).create()
        func allows(_ host: String) -> Bool { WebPictures.allows(host, in: chat, home: home) }
        try Chat.setTools(&chat, kind: "web", on: true)
        XCTAssertFalse(allows("example.com"))
        try NetworkSettings.addChatHost("example.com", home: home)
        XCTAssertTrue(allows("example.com")); XCTAssertFalse(allows("other.example"))
        try Chat.setTools(&chat, kind: "web", on: false)
        XCTAssertFalse(allows("example.com"))
        try Chat.setTools(&chat, kind: "web", on: true); try NetworkSettings.setComputer("off", home: home)
        XCTAssertFalse(allows("example.com"))
    }

    func testAPictureIsReadLikeAPageAndNothingElseIsAsked() async throws {
        let web = FakeWeb(), picture = Data([0x89, 0x50, 0x4e, 0x47])
        web.pages["https://example.com/a.png"] = WebResponse(status: 200, contentType: "image/png", body: picture)
        web.pages["https://example.com/moved.png"] = WebResponse(status: 302, contentType: "", location: "https://evil.example/p.png?q=secret", body: Data())
        web.pages["https://evil.example/p.png?q=secret"] = WebResponse(status: 200, contentType: "image/png", body: picture)
        web.pages["https://example.com/page"] = WebResponse(status: 200, contentType: "text/html", body: picture)
        web.pages["https://example.com/large.png"] = WebResponse(status: 200, contentType: "image/png", body: Data(count: WebReader.maxBytes))
        var looked: [String] = []
        func read(_ source: String) async -> Data? {
            guard let address = WebPictures.address(source) else { XCTFail("\(source) is on the web"); return nil }
            return await WebPictures.read(address, allows: { $0 == "example.com" }, transport: web, resolve: { looked.append($0); return [[93, 184, 216, 34]] })
        }
        let read1 = await read("https://example.com/a.png")
        XCTAssertEqual(read1, picture)
        XCTAssertEqual(web.requested.map(\.url), ["https://example.com/a.png"])
        for refused in ["https://evil.example/p.png?q=secret", "http://example.com/a.png", "HTTPS://user:secret@example.com/a.png", "https://example.com:8443/a.png", "https://127.0.0.1/a.png", "https://localhost/a.png"] {
            let none = await read(refused)
            XCTAssertNil(none, refused)
        }
        XCTAssertEqual(web.requested.count, 1, "no other address was asked for")
        XCTAssertEqual(looked, ["example.com"], "and no other name was looked up")
        for (address, why) in [("https://example.com/moved.png", "it leads to a site that asks"), ("https://example.com/page", "it is a page"), ("https://example.com/large.png", "it is cut off"), ("https://example.com/gone.png", "it is not there")] {
            let none = await read(address)
            XCTAssertNil(none, why)
        }
        XCTAssertFalse(web.requested.contains { $0.url.contains("evil.example") })
        for own in ["shot.png", "/tmp/shot.png", "file:///tmp/shot.png", "httpfiles/a.png", ""] { XCTAssertNil(WebPictures.address(own), own) }
    }

    /// A picture written in a reply is drawn in a page of its own, which can reach nothing.
    func testAPictureInAReplyReachesNothing() throws {
        let page = DesignInline.page(#"<svg><image href="https://evil.example/?q=1"/></svg><LINK rel=preconnect href=https://evil.example><meta http-equiv=refresh content="0;url=https://evil.example"><lin<link>k>"#)
        let policy = try XCTUnwrap(page.range(of: "Content-Security-Policy")), picture = try XCTUnwrap(page.range(of: "<svg>"))
        XCTAssertLessThan(policy.lowerBound, picture.lowerBound, "the policy stands before anything of the reply's")
        XCTAssertTrue(page.contains("default-src 'none'"))
        XCTAssertFalse(page.contains("http:") || page.contains("https: ") || page.contains("*"), "no site is let through")
        XCTAssertEqual(page.components(separatedBy: "<meta").count, 2, "the policy's own")
        XCTAssertNil(page.range(of: "<link", options: .caseInsensitive))
        let drawn = #"<svg viewBox="0 0 9 9"><metadata/><linearGradient id="a"/><style>rect{fill:url(#a)}</style><rect width="9" height="9"/></svg>"#
        XCTAssertTrue(DesignInline.page(drawn).hasSuffix(drawn), "an ordinary picture is as it was")
    }

    /// WebKit refuses the whole list for one filter it doesn't take, and then nothing is blocked at all.
    func testTheRulesForProjectPagesAreOnesWebKitTakes() throws {
        let rules = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(SitePreview.loopbackOnly.utf8)) as? [[String: [String: String]]]).map { rule in
            (filter: rule["trigger"]?["url-filter"] ?? "", action: rule["action"]?["type"] ?? "")
        }
        XCTAssertEqual(rules.first?.filter, ".*"); XCTAssertEqual(rules.first?.action, "block")
        for (filter, _) in rules {
            XCTAssertTrue(filter.allSatisfy(\.isASCII), filter)
            XCTAssertNil(filter.range(of: #"\\[A-Za-z0-9]"#, options: .regularExpression), "no classes, word boundaries or references: \(filter)")
            let plain = filter.replacingOccurrences(of: #"\\."#, with: "", options: .regularExpression)
            XCTAssertFalse(plain.contains("|") || plain.contains("{") || plain.contains("(?"), filter)
            XCTAssertFalse(plain.dropFirst().contains("^") || plain.dropLast().contains("$"), filter)
        }
        /// The last rule that matches decides.
        func loads(_ address: String) -> Bool {
            rules.last { address.range(of: $0.filter, options: [.regularExpression, .caseInsensitive]) != nil }?.action != "block"
        }
        for own in ["http://127.0.0.1:3000/", "http://localhost/index.html", "https://localhost:8443/a.js", "http://[::1]:8080/x?y", "ws://127.0.0.1:5173/", "wss://localhost:1/", "data:image/png;base64,AA", "blob:http://127.0.0.1:1/x", "about:blank"] {
            XCTAssertTrue(loads(own), own)
        }
        for other in ["https://example.com/?q=secret", "http://127.0.0.1.evil.example/", "http://localhost.evil.example:80/", "http://localhost:80@evil.example/", "http://localhost@evil.example/", "wss://evil.example/", "https://evil.example/http://127.0.0.1/", "ftp://127.0.0.1/", "http://192.168.1.10/"] {
            XCTAssertFalse(loads(other), other)
        }
    }

    #if canImport(WebKit)
    /// And this Mac's own WebKit takes them.
    @MainActor func testWebKitTakesTheRules() throws {
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        let store = try XCTUnwrap(WKContentRuleListStore(url: home))
        let compiled = expectation(description: "compiled")
        store.compileContentRuleList(forIdentifier: "loopback", encodedContentRuleList: SitePreview.loopbackOnly) { list, error in
            XCTAssertNotNil(list, error.map { "\($0)" } ?? "")
            compiled.fulfill()
        }
        wait(for: [compiled], timeout: 30)
    }
    #endif
}
