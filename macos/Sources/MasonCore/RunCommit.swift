import Foundation

/// "Also commit after each run" (agent-loop.md §10, docs/design/review-fixes.md §3): one commit of the files that a run
/// changed and that are still as it left them, on top of the commit that is current when the run ends. The model may have
/// committed some of its work itself, or gone to another branch. The commit is made from a private index that holds the
/// current commit and those files, so whatever else is staged stays staged and out of it.
struct RunCommit {
    private let root: URL
    /// The files that had changes of the user's own when the run began, with Git's two letters for each; nil when Git could not say.
    private let open: [String: String]?
    /// The commit that was current then; nil when there was none.
    private let began: String?

    init(_ workspace: Workspace) async {
        root = workspace.root
        guard RunCommit.isRepository(root) else { open = [:]; began = nil; return }
        let git = try? await OwnGit(root), files = try? await git?.open().files
        open = files.map { Dictionary($0.map { ($0.path, $0.code) }) { first, _ in first } }
        began = try? await git?.head()
    }

    private static func isRepository(_ root: URL) -> Bool { FileManager.default.fileExists(atPath: root.appendingPathComponent(".git").path) }

    /// Makes the commit and returns a sentence about it, or nil when nothing is left to commit. `say` hears what stays out.
    func finish(_ turn: Turn, workspace: Workspace, say: (String) -> Void) async throws -> String? {
        let kept = Keeping.stillAsRunLeft(turn, workspace: workspace)
        if !kept.skipped.isEmpty { say("Not committed, changed since the run: " + kept.skipped.joined(separator: ", ")) }
        guard !kept.paths.isEmpty else { return nil }
        guard RunCommit.isRepository(root) else { throw MasonError("Not committed: this project is not a Git repository.") }
        let git = try await OwnGit(root)
        // What the current commit already has needs no other, and an ignored file is not Git's. The names are Git's own.
        let ignoresCase = FileManager.default.fileExists(atPath: root.appendingPathComponent(".GIT").path)
        func known(_ path: String) -> String { ignoresCase ? path.lowercased() : path }
        let changed = Set(kept.paths.map(known))
        var paths = try await git.open().files.map(\.path).filter { changed.contains(known($0)) }
        // The user's own open edits stay out, unless a commit of the run took them in: then they are in it already.
        if let open {
            let taken = paths.contains { open[$0] != nil } ? try await committedByTheRun(git) : []
            let before = paths.count
            paths.removeAll { path in open[path].map { code in !taken.contains(path) || (code != "??" && !code.contains(" ")) } ?? false }
            if paths.count < before { say("Skipped files with pre-existing or unknown Git changes") }
        } else if !paths.isEmpty {
            say("Skipped files with pre-existing or unknown Git changes"); return nil
        }
        guard !paths.isEmpty else { return nil }
        guard !git.isMidMerge else { throw MasonError("Not committed: a merge or rebase is not finished yet.") }

        let index = FileManager.default.temporaryDirectory.appendingPathComponent("mason-index-" + UUID().uuidString)
        defer { for file in [index.path, index.path + ".lock"] { try? FileManager.default.removeItem(atPath: file) } }
        if try await git.head() != nil {
            // The user's own index knows which files are unchanged, so Git need not read them all again.
            RunCommit.copy(git.folder.appendingPathComponent("index"), to: index)
            try await git.ask(["read-tree", "--reset", "HEAD"], index: index.path)
        }
        try await git.stage(paths, index: index.path, use: .add)
        let staged = try await git.names(["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "-z"], index: index.path)
        guard !staged.isEmpty else { return nil }
        try await git.ask(["commit", "--quiet", "-m", Keeping.commitMessage(answer: turn.answer, request: turn.request, paths: staged)], index: index.path, use: .commit)
        let said = "Committed \(staged.count) \(staged.count == 1 ? "file" : "files")."
        return await follow(staged, git) ? said : said + " Another Git program was busy, so Git lists them as changed until you run git reset."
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

    /// The files in the commits that were added on top of the one the run began with.
    private func committedByTheRun(_ git: OwnGit) async throws -> Set<String> {
        guard let head = try await git.head(), head != began else { return [] }
        guard let began else { return Set(try await git.names(["ls-tree", "-r", "-z", "--name-only", head])) }
        guard try await git.run(["merge-base", "--is-ancestor", began, head]).code == 0 else { return [] }
        return Set(try await git.names(["diff-tree", "-r", "-z", "--name-only", "--no-renames", began, head]))
    }
}
