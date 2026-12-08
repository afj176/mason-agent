import Foundation

// Paused model downloads (docs/design/models-page.md, M4 downloads strip). A download that is paused, stopped by
// quitting, or cut off by the network keeps its bytes in `<file>.partial` beside the target and what it is in
// `<file>.partial.json`:
//
//   {"repository": "owner/name", "revision": "<40-hex commit>", "file": "path/in/repo.gguf", "bytes": 123,
//    "sha256": "<64 hex>", "etag": "\"…\"", "task": "text-generation", "tags": ["gguf"], "updated": "<ISO 8601>"}
//
// Resume asks for the rest with an HTTP Range (and If-Range with the ETag the first answer gave) at the same pinned
// revision, after hashing the bytes already there, so the hash always covers the whole file. Cancel deletes both files.

public struct PartialDownload: Codable, Equatable, Sendable {
    public var repository: String
    public var revision: String
    public var file: String
    public var bytes: Int64
    public var sha256: String
    public var etag: String?
    public var task: String
    public var tags: [String]
    public var updated: Date

    public init(repository: String, revision: String, file: String, bytes: Int64, sha256: String, etag: String? = nil, task: String = "", tags: [String] = [], updated: Date = Date()) {
        self.repository = repository; self.revision = revision; self.file = file; self.bytes = bytes; self.sha256 = sha256
        self.etag = etag; self.task = task; self.tags = tags; self.updated = updated
    }

    /// One file of a split build.
    public struct Part: Codable, Equatable, Sendable {
        public var file: String
        public var bytes: Int64
        public var sha256: String
    }
    /// For a part of a split build: every part, so Resume fetches the whole build. Absent for a single file.
    public var parts: [Part]?

    init(_ build: HubBuild, of repository: HubRepository, whole: HubBuild? = nil) {
        self.init(repository: repository.id, revision: repository.revision, file: build.file, bytes: build.bytes, sha256: build.sha256.lowercased(), task: repository.task, tags: repository.tags)
        if let whole, !whole.parts.isEmpty { parts = whole.parts.map { Part(file: $0.file, bytes: $0.bytes, sha256: $0.sha256.lowercased()) } }
    }

    /// The build and its repository, pinned to the revision the download began at, so it resumes without asking Hugging
    /// Face again. A part of a split build gives the whole build; the parts already here are not fetched again.
    public var build: HubBuild {
        guard let parts, let first = parts.first else { return HubBuild(file: file, bytes: bytes, sha256: sha256) }
        return HubBuild(file: first.file, bytes: parts.reduce(0) { $0 + $1.bytes }, sha256: first.sha256,
                        parts: parts.map { HubBuild(file: $0.file, bytes: $0.bytes, sha256: $0.sha256) })
    }
    public var hubRepository: HubRepository { HubRepository(id: repository, revision: revision, license: "", gated: false, builds: [build], task: task, tags: tags) }

    /// True when this state is for the same file of the same repository at the same revision, with the same size and hash.
    func same(_ build: HubBuild, of repository: HubRepository) -> Bool {
        self.repository == repository.id && revision == repository.revision && file == build.file && bytes == build.bytes && sha256 == build.sha256.lowercased()
    }

    /// The name shown on the downloads strip and in the command line: "Qwen3-Coder-30B Q4_K_M".
    public var name: String { ModelPicks.name(repository) + (build.quant.isEmpty ? "" : " " + build.quant) }
}

public enum PartialDownloads {
    /// Where a build of a repository is saved in Mason's model folder.
    public static func target(_ file: String, repository: String, folder: URL = ModelLibrary.downloadFolder) -> URL {
        folder.appendingPathComponent(repository.replacingOccurrences(of: "/", with: "--")).appendingPathComponent(URL(fileURLWithPath: file).lastPathComponent)
    }
    public static func partial(_ target: URL) -> URL { target.appendingPathExtension("partial") }
    public static func state(_ target: URL) -> URL { target.appendingPathExtension("partial.json") }

    public static func read(_ target: URL) -> PartialDownload? {
        guard let data = try? Data(contentsOf: state(target)) else { return nil }
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        return try? decoder.decode(PartialDownload.self, from: data)
    }

