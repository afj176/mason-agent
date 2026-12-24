import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

// The files of an experiment or a background run, brought into the project they came from (docs/design/review-fixes.md §24).

/// Where one of these files goes.
private struct Place {
    let root: URL, url: URL
    let kind: FileAttributeType?
    /// Whether something has exactly this name. Where letter case makes no difference, a file answers to other names too.
    let isThere: Bool

    init(_ path: String, in root: URL) {
        self.root = root; url = root.appendingPathComponent(path); kind = OwnGit.kind(url)
        let names = try? FileManager.default.contentsOfDirectory(atPath: url.deletingLastPathComponent().path)
        isThere = names?.contains(url.lastPathComponent) ?? false
    }
    var isFile: Bool { isThere && kind == .typeRegular }
    var isEmpty: Bool { (try? FileManager.default.contentsOfDirectory(atPath: url.path))?.isEmpty == true }
    /// Whether the project has the file, or the link, that the experiment has.
    func isLike(_ copy: URL) -> Bool {
        isThere && (kind == .typeRegular || kind == .typeSymbolicLink) && OwnGit.kind(copy) == kind && FileManager.default.contentsEqual(atPath: copy.path, andPath: url.path)
    }

    /// A linked folder must not lead out of the project.
    private func checkFolder() throws {
        var near = url.deletingLastPathComponent()
        while !FileManager.default.fileExists(atPath: near.path), near.path.count > root.path.count { near.deleteLastPathComponent() }
        guard (realPath(near.path) + "/").hasPrefix(realPath(root.path) + "/") else { throw MasonError("its folder in the project is a link to another place.") }
    }

    /// `executable` is nil when the experiment left that as it was.
    func write(_ content: Data, executable: Bool?) throws {
        try checkFolder()
        if kind == .typeDirectory { rmdir(url.path) }
        try Workspace.put(content, at: url)
        if let executable { setExecutable(executable) }
    }

    /// Everyone who may read the file may run it then, or nobody.
    func setExecutable(_ on: Bool) {
        let files = FileManager.default
        guard let mode = ((try? files.attributesOfItem(atPath: url.path))?[.posixPermissions] as? NSNumber)?.intValue else { return }
        try? files.setAttributes([.posixPermissions: on ? mode | (mode & 0o444) >> 2 : mode & ~0o111], ofItemAtPath: url.path)
    }

    /// Its folder goes with it when it was the last file there, unless the experiment kept the folder. rmdir never takes one
    /// that holds something.
    func remove(keptIn copy: URL) throws {
        try checkFolder()
        try FileManager.default.removeItem(at: url)
        var folder = url.deletingLastPathComponent(), kept = copy.deletingLastPathComponent()
        while folder.path.count > root.path.count, OwnGit.kind(kept) != .typeDirectory, rmdir(folder.path) == 0 { folder.deleteLastPathComponent(); kept.deleteLastPathComponent() }
    }
}

extension Experiments {
    public static func applyFile(_ experiment: Experiment, path: String) async throws {
        try await applyFile(experiment, path: path, now: changedNow(experiment), to: OwnGit(Workspace(path: experiment.parent).root))
    }

