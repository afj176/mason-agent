import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// Which files an AGENTS.md or CLAUDE.md may bring into the prompt (docs/design/review-fixes.md §4). `@path` in a project's
/// file reads files inside the project, after links are followed, and none while the folder isn't trusted; in a personal
/// file it reads files in the user's own folders. A protected file (.env, a private key, Git's own files) is never read,
/// and each file is read once. The same rules and words as Windows (CodeImports.cs) and Linux (imports.cpp).
public final class Imports {
    static let outsideProject = "outside the project", outsideYours = "outside your folders", protected = "a protected file", notTrusted = "this folder isn't trusted"

    private let root: String, trusted: Bool
    /// The user's home folder, where ~/.mason, ~/.codex and ~/.claude are.
    let home: String
    private var read: Set<String> = []
    /// A file was left out only because the folder isn't trusted.
    public private(set) var leftOut = false

    public init(project: String, trusted: Bool, home: String = NSHomeDirectory()) {
        root = Trust.real(project)
        self.trusted = trusted
        self.home = Trust.real(home)
    }

    /// The file `@target` in `from` stands for, or why it is not read; neither when there is no such file or the prompt
    /// has it already.
    func find(_ target: String, from: URL, personal: Bool) -> (file: String?, refused: String?) {
        let folder = realPath(from.deletingLastPathComponent().path)
        let named = target.hasPrefix("~/") ? [home + "/" + target.dropFirst(2)] : target.hasPrefix("/") ? [target, folder + target] : [folder + "/" + target]
        guard let real = named.map(realPath).first(where: Imports.isFile) else { return (nil, nil) }
        guard let inside = (personal ? [home, folder] : [root]).first(where: { Trust.within($0, real) }) else { return (nil, personal ? Imports.outsideYours : Imports.outsideProject) }
        if Imports.guarded(real, below: inside) { return (nil, Imports.protected) }
        if !personal, !trusted { leftOut = true; return (nil, Imports.notTrusted) }
        return read.insert(Trust.key(real)).inserted ? (real, nil) : (nil, nil)
    }

    /// The file to read for an instructions file itself, once; nil when it is not read. A project's may be a link: one that
    /// stays inside is read, one that leads elsewhere only once the folder is trusted, and one to a protected file never.
    func open(_ file: URL, personal: Bool) -> String? {
        let folder = realPath(file.deletingLastPathComponent().path), real = realPath(file.path)
        guard Imports.isFile(real) else { return nil }
        if !personal, Trust.key(real) != Trust.key(folder + "/" + file.lastPathComponent) {
            let inside = Trust.within(root, real)
            if Imports.guarded(real, below: inside ? root : "") { return nil }
            if !inside, !trusted { leftOut = true; return nil }
        }
        return read.insert(Trust.key(real)).inserted ? real : nil
    }

    private static func guarded(_ real: String, below: String) -> Bool {
        real.dropFirst(below.count).split(separator: "/").contains { Workspace.forbidden($0.lowercased()) }
    }

    /// A plain file: reading a pipe or a device could wait for ever.
    private static func isFile(_ path: String) -> Bool {
        var found = stat()
        return stat(path, &found) == 0 && found.st_mode & mode_t(S_IFMT) == mode_t(S_IFREG)
    }
}
