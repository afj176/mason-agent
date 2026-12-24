import Foundation

/// The project's files as they were at one moment, held in memory while a command runs, so that what the command
/// created, changed or deleted can be recorded and undone. Excluded folders (dependencies, build output, .git) are
/// not followed, the same as for the file tools.
public enum Snapshot {
    /// `settled` is false when the file was written so close to the capture that it could change again without its
    /// modification time moving; such an entry is always read again.
    public struct Entry { let size: Int; let modified: Date; let data: Data; var settled = true; var born: Date?; var executable = false }
    /// `made` is false for a file that is new here but may have been somewhere else before.
    public struct Change { public let path: String; public let before: Data?; public let after: Data?; var made = true; var executable = false }

    public static let maxFileBytes = 8 * 1024 * 1024
    public static let maxTotalBytes = 256 * 1024 * 1024
    public static let maxFiles = 5000

    /// How long before a capture a file must have been written for its size and modification time to be trusted.
    static let settle: TimeInterval = 2

    /// Reads the project. A file whose size and modification time match a settled entry in `previous` is taken from
    /// there instead of being read again, and what `previous` knew stays known. `complete` is false when a limit left some
    /// files out; those are not tracked, but the capture knows that they are there.
    public static func capture(_ workspace: Workspace, previous: Files = [:]) -> (entries: Files, complete: Bool) {
        var files: Files = [:]
        let started = Date()
        files.root = workspace.root; files.began = diskClock(); files.kept = previous.kept
        var total = 0
        let listing = try? workspace.files(limit: maxFiles, notes: &files.notes)
        if listing == nil { files.notes.leftOut.insert("") }
        var complete = listing?.truncated == false && !files.notes.leftOut.contains("")
        for path in listing?.paths ?? [] {
            guard let entry = entry(workspace.root.appendingPathComponent(path), known: previous[path], total: &total, started: started) else { complete = false; files.notes.leftOut.insert(path); continue }
            files.entries[path] = entry
        }
        files.keep(previous)
        return (files, complete)
    }

    /// One file as it is now; nil when it can't be read or is over a limit. `total` counts what was taken so far.
    static func entry(_ file: URL, known: Entry?, total: inout Int, started: Date) -> Entry? {
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: file.path),
              let size = (attributes[.size] as? NSNumber)?.intValue, let modified = attributes[.modificationDate] as? Date,
              size <= maxFileBytes, total + size <= maxTotalBytes else { return nil }
        let executable = Workspace.isExecutable(attributes)
        if var known, known.settled, known.size == size, known.modified == modified { total += size; known.executable = executable; return known }
        guard let data = try? Data(contentsOf: file) else { return nil }
        total += data.count
        return Entry(size: data.count, modified: modified, data: data, settled: modified < started.addingTimeInterval(-settle), born: born(file.path), executable: executable)
    }
}

/// File contents that cannot live in the session as text (binary, or larger than the text limit), kept by SHA-256.
public struct BlobStore {
    let folder: URL
    public init(home: URL) { folder = home.appendingPathComponent("blobs") }

    public func put(_ data: Data) throws -> String {
        var hasher = Sha256(); hasher.update(data)
        let name = hasher.hex()
        let file = folder.appendingPathComponent(name)
        if !FileManager.default.fileExists(atPath: file.path) {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try data.write(to: file, options: .atomic)
        }
        return name
    }
    public func get(_ name: String) -> Data? {
        guard name.count == 64, name.allSatisfy({ $0.isHexDigit }) else { return nil }
        return try? Data(contentsOf: folder.appendingPathComponent(name))
    }
}

extension FileChange {
    /// True when either side is kept as a blob, so there is no text to show a diff for.
    public var isOpaque: Bool { beforeBlob != nil || afterBlob != nil }
    public var created: Bool { before == nil && beforeBlob == nil }
    public var deleted: Bool { afterMissing == true }

    /// The bytes on each side; nil means the file did not exist. Throws when a blob has gone missing.
    func beforeBytes(_ blobs: BlobStore) throws -> Data? {
        if let beforeBlob { guard let data = blobs.get(beforeBlob) else { throw MasonError("The saved copy of \(path) is missing.") }; return data }
        return before.map { Data($0.utf8) }
    }
    func afterBytes(_ blobs: BlobStore) throws -> Data? {
        if afterMissing == true { return nil }
        if let afterBlob { guard let data = blobs.get(afterBlob) else { throw MasonError("The saved copy of \(path) is missing.") }; return data }
        return Data(after.utf8)
    }
}

