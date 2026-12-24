import Foundation

/// An experiment is a copy of a project in its own Git worktree, started from the project exactly as it stands
/// (uncommitted and untracked files included). Work there does not touch the project; a hunk that turns out well is
/// applied back by the user. Creating one is the user's own operation: the model cannot choose another workspace.
public struct Experiment: Codable, Equatable {
    public var name: String
    /// The project it was started from, and the worktree it lives in.
    public var parent: String
    public var path: String
    public var branch: String
    /// The commit that records the project's state when the experiment began.
    public var revision: String
    public var created: Date
}

public struct ExperimentHunk: Equatable {
    public let id: String
    public let title: String
    /// The patch as Git wrote it. A file need not be UTF-8, and then its text below is only for reading.
    let bytes: Data
    public var patch: String { String(decoding: bytes, as: UTF8.self) }
}

public enum Experiments {
    /// The name on Mason's own commits: where an experiment or a background run started.
    static let ownIdentity = ["-c", "user.name=Mason Experiment", "-c", "user.email=mason@localhost"]

    /// The tree of everything in the checkout now, built in a private index so the user's own index is untouched. With
    /// `.add` the files go through the repository's filters, for a commit the user asked for.
    static func snapshot(_ git: OwnGit, use: GitUse = .look) async throws -> String {
        let index = FileManager.default.temporaryDirectory.appendingPathComponent("mason-index-" + UUID().uuidString).path
        defer { try? FileManager.default.removeItem(atPath: index); try? FileManager.default.removeItem(atPath: index + ".lock") }
        try await git.ask(["read-tree", "HEAD"], index: index)
        try await git.stage(try await git.open().files.map(\.path), index: index, use: use)
        return try await git.line(["write-tree"], index: index)
    }

