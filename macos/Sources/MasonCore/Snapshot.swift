import Foundation

/// The project's files as they were at one moment, held in memory while a command runs, so that what the command
/// created, changed or deleted can be recorded and undone. Excluded folders (dependencies, build output, .git) are
/// not followed, the same as for the file tools.
public enum Snapshot {
    /// `settled` is false when the file was written so close to the capture that it could change again without its
    /// modification time moving; such an entry is always read again.
    public struct Entry { let size: Int; let modified: Date; let data: Data; var settled = true }
    public struct Change { public let path: String; public let before: Data?; public let after: Data? }

    public static let maxFileBytes = 8 * 1024 * 1024
    public static let maxTotalBytes = 256 * 1024 * 1024
    public static let maxFiles = 5000

    /// How long before a capture a file must have been written for its size and modification time to be trusted.
    static let settle: TimeInterval = 2

    /// Reads the project. A file whose size and modification time match a settled entry in `previous` is taken from
    /// there instead of being read again. `complete` is false when a limit left some files out; those are not tracked.
    public static func capture(_ workspace: Workspace, previous: [String: Entry] = [:]) -> (entries: [String: Entry], complete: Bool) {
        let started = Date()
        var entries: [String: Entry] = [:]
        var total = 0
        guard let listing = try? workspace.files(limit: maxFiles) else { return ([:], false) }
        var complete = !listing.truncated
        for path in listing.paths {
            let url = workspace.root.appendingPathComponent(path)
            guard let attributes = try? FileManager.default.attributesOfItem(atPath: url.path),
                  let size = (attributes[.size] as? NSNumber)?.intValue, let modified = attributes[.modificationDate] as? Date else { complete = false; continue }
            if size > maxFileBytes || total + size > maxTotalBytes { complete = false; continue }
            if let known = previous[path], known.settled, known.size == size, known.modified == modified { entries[path] = known; total += size; continue }
            guard let data = try? Data(contentsOf: url) else { complete = false; continue }
            entries[path] = Entry(size: data.count, modified: modified, data: data, settled: modified < started.addingTimeInterval(-settle))
            total += data.count
        }
        return (entries, complete)
    }

    /// What differs between two captures, in path order.
    public static func changes(from before: [String: Entry], to after: [String: Entry]) -> [Change] {
        var found: [Change] = []
        for (path, old) in before {
            if let new = after[path] { if new.data != old.data { found.append(Change(path: path, before: old.data, after: new.data)) } }
            else { found.append(Change(path: path, before: old.data, after: nil)) }
        }
        for (path, new) in after where before[path] == nil { found.append(Change(path: path, before: nil, after: new.data)) }
        return found.sorted { $0.path < $1.path }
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
    /// touched; one that changed since (and is not already as `to` has it) is left alone and reported.
    static func restore(home: URL, workspace: Workspace, from: UUID, to: UUID) throws -> Restore {
        let root = workspace.root.path
        guard let a = read(home: home, root: root, id: from), let b = read(home: home, root: root, id: to) else {
            throw MasonError("The workspace snapshot is no longer available.")
        }
        var left: [String: String] = [:], right: [String: String] = [:]
        for file in a.files { left[file.path] = file.hash }
        for file in b.files { right[file.path] = file.hash }
        var result = Restore()
        for path in Set(left.keys).union(right.keys).sorted() {
            let fromHash = left[path], toHash = right[path]
            if fromHash == toHash { continue }
            let current = (try? workspace.data(path)).flatMap { $0 }.map(hash)
            if current == toHash { continue }
            guard current == fromHash else { result.conflicts.append(path); continue }
            if let toHash {
                guard let data = content(home: home, root: root, hash: toHash) else { result.conflicts.append(path); continue }
                try workspace.write(path, data: data)
            } else { try workspace.delete(path) }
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
