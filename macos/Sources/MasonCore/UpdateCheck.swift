import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Tells people when a newer Mason release is out. It asks GitHub for the latest release, at most once a day, and
/// downloads it only when asked to update (or on its own when Install updates automatically is on). The app and the
/// CLI share the settings and the one cache file.
public enum UpdateCheck {
    public static let source = URL(string: "https://api.github.com/repos/afj176/mason-agent/releases/latest")!
    public static let releasesPage = "https://github.com/afj176/mason-agent/releases"
    public static let userAgent = "MasonAgent-UpdateCheck"
    public static let interval: TimeInterval = 24 * 60 * 60
    public static let settingTitle = "Check for updates"
    public static let settingNote = "Once a day, Mason asks GitHub for the latest release and, while Models is open, Hugging Face for newer versions of your downloaded models. It downloads an app update only when you choose Update, or on its own when Install updates automatically is on. Nothing about you or your projects is sent."
    public static let autoInstallTitle = "Install updates automatically"
    public static let autoInstallNote = "Downloads a new release on its own and verifies it; Mason installs it when you restart or quit."
    /// Release downloads are accepted only from this path, followed by the tag and the file name.
    public static let downloadPath = "/afj176/mason-agent/releases/download/"
    /// The largest release file Mason downloads.
    public static let sizeCap: Int64 = 600 * 1_048_576

    /// One file of a release, as GitHub lists it: pinned to the release's own download path, with its SHA-256.
    public struct Asset: Codable, Equatable {
        public var name: String
        public var size: Int64
        public var url: String
        /// GitHub's `digest` for the file, without the "sha256:" prefix; nil when GitHub has none.
        public var sha256: String?
        public init(name: String, size: Int64, url: String, sha256: String?) { self.name = name; self.size = size; self.url = url; self.sha256 = sha256 }
    }

    /// What is kept in update-check.json in the data folder.
    public struct Cache: Codable, Equatable {
        public var enabled = true
        public var checkedAt: Date?
        public var latest: String?
        public var url: String?
        /// The version whose app notice was closed; it stays hidden for that version only.
        public var dismissed: String?
        /// The first line of the latest release's notes.
        public var notes: String?
        /// The latest release's files.
        public var assets: [Asset]?
        /// Settings, General: Install updates automatically. Off unless switched on.
        public var autoInstall = false
        public init() {}

        public init(from decoder: Decoder) throws {
            let values = try decoder.container(keyedBy: CodingKeys.self)
            enabled = try values.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
            checkedAt = try values.decodeIfPresent(Date.self, forKey: .checkedAt)
            latest = try values.decodeIfPresent(String.self, forKey: .latest)
            url = try values.decodeIfPresent(String.self, forKey: .url)
            dismissed = try values.decodeIfPresent(String.self, forKey: .dismissed)
            notes = try values.decodeIfPresent(String.self, forKey: .notes)
            assets = try values.decodeIfPresent([Asset].self, forKey: .assets)
            autoInstall = try values.decodeIfPresent(Bool.self, forKey: .autoInstall) ?? false
        }
    }

    public struct Release: Equatable {
        public let version: String
        public let url: String
        /// The first line of the release notes; empty when there are none.
        public var notes: String = ""
        public var assets: [Asset] = []
        public init(version: String, url: String, notes: String = "", assets: [Asset] = []) { self.version = version; self.url = url; self.notes = notes; self.assets = assets }
        public func asset(_ name: String) -> Asset? { assets.first { $0.name == name } }
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("update-check.json") }

    static func saved(_ home: URL) -> SavedFile<Cache> {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        return SavedFile(file(home), "The settings for updates", decoder: decoder)
    }
    /// Why the settings for updates can't be read, for where they are shown; nil when they can be.
    public static func problem(home: URL = DataHome.url) -> String? { saved(home).problem }

    /// What is saved. While the file can't be read Mason looks for no update, because that may be switched off in it
    /// (docs/design/review-fixes.md §26).
    public static func load(home: URL = DataHome.url) -> Cache {
        do { return try saved(home).read() ?? Cache() } catch {
            var off = Cache(); off.enabled = false
            return off
        }
    }

    public static func save(_ cache: Cache, home: URL = DataHome.url) throws {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try saved(home).write(encoder.encode(cache))
    }

