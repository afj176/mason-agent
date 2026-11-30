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
                  let size = (attributes[.size] as? NSNumber)?.intValue, let modified = attributes[.modificationDate] as? Date else { continue }
            if size > maxFileBytes || total + size > maxTotalBytes { complete = false; continue }
            if let known = previous[path], known.settled, known.size == size, known.modified == modified { entries[path] = known; total += size; continue }
            guard let data = try? Data(contentsOf: url) else { continue }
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

/// The project's files as they were at one moment, kept on disk by content hash, so they can be read back or restored
/// later (docs/design/test-proof.md, "Putting the change back safely"). A manifest names each file and its SHA-256; the
/// contents are kept once per project in the profile's snapshots folder. Older snapshots are pruned as new ones are taken.
public enum StoredSnapshots {
    public struct File: Codable, Equatable, Sendable { public var path: String; public var hash: String }
    public struct Manifest: Codable, Equatable, Sendable {
        public var id: UUID
        public var files: [File]
        public var complete: Bool
        public func hash(_ path: String) -> String? { files.first { $0.path == path }?.hash }
    }
    public struct Restore: Equatable, Sendable { public var restored: [String] = []; public var conflicts: [String] = [] }
    /// How many snapshots of one project are kept.
    public static let keep = 8

    /// A short key for a project folder: the first 24 hex digits of its path's SHA-256.
    public static func key(_ root: String) -> String {
        var hasher = Sha256(); hasher.update(Data(TestFrameworks.trimmed(root).lowercased().utf8))
        return String(hasher.hex().prefix(24))
    }
    static func folder(_ home: URL, _ root: String) -> URL { home.appendingPathComponent("snapshots").appendingPathComponent(key(root)) }
    static func blob(_ home: URL, _ root: String, _ hash: String) -> URL { folder(home, root).appendingPathComponent("blobs").appendingPathComponent(hash) }

    public static func hash(_ data: Data) -> String { var hasher = Sha256(); hasher.update(data); return hasher.hex() }

    /// Reads and records the project (the same files the file tools see). `keeping` names snapshots pruning must not drop.
    public static func capture(home: URL, workspace: Workspace, keeping: [UUID] = []) throws -> Manifest {
        let listing = try workspace.files(limit: Snapshot.maxFiles)
        var files: [File] = []
        var complete = !listing.truncated, total = 0
        let blobs = folder(home, workspace.root.path).appendingPathComponent("blobs")
        try FileManager.default.createDirectory(at: blobs, withIntermediateDirectories: true)
        for path in listing.paths {
            let url = workspace.root.appendingPathComponent(path)
            guard let size = (try? FileManager.default.attributesOfItem(atPath: url.path))?[.size] as? NSNumber else { continue }
            if size.intValue > Snapshot.maxFileBytes || total + size.intValue > Snapshot.maxTotalBytes { complete = false; continue }
            guard let data = try? Data(contentsOf: url) else { complete = false; continue }
            total += data.count
            let name = hash(data)
            let target = blobs.appendingPathComponent(name)
            if !FileManager.default.fileExists(atPath: target.path) { try data.write(to: target, options: .atomic) }
            files.append(File(path: path, hash: name))
        }
        let manifest = Manifest(id: UUID(), files: files, complete: complete)
        let file = folder(home, workspace.root.path).appendingPathComponent(manifest.id.uuidString + ".json")
        try JSONEncoder().encode(manifest).write(to: file, options: .atomic)
        prune(home: home, root: workspace.root.path, keeping: keeping + [manifest.id])
        return manifest
    }

    public static func read(home: URL, root: String, id: UUID) -> Manifest? {
        let file = folder(home, root).appendingPathComponent(id.uuidString + ".json")
        return (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Manifest.self, from: $0) }
    }

    /// A file's content as a snapshot recorded it, by its hash.
    public static func content(home: URL, root: String, hash: String) -> Data? {
        guard hash.count == 64, hash.allSatisfy({ $0.isHexDigit }) else { return nil }
        return try? Data(contentsOf: blob(home, root, hash))
    }

    /// Moves the project from snapshot `from` to snapshot `to`. Only a file still exactly as `from` recorded it is
    /// touched; one that changed since (and is not already as `to` has it) is left alone and reported.
    public static func restore(home: URL, workspace: Workspace, from: UUID, to: UUID) throws -> Restore {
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

    /// Keeps the newest snapshots of a project (and those named), and the contents they still refer to.
    static func prune(home: URL, root: String, keeping: [UUID]) {
        let base = folder(home, root)
        let manager = FileManager.default
        guard let names = try? manager.contentsOfDirectory(atPath: base.path) else { return }
        let manifests = names.filter { $0.hasSuffix(".json") }.map { base.appendingPathComponent($0) }
            .map { ($0, ((try? manager.attributesOfItem(atPath: $0.path))?[.modificationDate] as? Date) ?? .distantPast) }
            .sorted { $0.1 > $1.1 }
        guard manifests.count > keep else { return }
        let kept = Set(keeping.map { $0.uuidString + ".json" })
        var used = Set<String>()
        for (index, (url, _)) in manifests.enumerated() {
            if index < keep || kept.contains(url.lastPathComponent) {
                if let data = try? Data(contentsOf: url), let manifest = try? JSONDecoder().decode(Manifest.self, from: data) { used.formUnion(manifest.files.map(\.hash)) }
            } else { try? manager.removeItem(at: url) }
        }
        let blobs = base.appendingPathComponent("blobs")
        for name in (try? manager.contentsOfDirectory(atPath: blobs.path)) ?? [] where !used.contains(name) {
            try? manager.removeItem(at: blobs.appendingPathComponent(name))
        }
    }
}
