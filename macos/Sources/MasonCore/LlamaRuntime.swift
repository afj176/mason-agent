import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Finds, checks and installs llama.cpp's server, which runs GGUF models.
public enum LlamaRuntime {
    public static var managedFolder: URL { DataHome.url.appendingPathComponent("runtimes/llama.cpp") }
    /// Where Mason's llama.cpp builds come from: upstream llama.cpp plus the TQ1_S weight type (ternary models),
    /// released with the same tags and file names as ggml-org/llama.cpp, until upstream has TQ1_S.
    public static let repository = "afj176/llama.cpp"
    /// Where the build comes from, as the app and the command line say it.
    public static let source = "github.com/\(repository), which is llama.cpp with support for more ternary models"
    public static let releasesPage = URL(string: "https://github.com/\(repository)/releases")!
    /// The releases API for `repository`.
    static let releasesAPI = URL(string: "https://api.github.com/repos/\(repository)/releases")!
    /// The only download link Mason accepts for a release file.
    static func downloadLink(tag: String, name: String) -> String { "https://github.com/\(repository)/releases/download/\(tag)/\(name)" }
    /// Written into the top folder of each build Mason installs, holding `repository`. A managed build without it came
    /// from ggml-org (an earlier Mason) and can't read every weight type, so it counts as out of date whatever its number.
    public static let sourceFile = "mason-source.txt"