    static func write(_ download: PartialDownload, _ target: URL) {
        var copy = download; copy.updated = Date()
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? encoder.encode(copy) { try? data.write(to: state(target), options: .atomic) }
    }

    /// Bytes already on disk for a target.
    public static func received(_ target: URL) -> Int64 {
        ((try? FileManager.default.attributesOfItem(atPath: partial(target).path))?[.size] as? NSNumber)?.int64Value ?? 0
    }

    /// Bytes here for a whole build: parts already finished count whole, the part under way as far as it got.
    public static func received(_ build: HubBuild, repository: String, folder: URL = ModelLibrary.downloadFolder) -> Int64 {
        build.files.reduce(Int64(0)) { sum, part in
            let target = self.target(part.file, repository: repository, folder: folder)
            let size = ((try? FileManager.default.attributesOfItem(atPath: target.path))?[.size] as? NSNumber)?.int64Value ?? 0
            return sum + (size == part.bytes ? size : received(target))
        }
    }

    /// Cancel: the bytes and the state go.
    public static func discard(_ target: URL) {
        try? FileManager.default.removeItem(at: partial(target))
        try? FileManager.default.removeItem(at: state(target))
    }

    /// Cancel for a whole build: every part's bytes and state go, and for a split build the parts already finished
    /// too, since a split model without all its parts cannot load.
    public static func discard(_ build: HubBuild, repository: String, folder: URL = ModelLibrary.downloadFolder) {
        for part in build.files {
            let target = self.target(part.file, repository: repository, folder: folder)
            discard(target)
            if !build.parts.isEmpty { try? FileManager.default.removeItem(at: target) }
        }
    }

    /// Every paused download in Mason's model folder, newest first. A state left without its bytes is tidied away.
    public static func list(folder: URL = ModelLibrary.downloadFolder) -> [(download: PartialDownload, target: URL, received: Int64)] {
        let files = FileManager.default
        var found: [(download: PartialDownload, target: URL, received: Int64)] = []
        for repository in (try? files.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? [] {
            for item in (try? files.contentsOfDirectory(at: repository, includingPropertiesForKeys: nil)) ?? [] where item.lastPathComponent.hasSuffix(".partial.json") {
                let target = repository.appendingPathComponent(String(item.lastPathComponent.dropLast(".partial.json".count)))
                guard let download = read(target) else { continue }
                guard files.fileExists(atPath: partial(target).path) else { try? files.removeItem(at: item); continue }
                found.append((download, target, received(download.build, repository: download.repository, folder: folder)))
            }
        }
        return found.sorted { $0.download.updated > $1.download.updated }
    }

    /// The paused download a name picks out: a number from the list, or text in its name or file; the only one when no name is given.
    public static func find(_ text: String, in list: [(download: PartialDownload, target: URL, received: Int64)]) -> (download: PartialDownload, target: URL, received: Int64)? {
        let wanted = text.trimmingCharacters(in: .whitespaces)
        if wanted.isEmpty { return list.count == 1 ? list[0] : nil }
        if let number = Int(wanted), number >= 1, number <= list.count { return list[number - 1] }
        return list.first { $0.download.name.localizedCaseInsensitiveContains(wanted) || $0.download.file.localizedCaseInsensitiveContains(wanted) }
    }

    /// "Paused · 3.2 of 17.3 GB" — the strip's line for a paused download.
    public static func pausedLine(received: Int64, total: Int64) -> String { "Paused · " + ModelsWords.number(received) + " of " + ModelsWords.gb(total) }

    /// The SHA-256 state after the first `count` bytes of a file, read in pieces.
    static func hashPrefix(_ file: URL, count: Int64) throws -> Sha256 {
        var digest = Sha256()
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        var left = count
        while left > 0 {
            let piece = try handle.read(upToCount: Int(min(left, 4 << 20))) ?? Data()
            if piece.isEmpty { throw MasonError("The paused download is shorter than recorded.") }
            digest.update(piece); left -= Int64(piece.count)
        }
        return digest
    }
}
