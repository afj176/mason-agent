import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

// search-providers.md: where web_search sends searches. One computer-wide choice, read afresh for every search, used by
// Coding, Chat and mason. A query goes only to the chosen provider; Mason never falls back to another on its own.

/// The search providers web_search can use.
public enum SearchProvider: String, CaseIterable, Identifiable, Sendable {
    case duckduckgo, searxng, brave, tavily

    public var id: String { rawValue }

    public var name: String {
        switch self {
        case .duckduckgo: return "DuckDuckGo"
        case .searxng: return "SearXNG"
        case .brave: return "Brave Search"
        case .tavily: return "Tavily"
        }
    }

    /// The provider's line in Settings (§1).
    public var note: String {
        switch self {
        case .duckduckgo: return "Free, no key. Often refuses automated searches."
        case .searxng: return "Free and private: your own metasearch server. Its JSON output must be switched on."
        case .brave: return "Brave's own index. Free monthly credit, then paid per search."
        case .tavily: return "Made for AI agents. 1,000 searches a month free, no card."
        }
    }

    public var needsKey: Bool { self == .brave || self == .tavily }

    /// Where to get a key, and the link's words.
    public var keyLink: (title: String, url: String)? {
        switch self {
        case .brave: return ("Get a Brave Search key", "https://brave.com/search/api/")
        case .tavily: return ("Get a Tavily key", "https://app.tavily.com/")
        default: return nil
        }
    }
}

/// What a failed search says, to the model (as the tool result) and to the user (§4). Never a raw error, body or key.
public enum SearchWords {
    public static let settings = "Settings › Web search"
    public static let noResults = "No results."
    public static let duckDuckGoRefused = "DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch."
    public static let notJSON = "Your SearXNG server isn't answering in JSON. Add json under search: formats in its settings.yml and restart it."
    public static let noAddress = "SearXNG needs the address of your server. Add it in Settings › Web search."
    public static func keyMissing(_ provider: SearchProvider) -> String { "\(provider.name) needs an API key. Add it in Settings › Web search." }
    public static func keyRejected(_ provider: SearchProvider) -> String { "\(provider.name) rejected the API key. Check it in Settings › Web search." }
    public static func allowanceUsed(_ provider: SearchProvider) -> String { "\(provider.name)'s search allowance is used up for now. Try again later or choose another provider in Settings › Web search." }
    public static func unreachable(searxng address: String) -> String { "Mason couldn't reach your SearXNG server at \(address)." }
    public static func unreachable(_ provider: SearchProvider) -> String { "Mason couldn't reach \(provider.name). Try again later or choose another provider in Settings › Web search." }
    public static func httpError(_ provider: SearchProvider, status: Int) -> String { "\(provider.name) answered with an error (HTTP \(status)). Try again later or choose another provider in Settings › Web search." }
}

/// The choice, kept in web-search.json in Mason's data folder; keys are kept apart in web-search-keys.json (0600).
public struct WebSearchSettings: Equatable {
    public var provider: SearchProvider = .duckduckgo
    /// The SearXNG address; kept when another provider is chosen.
    public var searxng: String = ""

    public init(provider: SearchProvider = .duckduckgo, searxng: String = "") { self.provider = provider; self.searxng = searxng }

    public static let intro = "Where web_search sends searches, in Coding, Chat and mason. Pages opened from the results still ask per site."
    public static let footer = "Your search words go to the provider you choose. Mason never switches to another one on its own."
    public static let exampleAddress = "http://localhost:8888"
    public static let testQuery = "mason agent"
    public static let keySaved = "Key saved on this computer only."

    static func file(_ home: URL) -> URL { home.appendingPathComponent("web-search.json") }
    static func keysFile(_ home: URL) -> URL { home.appendingPathComponent("web-search-keys.json") }