    /// Adds a worktree for a new branch at `destination`, which must be a new folder outside the project.
    public static func createWorktree(_ project: Workspace, destination: String, branch: String, revision: String = "HEAD") async throws -> String {
        guard revision == "HEAD" || revision.range(of: "^(?:[0-9a-f]{40}|[0-9a-f]{64})$", options: .regularExpression) != nil else { throw MasonError("Invalid base revision.") }
        guard branch.range(of: #"^\w[\w/-]{0,100}$"#, options: .regularExpression) != nil, !branch.contains(".."), !branch.contains("//"), !branch.hasSuffix("/") else { throw MasonError("Use a new Git branch name.") }
        let target = URL(fileURLWithPath: destination).standardizedFileURL
        let parent = target.deletingLastPathComponent()
        var folder: ObjCBool = false
        guard FileManager.default.fileExists(atPath: parent.path, isDirectory: &folder), folder.boolValue else { throw MasonError("The folder that would hold the worktree does not exist.") }
        let real = realPath(parent.path) + "/" + target.lastPathComponent, root = realPath(project.root.path)
        guard !FileManager.default.fileExists(atPath: real), real != root, !(real + "/").hasPrefix(root + "/"), !(root + "/").hasPrefix(real + "/") else {
            throw MasonError("Choose a new worktree path outside the project.")
        }
        try await OwnGit(project.root).ask(["worktree", "add", "-b", branch, "--", real, revision])
        // A Git LFS file that can't be filled in stays the pointer that the repository holds.
        try? await OwnGit(URL(fileURLWithPath: real)).fillPointers()
        return realPath(real)
    }

    // MARK: the record of experiments

    static func saved(_ home: URL) -> SavedFile<[Experiment]> {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        return SavedFile(home.appendingPathComponent("experiments.json"), "The list of experiments", decoder: decoder)
    }
    public static func load(home: URL = DataHome.url) -> [Experiment] { (try? saved(home).read()) ?? [] }
    /// Why the list can't be read, for where it is shown; nil when it can be.
    public static func problem(home: URL = DataHome.url) -> String? { saved(home).problem }

    static func save(_ all: [Experiment], home: URL) throws {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try saved(home).write(encoder.encode(all))
    }

    /// This project's experiments whose worktrees still exist.
    public static func list(_ workspace: Workspace, home: URL = DataHome.url) -> [Experiment] {
        let root = realPath(workspace.root.path)
        return load(home: home).filter { $0.parent == root && FileManager.default.fileExists(atPath: $0.path) }
    }

    // MARK: starting, reading and applying

    /// Starts an experiment beside the project, in `PROJECT-NAME` on the branch `mason/NAME`.
    public static func fork(_ workspace: Workspace, name: String, home: URL = DataHome.url) async throws -> Experiment {
        guard name.range(of: "^[A-Za-z0-9][A-Za-z0-9_-]{0,40}$", options: .regularExpression) != nil else { throw MasonError("Name the experiment with letters, digits, - or _ (up to 41 characters).") }
        let root = realPath(workspace.root.path)
        // Asked before the worktree is made: one that can't be listed would be lost.
        let listed = try saved(home).toChange() ?? []
        guard !listed.contains(where: { $0.parent == root && $0.name.lowercased() == name.lowercased() }) else { throw MasonError("This project already has an experiment named \(name).") }
        guard FileManager.default.fileExists(atPath: root + "/.git") else { throw MasonError("Experiments need a Git repository, and this project is not one.") }
        let revision = try await capture(workspace)
        let destination = URL(fileURLWithPath: root).deletingLastPathComponent().appendingPathComponent(URL(fileURLWithPath: root).lastPathComponent + "-" + name).path
        let path = try await createWorktree(workspace, destination: destination, branch: "mason/" + name, revision: revision)
        let experiment = Experiment(name: name, parent: root, path: path, branch: "mason/" + name, revision: revision, created: Date())
        try save(load(home: home) + [experiment], home: home)
        Trust.trustCopy(of: root, path, home: home)
        return experiment
    }

    /// A commit of the project exactly as it stands, uncommitted and untracked files included, made without touching
    /// the user's branch, index or files. Experiments and background runs start their worktrees from it.
    public static func capture(_ workspace: Workspace, message: String = "Mason experiment starting state") async throws -> String {
        let git = try await OwnGit(workspace.root)
        let head = try await git.line(["rev-parse", "--verify", "HEAD"]), tree = try await snapshot(git)
        guard try await snapshot(git) == tree, try await git.line(["rev-parse", "--verify", "HEAD"]) == head else {
            throw MasonError("The project changed while it was being captured. Try again.")
        }
        return try await git.line(["commit-tree", tree, "-p", head, "-m", message], options: ownIdentity)
    }

    /// A worktree as it is now, and the files that changed in it since the experiment began.
    struct Now {
        let git: OwnGit
        let tree: String
        let paths: [String]
    }

    /// Read once for several uses. `use` is `.add` when what comes of it is a commit the user asked for.
    static func changedNow(_ experiment: Experiment, use: GitUse = .look) async throws -> Now {
        let git = try await OwnGit(Workspace(path: experiment.path).root), tree = try await snapshot(git, use: use)
        return Now(git: git, tree: tree, paths: try await git.names(["diff-tree", "-r", "-z", "--no-renames", "--name-only", experiment.revision, tree]))
    }

    /// The files the experiment has changed since it began.
    public static func changed(_ experiment: Experiment) async throws -> [String] { try await changedNow(experiment).paths }

    /// One file's whole diff since the experiment began.
    static func fileDiff(_ experiment: Experiment, _ now: Now, path: String) async throws -> Data {
        guard !path.hasPrefix("/"), !path.split(separator: "/").contains("..") else { throw MasonError("Name a file inside the worktree.") }
        return try await now.git.bytes(["diff-tree", "-r", "-p", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames", "--binary", experiment.revision, now.tree, "--", path])
    }

    /// Applies everything the experiment changed in one file to the project it came from, or nothing: a file is written when
    /// every change in it fits (docs/design/review-fixes.md §24). `now` is the worktree's state when the caller already has it.
    public static func applyFile(_ experiment: Experiment, path: String) async throws { try await applyFile(experiment, path: path, now: changedNow(experiment)) }

    static func applyFile(_ experiment: Experiment, path: String, now: Now) async throws {
        let diff = try await fileDiff(experiment, now, path: path), parent = try await OwnGit(Workspace(path: experiment.parent).root)
        guard !diff.isEmpty else { throw MasonError("\(path) has no changes to apply.") }
        var applied = try await copy(path, of: experiment, now, to: parent.root)
        if applied == nil { applied = try await write(diff, path: path, to: parent) }
        guard applied == true else { throw MasonError("\(path) changed in the project since, so its changes do not fit and nothing was changed.") }
    }

    /// False when it does not fit. Git checks the whole patch before it writes, and the user's index is left alone. Where a
    /// change fits in several places Git takes the nearest, which need not be the one that was changed, so that is not left to it.
    private static func write(_ patch: Data, path: String, to parent: OwnGit) async throws -> Bool {
        let file = parent.root.appendingPathComponent(path).path
        func current() -> Data? {
            // Of a link, Git holds where it leads.
            if let link = try? FileManager.default.destinationOfSymbolicLink(atPath: file) { return Data(link.utf8) }
            return FileManager.default.contents(atPath: file)
        }
        guard PatchPlaces.fits(patch, in: current),
              try await parent.run(["apply", "--check", "--whitespace=nowarn", "-"], input: patch).code == 0 else { return false }
        try await parent.ask(["apply", "--whitespace=nowarn", "-"], input: patch)
        return true
    }

    /// A Git LFS file is copied as it is: the repository holds only a pointer to it, and that is no text a patch could change.
    /// Nil when this is not such a file, false when the project's file is no longer the one the experiment began with.
    private static func copy(_ path: String, of experiment: Experiment, _ now: Now, to parent: URL) async throws -> Bool? {
        let began = try await now.git.pointers([path], in: experiment.revision)[path]
        if began == nil { guard try await now.git.pointers([path], in: now.tree)[path] != nil else { return nil } }
        let source = now.git.root.appendingPathComponent(path), target = parent.appendingPathComponent(path), folder = target.deletingLastPathComponent(), files = FileManager.default
        let same: Bool
        if let began { same = OwnGit.isRegular(target) && (began.isContent(of: target) || files.contents(atPath: target.path).flatMap(LfsPointer.init) == began) }
        else if let text = try await now.git.stored([path], in: experiment.revision)[path] { same = OwnGit.isRegular(target) && files.contents(atPath: target.path) == text }
        else { same = !OwnGit.isFile(target) && !files.fileExists(atPath: target.path) }
        // A linked folder must not lead out of the project.
        var near = folder
        while !files.fileExists(atPath: near.path), near.path.count > parent.path.count { near.deleteLastPathComponent() }
        guard same, (realPath(near.path) + "/").hasPrefix(realPath(parent.path) + "/") else { return false }
        guard OwnGit.isFile(source) else { try files.removeItem(at: target); return true }
        try files.createDirectory(at: folder, withIntermediateDirectories: true)
        let mode = try files.attributesOfItem(atPath: (began == nil ? source : target).path)[.posixPermissions]
        try Data(contentsOf: source, options: .mappedIfSafe).write(to: target, options: .atomic)
        if let mode { try files.setAttributes([.posixPermissions: mode], ofItemAtPath: target.path) }
        return true
    }

    /// One file's changes, a hunk at a time. A file that was added, deleted or changed mode comes as one piece.
    public static func hunks(_ experiment: Experiment, path: String) async throws -> [ExperimentHunk] { try await hunks(experiment, path: path, now: changedNow(experiment)) }

    static func hunks(_ experiment: Experiment, path: String, now: Now) async throws -> [ExperimentHunk] {
        let diff = try await fileDiff(experiment, now, path: path)
        if diff.isEmpty { return [] }
        func hunk(_ title: String, _ patch: Data) -> ExperimentHunk { ExperimentHunk(id: fingerprint(patch), title: title, bytes: patch) }
        let starts = PatchPlaces.starts(diff), header = diff[..<(starts.first ?? diff.endIndex)], about = String(decoding: header, as: UTF8.self)
        if starts.isEmpty || ["\nnew file mode ", "\ndeleted file mode ", "\nold mode "].contains(where: about.contains) { return [hunk("Whole file · " + path, diff)] }
        return starts.enumerated().map { index, start in
            let end = index + 1 < starts.count ? starts[index + 1] : diff.endIndex, part = diff[start..<end]
            return hunk(String(decoding: part.prefix { $0 != 10 }, as: UTF8.self), header + part)
        }
    }

    /// Applies one hunk to the project the experiment came from. The hunk's context is checked first, and the user's
    /// index is left alone. The id is refused when the experiment has changed since the hunk was read.
    public static func apply(_ experiment: Experiment, path: String, hunk id: String) async throws {
        guard let chosen = try await hunks(experiment, path: path).first(where: { $0.id == id }) else { throw MasonError("The experiment changed, or there is no hunk \(id) in \(path). Read the diff again.") }
        guard try await write(chosen.bytes, path: path, to: OwnGit(Workspace(path: experiment.parent).root)) else { throw MasonError("The hunk does not fit the project as it is now, so nothing was changed.") }
    }

    /// A short name for a patch's exact text (FNV-1a), so a hunk that has changed is not applied by an old name.
    static func fingerprint(_ text: String) -> String { fingerprint(Data(text.utf8)) }
    static func fingerprint(_ bytes: Data) -> String {
        var hash: UInt64 = 0xcbf2_9ce4_8422_2325
        for byte in bytes { hash ^= UInt64(byte); hash = hash &* 0x0000_0100_0000_01b3 }
        return String(String(hash, radix: 16).suffix(8))
    }

    // MARK: the /experiment command, shared by the command line and the app

    public static let usage = """
        /experiment                       List this project's experiments and what each has changed
        /experiment new NAME              Copy the project as it stands into a worktree beside it (PROJECT-NAME, branch mason/NAME)
        /experiment diff NAME [PATH]      The files an experiment changed, or one file's hunks with their ids
        /experiment apply NAME PATH ID    Apply one hunk to this project (or "all" for every hunk of the file)
        /experiment forget NAME           Drop the record; the worktree and branch are left for you to remove
        """

    public static func command(_ rest: String, workspace: Workspace, home: URL = DataHome.url) async throws -> String {
        let words = rest.split(separator: " ", omittingEmptySubsequences: true).map(String.init)
        let all = list(workspace, home: home)
        func named(_ name: String?) throws -> Experiment {
            if let problem = problem(home: home) { throw MasonError(problem) }
            guard let name, let found = all.first(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("No experiment named \(name ?? "") in this project. /experiment lists them.") }
            return found
        }
        switch words.first?.lowercased() {
        case nil, "list":
            if let problem = problem(home: home) { return problem }
            if all.isEmpty { return "No experiments. /experiment new NAME copies this project, as it stands, into a worktree beside it." }
            var lines: [String] = []
            for experiment in all {
                let files = (try? await changed(experiment)) ?? []
                lines.append("\(experiment.name)  ·  \(experiment.path)  ·  \(files.count) file\(files.count == 1 ? "" : "s") changed" + (files.isEmpty ? "" : ": " + files.prefix(8).joined(separator: ", ") + (files.count > 8 ? ", …" : "")))
            }
            return lines.joined(separator: "\n")
        case "new":
            guard words.count == 2 else { throw MasonError("Use /experiment new NAME.") }
            let made = try await fork(workspace, name: words[1], home: home)
            return "Started the experiment \(made.name) in \(made.path) on the branch \(made.branch), from this project as it stands.\nWork on it with: mason --workspace \(Shell.quote(made.path))"
        case "diff":
            let experiment = try named(words.count > 1 ? words[1] : nil)
            if words.count == 2 {
                let files = try await changed(experiment)
                return files.isEmpty ? "\(experiment.name) has changed nothing yet." : "\(experiment.name) changed:\n" + files.joined(separator: "\n") + "\n/experiment diff \(experiment.name) PATH shows a file's hunks."
            }
            let path = words.dropFirst(2).joined(separator: " ")
            let found = try await hunks(experiment, path: path)
            if found.isEmpty { return "\(experiment.name) has not changed \(path)." }
            return found.map { "hunk \($0.id)  \($0.title)\n" + String($0.patch.prefix(6000)) }.joined(separator: "\n") + "\nApply one with /experiment apply \(experiment.name) \(path) ID."
        case "apply":
            guard words.count >= 4 else { throw MasonError("Use /experiment apply NAME PATH ID.") }
            let experiment = try named(words[1])
            let path = words[2..<(words.count - 1)].joined(separator: " "), id = words[words.count - 1]
            if id.lowercased() == "all" {
                let now = try await changedNow(experiment), found = try await hunks(experiment, path: path, now: now)
                guard !found.isEmpty else { throw MasonError("\(experiment.name) has not changed \(path).") }
                try await applyFile(experiment, path: path, now: now)
                return "Applied \(found.count) hunk\(found.count == 1 ? "" : "s") of \(path) from \(experiment.name) to this project."
            }
            try await apply(experiment, path: path, hunk: id)
            return "Applied hunk \(id) of \(path) from \(experiment.name) to this project."
        case "forget":
            let experiment = try named(words.count > 1 ? words[1] : nil)
            try save(load(home: home).filter { $0 != experiment }, home: home)
            return "Forgot \(experiment.name). Its worktree is still at \(experiment.path); remove it with: git worktree remove \(Shell.quote(experiment.path))"
        default:
            return usage
        }
    }
}
