import Foundation

/// "Also commit after each run" (agent-loop.md §10, docs/design/review-fixes.md §3): one commit of the files that a run
/// changed, as it left them, on top of the commit that is current when the run ends. The model may have committed some of its
/// work itself, or gone to another branch. A file with other uncommitted changes stays out whole (CommitStart). The commit is
/// made from a private index that holds the current commit and those files, so whatever else is staged stays staged and out of it.
struct RunCommit {
    let root: URL
    private let workspace: Workspace
    private let blobs: BlobStore

    init(_ workspace: Workspace, home: URL) { root = workspace.root; self.workspace = workspace; blobs = BlobStore(home: home) }

    /// Whether the project is in a repository: as its top, or as a folder inside it that Git doesn't ignore.
    static func isRepository(_ root: URL) async -> Bool {
        guard let top = OwnGit.top(root) else { return false }
        guard top.path != root.path, let git = try? await OwnGit(root) else { return true }
        return (try? await git.run(["--no-literal-pathspecs", "check-ignore", "--quiet", "."]))?.code != 0
    }

    /// Makes the commit of the last request and returns what to say about it, or nil when nothing was left to commit. `held` is
    /// why this run may not be committed, whatever it changed.
    func finish(_ session: inout Session, held: String?) async throws -> String? {
        let at = session.turns.count - 1
        guard session.turns[at].changes.contains(where: \.isLeft) else { return nil }
        guard await RunCommit.isRepository(root) else { return "Not committed: this project isn't a Git repository." }
        let git = try await OwnGit(root)
        // First the wait for another program: files and what is staged may change until it ends.
        let isBusy = try await git.isBusy()
        await look(&session)
        // What the current commit already has needs no other, and an ignored file is not Git's. The names are Git's own.
        let ignoresCase = FileManager.default.fileExists(atPath: (OwnGit.top(root) ?? root).appendingPathComponent(".GIT").path)
        func known(_ path: String) -> String { ignoresCase ? path.lowercased() : path }
        let turn = session.turns[at], changes = Dictionary(turn.changes.filter(\.isLeft).map { (known($0.path), $0) }) { $1 }
        let files = try await git.open().files, open = files.compactMap { file in changes[known(file.path)].map { (file: file, change: $0) } }
        guard !open.isEmpty else { return nil }
        if let held { return held }
        guard turn.commitStart?.others != nil else { return "Not committed: Git couldn't say which files had other changes." }
        let others = try await others(session, at, git, open: files), changed = Set(Keeping.stillAsRunLeft(turn, workspace: workspace).skipped)
        var paths: [String] = [], since: [(path: String, change: FileChange)] = [], stay = Set<String>()
        for (file, change) in open {
            if others.contains(change.path) { stay.insert(file.path) }
            else if !changed.contains(change.path) { paths.append(file.path) }
            // You have saved it since: Mason's version is committed and yours stays open. What you have staged of it would go.
            else if file.code == "??" || file.code.hasPrefix(" "), change.deleted || (try? change.afterBytes(blobs)) != nil { since.append((file.path, change)) }
            else { stay.insert(file.path) }
        }
        let named = RunCommit.names(stay.sorted())
        guard !paths.isEmpty || !since.isEmpty else { return "Not committed: \(named) had other uncommitted changes." }
        guard !git.isMidMerge else { return "Not committed: a merge or rebase is not finished yet." }
        guard !isBusy else { return "Not committed: another Git program is working in this repository." }

        let index = FileManager.default.temporaryDirectory.appendingPathComponent("mason-index-" + UUID().uuidString)
        defer { for file in [index.path, index.path + ".lock"] { try? FileManager.default.removeItem(atPath: file) } }
        if try await git.head() != nil {
            // The user's own index knows which files are unchanged, so Git need not read them all again.
            RunCommit.copy(git.folder.appendingPathComponent("index"), to: index)
            try await git.ask(["read-tree", "--reset", "HEAD"], index: index.path)
        }
        try await git.stage(paths, index: index.path, use: .add)
        try await stage(since, git, index: index.path)
        let staged = try await git.names(["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "--relative", "-z"], index: index.path)
        guard !staged.isEmpty else { return stay.isEmpty ? nil : "Not committed: \(named) had other uncommitted changes." }
        try await git.ask(["commit", "--quiet", "-m", Keeping.commitMessage(answer: turn.answer, request: turn.request, paths: staged)], index: index.path, use: .commit)
        var said = "Committed \(staged.count) \(staged.count == 1 ? "file" : "files")."
        if !(await follow(staged, git)) { said += " Another Git program was busy, so Git lists them as changed until you run git reset." }
        if !stay.isEmpty { said += " \(named) \(stay.count == 1 ? "stays out: it" : "stay out: they") had other uncommitted changes." }
        return said
    }

    /// Puts files into the index as the run left them, although they are something else in the folder by now. Git stores them by
    /// its own rules for the file, and one that it knows can be run as before.
    private func stage(_ files: [(path: String, change: FileChange)], _ git: OwnGit, index: String) async throws {
        let gone = files.filter(\.change.deleted).map(\.path)
        try await git.remove(gone, index: index, use: .add)
        guard gone.count < files.count else { return }
        let folder = try await git.prefix()
        var entries = ""
        for (path, change) in files where !change.deleted {
            guard let content = try change.afterBytes(blobs) else { continue }
            // "100755", its id and 0, a tab, the name.
            let kept = try await git.ask(["ls-files", "--stage", "-z", "--", path], index: index).text
            let id = try await git.ask(["hash-object", "-w", "--stdin", "--path=" + path], input: content, index: index, use: .add).text.trimmingCharacters(in: .whitespacesAndNewlines)
            let canRun = OwnGit.isRegular(root.appendingPathComponent(path)) ? workspace.isExecutable(path) : change.executable == true
            entries += (kept.hasPrefix("100") ? String(kept.prefix(6)) : canRun ? "100755" : "100644") + " " + id + "\t" + folder + path + "\0"
        }
        try await git.ask(["update-index", "-z", "--index-info"], input: Data(entries.utf8), index: index)
    }

    /// The user's index follows the new commit for these files only. Another Git program may hold it for a moment; the commit
    /// is made by then all the same.
    private func follow(_ staged: [String], _ git: OwnGit) async -> Bool {
        for wait in [0, 0.2, 0.5, 1] {
            if wait > 0 { try? await Task.sleep(nanoseconds: UInt64(wait * 1_000_000_000)) }
            if (try? await git.ask(["reset", "--quiet"] + OwnGit.fromInput, input: OwnGit.list(staged))) != nil { return true }
        }
        return false
    }

    /// Copies an index with its time. Git compares whole seconds and trusts what an index says of a file only when the index
    /// is newer than the file: with a new time, a file of the same size that changed in the second it was staged would
    /// count as unchanged. Without the time there is no copy, and Git reads every file it needs.
    private static func copy(_ index: URL, to copy: URL) {
        let files = FileManager.default
        guard let time = (try? files.attributesOfItem(atPath: index.path))?[.modificationDate] as? Date, (try? files.copyItem(at: index, to: copy)) != nil else { return }
        do { try files.setAttributes([.modificationDate: Date(timeIntervalSince1970: time.timeIntervalSince1970.rounded(.down))], ofItemAtPath: copy.path) }
        catch { try? files.removeItem(at: copy) }
    }
}