    static func saved(_ home: URL) -> SavedFile<[String: Any]> { SavedFile(object: file(home), "The web search settings") }
    static func savedKeys(_ home: URL) -> SavedFile<[String: String]> { SavedFile(keysFile(home), "The saved web search keys") }
    /// Why the choice can't be read, or the keys when the chosen provider needs one; nil when they can be.
    public static func problem(home: URL = DataHome.url) -> String? {
        saved(home).problem ?? (load(home: home).provider.needsKey ? savedKeys(home).problem : nil)
    }

    /// The saved choice. A missing or unreadable file, or an unknown provider, is DuckDuckGo.
    public static func load(home: URL = DataHome.url) -> WebSearchSettings { (try? read(home: home)) ?? WebSearchSettings() }

    /// The same for a search: without knowing which provider was chosen, Mason asks none.
    static func read(home: URL) throws -> WebSearchSettings {
        var settings = WebSearchSettings()
        guard let object = try saved(home).read() else { return settings }
        settings.provider = (object["provider"] as? String).flatMap { SearchProvider(rawValue: $0.lowercased()) } ?? .duckduckgo
        settings.searxng = (object["searxng"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return settings
    }

    /// Changes the saved choice. What `edit` leaves alone stays as it is saved.
    @discardableResult
    public static func change(home: URL = DataHome.url, _ edit: (inout WebSearchSettings) throws -> Void) throws -> WebSearchSettings {
        _ = try saved(home).toChange()
        var settings = try read(home: home)
        try edit(&settings)
        try save(settings, home: home)
        return settings
    }

    /// Saves the choice atomically.
    public static func save(_ settings: WebSearchSettings, home: URL = DataHome.url) throws {
        var object: [String: Any] = ["provider": settings.provider.rawValue]
        let address = settings.searxng.trimmingCharacters(in: .whitespacesAndNewlines)
        if !address.isEmpty { object["searxng"] = address }
        try saved(home).write(JSONSerialization.data(withJSONObject: object, options: [.sortedKeys]))
    }

    static func keys(_ home: URL) -> [String: String] { (try? savedKeys(home).read()) ?? [:] }

    /// The saved key for a provider, or nil.
    public static func key(for provider: SearchProvider, home: URL = DataHome.url) -> String? {
        guard provider.needsKey, let key = keys(home)[provider.rawValue]?.trimmingCharacters(in: .whitespacesAndNewlines), !key.isEmpty else { return nil }
        return key
    }

    public static func hasKey(_ provider: SearchProvider, home: URL = DataHome.url) -> Bool { key(for: provider, home: home) != nil }

    /// Saves a key, or removes it when `key` is empty. The file is created only the user can read (0600) and replaced
    /// atomically, so it is never readable by others, not even for a moment.
    public static func saveKey(_ key: String, for provider: SearchProvider, home: URL = DataHome.url) throws {
        guard provider.needsKey else { return }
        var all = try savedKeys(home).toChange() ?? [:]
        let trimmed = key.trimmingCharacters(in: .whitespacesAndNewlines)
        all[provider.rawValue] = trimmed.isEmpty ? nil : trimmed
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        let data = try JSONSerialization.data(withJSONObject: all, options: [.sortedKeys])
        try writePrivate(data, to: keysFile(home))
    }

    public static func removeKey(for provider: SearchProvider, home: URL = DataHome.url) throws { try saveKey("", for: provider, home: home) }

    /// Writes a file created with mode 0600, then moves it into place.
    static func writePrivate(_ data: Data, to target: URL) throws {
        let temporary = target.deletingLastPathComponent().appendingPathComponent("." + target.lastPathComponent + "." + UUID().uuidString)
        let descriptor = open(temporary.path, O_WRONLY | O_CREAT | O_EXCL, 0o600)
        guard descriptor >= 0 else { throw MasonError("Mason could not save the key.") }
        var written = 0
        let ok: Bool = data.withUnsafeBytes { buffer in
            guard let base = buffer.baseAddress else { return true }
            while written < buffer.count {
                let count = write(descriptor, base + written, buffer.count - written)
                if count <= 0 { return false }
                written += count
            }
            return true
        }
        _ = fchmod(descriptor, 0o600)
        close(descriptor)
        guard ok, rename(temporary.path, target.path) == 0 else {
            _ = unlink(temporary.path)
            throw MasonError("Mason could not save the key.")
        }
    }

    /// A SearXNG address as typed, if usable: http:// or https://, a host and optional port, an optional path prefix;
    /// no user name, password, query or fragment. The trailing slash is dropped.
    public static func address(_ text: String) -> URL? {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let components = URLComponents(string: trimmed), let scheme = components.scheme?.lowercased(), ["http", "https"].contains(scheme),
              let host = components.host, !host.isEmpty, components.user == nil, components.password == nil,
              components.query == nil, components.fragment == nil, !trimmed.contains("?"), !trimmed.contains("#") else { return nil }
        if let port = components.port, !(1...65535).contains(port) { return nil }
        var path = components.path
        while path.hasSuffix("/") { path.removeLast() }
        var clean = URLComponents()
        clean.scheme = scheme; clean.host = host; clean.port = components.port; clean.percentEncodedPath = path
        return clean.url
    }

    /// What /search says about the choice: "Web search: Brave Search · key saved".
    public static func status(home: URL = DataHome.url) -> String {
        if let problem = problem(home: home) { return problem }
        let settings = load(home: home)
        var line = "Web search: " + settings.provider.name
        switch settings.provider {
        case .duckduckgo: break
        case .searxng: line += " · " + (settings.searxng.isEmpty ? "no address" : settings.searxng)
        case .brave, .tavily: line += hasKey(settings.provider, home: home) ? " · key saved" : " · no key"
        }
        return line
    }

    /// /search use NAME [ADDRESS]: the new choice, saved. A key is asked for by the caller, never typed on the line.
    @discardableResult
    public static func use(_ words: [String], home: URL = DataHome.url) throws -> WebSearchSettings {
        guard let name = words.first?.lowercased() else { throw MasonError("Choose duckduckgo, searxng ADDRESS, brave or tavily.") }
        let aliases: [String: SearchProvider] = ["duckduckgo": .duckduckgo, "ddg": .duckduckgo, "searxng": .searxng, "brave": .brave, "tavily": .tavily]
        guard let provider = aliases[name] else { throw MasonError("Choose duckduckgo, searxng ADDRESS, brave or tavily.") }
        return try change(home: home) { settings in
            if provider == .searxng {
                if words.count > 1 {
                    guard let url = address(words[1]) else { throw MasonError("Give the SearXNG address as http://host:port, for example \(exampleAddress).") }
                    settings.searxng = url.absoluteString
                } else if settings.searxng.isEmpty {
                    throw MasonError("Give the address of your SearXNG server, for example /search use searxng \(exampleAddress).")
                }
            }
            settings.provider = provider
        }
    }
}

/// One request a search provider is sent.
public struct WebRequest: Equatable {
    public var url: URL
    public var method: String
    public var headers: [String: String]
    public var body: Data?
    public init(url: URL, method: String = "GET", headers: [String: String] = [:], body: Data? = nil) {
        self.url = url; self.method = method; self.headers = headers; self.body = body
    }
}

extension WebTransport {
    /// Transports that only know GET send a request as a GET.
    public func send(_ request: WebRequest, address: [UInt8]?) async throws -> WebResponse { try await get(request.url, address: address ?? []) }
}

/// The request each provider is sent, and how its answer is read.
public enum SearchRequests {
    public static let braveHost = "api.search.brave.com"
    public static let tavilyHost = "api.tavily.com"

    static func encode(_ query: String) -> String {
        var allowed = CharacterSet.urlQueryAllowed
        allowed.remove(charactersIn: "&+=?#")
        return query.addingPercentEncoding(withAllowedCharacters: allowed) ?? ""
    }

    public static func searxng(_ query: String, address: URL) -> WebRequest {
        let base = address.absoluteString.hasSuffix("/") ? String(address.absoluteString.dropLast()) : address.absoluteString
        return WebRequest(url: URL(string: base + "/search?q=" + encode(query) + "&format=json")!, headers: ["Accept": "application/json"])
    }

    public static func brave(_ query: String, key: String) -> WebRequest {
        WebRequest(url: URL(string: "https://\(braveHost)/res/v1/web/search?q=" + encode(query) + "&count=8")!,
                   headers: ["Accept": "application/json", "X-Subscription-Token": key])
    }

    public static func tavily(_ query: String, key: String) -> WebRequest {
        let body = (try? JSONSerialization.data(withJSONObject: ["query": query, "max_results": 8] as [String: Any], options: [.sortedKeys])) ?? Data()
        return WebRequest(url: URL(string: "https://\(tavilyHost)/search")!, method: "POST",
                          headers: ["Accept": "application/json", "Content-Type": "application/json", "Authorization": "Bearer " + key], body: body)
    }

    /// Up to eight results from a provider's JSON answer, or nil when the body is not the JSON expected.
    public static func parse(_ provider: SearchProvider, body: Data) -> [WebSearch.Result]? {
        guard let object = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] else { return nil }
        let items: [[String: Any]]
        let snippetKey: String
        switch provider {
        case .brave:
            snippetKey = "description"
            guard let web = object["web"] else { return [] }
            guard let results = (web as? [String: Any])?["results"] as? [[String: Any]] else { return nil }
            items = results
        case .searxng, .tavily:
            snippetKey = "content"
            guard let results = object["results"] as? [[String: Any]] else { return nil }
            items = results
        case .duckduckgo:
            return nil
        }
        var found: [WebSearch.Result] = []
        for item in items where found.count < 8 {
            guard let address = (item["url"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines),
                  let scheme = URL(string: address)?.scheme?.lowercased(), ["http", "https"].contains(scheme) else { continue }
            let title = HTMLText.inline(item["title"] as? String ?? "")
            let snippet = HTMLText.inline(item[snippetKey] as? String ?? "")
            found.append(WebSearch.Result(title: title.isEmpty ? address : title, url: address, snippet: snippet))
        }
        return found
    }

    /// The §4 words for an answer that is not a usable result list, or nil when it is.
    public static func failure(_ provider: SearchProvider, response: WebResponse) -> String? {
        let status = response.status
        let html = response.contentType == "text/html" || response.contentType == "application/xhtml+xml"
        if provider == .searxng, status == 403 || ((200..<300).contains(status) && html) { return SearchWords.notJSON }
        if provider.needsKey, status == 401 || status == 403 { return SearchWords.keyRejected(provider) }
        if status == 429 || (provider == .tavily && (status == 432 || status == 433)) { return SearchWords.allowanceUsed(provider) }
        guard (200..<300).contains(status) else { return SearchWords.httpError(provider, status: status) }
        if parse(provider, body: response.body) == nil { return provider == .searxng ? SearchWords.notJSON : SearchWords.httpError(provider, status: status) }
        return nil
    }
}

extension WebReader {
    /// web_search with the provider chosen now: its name and up to eight results. Failures throw the §4 words.
    public func searchResults(_ query: String) async throws -> (provider: SearchProvider, results: [WebSearch.Result]) {
        let trimmed = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed.count <= 500 else { throw MasonError("web_search needs a query of up to 500 characters.") }
        // Mason never switches to another provider on its own, so not when it can't read which one was chosen either.
        let settings = try WebSearchSettings.read(home: home)
        let provider = settings.provider
        switch provider {
        case .duckduckgo:
            let (url, host) = try WebReader.vet(WebReader.searchURL(trimmed))
            let response = try await reach(provider) { try await self.transport.get(url, address: try self.address(of: host)) }
            receipts.append("search: \(provider.name)")
            guard (200..<300).contains(response.status) else { throw MasonError(SearchWords.httpError(provider, status: response.status)) }
            let html = String(decoding: response.body, as: UTF8.self)
            if WebSearch.refused(status: response.status, html: html) { throw MasonError(SearchWords.duckDuckGoRefused) }
            return (provider, WebSearch.parse(html))
        case .searxng:
            guard let address = WebSearchSettings.address(settings.searxng) else { throw MasonError(SearchWords.noAddress) }
            let request = SearchRequests.searxng(trimmed, address: address)
            let response: WebResponse
            do {
                // The exact configured address, connected to directly; redirects are not followed.
                response = try await transport.send(request, address: nil)
            } catch {
                if Task.isCancelled { throw CancellationError() }
                throw MasonError(SearchWords.unreachable(searxng: address.absoluteString))
            }
            receipts.append("search: \(provider.name)")
            if let words = SearchRequests.failure(provider, response: response) { throw MasonError(words) }
            return (provider, SearchRequests.parse(provider, body: response.body) ?? [])
        case .brave, .tavily:
            _ = try WebSearchSettings.savedKeys(home).read()
            guard let key = WebSearchSettings.key(for: provider, home: home) else { throw MasonError(SearchWords.keyMissing(provider)) }
            let request = provider == .brave ? SearchRequests.brave(trimmed, key: key) : SearchRequests.tavily(trimmed, key: key)
            let host = try WebReader.vet(request.url.absoluteString).host
            let response = try await reach(provider) { try await self.transport.send(request, address: try self.address(of: host)) }
            receipts.append("search: \(provider.name)")
            if let words = SearchRequests.failure(provider, response: response) { throw MasonError(words) }
            return (provider, SearchRequests.parse(provider, body: response.body) ?? [])
        }
    }

    /// Runs one request to a fixed provider host; any failure to get an answer becomes the plain words.
    private func reach(_ provider: SearchProvider, _ body: () async throws -> WebResponse) async throws -> WebResponse {
        do { return try await body() } catch {
            if Task.isCancelled || error is CancellationError { throw CancellationError() }
            throw MasonError(SearchWords.unreachable(provider))
        }
    }

    /// web_search: up to eight results from the chosen provider, as the model reads them.
    public func search(_ query: String) async throws -> String {
        let found = try await searchResults(query)
        return WebSearch.report(found.results, query: query.trimmingCharacters(in: .whitespacesAndNewlines), provider: found.provider)
    }
}

/// Test in Settings and /search test: one search, and what it found or the plain problem.
public enum WebSearchCheck {
    public struct Outcome: Equatable {
        public let ok: Bool
        public let count: Int
        public let seconds: Double
        public let line: String
    }

    public static func run(query: String = WebSearchSettings.testQuery, home: URL = DataHome.url, transport: WebTransport? = nil, resolve: ((String) -> [[UInt8]])? = nil) async -> Outcome {
        let reader = WebReader(ask: { _ in true }, transport: transport, resolve: resolve, home: home)
        defer { reader.transport.close() }
        let started = Date()
        do {
            let answer = try await reader.searchResults(query)
            let seconds = Date().timeIntervalSince(started)
            guard !answer.results.isEmpty else { return Outcome(ok: false, count: 0, seconds: seconds, line: SearchWords.noResults) }
            return Outcome(ok: true, count: answer.results.count, seconds: seconds, line: found(answer.results.count, seconds: seconds))
        } catch {
            let words = (error as? MasonError)?.description ?? "The search was stopped."
            return Outcome(ok: false, count: 0, seconds: Date().timeIntervalSince(started), line: words)
        }
    }

    /// "Found 8 results in 0.6 s"
    public static func found(_ count: Int, seconds: Double) -> String {
        "Found \(count) result\(count == 1 ? "" : "s") in " + String(format: "%.1f", seconds) + " s"
    }
}
