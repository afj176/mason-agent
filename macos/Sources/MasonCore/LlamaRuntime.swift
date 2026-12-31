import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Finds, checks and installs llama.cpp's server, which runs GGUF models.
public enum LlamaRuntime {
    public static var managedFolder: URL { DataHome.url.appendingPathComponent("runtimes/llama.cpp") }
    public static let releasesPage = URL(string: "https://github.com/ggml-org/llama.cpp/releases")!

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
        OwnPrograms.ready(process)
        process.standardOutput = pipe; process.standardError = pipe; process.standardInput = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return nil }
        let deadline = Date().addingTimeInterval(5)
        while process.isRunning, Date() < deadline { usleep(50_000) }
        if process.isRunning { process.terminate(); return nil }
        let text = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        guard let range = text.range(of: #"version: \d+"#, options: .regularExpression) else { return nil }
        return "b" + text[range].dropFirst(9)
    }

    /// The llama-server programs Mason installed, newest build first. Builds are compared as numbers, so b10000 comes
    /// before b9999; a folder without a build number comes last.
    public static func managedServers(in folder: URL = managedFolder) -> [String] {
        let builds = ((try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? [])
            .filter { !$0.lastPathComponent.hasPrefix(".") }
            .sorted { left, right in
                let a = buildNumber(left.lastPathComponent) ?? -1, b = buildNumber(right.lastPathComponent) ?? -1
                return a != b ? a > b : left.lastPathComponent > right.lastPathComponent
            }
        return builds.compactMap { server(in: $0) }
    }

    /// The llama-server inside an unpacked release. Release archives have changed their inner layout over time, so
    /// the program is looked for by name.
    public static func server(in folder: URL) -> String? {
        guard let walker = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: nil) else { return nil }
        for case let file as URL in walker where file.lastPathComponent == "llama-server" && FileManager.default.isExecutableFile(atPath: file.path) { return file.path }
        return nil
    }

    /// The llama-server Mason uses: the one chosen in settings (`/models runtime PATH`, or Choose in the app), else the
    /// newest build Mason installed, else one on this computer.
    public static func find(chosen: String? = Preferences.load().llamaServer) -> String? {
        if let chosen, FileManager.default.isExecutableFile(atPath: chosen) { return URL(fileURLWithPath: chosen).path }
        return managedServers().first { FileManager.default.isExecutableFile(atPath: $0) }
            ?? OwnPrograms.find("llama-server", in: OwnPrograms.usual + LoginPath.shared.folders)
    }

    /// Settings: use this llama-server rather than Mason's own; nil goes back to Mason's.
    public static func choose(_ path: String?) throws {
        var preferences = Preferences.load()
        if let path {
            let expanded = URL(fileURLWithPath: (path as NSString).expandingTildeInPath).path
            guard FileManager.default.isExecutableFile(atPath: expanded) else { throw MasonError("\(expanded) is not a program.") }
            preferences.llamaServer = expanded
        } else {
            preferences.llamaServer = nil
        }
        try preferences.save()
    }

    /// The release asset name suffix for this computer, as published by ggml-org.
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

    /// True when the build for this Mac has no graphics support, so every model runs on the processor: an Intel Mac.
    public static var runsOnProcessor: Bool {
        #if os(macOS)
        return backend == "CPU"
        #else
        // MasonCore is also built and tested on Linux, where it stands in for a Mac without a Metal reading.
        return false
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
        let link = "https://github.com/ggml-org/llama.cpp/releases/download/\(tag)/\(name)"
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

    /// The stable release. When build `beyond` is too old for a model here and the stable release is no newer, the newest
    /// numbered build is taken, if that is.
    public static func latest(beyond: Int = 0, fetch: UpdateCheck.Fetch? = nil) async throws -> Release {
        try await latest(suffix: assetSuffix, beyond: beyond, fetch: fetch ?? { try await Net.data($0) })
    }

    static func latest(suffix: String, beyond: Int, fetch: UpdateCheck.Fetch) async throws -> Release {
        let stable = try await latest(suffix: suffix, fetch: fetch)
        guard beyond > 0, (stable.build ?? 0) <= beyond else { return stable }
        let data = try await ask(URL(string: "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10")!, fetch)
        // The newest one may still be uploading its files, so only those with this computer's count.
        let builds = ((try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? [])
            .compactMap { buildRelease($0, suffix: suffix, pinnedTag: $0["tag_name"] as? String) }
        guard let newest = builds.max(by: { ($0.build ?? 0) < ($1.build ?? 0) }), (newest.build ?? 0) > beyond else { return stable }
        return newest
    }

    /// Throws when a build that is too old for a model here is the newest there is.
    public static func requireNewer(_ release: Release, than beyond: Int) throws {
        if beyond > 0, (release.build ?? 0) <= beyond { throw MasonError("You have b\(beyond), the newest llama.cpp there is. Mason looks for a newer one every day.") }
    }

    private static func ask(_ url: URL, _ fetch: UpdateCheck.Fetch) async throws -> Data {
        var request = URLRequest(url: url, timeoutInterval: 15)
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
        if url.host == "api.github.com" { request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept") }
        return try await fetch(request)
    }

    /// Stable v-tags carry nightly-tag.txt. Only that numbered build can bypass the prerelease filter.
    static func latest(suffix: String, fetch: UpdateCheck.Fetch) async throws -> Release {
        func get(_ url: URL) async throws -> Data { try await ask(url, fetch) }
        let api = URL(string: "https://api.github.com/repos/ggml-org/llama.cpp/releases")!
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
    /// A build already installed is never replaced in its folder, so a model it is serving keeps running.
    public static func freshFolder(for tag: String, in folder: URL = managedFolder) -> URL {
        var target = folder.appendingPathComponent(tag), count = 2
        while FileManager.default.fileExists(atPath: target.path) { target = folder.appendingPathComponent("\(tag)-\(count)"); count += 1 }
        return target
    }

    /// Reuse an executable managed build, including a newer one if the stable channel has moved back.
    public static func installed(for release: Release, in folder: URL = managedFolder) -> String? {
        guard let wanted = release.build, let path = managedServers(in: folder).first else { return nil }
        let depth = folder.standardizedFileURL.pathComponents.count
        let parts = URL(fileURLWithPath: path).standardizedFileURL.pathComponents
        guard parts.count > depth, let current = buildNumber(parts[depth]), current >= wanted else { return nil }
        return path
    }

    /// Downloads the release, checks its SHA-256 when GitHub publishes one, unpacks it into a fresh folder and returns
    /// the llama-server path. Older builds stay until this one has served a reply (LlamaBuilds). `work` gets each step with
    /// how far it is.
    public static func install(_ release: Release, progress: @escaping (String) -> Void, work: @escaping (EngineWork) -> Void = { _ in }) async throws -> String {
        if let path = installed(for: release) { return path }
        try FileManager.default.createDirectory(at: managedFolder, withIntermediateDirectories: true)
        let staging = managedFolder.appendingPathComponent(".\(release.tag).partial-" + UUID().uuidString.prefix(8).lowercased())
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: staging) }
        let archive = staging.appendingPathComponent(release.asset)
        let digest = try await Downloader(allowedHosts: ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"]).download(release.url, to: archive, expectedBytes: release.size) { done, total in
            progress("Downloading \(release.asset) · \(ByteText.size(done)) of \(ByteText.size(total))")
            work(EngineWork("Downloading llama.cpp \(release.tag)", fraction: total > 0 ? Double(done) / Double(total) : nil))
        }
        if let expected = release.sha256, expected.lowercased() != digest { throw MasonError("\(release.asset) didn't match the published file, so it was discarded.") }
        let unpacked = staging.appendingPathComponent("build")
        try FileManager.default.createDirectory(at: unpacked, withIntermediateDirectories: true)
        progress("Unpacking \(release.asset)")
        work(EngineWork("Unpacking llama.cpp \(release.tag)", fraction: 1))
        let unzip = Process()
        unzip.executableURL = URL(fileURLWithPath: "/usr/bin/tar")
        unzip.arguments = ["-xzf", archive.path, "-C", unpacked.path]
        try unzip.run(); unzip.waitUntilExit()
        guard unzip.terminationStatus == 0, server(in: unpacked) != nil else { throw MasonError("The llama.cpp release did not unpack to a usable llama-server.") }
        if let path = installed(for: release) { return path }
        let target = freshFolder(for: release.tag)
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

/// A load refused or failed because the llama.cpp build does not know the model's architecture.
public struct RuntimeTooOld: Error, LocalizedError, CustomStringConvertible {
    public let architecture: String
    /// True when the runtime is Mason's own, so updating it is offered.
    public let managed: Bool
    public init(architecture: String, managed: Bool) { self.architecture = architecture; self.managed = managed }
    public var description: String { RuntimeGate.cannotRun(architecture) }
    public var errorDescription: String? { description }
}

/// The picture reader (mmproj) beside a model didn't load; the model itself may. `tooNew`: this llama.cpp doesn't know it.
struct ReaderFailed: Error { let tooNew: Bool }
/// The server started and didn't get as far as answering, for a reason of its own.
struct LoadFailed: Error { let reason: Error }

/// What llama.cpp says about the reader beside a model, and what a model that started without it says.
public enum ReaderWords {
    /// llama.cpp doesn't know the kind of reader. It says so at once, then reads all the weights before it stops.
    static func unknown(in log: String) -> Bool { log.contains("unknown projector type") }
    /// The model stopped over its reader and nothing else: memory has its own answer, a smaller size.
    static func failed(in log: String) -> Bool { unknown(in: log) || (log.contains("failed to load multimodal model") && !ModelReadiness.outOfMemory(log)) }
    /// `sees` is false for a reader of sound only.
    public static func off(tooNew: Bool, sees: Bool) -> String {
        (sees ? "Images are off: " : "Sound is off: ")
            + (tooNew ? "this llama.cpp can't read \(sees ? "them" : "it") for this model yet." : "the \(sees ? "image" : "sound") reader beside this model didn't load.")
    }
    public static func out(_ release: LlamaRuntime.Release) -> String { "llama.cpp \(release.tag) is out." }
}

/// Reads a model's architecture and checks it against the llama.cpp build before any load.
public enum RuntimeGate {
    public static let updateAndLoad = "Update and load"
    public static let releasePage = "Release page"
    public static func needsNewer(build: String?) -> String { "Needs a newer llama.cpp · you have \(build ?? "an older build")" }
    public static func needsNewerThanOwn(folder: String) -> String { "Needs a newer llama.cpp than the one at \(folder)" }
    public static func cannotRun(_ architecture: String) -> String { "This llama.cpp can't run \(architecture) models yet. Update llama.cpp and try again." }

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
}

/// Tells people when a newer llama.cpp is out for the build Mason manages. Checked at start and once a day while
/// Check for updates is on, cached in runtime-check.json beside update-check.json.
public enum RuntimeCheck {
    public struct Cache: Codable, Equatable {
        public var checkedAt: Date?
        public var latest: LlamaRuntime.Release?
        /// The models a build (`lacksIn`, its path and time) turned out too old for, wholly or for their images.
        public var lacks: [String]?
        public var lacksIn: String?
        /// The models whose own prediction layers a build (`unpredictedIn`) couldn't use.
        public var unpredicted: [String]?
        public var unpredictedIn: String?
        public init() {}
    }

    /// A build as it is now: its path and the time of the file it leads to.
    static func stamp(_ runtime: String) -> String {
        let changed = (try? FileManager.default.attributesOfItem(atPath: URL(fileURLWithPath: runtime).resolvingSymlinksInPath().path))?[.modificationDate] as? Date
        return "\(runtime)|\(changed?.timeIntervalSince1970 ?? 0)"
    }

    /// The models this build turned out too old for. One replaced in place is another build.
    public static func lacks(home: URL = DataHome.url, runtime: String?) -> [String] {
        let cache = load(home: home)
        guard let runtime, let known = cache.lacks, !known.isEmpty, cache.lacksIn == stamp(runtime) else { return [] }
        return known
    }

    /// Remembers that this build is too old for a model, so the next check looks past the stable release.
    public static func saveLack(_ model: String, home: URL = DataHome.url, runtime: String) {
        let known = lacks(home: home, runtime: runtime)
        guard !known.contains(model) else { return }
        var cache = load(home: home)
        cache.lacks = known + [model]; cache.lacksIn = stamp(runtime)
        cache.checkedAt = nil  // asked again now, for a build that is newer than the stable one
        save(cache, home: home)
    }

    /// The models whose own prediction layers this build turned out not to be able to use (docs/design/faster-replies.md §4).
    static func unpredicted(home: URL = DataHome.url, runtime: String) -> [String] {
        let cache = load(home: home)
        return cache.unpredictedIn == stamp(runtime) ? cache.unpredicted ?? [] : []
    }
    static func saveUnpredicted(_ model: String, home: URL = DataHome.url, runtime: String) {
        let known = unpredicted(home: home, runtime: runtime)
        guard !known.contains(model) else { return }
        var cache = load(home: home)
        cache.unpredicted = known + [model]; cache.unpredictedIn = stamp(runtime)
        save(cache, home: home)
    }

    /// The number of Mason's own build when it is too old for a model here, else 0: what `latest` has to go beyond.
    public static func beyond(home: URL = DataHome.url, runtime: String?) -> Int {
        guard let runtime, LlamaRuntime.isManaged(runtime), !lacks(home: home, runtime: runtime).isEmpty else { return 0 }
        return LlamaRuntime.build(at: runtime).flatMap(LlamaRuntime.buildNumber) ?? 0
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("runtime-check.json") }

    public static func load(home: URL = DataHome.url) -> Cache {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: file(home)), data.count <= 64 * 1024, let cache = try? decoder.decode(Cache.self, from: data) else { return Cache() }
        return cache
    }

    public static func save(_ cache: Cache, home: URL = DataHome.url) {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try? encoder.encode(cache).write(to: file(home), options: .atomic)
    }

    /// An explicit check or install also updates the daily check's record. Surface errors to the caller.
    public static func checkNow(home: URL = DataHome.url, fetch: UpdateCheck.Fetch? = nil) async throws -> LlamaRuntime.Release {
        let release = try await LlamaRuntime.latest(beyond: beyond(home: home, runtime: LlamaRuntime.find()), fetch: fetch)
        var cache = load(home: home)  // what the build is too old for stays known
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
        if let newest = try? await LlamaRuntime.latest(beyond: beyond(home: home, runtime: LlamaRuntime.find()), fetch: fetch) { cache.latest = newest }
        // A model found too new while GitHub was asked is not forgotten.
        let meanwhile = load(home: home)
        cache.lacks = meanwhile.lacks; cache.lacksIn = meanwhile.lacksIn
        cache.unpredicted = meanwhile.unpredicted; cache.unpredictedIn = meanwhile.unpredictedIn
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

    /// Only a known managed build can be compared with a verified release.
    public static func status(_ cache: Cache, runtime: String?) -> Status {
        guard let runtime, LlamaRuntime.isManaged(runtime), let latest = cache.latest, let newest = latest.build,
              let current = LlamaRuntime.build(at: runtime).flatMap(LlamaRuntime.buildNumber) else { return .unknown }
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