    /// True when a build's top folder holds `sourceFile` naming `repository`.
    static func marked(_ top: URL) -> Bool {
        let marker = top.appendingPathComponent(sourceFile)
        guard let size = (try? FileManager.default.attributesOfItem(atPath: marker.path))?[.size] as? NSNumber, size.int64Value < 256,
              let data = try? Data(contentsOf: marker) else { return false }
        return String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines) == repository
    }

    /// True only for a managed build that Mason installed from `repository`: its top folder under the runtimes folder
    /// holds `sourceFile` with that repository in it.
    public static func fromReleaseRepository(_ server: String, in folder: URL = managedFolder) -> Bool {
        let managed = folder.standardizedFileURL.pathComponents, parts = URL(fileURLWithPath: server).standardizedFileURL.pathComponents
        guard parts.count > managed.count, Array(parts.prefix(managed.count)) == managed else { return false }
        return marked(folder.appendingPathComponent(parts[managed.count]))
    }

    /// The build number in a tag or folder name: "b7240" and "b7240-2" read as 7240. nil for anything else.
    public static func buildNumber(_ tag: String) -> Int? {
        guard let match = tag.range(of: #"^b\d{1,9}(?=$|-)"#, options: .regularExpression) else { return nil }
        return Int(tag[match].dropFirst())
    }

    /// True when the server is one Mason installed, under its runtimes folder.
    public static func isManaged(_ path: String) -> Bool {
        let managed = managedFolder.standardizedFileURL.pathComponents, parts = URL(fileURLWithPath: path).standardizedFileURL.pathComponents
        return parts.count > managed.count && Array(parts.prefix(managed.count)) == managed
    }

    /// The llama.cpp build of a runtime, such as "b12716": the release folder Mason installed it in, else what it reports.
    public static func build(at path: String) -> String? {
        let managed = managedFolder.standardizedFileURL.pathComponents, parts = URL(fileURLWithPath: path).standardizedFileURL.pathComponents
        if parts.count > managed.count, Array(parts.prefix(managed.count)) == managed {
            return buildNumber(parts[managed.count]).map { "b\($0)" } ?? parts[managed.count]
        }
        let process = Process(), pipe = Pipe()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = ["--version"]
        process.standardOutput = pipe; process.standardError = pipe; process.standardInput = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return nil }
        let deadline = Date().addingTimeInterval(5)
        while process.isRunning, Date() < deadline { usleep(50_000) }
        if process.isRunning { process.terminate(); return nil }
        let text = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        guard let range = text.range(of: #"version: \d+"#, options: .regularExpression) else { return nil }
        return "b" + text[range].dropFirst(9)
    }

    /// The llama-server programs Mason installed: the builds from `repository` first, then any others (from ggml-org,
    /// installed by an earlier Mason), each group newest build first. Builds are compared as numbers, so b10000 comes
    /// before b9999; a folder without a build number comes last in its group.
    public static func managedServers(in folder: URL = managedFolder) -> [String] {
        let builds = ((try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? [])
            .filter { !$0.lastPathComponent.hasPrefix(".") }
            .map { (folder: $0, marked: marked($0), number: buildNumber($0.lastPathComponent) ?? -1) }
            .sorted { left, right in
                if left.marked != right.marked { return left.marked }
                return left.number != right.number ? left.number > right.number : left.folder.lastPathComponent > right.folder.lastPathComponent
            }
        return builds.compactMap { server(in: $0.folder) }
    }

    /// The llama-server inside an unpacked release. Release archives have changed their inner layout over time, so
    /// the program is looked for by name.
    public static func server(in folder: URL) -> String? {
        guard let walker = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: nil) else { return nil }
        for case let file as URL in walker where file.lastPathComponent == "llama-server" && FileManager.default.isExecutableFile(atPath: file.path) { return file.path }
        return nil
    }

    /// The llama-server Mason uses: the one chosen in settings (`/models runtime PATH`, or Choose in the app), else the
    /// first of `managedServers` (the newest build from `repository`, then any other), else one on this computer.
    public static func find(chosen: String? = Preferences.load().llamaServer) -> String? {
        if let chosen, FileManager.default.isExecutableFile(atPath: chosen) { return chosen }
        var candidates = ["/opt/homebrew/bin/llama-server", "/usr/local/bin/llama-server", "/usr/bin/llama-server"]
        candidates += (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map { $0 + "/llama-server" }
        return (managedServers() + candidates).first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    /// Settings: use this llama-server rather than Mason's own; nil goes back to Mason's.
    public static func choose(_ path: String?) throws {
        var preferences = Preferences.load()
        if let path {
            let expanded = (path as NSString).expandingTildeInPath
            guard FileManager.default.isExecutableFile(atPath: expanded) else { throw MasonError("\(expanded) is not a program.") }
            preferences.llamaServer = expanded
        } else {
            preferences.llamaServer = nil
        }
        preferences.save()
    }

    /// The release asset name suffix for this computer, as published by ggml-org (the fork keeps the same names).
    public static var assetSuffix: String {
        #if os(macOS)
        #if arch(arm64)
        return "bin-macos-arm64.tar.gz"
        #else
        return "bin-macos-x64.tar.gz"
        #endif
        #elseif arch(arm64)
        return "bin-ubuntu-arm64.tar.gz"
        #else
        return "bin-ubuntu-x64.tar.gz"
        #endif
    }

    /// What the build for this computer runs on, as the Models page names it.
    public static var backend: String {
        #if os(macOS) && arch(arm64)
        return "Metal"
        #else
        return "CPU"
        #endif
    }

    public struct Release: Codable, Equatable {
        public let tag: String
        public let asset: String
        public let url: URL
        public let size: Int64
        public let sha256: String?
        public var build: Int? { LlamaRuntime.buildNumber(tag) }
        /// The release's page on GitHub.
        public var page: URL { LlamaRuntime.releasesPage.appendingPathComponent("tag").appendingPathComponent(tag) }
        public init(tag: String, asset: String, url: URL, size: Int64, sha256: String?) { self.tag = tag; self.asset = asset; self.url = url; self.size = size; self.sha256 = sha256 }
    }

    /// A directly published build, or the exact nightly named by a stable release.
    private static func buildRelease(_ release: [String: Any], suffix: String, pinnedTag: String? = nil) -> Release? {
        guard let tag = release["tag_name"] as? String, tag.range(of: #"^b[0-9]{1,9}\z"#, options: .regularExpression) != nil,
              release["draft"] as? Bool != true,
              pinnedTag.map({ tag == $0 }) ?? (release["prerelease"] as? Bool != true) else { return nil }
        let name = "llama-\(tag)-\(suffix)"
        guard let asset = verifiedAsset(in: release, tag: tag, name: name) else { return nil }
        return Release(tag: tag, asset: name, url: asset.url, size: asset.size, sha256: asset.sha)
    }

    private static func verifiedAsset(in release: [String: Any], tag: String, name: String) -> (url: URL, size: Int64, sha: String)? {
        let link = downloadLink(tag: tag, name: name)
        guard let assets = release["assets"] as? [[String: Any]],
              let asset = assets.first(where: { $0["name"] as? String == name && $0["browser_download_url"] as? String == link }),
              let url = URL(string: link), let size = asset["size"] as? Int64, size > 0,
              let digest = asset["digest"] as? String, digest.hasPrefix("sha256:") else { return nil }
        let hex = digest.dropFirst(7)
        guard hex.count == 64, hex.allSatisfy({ $0.isASCII && $0.isHexDigit }) else { return nil }
        return (url, size, hex.lowercased())
    }

    /// Older releases published their binaries directly under stable b-number tags.
    public static func releases(from data: Data, suffix: String = assetSuffix) -> [Release] {
        guard let list = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else { return [] }
        return list.compactMap { buildRelease($0, suffix: suffix) }.sorted { ($0.build ?? 0) > ($1.build ?? 0) }
    }

    public static func latest(fetch: UpdateCheck.Fetch? = nil) async throws -> Release {
        try await latest(suffix: assetSuffix, fetch: fetch ?? { try await Net.data($0) })
    }

    /// The latest stable release: a b-number build published directly (as `repository` does), or a stable v-tag whose
    /// nightly-tag.txt names the build. Only that numbered build can bypass the prerelease filter.
    static func latest(suffix: String, fetch: UpdateCheck.Fetch) async throws -> Release {
        func get(_ url: URL) async throws -> Data {
            var request = URLRequest(url: url, timeoutInterval: 15)
            request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
            if url.host == "api.github.com" { request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept") }
            return try await fetch(request)
        }
        let api = releasesAPI
        let data = try await get(api.appendingPathComponent("latest"))
        guard let stable = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              stable["draft"] as? Bool != true, stable["prerelease"] as? Bool != true,
              let version = stable["tag_name"] as? String else { throw MasonError("GitHub did not return a stable llama.cpp release.") }
        if let direct = buildRelease(stable, suffix: suffix) { return direct }
        guard version.range(of: #"^v[0-9]+\.[0-9]+\.[0-9]+\z"#, options: .regularExpression) != nil,
              let pointer = verifiedAsset(in: stable, tag: version, name: "nightly-tag.txt"), pointer.size <= 32 else {
            throw MasonError("The stable llama.cpp release has no verified build reference for this computer (\(suffix)).")
        }
        let bytes = try await get(pointer.url)
        var hash = Sha256()
        hash.update(bytes)
        let tag = String(decoding: bytes, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
        guard bytes.count == pointer.size, hash.hex() == pointer.sha,
              tag.range(of: #"^b[0-9]{1,9}\z"#, options: .regularExpression) != nil else {
            throw MasonError("Could not verify the llama.cpp build reference for \(version).")
        }
        let metadata = try await get(api.appendingPathComponent("tags").appendingPathComponent(tag))
        guard let build = try JSONSerialization.jsonObject(with: metadata) as? [String: Any],
              let result = buildRelease(build, suffix: suffix, pinnedTag: tag) else {
            throw MasonError("llama.cpp \(version) points to \(tag), but it has no verified \(suffix) download.")
        }
        return result
    }

    /// A folder name for a release that is not in use: the tag, or the tag with -2, -3… when a build is already there.
    /// A build already installed is never deleted, so a model it is serving keeps running.
    public static func freshFolder(for tag: String, in folder: URL = managedFolder) -> URL {
        var target = folder.appendingPathComponent(tag), count = 2
        while FileManager.default.fileExists(atPath: target.path) { target = folder.appendingPathComponent("\(tag)-\(count)"); count += 1 }
        return target
    }

    /// The build to reuse instead of installing `release`: the newest one Mason installed from `repository`, including a
    /// newer one if the stable channel has moved back. A build from another repository never counts, whatever its number.
    public static func installed(for release: Release, in folder: URL = managedFolder) -> String? {
        guard let wanted = release.build, let path = managedServers(in: folder).first(where: { fromReleaseRepository($0, in: folder) }) else { return nil }
        let depth = folder.standardizedFileURL.pathComponents.count
        let parts = URL(fileURLWithPath: path).standardizedFileURL.pathComponents
        guard parts.count > depth, let current = buildNumber(parts[depth]), current >= wanted else { return nil }
        return path
    }

    /// Downloads the release, checks its SHA-256 when GitHub publishes one, unpacks it into a fresh folder marked with
    /// `sourceFile` and returns the llama-server path. Older builds stay where they are.
    public static func install(_ release: Release, progress: @escaping (String) -> Void) async throws -> String {
        try await install(release, in: managedFolder, allowLoopbackHTTP: false, progress: progress)
    }

    /// `folder` and `allowLoopbackHTTP` are for tests, which serve the archive from 127.0.0.1.
    static func install(_ release: Release, in folder: URL, allowLoopbackHTTP: Bool, progress: @escaping (String) -> Void) async throws -> String {
        if let path = installed(for: release, in: folder) { return path }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let staging = folder.appendingPathComponent(".\(release.tag).partial-" + UUID().uuidString.prefix(8).lowercased())
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: staging) }
        let archive = staging.appendingPathComponent(release.asset)
        let downloader = Downloader(allowedHosts: ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"], allowLoopbackHTTP: allowLoopbackHTTP)
        let digest = try await downloader.download(release.url, to: archive, expectedBytes: release.size) { done, total in
            progress("Downloading \(release.asset) · \(ByteText.size(done)) of \(ByteText.size(total))")
        }
        if let expected = release.sha256, expected.lowercased() != digest { throw MasonError("\(release.asset) didn't match the published file, so it was discarded.") }
        let unpacked = staging.appendingPathComponent("build")
        try FileManager.default.createDirectory(at: unpacked, withIntermediateDirectories: true)
        progress("Unpacking \(release.asset)")
        let unzip = Process()
        unzip.executableURL = URL(fileURLWithPath: "/usr/bin/tar")
        unzip.arguments = ["-xzf", archive.path, "-C", unpacked.path]
        try unzip.run(); unzip.waitUntilExit()
        guard unzip.terminationStatus == 0, server(in: unpacked) != nil else { throw MasonError("The llama.cpp release did not unpack to a usable llama-server.") }
        // Says where the build came from before it is put in place, so a build without it came from elsewhere.
        try Data(repository.utf8).write(to: unpacked.appendingPathComponent(sourceFile))
        if let path = installed(for: release, in: folder) { return path }
        let target = freshFolder(for: release.tag, in: folder)
        try FileManager.default.moveItem(at: unpacked, to: target)
        guard let installed = server(in: target) else { throw MasonError("The llama.cpp release did not unpack to a usable llama-server.") }
        return installed
    }

    // MARK: which models a build can load

    /// The llama.cpp library a llama-server uses: libllama beside it or in ../lib (Homebrew), else the program itself
    /// when it was built with the library inside.
    public static func libraryFile(for server: String) -> URL {
        let program = URL(fileURLWithPath: server).resolvingSymlinksInPath()
        let folders = [program.deletingLastPathComponent(), program.deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("lib")]
        for folder in folders {
            let names = ((try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []).sorted()
            if let name = names.first(where: { $0.hasPrefix("libllama") && ($0.hasSuffix(".dylib") || $0.contains(".so")) }) {
                return folder.appendingPathComponent(name).resolvingSymlinksInPath()
            }
        }
        return program
    }

    private static let scanLock = NSLock()
    private static var scans: [String: (stamp: Date, names: LibraryNames?)] = [:]

    /// The architecture names the server's library knows, read from its bytes; nil when the library cannot be read or
    /// does not look like llama.cpp, and then nothing is blocked. Cached until the file changes.
    public static func architectures(for server: String) -> LibraryNames? {
        let library = libraryFile(for: server)
        let stamp = ((try? FileManager.default.attributesOfItem(atPath: library.path))?[.modificationDate] as? Date) ?? .distantPast
        scanLock.lock()
        if let hit = scans[library.path], hit.stamp == stamp { scanLock.unlock(); return hit.names }
        scanLock.unlock()
        var names: LibraryNames?
        if let size = (try? FileManager.default.attributesOfItem(atPath: library.path))?[.size] as? NSNumber, size.int64Value <= 512 * 1_048_576,
           let bytes = try? Data(contentsOf: library, options: .mappedIfSafe) {
            let read = LibraryNames(bytes)
            names = read.valid ? read : nil
        }
        scanLock.lock(); scans[library.path] = (stamp, names); scanLock.unlock()
        return names
    }
}

/// The model architecture names compiled into a llama.cpp library. Short names may be compiled into code as 8-byte
/// immediates, so a name longer than 8 characters also matches as its first 8 bytes followed closely by the rest, as
/// Windows' LibraryNames does.
public final class LibraryNames: @unchecked Sendable {
    let bytes: Data
    private var known: [String: Bool] = [:]
    private let lock = NSLock()

    public init(_ bytes: Data) { self.bytes = bytes }

    /// A real llama.cpp library names at least these two.
    public var valid: Bool { contains("llama") && contains("qwen2") }

    public func contains(_ name: String) -> Bool {
        guard !name.isEmpty, name.count <= 64, name.allSatisfy(\.isASCII) else { return false }
        lock.lock(); defer { lock.unlock() }
        if let hit = known[name] { return hit }
        let wanted = Data(name.utf8)
        var found = bytes.range(of: wanted) != nil
        if !found, wanted.count > 8 {
            let head = wanted.prefix(8), rest = Data(wanted.dropFirst(8))
            var from = bytes.startIndex
            while !found, let at = bytes.range(of: head, in: from..<bytes.endIndex) {
                let start = at.upperBound, end = min(bytes.endIndex, start + 24)
                if start < end, bytes.range(of: rest, in: start..<end) != nil { found = true }
                from = at.lowerBound + 1
            }
        }
        known[name] = found
        return found
    }
}

/// Whether a model can be picked and loaded with the llama.cpp Mason would use (updates-models.md, C).
public enum ModelPickState: Equatable {
    case selectable
    /// Mason's own llama.cpp is too old for this model; "Update and load" fixes it.
    case needsRuntime(String)
    /// The user's own llama-server is too old; only its release page can help.
    case ownRuntimeTooOld(String)

    public var isSelectable: Bool { self == .selectable }
    /// The row's second line when it cannot be picked.
    public var text: String? {
        switch self {
        case .selectable: return nil
        case .needsRuntime(let text), .ownRuntimeTooOld(let text): return text
        }
    }
}

/// A load refused or failed because the llama.cpp build does not know the model's architecture, or one of its weight
/// types. Either way the next step is the same: update a managed build, else the release page.
public struct RuntimeTooOld: Error, LocalizedError, CustomStringConvertible {
    /// The architecture the build does not know; empty when it was a weight type.
    public let architecture: String
    /// The GGML type number the build could not read (150 is TQ1_S); nil when it was the architecture.
    public let weightType: Int?
    /// True when the runtime is Mason's own, so updating it is offered.
    public let managed: Bool
    public init(architecture: String, managed: Bool) { self.architecture = architecture; self.weightType = nil; self.managed = managed }
    public init(weightType: Int, managed: Bool) { self.architecture = ""; self.weightType = weightType; self.managed = managed }
    public var description: String { weightType == nil ? RuntimeGate.cannotRun(architecture) : RuntimeGate.cannotReadWeights }
    public var errorDescription: String? { description }
}

/// Reads a model's architecture and checks it against the llama.cpp build before any load.
public enum RuntimeGate {
    public static let updateAndLoad = "Update and load"
    public static let releasePage = "Release page"
    public static func needsNewer(build: String?) -> String { "Needs a newer llama.cpp · you have \(build ?? "an older build")" }
    public static func needsNewerThanOwn(folder: String) -> String { "Needs a newer llama.cpp than the one at \(folder)" }
    public static func cannotRun(_ architecture: String) -> String { "This llama.cpp can't run \(architecture) models yet. Update llama.cpp and try again." }
    public static let cannotReadWeights = "This llama.cpp can't read this model's weight type yet. Update llama.cpp and try again."

    /// The decision, from what was read.
    public static func state(architecture: String?, runtime: String?, names: LibraryNames?, build: String?) -> ModelPickState {
        guard let architecture, !architecture.isEmpty, let runtime, let names, !names.contains(architecture) else { return .selectable }
        if LlamaRuntime.isManaged(runtime) { return .needsRuntime(needsNewer(build: build)) }
        return .ownRuntimeTooOld(needsNewerThanOwn(folder: URL(fileURLWithPath: runtime).deletingLastPathComponent().path))
    }

    /// Whether `runtime` can load `model`. Transformers folders and files whose architecture cannot be read are not
    /// blocked; nor is anything when the library cannot be read.
    public static func check(_ model: LocalModel, runtime: String?) -> ModelPickState {
        guard !model.transformers, let runtime else { return .selectable }
        let architecture = GgufArchitecture.architecture(at: model.path)
        guard let architecture, let names = LlamaRuntime.architectures(for: runtime), !names.contains(architecture) else { return .selectable }
        return state(architecture: architecture, runtime: runtime, names: names, build: LlamaRuntime.build(at: runtime))
    }

    /// Throws `RuntimeTooOld` when the build cannot load the model; every load path calls this first.
    public static func require(_ model: LocalModel, runtime: String?) throws {
        guard check(model, runtime: runtime) != .selectable, let runtime else { return }
        throw RuntimeTooOld(architecture: GgufArchitecture.architecture(at: model.path) ?? "this", managed: LlamaRuntime.isManaged(runtime))
    }

    /// llama.cpp's own words when it does not know an architecture: `unknown model architecture: 'name'`.
    public static func unknownArchitecture(in log: String) -> String? {
        guard let range = log.range(of: #"unknown model architecture: '[^']{1,64}'"#, options: .regularExpression) else { return nil }
        return String(log[range].dropFirst("unknown model architecture: '".count).dropLast())
    }

    /// llama.cpp's own words when it does not know a tensor's weight type, the type number:
    /// `tensor 'blk.0.ffn_down_exps.weight' has invalid ggml type 150. should be in [0, 150)`.
    public static func unknownWeightType(in log: String) -> Int? {
        guard let range = log.range(of: #"has invalid ggml type \d{1,9}"#, options: .regularExpression) else { return nil }
        return Int(log[range].dropFirst("has invalid ggml type ".count))
    }
}

/// Tells people when a newer llama.cpp is out for the build Mason manages. Checked at start and once a day while
/// Check for updates is on, cached in runtime-check.json beside update-check.json.
public enum RuntimeCheck {
    public struct Cache: Codable, Equatable {
        public var checkedAt: Date?
        public var latest: LlamaRuntime.Release?
        public init() {}
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("runtime-check.json") }

    /// The last check. A release cached from another repository (ggml-org's, before Mason took its builds from
    /// `LlamaRuntime.repository`) is not used, and GitHub is asked again.
    public static func load(home: URL = DataHome.url) -> Cache {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: file(home)), data.count <= 64 * 1024, let cache = try? decoder.decode(Cache.self, from: data) else { return Cache() }
        if let latest = cache.latest, latest.build == nil || latest.url.absoluteString != LlamaRuntime.downloadLink(tag: latest.tag, name: latest.asset) { return Cache() }
        return cache
    }

    public static func save(_ cache: Cache, home: URL = DataHome.url) {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try? encoder.encode(cache).write(to: file(home), options: .atomic)
    }

    /// An explicit check or install also updates the daily check's record. Surface errors to the caller.
    public static func checkNow(home: URL = DataHome.url, fetch: UpdateCheck.Fetch? = nil) async throws -> LlamaRuntime.Release {
        let release = try await LlamaRuntime.latest(fetch: fetch)
        var cache = Cache()
        cache.checkedAt = Date()
        cache.latest = release
        save(cache, home: home)
        return release
    }

    /// Asks GitHub when a day has passed (or with `force`), while Check for updates is on. Failures keep what was known.
    @discardableResult
    public static func refresh(home: URL = DataHome.url, now: Date = Date(), force: Bool = false, fetch: UpdateCheck.Fetch? = nil) async -> Cache {
        var cache = load(home: home)
        guard UpdateCheck.load(home: home).enabled else { return cache }
        if !force, let checked = cache.checkedAt, now.timeIntervalSince(checked) < UpdateCheck.interval, checked <= now { return cache }
        cache.checkedAt = now
        if let newest = try? await LlamaRuntime.latest(fetch: fetch) { cache.latest = newest }
        save(cache, home: home)
        return cache
    }

    public enum Status: Equatable {
        case unknown, current, update(LlamaRuntime.Release)

        public var available: LlamaRuntime.Release? {
            if case .update(let release) = self { return release }
            return nil
        }
    }

    /// Only a managed build is compared with a verified release; the user's own llama-server gets no notice. A managed
    /// build that did not come from `LlamaRuntime.repository` (an earlier Mason installed it from ggml-org) is out of
    /// date whatever its number. One from it is current only when its number is the release's or higher.
    public static func status(_ cache: Cache, runtime: String?) -> Status {
        guard let runtime, LlamaRuntime.isManaged(runtime), let latest = cache.latest, let newest = latest.build else { return .unknown }
        guard LlamaRuntime.fromReleaseRepository(runtime) else { return .update(latest) }
        guard let current = LlamaRuntime.build(at: runtime).flatMap(LlamaRuntime.buildNumber) else { return .unknown }
        return newest > current ? .update(latest) : .current
    }

    public static func notice(_ cache: Cache, runtime: String?) -> LlamaRuntime.Release? {
        status(cache, runtime: runtime).available
    }

    public static func title(_ release: LlamaRuntime.Release) -> String { "llama.cpp \(release.tag) is out" }
    public static func detail(current: String) -> String { "You have \(current) · \(LlamaRuntime.backend)" }
    public static func cliLine(_ release: LlamaRuntime.Release, current: String) -> String { "llama.cpp \(release.tag) is out (you have \(current)) · /models runtime" }
    public static func reloadQuestion(_ model: String, tag: String) -> String { "Reload \(model) on \(tag)?" }
    public static let releaseNotes = "Release notes", updateButton = "Update llama.cpp", reload = "Reload", later = "Later"
}
