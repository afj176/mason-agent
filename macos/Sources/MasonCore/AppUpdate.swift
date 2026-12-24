import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// The update card's states, the same on every platform (updates-models.md, A).
public enum UpdateCardState: Equatable {
    case hidden
    case available(UpdateCheck.Release)
    case downloading(version: String, done: Int64, total: Int64)
    case ready(version: String)
    case failed(version: String, reason: String)
}

/// Downloads, verifies and installs a Mason release on macOS. The zip replaces the app in place when the folder it is in
/// can be written to, and Mason reopens with `open -n`; otherwise the installer package opens in Installer.app. Files
/// come only from this project's release download path on github.com (or GitHub's storage host it redirects to), are
/// size-capped, and must match GitHub's SHA-256 digest and SHA256SUMS.txt when the release has one.
public enum AppUpdate {
    // MARK: words

    public static func availableTitle(_ version: String) -> String { "Mason \(version) is out" }
    public static func downloadingTitle(_ version: String) -> String { "Downloading \(version)" }
    public static func progressText(_ done: Int64, _ total: Int64) -> String { "\(megabytes(done)) of \(megabytes(total)) MB" }
    public static let readyTitle = "Ready to install"
    public static let readyBody = "Verified. Mason restarts and reopens this session."
    public static func quittingBody(_ version: String) -> String { "Verified. Mason \(version) installs when you quit." }
    public static let failedTitle = "Couldn't update"
    public static let update = "Update", whatsNew = "What's new", later = "Later", cancel = "Cancel"
    public static let restartNow = "Restart now", restartAfterRun = "Restart when this run ends", whenIQuit = "When I quit"
    public static let tryAgain = "Try again", downloadPage = "Download page"
    public static func verifiedLine(_ version: String) -> String { "Verified Mason \(version)." }

    static func megabytes(_ bytes: Int64) -> Int { Int((Double(max(0, bytes)) / 1_000_000).rounded()) }

    /// An error in plain words for the Failed card.
    public static func reason(_ error: Error) -> String {
        if let mason = error as? MasonError { return mason.description }
        if (error as NSError).domain == NSURLErrorDomain { return "Mason could not reach GitHub. Check the connection and try again." }
        return error.localizedDescription
    }

    // MARK: files

    public static func zipName(_ version: String) -> String { "MasonAgent-\(version)-macos.zip" }
    public static func packageName(_ version: String) -> String { "MasonAgent-\(version)-macos.pkg" }
    public static let sumsName = "SHA256SUMS.txt"
    public static let allowedHosts = ["github.com", "githubusercontent.com"]

    /// Where downloads wait to be installed, and where a replaced app is kept until the next start.
    public static func folder(_ home: URL) -> URL { home.appendingPathComponent("updates") }

    /// `SHA256SUMS.txt` read as file name → lower-case SHA-256. Lines are `<hex>  <name>` (or `<hex> *<name>`).
    public static func sums(_ text: String) -> [String: String] {
        var found: [String: String] = [:]
        for line in text.split(whereSeparator: \.isNewline) {
            let parts = line.split(separator: " ", maxSplits: 1, omittingEmptySubsequences: true)
            guard parts.count == 2 else { continue }
            let hex = parts[0].lowercased()
            var name = parts[1].trimmingCharacters(in: .whitespaces)
            if name.hasPrefix("*") { name.removeFirst() }
            guard hex.count == 64, hex.allSatisfy({ $0.isHexDigit }), !name.isEmpty else { continue }
            found[name] = hex
        }
        return found
    }

    /// Checks a downloaded file's SHA-256 against what GitHub and SHA256SUMS.txt publish. At least one must be published.
    public static func verify(_ asset: UpdateCheck.Asset, sha256 actual: String, sums: [String: String]?) throws {
        let listed = sums?[asset.name]
        if sums != nil, listed == nil { throw MasonError("The release's list of files doesn't include \(asset.name), so it was not installed.") }
        guard asset.sha256 != nil || listed != nil else { throw MasonError("This release gives no way to check \(asset.name), so it was not installed.") }
        for expected in [asset.sha256, listed].compactMap({ $0 }) where expected.lowercased() != actual.lowercased() {
            throw MasonError("The download didn't match the published file, so it was discarded.")
        }
    }

    /// Streams a file to disk and returns its SHA-256: (from, to, expected bytes, progress).
    public typealias Download = @Sendable (URL, URL, Int64, @escaping (Int64, Int64) -> Void) async throws -> String
    public static let network: Download = { url, file, bytes, progress in
        try await Downloader(allowedHosts: allowedHosts).download(url, to: file, expectedBytes: bytes, progress: progress)
    }

    // MARK: where and how

    /// How an update is put in place.
    public enum Method: String, Codable { case replaceApp, openPackage }

    /// The `.app` a program runs from: the app itself, or the mason tool inside it (through a /usr/local/bin link).
    public static func enclosingApp(_ executable: URL) -> URL? {
        var url = executable.resolvingSymlinksInPath()
        while url.pathComponents.count > 1 {
            if url.pathExtension == "app" {
                return FileManager.default.fileExists(atPath: url.appendingPathComponent("Contents/Info.plist").path) ? url : nil
            }
            url.deleteLastPathComponent()
        }
        return nil
    }

