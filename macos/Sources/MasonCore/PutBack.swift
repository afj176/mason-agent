import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// A file that Undo, Redo or Rewind left as it is although nobody changed it since the run, and why.
public struct NotPutBack: Equatable, Sendable {
    public let path: String
    public let why: String

    static let mayBeYours = "it may be yours, so it stays"
    static let folderInPlace = "a folder is in its place"
    static let notWritten = "it could not be written"
    static let notRemoved = "it could not be removed"
    static let copyMissing = "its saved copy is missing"
    static let notRead = "Mason could not read it any more"

    /// "a.txt (a folder is in its place), b.txt (it could not be written)", at most five of them.
    public static func list(_ files: [NotPutBack]) -> String {
        let named = files.prefix(5).map { "\($0.path) (\($0.why))" }.joined(separator: ", ")
        return files.count > 5 ? "\(named) and \(files.count - 5) more" : named
    }
    /// "Could not be put back: …."; nothing when there is nothing to name.
    public static func words(_ files: [NotPutBack]) -> String { files.isEmpty ? "" : "Could not be put back: " + list(files) + "." }
}

/// A file that Mason could not read any more after a step of a request, because it was too large by then, a link or locked.
public struct UnreadFile: Codable, Equatable, Sendable {
    public var path: String
    /// The SHA-256 of what was in it before.
    public var before: String
}

/// Moves files from how a run left them to how they were before it, or back again (docs/design/review-fixes.md §2–3).
/// Only a file that is still as expected is touched, one that can't be moved does not stop the others, and a file that
/// Mason can't be sure the run made is not deleted.
enum PutBack {
    struct Result {
        var done: [String] = []
        /// Changed since, so left alone.
        var changed: [String] = []
        var left: [NotPutBack] = []
        /// Of `done`, the files that are now as you saved them while the request worked.
        var saved: [String] = []
    }
    private enum End { case done, changed, left(String) }

    /// Each change comes with the start of the request that first changed its file.
    static func move(_ changes: [(change: FileChange, started: Date?)], redo: Bool = false, blobs: BlobStore, in workspace: Workspace) -> Result {
        var ends = [End](repeating: .changed, count: changes.count)
        // Files that go come first: then a folder can take the place of a file, a file that of a folder, and a name that
        // changed only its letter case is free again.
        for going in [true, false] {
            for (index, item) in changes.enumerated() where (redo ? item.change.deleted : item.change.created) == going {
                ends[index] = move(item.change, started: item.started, redo: redo, blobs: blobs, in: workspace)
            }
        }
        var result = Result()
        for (item, end) in zip(changes, ends) {
            switch end {
            case .done:
                result.done.append(item.change.path)
                if !redo, item.change.startsOver == true, !item.change.created { result.saved.append(item.change.path) }
            case .changed: result.changed.append(item.change.path)
            case .left(let why): result.left.append(NotPutBack(path: item.change.path, why: why))
            }
        }
        return result
    }

    private static func move(_ change: FileChange, started: Date?, redo: Bool, blobs: BlobStore, in workspace: Workspace) -> End {
        let from: Data?, to: Data?
        do {
            let before = try change.beforeBytes(blobs), after = try change.afterBytes(blobs)
            (from, to) = redo ? (before, after) : (after, before)
        } catch { return .left(NotPutBack.copyMissing) }
        guard let url = try? workspace.resolve(change.path) else { return .left(to == nil ? NotPutBack.notRemoved : NotPutBack.notWritten) }
        var isFolder: ObjCBool = false
        let isThere = FileManager.default.fileExists(atPath: url.path, isDirectory: &isFolder), isFile = isThere && !isFolder.boolValue
        let current = isFile ? try? Data(contentsOf: url) : nil
        // A file that can't be read, and a link that leads nowhere, are something else than what the run left.
        if isFile ? current == nil : !isThere && (try? FileManager.default.attributesOfItem(atPath: url.path)) != nil { return .changed }
        if current == to { return .done }
        guard current == from else { return .changed }
        guard let to else {
            guard redo || madeByRun(change, started: started, at: url) else { return .left(NotPutBack.mayBeYours) }
            return (try? FileManager.default.removeItem(at: url)) == nil ? .left(NotPutBack.notRemoved) : .done
        }
        if isFolder.boolValue, !makeWay(url) { return .left(NotPutBack.folderInPlace) }
        guard (try? workspace.write(change.path, data: to)) != nil else { return .left(NotPutBack.notWritten) }
        if !isFile, change.executable == true { Workspace.setExecutable(url, true) }
        return .done
    }

    /// Which of these files are not as they were before the run. Nobody knows what the run did to them, so they stay.
    static func changed(_ unread: [UnreadFile]?, in project: String) -> [NotPutBack] {
        guard let unread, !unread.isEmpty, let root = (try? Workspace(path: project))?.root else { return [] }
        var look = Snapshot.Look(root: root)
        return unread.filter { file in
            guard case .there(let now) = look.look(at: file.path) else { return true }
            return StoredSnapshots.hash(now.data) != file.before
        }.map { NotPutBack(path: $0.path, why: NotPutBack.notRead) }
    }