/// The project's files as an older version of Mason recorded them on disk by content hash: a manifest names each file
/// and its SHA-256, and the contents are kept once per project in the profile's snapshots folder. Mason no longer
/// takes these; it reads them only to put back a change that an older version set aside and never restored.
public enum StoredSnapshots {
    public struct File: Codable, Equatable, Sendable { public var path: String; public var hash: String }
    public struct Manifest: Codable, Equatable, Sendable {
        public var id: UUID
        public var files: [File]
        public var complete: Bool
    }
    public struct Restore: Equatable, Sendable { public var restored: [String] = []; public var conflicts: [String] = [] }

    /// A short key for a project folder: the first 24 hex digits of its path's SHA-256.
    public static func key(_ root: String) -> String {
        var path = URL(fileURLWithPath: root).standardizedFileURL.path
        while path.count > 1, path.hasSuffix("/") { path.removeLast() }
        var hasher = Sha256(); hasher.update(Data(path.lowercased().utf8))
        return String(hasher.hex().prefix(24))
    }
    static func folder(_ home: URL, _ root: String) -> URL { home.appendingPathComponent("snapshots").appendingPathComponent(key(root)) }

    public static func hash(_ data: Data) -> String { var hasher = Sha256(); hasher.update(data); return hasher.hex() }

    static func read(home: URL, root: String, id: UUID) -> Manifest? {
        let file = folder(home, root).appendingPathComponent(id.uuidString + ".json")
        return (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Manifest.self, from: $0) }
    }

    /// A file's content as a snapshot recorded it, by its hash.
    static func content(home: URL, root: String, hash: String) -> Data? {
        guard hash.count == 64, hash.allSatisfy({ $0.isHexDigit }) else { return nil }
        return try? Data(contentsOf: folder(home, root).appendingPathComponent("blobs").appendingPathComponent(hash))
    }

    /// Moves the project from snapshot `from` to snapshot `to`. Only a file still exactly as `from` recorded it is
    /// touched; one that changed since (and is not already as `to` has it) is left alone and reported. So is one that
    /// `to` does not name although it was there already: the ignore rules or a limit only hid it.
    static func restore(home: URL, workspace: Workspace, from: UUID, to: UUID) throws -> Restore {
        let root = workspace.root.path
        guard let a = read(home: home, root: root, id: from), let b = read(home: home, root: root, id: to) else {
            throw MasonError("The workspace snapshot is no longer available.")
        }
        var left: [String: String] = [:], right: [String: String] = [:]
        for file in a.files { left[file.path] = file.hash }
        for file in b.files { right[file.path] = file.hash }
        var result = Restore()
        // The files of `from` were put in place after `to` was taken.
        let taken = (try? FileManager.default.attributesOfItem(atPath: folder(home, root).appendingPathComponent(to.uuidString + ".json").path))?[.modificationDate] as? Date
        for path in Set(left.keys).union(right.keys).sorted() {
            let fromHash = left[path], toHash = right[path]
            if fromHash == toHash { continue }
            let current = (try? workspace.data(path)).flatMap { $0 }.map(hash)
            if current == toHash { continue }
            guard current == fromHash else { result.conflicts.append(path); continue }
            if let toHash {
                guard let data = content(home: home, root: root, hash: toHash), (try? workspace.write(path, data: data)) != nil else { result.conflicts.append(path); continue }
            } else {
                guard let taken, let file = try? workspace.resolve(path), let born = Snapshot.born(file.path), born >= taken, (try? workspace.delete(path)) != nil else { result.conflicts.append(path); continue }
            }
            result.restored.append(path)
        }
        return result
    }

    /// The journal an older version wrote before it put a project's original code back to run its tests on it:
    /// restoring from `from` to `after` puts the user's change back.
    struct Swap: Codable { var after: UUID; var from: UUID }
    static func journal(_ home: URL, _ root: String) -> URL {
        home.appendingPathComponent("test-proof").appendingPathComponent(key(root) + ".json")
    }

    /// Puts the user's change back in every project where an older version stopped while the original code was in
    /// place, then drops the journal. A file that changed since is left alone. Returns the projects it touched.
    @discardableResult
    public static func putBackInterrupted(home: URL, workspaces: [String]) -> [String] {
        var touched: [String] = []
        for path in Set(workspaces) {
            guard let workspace = try? Workspace(path: path) else { continue }
            let journal = journal(home, workspace.root.path)
            guard FileManager.default.fileExists(atPath: journal.path) else { continue }
            if let data = try? Data(contentsOf: journal), let swap = try? JSONDecoder().decode(Swap.self, from: data) {
                _ = try? restore(home: home, workspace: workspace, from: swap.from, to: swap.after)
            }
            try? FileManager.default.removeItem(at: journal)
            touched.append(path)
        }
        return touched
    }
}
