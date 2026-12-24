import Foundation

/// What apply_patch is going to write (docs/design/harness-parity.md §6): every section is worked out before any file is
/// touched, each on what the ones before it left, so a patch may have several sections for one file (docs/design/review-fixes.md §24).
struct PatchPlan {
    /// A file the patch touches: as it is on disk, and as the sections so far leave it (nil: no such file).
    struct Planned {
        let key: String
        let path: String
        let before: String?
        var after: String?
        /// Where the file comes from, when it moves here.
        var movedFrom: String?
        /// It only gets other capitals in its name, and the disk opens it under both names.
        var isRenamed = false

        /// What the question calls it: "Edit src/a.txt".
        var title: String {
            if after == nil { return "Delete " + path }
            return (before == nil ? "Create " : "Edit ") + path
        }
    }
    private(set) var files: [Planned] = []

    /// `seen` is what the model last saw of each file: one that changed on disk since is shown to it instead.
    init(_ patch: String, workspace: Workspace, seen: inout [String: String]) throws {
        do {
            for op in try ApplyPatch.parse(patch) { try add(op, workspace: workspace, seen: &seen) }
        } catch let invalid as ApplyPatch.Invalid { throw MasonError(invalid.description) }
        files.removeAll { file in
            guard let before = file.before, let after = file.after else { return file.before == nil && file.after == nil }
            return before.utf8.elementsEqual(after.utf8)
        }
        if files.isEmpty { throw MasonError("The patch changes nothing.") }
        for file in files where (file.after?.utf8.count ?? 0) > Workspace.maxFileBytes { throw MasonError("\(file.path) would be larger than 2 MiB. Nothing was changed.") }
        // A file that moves is written at its new place before it goes from the old one, so it is never nowhere. Only what
        // stands where a folder has to be, or has the new name in other capitals, goes first.
        let written = files.filter { $0.after != nil }, gone = files.filter { $0.after == nil }
        let inTheWay = gone.filter { file in
            written.contains { $0.key.hasPrefix(file.key + "/") || $0.key.lowercased() == file.key.lowercased() }
        }.map(\.key)
        files = gone.filter { inTheWay.contains($0.key) } + written + gone.filter { !inTheWay.contains($0.key) }
    }

    private mutating func open(_ path: String, workspace: Workspace, seen: inout [String: String]) throws -> Int {
        let key = Agent.scopePath(path, workspace: workspace)
        if let at = files.firstIndex(where: { $0.key == key }) { return at }
        let before: String? = workspace.exists(path) ? try workspace.read(path) : nil
        if let before, let saw = seen[key], saw != before {
            seen[key] = before
            throw MasonError(FileTools.staleMessage(path: path, current: before, near: nil))
        }
        files.append(Planned(key: key, path: path, before: before, after: before))
        return files.count - 1
    }

    private mutating func add(_ op: ApplyPatch.FileOp, workspace: Workspace, seen: inout [String: String]) throws {
        let at = try open(op.path, workspace: workspace, seen: &seen)
        switch op.kind {
        case .add:
            guard files[at].after == nil else { throw MasonError("\(op.path) already exists; change it with *** Update File. Nothing was changed.") }
            files[at].after = op.lines.joined(separator: "\n") + "\n"
        case .delete:
            guard files[at].after != nil else { throw MasonError("\(op.path) does not exist. Nothing was changed.") }
            files[at].after = nil
        case .update:
            guard let text = files[at].after else { throw MasonError("\(op.path) does not exist; create it with *** Add File. Nothing was changed.") }
            let after: String
            do { after = try ApplyPatch.apply(op, to: text) } catch let invalid as ApplyPatch.Invalid {
                seen[files[at].key] = files[at].before
                throw MasonError(invalid.description + " Nothing was changed.")
            }
            guard let to = op.moveTo, case let key = Agent.scopePath(to, workspace: workspace), key != files[at].key else { files[at].after = after; return }
            _ = try workspace.resolve(to)
            if workspace.isSame(files[at].key, inOtherCapitals: key) { files.append(Planned(key: key, path: to, before: nil, after: nil, isRenamed: true)) }
            // The place may be one that an earlier section left empty.
            guard files.first(where: { $0.key == key }).map({ $0.after == nil }) ?? !workspace.exists(to) else { throw MasonError("\(to) already exists. Nothing was changed.") }
            let moved = try open(to, workspace: workspace, seen: &seen)
            files[at].after = nil; files[moved].after = after; files[moved].movedFrom = files[at].movedFrom ?? op.path
        }
    }
}

extension Workspace {
    /// Whether another name is this file's own in other capitals. Most Mac disks open a file under any mix of them, and only
    /// its folder tells which name it has.
    func isSame(_ path: String, inOtherCapitals other: String) -> Bool {
        let folder = (path as NSString).deletingLastPathComponent, name = (other as NSString).lastPathComponent
        guard path.lowercased() == other.lowercased(), folder == (other as NSString).deletingLastPathComponent, exists(other) else { return false }
        let names = (try? resolve(other)).flatMap { try? FileManager.default.contentsOfDirectory(atPath: $0.deletingLastPathComponent().path) }
        return names?.contains(name) == false
    }
}

extension Agent {
    /// Writes what a patch came to, and returns what is said about each file. When one can't be written, the ones before it
    /// are there already, and the model has to know which (docs/design/review-fixes.md §24).
    func writePatch(_ planned: [PatchPlan.Planned], workspace: Workspace, session: inout Session) throws -> [String] {
        var said: [String] = []
        // A script stays one where it moves to, and when Undo brings it back.
        let executable = planned.map { workspace.isExecutable($0.after == nil ? $0.path : $0.movedFrom) }
        for (index, file) in planned.enumerated() {
            do {
                if let after = file.after { try workspace.write(file.path, after) } else { try workspace.delete(file.path) }
            } catch where index > 0 {
                let missing = planned[index...].map(\.path).joined(separator: ", ")
                throw MasonError("\(file.path) could not be \(file.after == nil ? "deleted" : "written"): \(ToolFailure.words(error))\nNot changed: \(missing).\nChanged before that:\n" + said.joined(separator: "\n"))
            }
            seen[file.key] = file.after
            if let after = file.after {
                if executable[index], let moved = try? workspace.resolve(file.path) { Workspace.setExecutable(moved, true) }
                record(path: file.key, before: file.before, after: after, session: &session)
                said.append(Agent.changeResult(file.before == nil ? "Created" : "Edited", path: file.path, before: file.before, after: after, loose: false))
            } else {
                recordDeleted(path: file.key, before: file.before, session: &session)
                said.append("Deleted \(file.path).")
            }
            if executable[index] { session.turns[session.turns.count - 1].note(executable: file.key) }
        }
        return said
    }
}
