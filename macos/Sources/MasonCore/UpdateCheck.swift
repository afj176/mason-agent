import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Tells people when a newer Mason release is out. It only asks GitHub for the latest release number, at most once a
/// day, and never downloads or installs anything. The app and the CLI share the one setting and the one cache file.
public enum UpdateCheck {
    public static let source = URL(string: "https://api.github.com/repos/afj176/mason-agent/releases/latest")!
    public static let userAgent = "MasonAgent-UpdateCheck"
    public static let interval: TimeInterval = 24 * 60 * 60
    public static let settingTitle = "Check for updates"
    public static let settingNote = "Once a day, Mason asks GitHub for the latest release number. Nothing about you or your projects is sent."

    /// What is kept in update-check.json in the data folder.
    public struct Cache: Codable, Equatable {
        public var enabled = true
        public var checkedAt: Date?
        public var latest: String?
        public var url: String?
        /// The version whose app notice was closed; it stays hidden for that version only.
        public var dismissed: String?
        public init() {}

        public init(from decoder: Decoder) throws {
            let values = try decoder.container(keyedBy: CodingKeys.self)
            enabled = try values.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
            checkedAt = try values.decodeIfPresent(Date.self, forKey: .checkedAt)
            latest = try values.decodeIfPresent(String.self, forKey: .latest)
            url = try values.decodeIfPresent(String.self, forKey: .url)
            dismissed = try values.decodeIfPresent(String.self, forKey: .dismissed)
        }
    }

    public struct Release: Equatable {
        public let version: String
        public let url: String
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("update-check.json") }

