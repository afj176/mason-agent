import XCTest
@testable import MasonCore

/// search-providers.md: the choice and keys on disk, each provider's request and answer, every failure's words, the
/// exact-address allowance for SearXNG, and no silent fallback. Every request goes to FakeWeb; no test uses a real key.
final class SearchProvidersTests: XCTestCase {
    var home: URL!
    let publicAddress: [UInt8] = [93, 184, 216, 34]
    let secret = "BSA-test-0123456789abcdef"

    override func setUpWithError() throws {
        home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-search-tests-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: home) }

    func reader(_ web: FakeWeb, asked: @escaping (String) -> Void = { _ in }) -> WebReader {
        WebReader(ask: { asked($0); return true }, transport: web, resolve: { _ in [self.publicAddress] }, home: home)
    }

    func use(_ provider: SearchProvider, searxng: String = "", key: String? = nil) throws {
        try WebSearchSettings.save(WebSearchSettings(provider: provider, searxng: searxng), home: home)
        if let key { try WebSearchSettings.saveKey(key, for: provider, home: home) }
    }

    func json(_ object: Any, status: Int = 200) -> WebResponse {
        WebResponse(status: status, contentType: "application/json", body: try! JSONSerialization.data(withJSONObject: object))
    }

    func failure(_ reader: WebReader, _ query: String = "swift") async -> String {
        do { _ = try await reader.search(query); return "no failure" } catch { return (error as? MasonError)?.description ?? "\(error)" }
    }

    // MARK: settings

    func testTheChoiceDefaultsToDuckDuckGoAndRoundTrips() throws {
        XCTAssertEqual(WebSearchSettings.load(home: home), WebSearchSettings(), "no file is DuckDuckGo")
        try "not json".write(to: home.appendingPathComponent("web-search.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(WebSearchSettings.load(home: home).provider, .duckduckgo, "an unreadable file is DuckDuckGo")
        try #"{"provider":"bing"}"#.write(to: home.appendingPathComponent("web-search.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(WebSearchSettings.load(home: home).provider, .duckduckgo, "an unknown provider is DuckDuckGo")

        try WebSearchSettings.save(WebSearchSettings(provider: .searxng, searxng: "http://localhost:8888"), home: home)
        XCTAssertEqual(WebSearchSettings.load(home: home), WebSearchSettings(provider: .searxng, searxng: "http://localhost:8888"))
        let saved = try JSONSerialization.jsonObject(with: Data(contentsOf: home.appendingPathComponent("web-search.json"))) as? [String: String]
        XCTAssertEqual(saved, ["provider": "searxng", "searxng": "http://localhost:8888"])

        try WebSearchSettings.use(["brave"], home: home)
        XCTAssertEqual(WebSearchSettings.load(home: home), WebSearchSettings(provider: .brave, searxng: "http://localhost:8888"), "the SearXNG address is kept")
        XCTAssertEqual(WebSearchSettings.status(home: home), "Web search: Brave Search · no key")
        try WebSearchSettings.use(["searxng", "http://192.168.1.20:8080/searx/"], home: home)
        XCTAssertEqual(WebSearchSettings.load(home: home).searxng, "http://192.168.1.20:8080/searx")
        XCTAssertEqual(WebSearchSettings.status(home: home), "Web search: SearXNG · http://192.168.1.20:8080/searx")
        XCTAssertThrowsError(try WebSearchSettings.use(["searxng", "ftp://example.com"], home: home))
        XCTAssertThrowsError(try WebSearchSettings.use(["google"], home: home))
        try WebSearchSettings.use(["duckduckgo"], home: home)
        XCTAssertEqual(WebSearchSettings.status(home: home), "Web search: DuckDuckGo")
    }

    func testSearXNGAddressesAreCheckedAsTyped() {
        XCTAssertEqual(WebSearchSettings.address("http://localhost:8888")?.absoluteString, "http://localhost:8888")
        XCTAssertEqual(WebSearchSettings.address(" https://search.example.org/ ")?.absoluteString, "https://search.example.org")
        XCTAssertNil(WebSearchSettings.address("http://user:pw@localhost:8888"), "no user name or password")
        XCTAssertNil(WebSearchSettings.address("http://localhost:8888/?q=x"), "no query")
        XCTAssertNil(WebSearchSettings.address("localhost:8888"), "a scheme is needed")
        XCTAssertNil(WebSearchSettings.address("file:///etc/passwd"))
    }

    func testKeysAreKeptApartInAFileOnlyTheUserCanRead() throws {
        try use(.brave, key: secret)
        try WebSearchSettings.saveKey("tvly-test-key", for: .tavily, home: home)
        let file = home.appendingPathComponent("web-search-keys.json")
        let mode = try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber
        XCTAssertEqual(mode?.intValue, 0o600)
        XCTAssertEqual(try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: String], ["brave": secret, "tavily": "tvly-test-key"])
        XCTAssertFalse(try String(contentsOf: home.appendingPathComponent("web-search.json"), encoding: .utf8).contains(secret), "keys never go in the choice")
        XCTAssertEqual(WebSearchSettings.status(home: home), "Web search: Brave Search · key saved")
        XCTAssertFalse(WebSearchSettings.status(home: home).contains(secret))
        try WebSearchSettings.removeKey(for: .brave, home: home)
        XCTAssertNil(WebSearchSettings.key(for: .brave, home: home))
        XCTAssertEqual(WebSearchSettings.key(for: .tavily, home: home), "tvly-test-key")
        let after = try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber
        XCTAssertEqual(after?.intValue, 0o600, "still 0600 after a rewrite")
        let leftovers = try FileManager.default.contentsOfDirectory(atPath: home.path).filter { $0.hasPrefix(".") }
        XCTAssertTrue(leftovers.isEmpty, "\(leftovers)")
    }

    // MARK: providers

    func testBraveIsAskedWithTheKeyInAHeaderAndItsSnippetsAreCleaned() async throws {
        try use(.brave, key: secret)
        let web = FakeWeb()
        let url = "https://api.search.brave.com/res/v1/web/search?q=swift%20%26%20docs&count=8"
        web.pages[url] = json(["web": ["results": [
            ["title": "Swift &amp; <strong>Docs</strong>", "url": "https://www.swift.org/documentation/", "description": "The <strong>Swift</strong> language &#38; its tools."],
            ["title": "Not a page", "url": "javascript:alert(1)", "description": "skipped"],
        ] + (0..<10).map { ["title": "R\($0)", "url": "https://example.com/\($0)", "description": ""] }]])
        var asked: [String] = []
        let found = try await reader(web) { asked.append($0) }.search("swift & docs")
        let sent = try XCTUnwrap(web.sent.first)
        XCTAssertEqual(sent.request.url.absoluteString, url)
        XCTAssertEqual(sent.request.method, "GET")
        XCTAssertEqual(sent.request.headers["X-Subscription-Token"], secret)
        XCTAssertEqual(sent.request.headers["Accept"], "application/json")
        XCTAssertFalse(sent.request.url.absoluteString.contains(secret), "no key in the address")
        XCTAssertEqual(sent.address, publicAddress, "through the vetted public address")
        XCTAssertTrue(asked.isEmpty, "the provider's host is not put to the per-host ask")
        XCTAssertTrue(found.hasPrefix("Results for \"swift & docs\" from Brave Search. " + WebReader.untrusted), found)
        XCTAssertTrue(found.contains("1. Swift & Docs\n   https://www.swift.org/documentation/\n   The Swift language & its tools."), found)
        XCTAssertFalse(found.contains("javascript:"))
        XCTAssertTrue(found.contains("8. R6") && !found.contains("9. "), "eight results at most")
        XCTAssertFalse(found.contains(secret))

        web.pages[url] = json(["query": ["original": "swift & docs"]])
        let none = try await reader(web).search("swift & docs")
        XCTAssertEqual(none, "No results.", "Brave leaves out web when nothing is found")
    }

    func testTavilyIsPostedWithABearerKey() async throws {
        try use(.tavily, key: "tvly-test-key")
        let web = FakeWeb()
        web.pages["https://api.tavily.com/search"] = json(["query": "mason", "results": [["title": "Mason", "url": "https://example.com/", "content": "A tool.", "score": 0.9]]])
        let found = try await reader(web).search("mason")
        let sent = try XCTUnwrap(web.sent.first)
        XCTAssertEqual(sent.request.method, "POST")
        XCTAssertEqual(sent.request.url.absoluteString, "https://api.tavily.com/search")
        XCTAssertEqual(sent.request.headers["Authorization"], "Bearer tvly-test-key")
        XCTAssertEqual(sent.request.headers["Content-Type"], "application/json")
        let body = try JSONSerialization.jsonObject(with: try XCTUnwrap(sent.request.body)) as? [String: Any]
        XCTAssertEqual(body?["query"] as? String, "mason")
        XCTAssertEqual(body?["max_results"] as? Int, 8)
        XCTAssertNil(body?["api_key"], "the key goes in the header only")
        XCTAssertEqual(found, "Results for \"mason\" from Tavily. \(WebReader.untrusted)\n1. Mason\n   https://example.com/\n   A tool.")
    }

    func testSearXNGIsReachedAtItsExactAddressOnly() async throws {
        try use(.searxng, searxng: "http://127.0.0.1:8888/searx")
        let web = FakeWeb()
        let url = "http://127.0.0.1:8888/searx/search?q=mason%20agent&format=json"
        web.pages[url] = json(["results": [["title": "Mason Agent", "url": "https://example.com/mason", "content": "Local <b>coding</b> agent."]]])
        var asked: [String] = []
        let found = try await reader(web) { asked.append($0) }.search("mason agent")
        XCTAssertEqual(web.sent.map(\.request.url.absoluteString), [url])
        XCTAssertNil(web.sent.first?.address, "the configured address is connected to directly")
        XCTAssertTrue(asked.isEmpty, "the configured SearXNG address is not put to the per-host ask")
        XCTAssertTrue(found.contains("from SearXNG.") && found.contains("1. Mason Agent\n   https://example.com/mason\n   Local coding agent."), found)

        // Only that exact address: web_fetch still refuses it, and a redirect away from it is not followed.
        XCTAssertThrowsError(try WebReader.vet("http://127.0.0.1:8888/searx/search"))
        XCTAssertThrowsError(try WebReader.vet("https://127.0.0.1/"))
        web.pages[url] = WebResponse(status: 302, contentType: "", location: "http://192.168.1.1/admin", body: Data())
        let redirected = await failure(reader(web), "mason agent")
        XCTAssertEqual(redirected, "SearXNG answered with an error (HTTP 302). Try again later or choose another provider in Settings › Web search.")
        XCTAssertFalse(web.requested.contains { $0.url.contains("192.168.1.1") }, "the redirect is not followed")
    }

    // MARK: failures

    func testEveryFailureSaysWhichProviderFailedAndWhy() async throws {
        let web = FakeWeb()
        let brave = "https://api.search.brave.com/res/v1/web/search?q=swift&count=8"
        let tavily = "https://api.tavily.com/search"

        try use(.brave)
        var said = await failure(reader(web))
        XCTAssertEqual(said, "Brave Search needs an API key. Add it in Settings › Web search.")
        XCTAssertTrue(web.sent.isEmpty && web.requested.isEmpty, "nothing is sent without a key")

        try WebSearchSettings.saveKey(secret, for: .brave, home: home)
        for status in [401, 403] {
            web.pages[brave] = WebResponse(status: status, contentType: "application/json", body: Data(#"{"error":{"detail":"bad token \#(secret)"}}"#.utf8))
            said = await failure(reader(web))
            XCTAssertEqual(said, "Brave Search rejected the API key. Check it in Settings › Web search.")
        }
        web.pages[brave] = json([:], status: 429)
        said = await failure(reader(web))
        XCTAssertEqual(said, "Brave Search's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.")
        web.pages[brave] = WebResponse(status: 503, contentType: "text/html", body: Data("<h1>Service Unavailable</h1> secret body".utf8))
        said = await failure(reader(web))
        XCTAssertEqual(said, "Brave Search answered with an error (HTTP 503). Try again later or choose another provider in Settings › Web search.")
        web.pages[brave] = WebResponse(status: 200, contentType: "text/plain", body: Data("not json".utf8))
        said = await failure(reader(web))
        XCTAssertEqual(said, "Brave Search answered with an error (HTTP 200). Try again later or choose another provider in Settings › Web search.")
        XCTAssertFalse(said.contains(secret) || said.contains("body"))

        try use(.tavily, key: "tvly-test-key")
        for status in [429, 432, 433] {
            web.pages[tavily] = json(["detail": ["error": "limit"]], status: status)
            said = await failure(reader(web))
            XCTAssertEqual(said, "Tavily's search allowance is used up for now. Try again later or choose another provider in Settings › Web search.")
        }
        web.pages[tavily] = json([:], status: 401)
        said = await failure(reader(web))
        XCTAssertEqual(said, "Tavily rejected the API key. Check it in Settings › Web search.")

        try use(.searxng, searxng: "http://localhost:8888")
        let searx = "http://localhost:8888/search?q=swift&format=json"
        let notJSON = "Your SearXNG server isn't answering in JSON. Add json under search: formats in its settings.yml and restart it."
        web.pages[searx] = WebResponse(status: 403, contentType: "text/html", body: Data("<h1>403 Forbidden</h1>".utf8))
        said = await failure(reader(web))
        XCTAssertEqual(said, notJSON)
        web.pages[searx] = WebResponse(status: 200, contentType: "text/html", body: Data("<html>results page</html>".utf8))
        said = await failure(reader(web))
        XCTAssertEqual(said, notJSON)
        web.failing = MasonError("The page could not be read: Could not connect to the server.")
        said = await failure(reader(web))
        XCTAssertEqual(said, "Mason couldn't reach your SearXNG server at http://localhost:8888.")
        web.failing = nil
        web.pages[searx] = json(["results": []])
        let empty = try await reader(web).search("swift")
        XCTAssertEqual(empty, "No results.")

        try use(.duckduckgo)
        web.pages[WebReader.searchURL("swift")] = WebResponse(status: 202, contentType: "text/html", body: Data("<html></html>".utf8))
        said = await failure(reader(web))
        XCTAssertEqual(said, "DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch.")
    }

    func testAFailedSearchNeverFallsBackToAnotherProvider() async throws {
        try use(.brave, key: secret)
        let web = FakeWeb()
        web.page(WebReader.searchURL("swift"), #"<a class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2F">Ex</a>"#)
        _ = await failure(reader(web))
        XCTAssertEqual(web.requested.map(\.url), ["https://api.search.brave.com/res/v1/web/search?q=swift&count=8"], "only the chosen provider is asked")
        XCTAssertFalse(web.requested.contains { $0.url.contains("duckduckgo") })
    }

    func testTheChoiceIsReadAfreshForEverySearch() async throws {
        let web = FakeWeb()
        let reader = reader(web)
        try use(.duckduckgo)
        _ = try? await reader.search("one")
        try use(.tavily, key: "tvly-test-key")
        _ = try? await reader.search("two")
        XCTAssertEqual(web.requested.map(\.url), [WebReader.searchURL("one"), "https://api.tavily.com/search"])
    }

    func testTestSaysWhatItFoundOrThePlainProblem() async throws {
        try use(.tavily, key: "tvly-test-key")
        let web = FakeWeb()
        web.pages["https://api.tavily.com/search"] = json(["results": (0..<8).map { ["title": "T\($0)", "url": "https://example.com/\($0)", "content": ""] }])
        let good = await WebSearchCheck.run(home: home, transport: web, resolve: { _ in [self.publicAddress] })
        XCTAssertTrue(good.ok)
        XCTAssertEqual(good.count, 8)
        XCTAssertTrue(good.line.hasPrefix("Found 8 results in ") && good.line.hasSuffix(" s"), good.line)
        let body = try JSONSerialization.jsonObject(with: try XCTUnwrap(web.sent.first?.request.body)) as? [String: Any]
        XCTAssertEqual(body?["query"] as? String, "mason agent")
        XCTAssertEqual(WebSearchCheck.found(8, seconds: 0.62), "Found 8 results in 0.6 s")
        XCTAssertEqual(WebSearchCheck.found(1, seconds: 1.04), "Found 1 result in 1.0 s")

        web.pages["https://api.tavily.com/search"] = json([:], status: 401)
        let bad = await WebSearchCheck.run(home: home, transport: web, resolve: { _ in [self.publicAddress] })
        XCTAssertFalse(bad.ok)
        XCTAssertEqual(bad.line, "Tavily rejected the API key. Check it in Settings › Web search.")
    }

    func testAFailedSearchIsTheToolResultAndTheKeyStaysOut() async throws {
        try use(.brave, key: secret)
        let web = FakeWeb()
        web.pages["https://api.search.brave.com/res/v1/web/search?q=mason&count=8"] = json([:], status: 401)
        let store = try ChatStore(home: home)
        var conversation = try store.create()
        let model = ScriptedModel([call("web_search", ["query": "mason"], id: "c1"), ModelReply(text: "Search failed.")])
        var steps: [ChatStep] = []
        let tools = ChatTools(home: home, approve: { _ in .once }, onStep: { steps.append($0) })
        tools.webTransport = web
        tools.webResolve = { _ in [self.publicAddress] }
        try await Chat.send(&conversation, text: "Search for mason", model: model, store: store, tools: tools) { _ in }
        let words = "Brave Search rejected the API key. Check it in Settings › Web search."
        XCTAssertEqual(steps.first?.state, .failed)
        XCTAssertEqual(steps.first?.outcome, "error: " + words)
        XCTAssertTrue(conversation.messages.contains { $0.role == "tool" && $0.content.contains(words) })
        XCTAssertFalse(conversation.messages.contains { $0.content.contains(secret) }, "the key never reaches the model")
        XCTAssertFalse(Agent.webTools.first { $0.name == "web_search" }!.description.contains("DuckDuckGo"), "the tool names no provider")
        XCTAssertEqual(Agent.webTools.first { $0.name == "web_search" }?.description, "Search the web. Returns up to 8 results with title, address and snippet. Read a result with web_fetch.")
    }
}