    /// Whether Mason knows that the run made the file at `url`. An edit tool makes its files itself. What an earlier
    /// version of Mason noted of a command only says that the file was not on its list, so there the disk is asked.
    private static func madeByRun(_ change: FileChange, started: Date?, at url: URL) -> Bool {
        if let made = change.made { return made }
        guard change.byCommand == true else { return true }
        guard let started, let born = Snapshot.born(url.path) else { return false }
        // A session keeps its times in whole seconds.
        return born >= started.addingTimeInterval(1)
    }

    /// Removes a folder in which nothing but empty folders is left. With anything else in it, it stays as it is.
    private static func makeWay(_ folder: URL) -> Bool {
        guard let inside = try? FileManager.default.subpathsOfDirectory(atPath: folder.path) else { return false }
        let all = [folder.path] + inside.map { folder.path + "/" + $0 }
        func isFolder(_ path: String) -> Bool { (try? FileManager.default.attributesOfItem(atPath: path))?[.type] as? FileAttributeType == .typeDirectory }
        guard all.allSatisfy(isFolder) else { return false }
        // The deepest first. rmdir never takes a folder that holds something.
        return all.sorted { $0.utf8.count > $1.utf8.count }.allSatisfy { rmdir($0) == 0 }
    }
}

extension FileChange {
    /// Whether this change left the file with these bytes; nil stands for no file.
    func left(_ data: Data?) -> Bool {
        guard let data, !deleted else { return data == nil && deleted }
        guard let afterBlob else { return data == Data(after.utf8) }
        return afterBlob == StoredSnapshots.hash(data)
    }

    /// Whether this change found the file as the earlier one left it.
    func follows(_ earlier: FileChange) -> Bool {
        if created || earlier.deleted { return created && earlier.deleted }
        if beforeBlob == nil, earlier.afterBlob == nil { return (before ?? "").utf8.elementsEqual(earlier.after.utf8) }
        let found = beforeBlob ?? StoredSnapshots.hash(Data((before ?? "").utf8))
        return found == earlier.afterBlob ?? StoredSnapshots.hash(Data(earlier.after.utf8))
    }

    /// Whether this change and the earlier one are one. What Mason does after a change of yours in the Design tab is not.
    func goesOn(from earlier: FileChange) -> Bool { follows(earlier) && (earlier.yours == nil || yours == true) }

    /// This change and a later one of the same file as one: how the file was at first, and how it is now. When the later one
    /// did not find it as this one left it, you saved it in between, and the change begins at your version.
    func then(_ later: FileChange) -> FileChange {
        guard later.startsOver != true, later.goesOn(from: self) else {
            var new = later
            // The Design tab changes nothing while a request works, so what you saved before that you saved after the run.
            if later.yours == nil { new.startsOver = true } else { new.yours = false }
            return new
        }
        var all = self
        all.after = later.after; all.afterBlob = later.afterBlob; all.afterMissing = later.afterMissing
        if later.byCommand == true { all.byCommand = true }
        if later.created || later.deleted { all.executable = later.executable }
        if later.created { all.made = later.made }
        all.yours = later.yours.map { $0 && yours == true }
        return all
    }
}

extension Turn {
    /// Adds what one step did to a file. The first "before" of each file stays, so undo returns to the state the request
    /// started from, or to the version you saved while it worked.
    mutating func add(_ change: FileChange) {
        if let index = changes.firstIndex(where: { $0.path == change.path }) { changes[index] = changes[index].then(change) } else { changes.append(change) }
    }

    mutating func note(executable path: String) {
        if let index = changes.firstIndex(where: { $0.path == path }) { changes[index].executable = true }
    }

    /// Keeps which files can't be read any more after a step, and what was in them. One that this request had changed before
    /// is compared with that change instead.
    mutating func note(unread files: Snapshot.Files) {
        let changed = Set(changes.map(\.path)), noted = Dictionary((unread ?? []).map { ($0.path, $0) }) { first, _ in first }
        let now = files.unread.subtracting(changed).sorted().compactMap { path in
            noted[path] ?? files.entries[path].map { UnreadFile(path: path, before: StoredSnapshots.hash($0.data)) }
        }
        unread = now.isEmpty ? nil : now
    }
}

extension Session {
    /// The latest request with files that Undo puts back or has to name.
    func nextToUndo() -> Int? {
        turns.lastIndex { !$0.undone && (!$0.changes.isEmpty || !PutBack.changed($0.unread, in: workspace).isEmpty) }
    }

    /// The request that was undone last. An earlier version did not write down the order: then it is the earliest of the
    /// last ones undone in a row, so that each finds its files as it did the first time.
    func nextToRedo() -> Int? {
        let changed = turns.indices.filter { !turns[$0].changes.isEmpty }, undone = changed.filter { turns[$0].undone }
        if let last = undone.compactMap({ turns[$0].undoNumber }).max() { return undone.first { turns[$0].undoNumber == last } }
        guard let latest = undone.last, var at = changed.firstIndex(of: latest) else { return nil }
        while at > 0, turns[changed[at - 1]].undone { at -= 1 }
        return changed[at]
    }
}