    public static func load(home: URL = DataHome.url) -> Cache {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: file(home)), data.count <= 64 * 1024, let cache = try? decoder.decode(Cache.self, from: data) else { return Cache() }
        return cache
    }

    public static func save(_ cache: Cache, home: URL = DataHome.url) throws {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try encoder.encode(cache).write(to: file(home), options: .atomic)
    }

    /// A version as three numbers: "v2.9.0" and "2.9" read as 2.9.0. Anything else is nil.
    public static func parts(_ version: String) -> [Int]? {
        var text = version.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.hasPrefix("v") || text.hasPrefix("V") { text.removeFirst() }
        let pieces = text.split(separator: ".", omittingEmptySubsequences: false)
        guard (1...3).contains(pieces.count) else { return nil }
        var numbers: [Int] = []
        for piece in pieces {
            guard !piece.isEmpty, piece.allSatisfy({ $0.isASCII && $0.isNumber }), let number = Int(piece) else { return nil }
            numbers.append(number)
        }
        while numbers.count < 3 { numbers.append(0) }
        return numbers
    }

    /// -1, 0 or 1 as `a` is older than, the same as or newer than `b`; nil when either is not a version.
    public static func compare(_ a: String, _ b: String) -> Int? {
        guard let left = parts(a), let right = parts(b) else { return nil }
        for (x, y) in zip(left, right) where x != y { return x < y ? -1 : 1 }
        return 0
    }

    /// True only when `latest` is a version newer than `current`.
    public static func isNewer(_ latest: String, than current: String) -> Bool { compare(latest, current) == 1 }

    /// The tag without its leading v.
    public static func clean(_ tag: String) -> String {
        let text = tag.trimmingCharacters(in: .whitespacesAndNewlines)
        return text.hasPrefix("v") || text.hasPrefix("V") ? String(text.dropFirst()) : text
    }

    /// Whether a check is due: switched on and not checked in the last 24 hours.
    public static func due(_ cache: Cache, now: Date = Date()) -> Bool {
        guard cache.enabled else { return false }
        guard let checked = cache.checkedAt else { return true }
        return now.timeIntervalSince(checked) >= interval || checked > now
    }

    /// The newer release the cache knows of, if any.
    public static func available(_ cache: Cache, current: String = MasonVersion.current) -> Release? {
        guard cache.enabled, let latest = cache.latest, let url = cache.url, isNewer(latest, than: current) else { return nil }
        return Release(version: clean(latest), url: url)
    }

    /// The release the app's notice shows: a newer one that was not dismissed.
    public static func notice(_ cache: Cache, current: String = MasonVersion.current) -> Release? {
        guard let release = available(cache, current: current), cache.dismissed.map(clean) != release.version else { return nil }
        return release
    }

    public static func noticeText(_ release: Release) -> String { "Mason \(release.version) is available." }
    public static func cliLine(_ release: Release) -> String { "Mason \(release.version) is available: \(release.url)" }

    /// Hides the app notice for this version only.
    public static func dismiss(_ version: String, home: URL = DataHome.url) {
        var cache = load(home: home)
        cache.dismissed = clean(version)
        try? save(cache, home: home)
    }

    public static func setEnabled(_ on: Bool, home: URL = DataHome.url) {
        var cache = load(home: home)
        cache.enabled = on
        try? save(cache, home: home)
    }

    /// Reads tag_name and html_url from the releases answer.
    public static func parse(_ data: Data) -> Release? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let tag = object["tag_name"] as? String,
              let url = object["html_url"] as? String, parts(tag) != nil, url.hasPrefix("https://") else { return nil }
        return Release(version: clean(tag), url: url)
    }

    public typealias Fetch = @Sendable (URLRequest) async throws -> Data

    /// The one request: a GET with a generic User-Agent, no cookies or other identifying data, 10 second timeout.
    public static let network: Fetch = { request in
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 10
        configuration.timeoutIntervalForResource = 10
        configuration.httpCookieStorage = nil
        configuration.urlCache = nil
        let session = URLSession(configuration: configuration)
        defer { session.finishTasksAndInvalidate() }
        return try await withCheckedThrowingContinuation { continuation in
            session.dataTask(with: request) { data, response, error in
                if let error { continuation.resume(throwing: error); return }
                guard (response as? HTTPURLResponse)?.statusCode == 200, let data else { continuation.resume(throwing: MasonError("No release answer.")); return }
                continuation.resume(returning: data)
            }.resume()
        }
    }

    static var request: URLRequest {
        var made = URLRequest(url: source, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 10)
        made.httpMethod = "GET"
        made.httpShouldHandleCookies = false
        made.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        made.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        return made
    }

    /// Checks when due (or always, with `force`, unless checks are off) and returns the cache as it now is. Failures are
    /// silent: the cache keeps what it knew, with the time of the attempt, so a failing check is not repeated within a day.
    @discardableResult
    public static func refresh(home: URL = DataHome.url, now: Date = Date(), force: Bool = false, fetch: Fetch = network) async -> Cache {
        await check(home: home, now: now, force: force, fetch: fetch).cache
    }

    /// `refresh`, also saying whether GitHub answered.
    static func check(home: URL, now: Date, force: Bool, fetch: Fetch) async -> (cache: Cache, answered: Bool) {
        var cache = load(home: home)
        guard cache.enabled, force || due(cache, now: now) else { return (cache, false) }
        cache.checkedAt = now
        var answered = false
        if let data = try? await fetch(request), let release = parse(data) {
            cache.latest = release.version
            cache.url = release.url
            answered = true
        }
        try? save(cache, home: home)
        return (cache, answered)
    }

    /// The /update command, shared by the command line and the app: check now, or switch checks on or off.
    public static func command(_ rest: String, home: URL = DataHome.url, current: String = MasonVersion.current, fetch: Fetch = network) async -> String {
        switch rest.trimmingCharacters(in: .whitespaces).lowercased() {
        case "on":
            setEnabled(true, home: home)
            return "Update checks are on. " + settingNote
        case "off":
            setEnabled(false, home: home)
            return "Update checks are off. Mason does not ask GitHub for the latest release."
        case "":
            guard load(home: home).enabled else { return "Update checks are off. /update on switches them back on." }
            let result = await check(home: home, now: Date(), force: true, fetch: fetch)
            guard result.answered else { return "Mason could not reach GitHub to check for updates." }
            if let release = available(result.cache, current: current) { return cliLine(release) }
            return "Mason \(current) is the latest release."
        default:
            return "/update        Check for a newer Mason release now\n/update on     Check once a day (the default)\n/update off    Never check"
        }
    }
}