    private static func change(_ home: URL, _ edit: (inout Cache) -> Void) throws {
        var cache = try saved(home).toChange() ?? Cache()
        edit(&cache)
        try save(cache, home: home)
    }

    /// A version as three numbers. It accepts `x`, `x.y` and `x.y.z`, with or without a leading v, as every platform
    /// does: "v2.9.0" and "2.9" read as 2.9.0, "3" as 3.0.0. Anything else is nil.
    public static func parts(_ version: String) -> [Int]? {
        var text = version.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.hasPrefix("v") || text.hasPrefix("V") { text.removeFirst() }
        let pieces = text.split(separator: ".", omittingEmptySubsequences: false)
        guard (1...3).contains(pieces.count) else { return nil }
        var numbers: [Int] = []
        for piece in pieces {
            guard !piece.isEmpty, piece.count <= 9, piece.allSatisfy({ $0.isASCII && $0.isNumber }), let number = Int(piece) else { return nil }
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

    /// The release page of a version: the What's new link when GitHub's own is missing or points elsewhere.
    public static func page(_ version: String) -> String { releasesPage + "/tag/v" + clean(version) }

    /// Whether a check is due: switched on and not checked in the last 24 hours.
    public static func due(_ cache: Cache, now: Date = Date()) -> Bool {
        guard cache.enabled else { return false }
        guard let checked = cache.checkedAt else { return true }
        return now.timeIntervalSince(checked) >= interval || checked > now
    }

    /// The newer release the cache knows of, if any.
    public static func available(_ cache: Cache, current: String = MasonVersion.current) -> Release? {
        guard cache.enabled, let latest = cache.latest, isNewer(latest, than: current) else { return nil }
        let url = cache.url.flatMap { isOwnPage($0) ? $0 : nil } ?? page(latest)
        return Release(version: clean(latest), url: url, notes: cache.notes ?? "", assets: cache.assets ?? [])
    }

    /// The release the app's notice shows: a newer one that was not dismissed.
    public static func notice(_ cache: Cache, current: String = MasonVersion.current) -> Release? {
        guard let release = available(cache, current: current), cache.dismissed.map(clean) != release.version else { return nil }
        return release
    }

    public static func noticeText(_ release: Release) -> String { "Mason \(release.version) is available." }
    public static func cliLine(_ release: Release) -> String { "Mason \(release.version) is available: \(release.url)" }

    /// Hides the app notice for this version only.
    public static func dismiss(_ version: String, home: URL = DataHome.url) { try? change(home) { $0.dismissed = clean(version) } }
    public static func setEnabled(_ on: Bool, home: URL = DataHome.url) throws { try change(home) { $0.enabled = on } }
    public static func setAutoInstall(_ on: Bool, home: URL = DataHome.url) throws { try change(home) { $0.autoInstall = on } }

    /// True for a page of this project's releases on GitHub.
    static func isOwnPage(_ url: String) -> Bool {
        guard let parsed = URL(string: url), parsed.scheme == "https", parsed.host == "github.com" else { return false }
        return parsed.path.hasPrefix("/afj176/mason-agent/releases")
    }

    /// The first line of release notes worth showing: Markdown headings, bullets and emphasis taken off, at most 160 characters.
    public static func firstLine(_ body: String) -> String {
        for raw in body.split(whereSeparator: \.isNewline) {
            var line = raw.trimmingCharacters(in: .whitespaces)
            while let first = line.first, "#*-_>`".contains(first) { line.removeFirst(); line = line.trimmingCharacters(in: .whitespaces) }
            line = line.replacingOccurrences(of: "**", with: "").replacingOccurrences(of: "`", with: "")
            guard !line.isEmpty else { continue }
            // A heading that only repeats the release name says nothing.
            if line.lowercased().hasPrefix("mason agent "), parts(String(line.dropFirst(12)).split(separator: " ").first.map(String.init) ?? "") != nil { continue }
            return line.count > 160 ? String(line.prefix(159)) + "…" : line
        }
        return ""
    }

    /// An asset Mason may download: https from github.com under this release's own download path, a plain file name,
    /// a size within the cap and, when GitHub gives one, a well-formed SHA-256.
    public static func pinned(name: String, size: Int64, url: String, tag: String, digest: String?) -> Asset? {
        guard !name.isEmpty, !name.contains("/"), !name.contains(".."), size > 0, size <= sizeCap,
              let parsed = URL(string: url), parsed.scheme == "https", parsed.host == "github.com", parsed.query == nil,
              parsed.path == downloadPath + tag + "/" + name else { return nil }
        var sha: String?
        if let digest, digest.hasPrefix("sha256:") {
            let hex = String(digest.dropFirst(7)).lowercased()
            guard hex.count == 64, hex.allSatisfy({ $0.isHexDigit }) else { return nil }
            sha = hex
        }
        return Asset(name: name, size: size, url: url, sha256: sha)
    }

    /// Reads the tag, the release page, the notes and the files from the releases answer.
    public static func parse(_ data: Data) -> Release? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let tag = object["tag_name"] as? String, parts(tag) != nil else { return nil }
        if object["draft"] as? Bool == true || object["prerelease"] as? Bool == true { return nil }
        let given = object["html_url"] as? String
        let url = given.flatMap { isOwnPage($0) ? $0 : nil } ?? page(tag)
        let assets = (object["assets"] as? [[String: Any]] ?? []).compactMap { asset -> Asset? in
            guard let name = asset["name"] as? String, let link = asset["browser_download_url"] as? String else { return nil }
            return pinned(name: name, size: (asset["size"] as? NSNumber)?.int64Value ?? 0, url: link, tag: tag, digest: asset["digest"] as? String)
        }
        return Release(version: clean(tag), url: url, notes: firstLine(object["body"] as? String ?? ""), assets: assets)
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

    static func request(_ url: URL) -> URLRequest {
        var made = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 10)
        made.httpMethod = "GET"
        made.httpShouldHandleCookies = false
        made.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        made.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        return made
    }
    static var request: URLRequest { request(source) }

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
            cache.notes = release.notes
            cache.assets = release.assets
            answered = true
        }
        try? save(cache, home: home)
        return (cache, answered)
    }

    public static let help = "/update          Check for a newer Mason release now\n/update install  Download, verify and install it\n/update on       Check once a day (the default)\n/update off      Never check"

    /// The /update command, shared by the command line and the app: check now, install, or switch checks on or off.
    /// `install` downloads, verifies and installs the release for the program at `executable` (the command line's own
    /// path); `progress` hears each step.
    public static func command(_ rest: String, home: URL = DataHome.url, current: String = MasonVersion.current, fetch: Fetch = network,
                               executable: URL? = nil, progress: @escaping @Sendable (String) -> Void = { _ in }) async -> String {
        let word = rest.trimmingCharacters(in: .whitespaces).lowercased()
        if ["", "install"].contains(word), let unread = problem(home: home) { return unread }
        switch word {
        case "on", "off":
            do { try setEnabled(word == "on", home: home) } catch { return (error as? MasonError)?.description ?? error.localizedDescription }
            return word == "on" ? "Update checks are on. " + settingNote : "Update checks are off. Mason does not ask GitHub for the latest release."
        case "":
            guard load(home: home).enabled else { return "Update checks are off. /update on switches them back on." }
            let result = await check(home: home, now: Date(), force: true, fetch: fetch)
            guard result.answered else { return "Mason could not reach GitHub to check for updates." }
            if let release = available(result.cache, current: current) { return cliLine(release) }
            return "Mason \(current) is the latest release."
        case "install":
            // Installing is something the user asked for, so it checks even when daily checks are off.
            var cache = load(home: home)
            let wasOff = !cache.enabled
            if wasOff { cache.enabled = true; try? save(cache, home: home) }
            let result = await check(home: home, now: Date(), force: true, fetch: fetch)
            if wasOff { try? setEnabled(false, home: home) }
            guard result.answered else { return "Mason could not reach GitHub to check for updates." }
            var enabled = result.cache; enabled.enabled = true
            guard let release = available(enabled, current: current) else { return "Mason \(current) is the latest release." }
            do {
                let prepared = try await AppUpdate.prepare(release, home: home, app: executable.flatMap(AppUpdate.enclosingApp), fetch: AppUpdate.network) { done, total in
                    progress(AppUpdate.downloadingTitle(release.version) + " · " + AppUpdate.progressText(done, total))
                }
                progress(AppUpdate.verifiedLine(release.version))
                return try AppUpdate.installNow(prepared, waitFor: nil, relaunch: false)
            } catch is CancellationError {
                return "Cancelled. Mason \(current) is unchanged."
            } catch {
                return AppUpdate.failedTitle + ": " + AppUpdate.reason(error)
            }
        default:
            return help
        }
    }
}