    /// Replace in place when the app and the folder it is in can be written to; otherwise the installer package.
    public static func method(app: URL?) -> Method {
        guard let app else { return .openPackage }
        let files = FileManager.default
        return files.isWritableFile(atPath: app.deletingLastPathComponent().path) && files.isWritableFile(atPath: app.path) ? .replaceApp : .openPackage
    }

    /// The version an app bundle says it is.
    public static func bundleVersion(_ app: URL) -> String? {
        guard let data = try? Data(contentsOf: app.appendingPathComponent("Contents/Info.plist")),
              let plist = try? PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any] else { return nil }
        return plist["CFBundleShortVersionString"] as? String
    }

    /// A verified download, ready to install.
    public struct Prepared: Equatable {
        public let version: String
        public let method: Method
        /// The unpacked app (replaceApp) or the installer package (openPackage).
        public let file: URL
        /// The app to replace; nil for the package.
        public let app: URL?
    }

    /// The verified update that waits to be put in place, by Restart now or as Mason quits when the user chose that.
    public struct Waiting: Equatable {
        public private(set) var update: Prepared?
        public private(set) var whenQuitting = false
        public init() {}

        public mutating func ready(_ prepared: Prepared) { update = prepared; whenQuitting = false }
        public mutating func chooseQuitting() { whenQuitting = update != nil }

        /// The update to put in place now. Nothing waits after that: a second copy of the swap would take away the app
        /// the first one just put there.
        public mutating func take(quitting: Bool) -> Prepared? {
            guard !quitting || whenQuitting else { return nil }
            defer { update = nil; whenQuitting = false }
            return update
        }
    }

    /// Whether a file downloaded earlier is still the one the release publishes: it is checked like a new download.
    static func verified(_ file: URL, _ asset: UpdateCheck.Asset, sums: [String: String]?) -> Bool {
        guard let handle = try? FileHandle(forReadingFrom: file) else { return false }
        defer { try? handle.close() }
        var hash = Sha256()
        while let piece = try? handle.read(upToCount: 1 << 20), !piece.isEmpty { hash.update(piece) }
        return (try? verify(asset, sha256: hash.hex(), sums: sums)) != nil
    }

    /// Downloads the release file this Mac needs, or takes the one it already has, checks it, and for the zip unpacks it
    /// and checks the app inside says the right version. Nothing is installed yet.
    public static func prepare(_ release: UpdateCheck.Release, home: URL, app: URL?, fetch: Download = network,
                               progress: @escaping (Int64, Int64) -> Void) async throws -> Prepared {
        var method = method(app: app)
        if method == .replaceApp, release.asset(zipName(release.version)) == nil { method = .openPackage }
        let name = method == .replaceApp ? zipName(release.version) : packageName(release.version)
        guard let asset = release.asset(name) else { throw MasonError("Release \(release.version) has no \(name) to download.") }
        let sumsAsset = release.asset(sumsName)
        guard asset.sha256 != nil || sumsAsset != nil else { throw MasonError("This release gives no way to check \(asset.name), so it was not installed.") }
        let target = folder(home).appendingPathComponent(release.version)
        let files = FileManager.default
        try files.createDirectory(at: target, withIntermediateDirectories: true)

        let partial = target.appendingPathComponent(asset.name + ".partial"), final = target.appendingPathComponent(asset.name)
        let sumsFile = target.appendingPathComponent(sumsName)
        func listed() -> [String: String]? { sumsAsset == nil ? nil : sums((try? String(contentsOf: sumsFile, encoding: .utf8)) ?? "") }
        if !verified(final, asset, sums: listed()) {
            if let sumsAsset, let url = URL(string: sumsAsset.url) {
                guard sumsAsset.size <= 64 * 1024 else { throw MasonError("The release's list of files is larger than expected, so nothing was installed.") }
                _ = try await fetch(url, sumsFile, sumsAsset.size) { _, _ in }
            }
            guard let url = URL(string: asset.url) else { throw MasonError("The download address of \(asset.name) is not valid.") }
            try? files.removeItem(at: partial)
            let digest: String
            do { digest = try await fetch(url, partial, asset.size, progress) } catch { try? files.removeItem(at: partial); throw error }
            do { try verify(asset, sha256: digest, sums: listed()) } catch { try? files.removeItem(at: partial); throw error }
            try? files.removeItem(at: final)
            try files.moveItem(at: partial, to: final)
        }

        guard method == .replaceApp, let app else { return Prepared(version: release.version, method: .openPackage, file: final, app: nil) }
        let unpacked = target.appendingPathComponent("unpacked")
        try? files.removeItem(at: unpacked)
        try files.createDirectory(at: unpacked, withIntermediateDirectories: true)
        try run("/usr/bin/ditto", ["-x", "-k", final.path, unpacked.path], failure: "The downloaded zip could not be unpacked.")
        guard let bundle = (try? files.contentsOfDirectory(at: unpacked, includingPropertiesForKeys: nil))?.first(where: { $0.pathExtension == "app" }) else {
            throw MasonError("The downloaded zip has no app in it.")
        }
        let says = bundleVersion(bundle) ?? "unknown"
        guard says == release.version else { throw MasonError("The downloaded app says it is version \(says), not \(release.version), so it was not installed.") }
        return Prepared(version: release.version, method: .replaceApp, file: bundle, app: app)
    }

    // MARK: installing

    /// The shell that swaps the app: it waits for the given process to end (a minute at most), moves the running app
    /// into the updates folder, moves the new one into its place (putting the old one back if that fails), and reopens
    /// it with `open -n` when asked. Arguments: process id (or empty), new app, app, relaunch (1 or 0), keep folder.
    public static let swapScript = "PATH=/usr/bin:/bin; pid=\"$1\"; new=\"$2\"; app=\"$3\"; relaunch=\"$4\"; keep=\"$5\"; trap '' HUP; if [ -n \"$pid\" ]; then n=0; while kill -0 \"$pid\" 2>/dev/null && [ $n -lt 300 ]; do sleep 0.2; n=$((n+1)); done; fi; mkdir -p \"$keep\" || exit 1; name=$(basename \"$app\"); status=1; if mv \"$app\" \"$keep/$name\"; then if mv \"$new\" \"$app\"; then status=0; else mv \"$keep/$name\" \"$app\"; fi; fi; if [ \"$relaunch\" = 1 ]; then open -n \"$app\"; fi; exit $status"

    /// Puts a prepared update in place. With `waitFor` (the app's own process id) the swap waits in the background for
    /// the app to quit and reopens it when `relaunch` is set; without it (the command line) the swap happens now.
    /// Returns what to tell the user.
    @discardableResult
    public static func installNow(_ prepared: Prepared, waitFor pid: Int32?, relaunch: Bool, home: URL = DataHome.url) throws -> String {
        switch prepared.method {
        case .openPackage:
            try run("/usr/bin/open", [prepared.file.path], failure: "The installer for Mason \(prepared.version) did not open.")
            return "Opened the installer for Mason \(prepared.version). Follow it, then start mason again."
        case .replaceApp:
            guard let app = prepared.app else { throw MasonError("There is no app to replace.") }
            let keep = folder(home).appendingPathComponent("replaced-" + String(Int(Date().timeIntervalSince1970)))
            let process = Process()
            process.executableURL = URL(fileURLWithPath: "/bin/sh")
            process.arguments = ["-c", swapScript, "mason-update", pid.map(String.init) ?? "", prepared.file.path, app.path, relaunch ? "1" : "0", keep.path]
            process.standardInput = FileHandle.nullDevice; process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
            do { try process.run() } catch { throw MasonError("The update could not start: \(error.localizedDescription)") }
            guard pid == nil else { return "Mason \(prepared.version) installs when Mason quits." }
            process.waitUntilExit()
            guard process.terminationStatus == 0 else { throw MasonError("\(app.lastPathComponent) could not be replaced. Your copy of Mason is unchanged.") }
            return "Installed Mason \(prepared.version). Start mason again to use it; if Mason Agent is open, quit and reopen it."
        }
    }

    /// Removes what earlier updates left in the updates folder: replaced apps and downloads of versions not newer than
    /// this one. Only that folder is touched.
    public static func prune(home: URL = DataHome.url, current: String = MasonVersion.current) {
        let root = folder(home), files = FileManager.default
        for item in (try? files.contentsOfDirectory(at: root, includingPropertiesForKeys: nil)) ?? [] {
            let name = item.lastPathComponent
            if name.hasPrefix("replaced-") || (UpdateCheck.parts(name) != nil && !UpdateCheck.isNewer(name, than: current)) { try? files.removeItem(at: item) }
        }
    }

    static func run(_ program: String, _ arguments: [String], failure: String) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: program)
        process.arguments = arguments
        process.standardInput = FileHandle.nullDevice; process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { throw MasonError(failure) }
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw MasonError(failure) }
    }

    // MARK: reopening the session

    static func reopenFile(_ home: URL) -> URL { folder(home).appendingPathComponent("reopen-session") }

    /// Remembers the session to open again after a restart for an update.
    public static func rememberSession(_ id: UUID?, home: URL = DataHome.url) {
        guard let id else { return }
        try? FileManager.default.createDirectory(at: folder(home), withIntermediateDirectories: true)
        try? Data(id.uuidString.utf8).write(to: reopenFile(home), options: .atomic)
    }

    /// The session a restart for an update left to reopen, read once.
    public static func sessionToReopen(home: URL = DataHome.url) -> UUID? {
        let file = reopenFile(home)
        defer { try? FileManager.default.removeItem(at: file) }
        guard let data = try? Data(contentsOf: file), data.count < 100 else { return nil }
        return UUID(uuidString: String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines))
    }
}
