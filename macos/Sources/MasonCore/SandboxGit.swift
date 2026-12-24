import Foundation

/// What a command in the sandbox may not write for Git's sake (docs/design/review-fixes.md §4): the files that tell Git
/// where to look and what to run, in the project, in the repositories inside it and in the one a worktree belongs to. Git
/// reads them outside the sandbox too, so what a command put there would run without it. The same files as on Linux
/// (sandbox_git.cpp).
struct SandboxGit: Equatable {
    /// Neither written nor removed; one that isn't there can't be made.
    private(set) var files: [String] = []
    /// The folders those are in, up to the repository's own .git: none can be moved away with them.
    private(set) var folders: [String] = []
    /// Mason's data folder, where the copies of background runs are.
    private let data: [String]

    /// In a repository's own folder: its settings, those of one worktree, where the part worktrees share is, and its hooks.
    static let names = ["config", "config.worktree", "commondir", "hooks"]
    /// How much of the project is looked through for repositories: the nearest folders, and the nearest repositories.
    static let mostFolders = 1000, mostRepositories = 100

    init(project: String, data: String? = nil) {
        self.data = data.map { [$0, realPath($0)] } ?? []
        // Without a repository a command can't start one: Git would take the project for it from then on.
        if !add(repository: project) { add(project + "/.git") }
        // What the project ignores is left out: a build's own downloads come and go.
        let ignore = IgnoreRules(root: URL(fileURLWithPath: project))
        var inside = [""], next = 0, repositories = 0
        while next < inside.count, next < SandboxGit.mostFolders {
            let folder = inside[next]
            next += 1
            for name in SandboxGit.folders(in: project + "/" + folder) where name != ".git" {
                let path = folder.isEmpty ? name : folder + "/" + name
                if ignore.ignored(path, isFolder: true, parentsChecked: true) { continue }
                inside.append(path)
                if repositories < SandboxGit.mostRepositories, add(repository: project + "/" + path) { repositories += 1 }
            }
        }
    }

    /// Whether a path is one of these files, in whichever repository.
    static func covers(_ path: String) -> Bool {
        let parts = path.split(separator: "/").map(String.init)
        guard let git = parts.lastIndex(of: ".git") else { return false }
        return git == parts.count - 1 || names.contains(parts[parts.count - 1]) || parts[(git + 1)...].contains("hooks")
    }

    private mutating func add(_ path: String) { if !files.contains(path) { files.append(path) } }

    /// Files in a folder of Git's own, and that folder with those above it up to the .git; Git data kept elsewhere is one
    /// folder.
    private mutating func add(_ names: [String], in folder: String) {
        for name in names { add(folder + "/" + name) }
        var above = [folder]
        while let last = above.last, !last.hasSuffix("/.git"), last.contains("/") { above.append(String(last[..<last.lastIndex(of: "/")!])) }
        for each in above.last!.hasSuffix("/.git") ? above : [folder] where !folders.contains(each) { folders.append(each) }
    }

    /// False when the folder is no repository's.
    @discardableResult
    private mutating func add(repository folder: String) -> Bool {
        let git = folder + "/.git"
        var isFolder: ObjCBool = false
        guard FileManager.default.fileExists(atPath: git, isDirectory: &isFolder) else { return false }
        var own = git
        if !isFolder.boolValue {
            // A worktree's and a submodule's .git is a file that says where the folder is.
            add(git)
            guard let named = SandboxGit.path(in: git, after: "gitdir:", from: folder) else { return true }
            own = named
        }
        let shared = SandboxGit.path(in: own + "/commondir", after: "", from: own) ?? own
        // The sandbox knows files by their real path.
        for place in [own, realPath(own), realPath(shared)] { add(SandboxGit.names, in: place) }
        for name in SandboxGit.folders(in: realPath(shared) + "/worktrees") {
            let worktree = realPath(shared) + "/worktrees/" + name
            add(["config.worktree", "commondir"], in: worktree)
            guard let copy = SandboxGit.path(in: worktree + "/gitdir", after: "", from: worktree),
                  data.contains(where: { SandboxPaths.within(copy, $0) || SandboxPaths.within(realPath(copy), $0) }) else { continue }
            // One that was made before Mason locked them.
            let files = FileManager.default
            if files.fileExists(atPath: copy), !files.fileExists(atPath: worktree + "/locked") { SandboxGit.lock(worktree) }
            add(["locked"], in: worktree)
        }
        return true
    }

    /// Locks a background run's copy, by its folder in the project's .git. A command in the sandbox can't see Mason's data
    /// folder, so to its Git the copy is gone, and `git worktree prune` would delete what makes it a repository. Git passes over
    /// a locked one. `git worktree add` takes a reason only since Git 2.33.
    static func lock(_ worktree: String) {
        try? "In use by a background run of Mason\n".write(toFile: worktree + "/locked", atomically: true, encoding: .utf8)
    }

    /// The path a small file of Git's holds; a relative one starts at `folder`.
    static func path(in file: String, after label: String, from folder: String) -> String? {
        guard Imports.isFile(file), let data = try? Data(contentsOf: URL(fileURLWithPath: file)), data.count <= 8192 else { return nil }
        let text = String(decoding: data, as: UTF8.self)
        guard text.hasPrefix(label) else { return nil }
        let path = text.dropFirst(label.count).trimmingCharacters(in: .whitespacesAndNewlines)
        guard !path.isEmpty else { return nil }
        return SandboxPaths.standardized(path.hasPrefix("/") ? path : folder + "/" + path)
    }

    /// The folders in a folder, links left out.
    private static func folders(in folder: String) -> [String] {
        let found = (try? FileManager.default.contentsOfDirectory(at: URL(fileURLWithPath: folder), includingPropertiesForKeys: [.isDirectoryKey])) ?? []
        return found.filter { (try? $0.resourceValues(forKeys: [.isDirectoryKey]))?.isDirectory == true }.map(\.lastPathComponent).sorted()
    }
}
