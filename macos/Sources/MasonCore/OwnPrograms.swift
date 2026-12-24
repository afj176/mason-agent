import Foundation

/// The programs Mason starts for itself: ripgrep, Node, Python, a language server, Git, llama-server. None of them comes
/// out of the project (docs/design/review-fixes.md §4). PATH can lead into it, as node_modules/.bin or an active Python
/// environment does, and what lies there came with the project. One that the user chose by its path is used as chosen, and
/// what a command of the model finds is not decided here.
public enum OwnPrograms {
    /// Where programs are usually installed, for after the folders of PATH.
    static let usual = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]
    /// The project `mason` was told to work in. It counts where no session says which one is meant, beside the folder that
    /// `mason` was started in.
    public static var workedIn: String?

    /// The first program with this name in these folders that did not come with the project. A folder that is not named in
    /// full is passed over: it would be looked for where Mason was started.
    static func find(_ name: String, in folders: [String]? = nil, for workspace: Workspace? = nil) -> String? {
        find(name, in: folders ?? LoginPath.shared.folders + usual, notFrom: ProjectFolders(workspace))
    }
    static func find(_ name: String, in folders: [String], notFrom project: ProjectFolders) -> String? {
        folders.lazy.map { ($0.hasSuffix("/") ? $0 : $0 + "/") + name }.first { McpEnvironment.canStart($0) && !project.brought($0) }
    }

    /// The environment for one of them. Many are scripts, and what runs a script is looked for on PATH too, as npm's node is.
    static func environment(for workspace: Workspace? = nil, from given: [String: String] = LoginPath.shared.environment) -> [String: String] {
        let project = ProjectFolders(workspace)
        var folders = (given["PATH"] ?? "").split(separator: ":").map(String.init).filter { $0.hasPrefix("/") && !project.brought($0) }
        // An empty PATH would mean the folder it is started in.
        if folders.isEmpty { folders = ["/usr/bin", "/bin"] }
        return given.merging(["PATH": folders.joined(separator: ":")]) { $1 }
    }

    /// How one of them is started that asks the project's own tools itself, as a language server asks for its Python, and so
    /// keeps PATH as it is. A script whose first line is "#!/usr/bin/env node" is given to the node that is found here;
    /// nothing when there is none.
    static func command(_ program: String, for workspace: Workspace? = nil) -> [String]? {
        guard let file = FileHandle(forReadingAtPath: program) else { return [program] }
        defer { try? file.close() }
        let start = String(decoding: (try? file.read(upToCount: 200)) ?? Data(), as: UTF8.self)
        let line = start.split(whereSeparator: \.isNewline).first ?? "", words = line.split(separator: " ")
        guard words.count == 2, words[0] == "#!/usr/bin/env" else { return [program] }
        return find(String(words[1]), for: workspace).map { [$0, program] }
    }

    /// Readies a process that starts one of them. It doesn't begin in the project, because some look there for a part of
    /// their own: llama.cpp for its libraries, an installer for the servers it downloads from.
    static func ready(_ process: Process, for workspace: Workspace? = nil, from given: [String: String] = LoginPath.shared.environment) {
        process.environment = environment(for: workspace, from: given)
        process.currentDirectoryURL = URL(fileURLWithPath: "/")
    }
}

/// The folders whose programs came with a project: the one worked in, the project it is a copy of, the repository around
/// them and, for a worktree, the folder it was made from. The home folder and a whole drive came from nobody, so the
/// user's own programs are found there also while Mason works in them.
struct ProjectFolders {
    private let folders: [String]

    init(_ workspace: Workspace?) {
        let given = workspace.map { [$0.root.path, $0.project] } ?? [FileManager.default.currentDirectoryPath, OwnPrograms.workedIn].compactMap { $0 }
        self.init(given)
    }
    init(_ given: [String], home: String = NSHomeDirectory()) {
        let home = realPath(home)
        var found: [String] = []
        for folder in given.map(realPath).flatMap(ProjectFolders.around).map(realPath) where !found.contains(folder) {
            if !Trust.within(folder, home), !Trust.isDrive(folder) { found.append(folder) }
        }
        folders = found
    }

    /// Whether a program came with the project: the way to it leads through one of them, with links followed at each step.
    func brought(_ program: String) -> Bool {
        var path = URL(fileURLWithPath: program).standardizedFileURL.path
        while path.count > 1 {
            let real = realPath(path)
            if folders.contains(where: { Trust.within($0, real) }) { return true }
            path = (path as NSString).deletingLastPathComponent
        }
        return false
    }

    /// The folder itself, the repository it lies in and, when that is a worktree, the folder it was made from: its .git is
    /// a file then, "gitdir: /work/site/.git/worktrees/task".
    private static func around(_ folder: String) -> [String] {
        var at = folder
        while at.count > 1 {
            let git = at + "/.git"
            if FileManager.default.fileExists(atPath: git) {
                let line = (try? String(contentsOfFile: git, encoding: .utf8))?.split(whereSeparator: \.isNewline).first ?? ""
                guard line.hasPrefix("gitdir:"), let end = line.range(of: "/.git/worktrees/", options: .backwards) else { return [folder, at] }
                let made = line[..<end.lowerBound].dropFirst("gitdir:".count).trimmingCharacters(in: .whitespaces)
                return [folder, at, made.hasPrefix("/") ? made : at + "/" + made]
            }
            at = (at as NSString).deletingLastPathComponent
        }
        return [folder]
    }
}