    /// Applies everything the experiment changed in one file to the project it came from, or nothing. A file that the project
    /// still has as the experiment found it, or doesn't have, is taken over byte for byte. One that changed there since takes
    /// the changes when every one fits. The user's index is left alone.
    static func applyFile(_ experiment: Experiment, path: String, now: Now, to parent: OwnGit) async throws {
        guard let file = now.files.first(where: { $0.path == path }) else { throw MasonError("\(path) has no changes to apply.") }
        let copy = now.git.root.appendingPathComponent(path), place = Place(path, in: parent.root)
        let executable: Bool? = file.ended.flatMap { !$0.isPlain || $0.mode == file.began?.mode ? nil : $0.mode == "100755" }
        // The project may have these changes already.
        if file.ended == nil, !place.isThere || (file.isPlain && place.kind == .typeDirectory) { return }
        if file.ended != nil, place.isLike(copy) {
            if let executable { place.setExecutable(executable) }
            return
        }
        guard file.isPlain else {
            // A link or a submodule: Git puts it in place.
            let diff = try await fileDiff(experiment, now, path: path)
            guard try await parent.run(["apply", "--check", "--whitespace=nowarn", "-"], input: diff).code == 0 else { throw misfit(path) }
            guard try await parent.run(["apply", "--whitespace=nowarn", "-"], input: diff).code == 0 else { throw MasonError("\(path) could not be \(file.ended == nil ? "deleted" : "written").") }
            return
        }
        let isAsFound = try await isAsFound(file, place, experiment, now, parent)
        if isAsFound, file.ended == nil { return try attempt(path, "deleted") { try place.remove(keptIn: copy) } }
        if isAsFound {
            guard place.kind != .typeDirectory || place.isEmpty else { throw MasonError("\(path) · a folder with other files is in its place, so nothing was changed.") }
            guard let content = try? Data(contentsOf: copy, options: .mappedIfSafe) else { throw unreadable(path) }
            return try attempt(path, "written") { try place.write(content, executable: executable) }
        }
        // A Git LFS file is only a pointer in the repository, and that is no text a patch could change.
        for revision in [experiment.revision, now.tree] { guard try await now.git.pointers([path], in: revision).isEmpty else { throw misfit(path) } }
        guard file.ended != nil, place.isFile else {
            let isFiltered = try await place.isFile ? parent.isFiltered(path) : false
            throw misfit(path, isFiltered: isFiltered)
        }
        guard let current = FileManager.default.contents(atPath: place.url.path) else { throw unreadable(path) }
        guard let text = PatchPlaces.applied(try await fileDiff(experiment, now, path: path), to: current, asFound: false) else {
            let isFiltered = try await parent.isFiltered(path)
            throw misfit(path, isFiltered: isFiltered)
        }
        try attempt(path, "written") { try place.write(text, executable: executable) }
    }

    /// Why a file's changes can't go in. What the repository holds of a file with a filter is not what the folder holds,
    /// whether or not the file changed.
    private static func misfit(_ path: String, isFiltered: Bool = false) -> MasonError {
        MasonError("\(path) \(isFiltered ? "goes through a Git filter" : "changed in the project since"), so its changes do not fit and nothing was changed.")
    }
    private static func unreadable(_ path: String) -> MasonError { MasonError("\(path) can't be read, so nothing was changed.") }

    /// Applies one hunk to the project the experiment came from. The hunk's context is checked first, and the user's
    /// index is left alone. The id is refused when the experiment has changed since the hunk was read.
    public static func apply(_ experiment: Experiment, path: String, hunk id: String) async throws {
        let now = try await changedNow(experiment), parent = try await OwnGit(Workspace(path: experiment.parent).root)
        guard let chosen = try await hunks(experiment, path: path, now: now).first(where: { $0.id == id }), let file = now.files.first(where: { $0.path == path }) else {
            throw MasonError("The experiment changed, or there is no hunk \(id) in \(path). Read the diff again.")
        }
        if PatchPlaces.isOnePiece(chosen.bytes) || !file.isPlain { return try await applyFile(experiment, path: path, now: now, to: parent) }
        let place = Place(path, in: parent.root), isAsFound = try await isAsFound(file, place, experiment, now, parent)
        guard place.isFile, let current = FileManager.default.contents(atPath: place.url.path), let text = PatchPlaces.applied(chosen.bytes, to: current, asFound: isAsFound) else {
            throw MasonError("The hunk does not fit the project as it is now, so nothing was changed.")
        }
        try attempt(path, "written") { try place.write(text, executable: nil) }
    }

    private static func attempt(_ path: String, _ what: String, _ body: () throws -> Void) throws {
        do { try body() } catch { throw MasonError("\(path) could not be \(what): \(ToolFailure.words(error))") }
    }

    /// Whether the project still has a file as the experiment found it, or still has none.
    private static func isAsFound(_ file: OwnGit.Changed, _ place: Place, _ experiment: Experiment, _ now: Now, _ parent: OwnGit) async throws -> Bool {
        // A folder that is there by now makes way when it is empty.
        guard let began = file.began else { return place.kind == nil || place.kind == .typeDirectory }
        guard place.isFile else { return false }
        if let pointer = try await now.git.pointers([file.path], in: experiment.revision)[file.path], pointer.isContent(of: place.url) { return true }
        return try await parent.isStill(began, at: file.path)
    }
}
