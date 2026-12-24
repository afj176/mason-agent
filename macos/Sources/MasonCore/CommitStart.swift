import Foundation

/// What was uncommitted in the project when a request began, for "Also commit after each run" (docs/design/review-fixes.md §3):
/// a file that holds changes which are not Mason's stays out of the commit. It is kept with the session, because a request can
/// be paused and go on later, and the next one asks which of the files it finds open are Mason's own work.
struct CommitStart: Codable, Equatable {
    /// The commit that was current then, and the one that was when Mason looked last; nil before the first commit.
    var commit: String?
    var looked: String?
    /// The files with other changes, with Git's two letters for each; nil when Git could not say. The names are in small
    /// letters: on a Mac "Notes.txt" and "notes.txt" are usually one file.
    var others: [String: String]? = [:]
    /// True when the folder was no repository yet. One that the run makes begins with nothing of anybody's.
    var isNew: Bool?

    static func name(_ path: String) -> String { path.lowercased() }
    func holds(_ path: String) -> Bool { others?[CommitStart.name(path)] != nil }
    /// Whether a part of the file was staged and another part not, so that a commit of the first leaves the second open.
    func isPartlyStaged(_ path: String) -> Bool { others?[CommitStart.name(path)].map { $0.count == 2 && $0 != "??" && !$0.contains(" ") } ?? false }
}

extension Turn {
    /// A session does not keep the names of files that a request had nothing to do with: there can be thousands.
    mutating func keepOwnNames() {
        guard let others = commitStart?.others, !others.isEmpty else { return }
        let own = Set(changes.map { CommitStart.name($0.path) })
        commitStart?.others = others.filter { own.contains($0.key) }
    }
}

extension RunCommit {
    /// Looks at what is uncommitted as a request begins. One that goes on after a pause keeps the commit it began at, and what
    /// it changed before the pause is its own.
    func begin(_ session: inout Session, resuming: Bool) async -> CommitStart {
        let at = session.turns.count - 1
        var start = resuming ? session.turns[at].commitStart : nil
        if await RunCommit.isRepository(root) {
            do { start = try await found(&session, resuming: resuming) } catch { start = CommitStart(others: nil) }
        } else if start == nil { start = CommitStart(isNew: true) }
        if resuming { session.turns[at].commitStart = start }
        return start ?? CommitStart(others: nil)
    }

    private func found(_ session: inout Session, resuming: Bool) async throws -> CommitStart {
        let git = try await OwnGit(root), head = try await git.head(), at = session.turns.count - 1
        if resuming { await look(&session, paused: true) }
        let open = try await git.open().files
        // By now it can be said what the last request left. It may have ended without a word, when you stopped it.
        if let last = session.turns.lastIndex(where: { $0.commitStart?.others != nil }) {
            for path in try await others(session, last, git, open: open) where session.turns[last].commitStart?.holds(path) == false { session.turns[last].commitStart?.others?[CommitStart.name(path)] = "" }
            if !resuming || last != at { session.turns[last].keepOwnNames() }
        }
        let changed = Set(session.turns.flatMap { $0.changes.map { CommitStart.name($0.path) } }), left = versions(session, before: session.turns.count)
        let known = resuming ? session.turns[at].commitStart : nil
        var others: [String: String] = [:]
        for file in open {
            let name = CommitStart.name(file.path)
            if !changed.contains(name) {
                // A new file can be told by its text once a step changes it: no commit has that.
                if file.code == "??", !name.contains("\n") { continue }
            } else if let versions = left[name], isAsLeft(file.path, versions) { continue }
            others[name] = known?.isPartlyStaged(name) == true ? known?.others?[name] : file.code
        }
        guard var start = known, start.others != nil else { return CommitStart(commit: head, looked: head, others: others) }
        start.others = others
        return start
    }

    /// Whether the file is now what one of these changes made of it.
    private func isAsLeft(_ path: String, _ versions: [FileChange]) -> Bool {
        let file = root.appendingPathComponent(path), data = OwnGit.isFile(file) ? FileManager.default.contents(atPath: file.path) : nil
        return versions.contains { $0.left(data) } && (data != nil || !OwnGit.isFile(file))
    }

    /// The versions in which the requests before this one left their files, without the files that held other changes.
    private func versions(_ session: Session, before turn: Int) -> [String: [FileChange]] {
        var found: [String: [FileChange]] = [:]
        for earlier in session.turns[..<turn] {
            guard let start = earlier.commitStart, start.others != nil else { continue }
            for change in earlier.changes where !start.holds(change.path) { found[CommitStart.name(change.path), default: []].append(change) }
        }
        return found
    }

    /// After a step: the model may have made a commit itself. A file that it took in holds nothing else any more, and what the
    /// run changes in it from then on is only its own. After a pause it may be your commit as well.
    func look(_ session: inout Session, paused: Bool = false) async {
        let at = session.turns.count - 1
        guard let start = session.turns[at].commitStart, start.others != nil, OwnGit.top(root) != nil, let git = try? await OwnGit(root),
              let head = try? await git.head(), head != start.looked, let open = try? await git.open().files,
              let taken = try? await committed(git, from: start.looked, to: head, since: session.turns[at].started) else { return }
        session.turns[at].commitStart?.looked = head
        let isOpen = Set(open.map { CommitStart.name($0.path) })
        let changes = Dictionary(session.turns[at].changes.enumerated().map { (CommitStart.name($0.element.path), $0.offset) }) { $1 }
        for name in Set(taken.map(CommitStart.name)) {
            // Still open: the same command changed it again, or a part of yours was not in the commit.
            if isOpen.contains(name), paused || start.isPartlyStaged(name) || changes[name].map({ session.turns[at].changes[$0].startsOver == true }) == true { continue }
            session.turns[at].commitStart?.others?[name] = nil
            if let index = changes[name] { session.turns[at].changes[index].committed = true }
        }
    }

    /// The files in the commits that came since the last look and were made since the request began, not only brought by a pull.
    private func committed(_ git: OwnGit, from old: String?, to new: String, since began: Date?) async throws -> Set<String> {
        let made = try await git.ask(["rev-list", "--max-age=\(Int((began ?? Date()).timeIntervalSince1970))", old.map { $0 + ".." + new } ?? new])
        let how = ["-r", "-z", "--name-only", "--no-renames", "--relative"]
        let names = Set(try await git.ask(["diff-tree", "--stdin", "--root", "--no-commit-id"] + how, input: made.output).text.components(separatedBy: "\0").filter { !$0.isEmpty })
        // One that was put together anew lists what it held before as well.
        guard let old else { return names }
        return names.intersection(try await git.names(["diff-tree"] + how + [old, new]))
    }

    /// The files of a request that hold uncommitted changes which are not Mason's. Which files had some when it began is known.
    /// Of the others the version counts that its change begins at: a committed one, or what an earlier request left, held
    /// nothing else, and any other is one that you saved before Mason's first step on the file or between two of them.
    func others(_ session: Session, _ at: Int, _ git: OwnGit, open: [OwnGit.Open]) async throws -> Set<String> {
        let turn = session.turns[at], start = turn.commitStart ?? CommitStart(others: nil), left = versions(session, before: at)
        var found = Set<String>(), unsure: [FileChange] = []
        // Most Mac disks open a file under any mix of capitals, and with an accent written either way, which is one name to
        // Swift. A commit has it under one name, letter for letter.
        let names = Dictionary(open.map { ($0.path, $0.path) }) { $1 }, known = Dictionary(names.values.map { (CommitStart.name($0), $0) }) { $1 }
        func inGit(_ path: String) -> String { names[path] ?? known[CommitStart.name(path)] ?? path }
        for change in turn.changes {
            if change.committed == true { continue }
            if start.holds(change.path) { found.insert(change.path); continue }
            let earlier = left[CommitStart.name(change.path)] ?? []
            if !change.created, !earlier.contains(where: { change.follows($0) }) { unsure.append(change) }
        }
        var unread = Set<String>()
        for commit in Set([start.commit, try await git.head()].compactMap { $0 }) where !unsure.isEmpty {
            let kept = try await git.contents(unsure.map { (commit + ":./" + inGit($0.path), $0.path) }, largest: Snapshot.maxFileBytes)
            for (change, content) in zip(unsure, kept) { if let content, LfsPointer(content) == nil { unread.insert(change.path) } }
            unsure = zip(unsure, kept).filter { change, content in content.map { !change.begins(at: $0) } ?? true }.map(\.0)
        }
        // Without the commit it began at, this is another repository: the run made one in a folder of yours.
        var isNew = start.isNew == true
        if !isNew, !unsure.isEmpty, let commit = start.commit { isNew = try await git.run(["cat-file", "-e", commit]).code != 0 }
        for change in unsure {
            // Where the commit can't be compared, only a version that you saved between two steps is known to be yours.
            var isKnown = !isNew && !change.path.contains("\n")
            if isKnown, unread.contains(change.path) { isKnown = try await !git.isFiltered(inGit(change.path)) }
            if isKnown || change.startsOver == true { found.insert(change.path) }
        }
        // What was in a file that the run moved is under its new name now.
        for change in turn.changes where change.created && change.committed != true {
            if turn.changes.contains(where: { found.contains($0.path) && change.isMoved(from: $0) }) { found.insert(change.path) }
        }
        return found
    }
}

extension FileChange {
    /// Whether anything of this change is left: not when a file was made and deleted again, or put back as it was.
    var isLeft: Bool {
        if deleted || created { return deleted != created }
        if beforeBlob != nil || afterBlob != nil { return beforeBlob != afterBlob }
        return !(before ?? "").utf8.elementsEqual(after.utf8)
    }

    /// Whether the change begins at what a commit holds. Git may keep the line endings another way, and of a Git LFS file only a
    /// pointer to it.
    func begins(at committed: Data) -> Bool {
        let pointer = LfsPointer(committed)
        if let beforeBlob { return beforeBlob == pointer?.hash ?? StoredSnapshots.hash(committed) }
        let text = Data((before ?? "").utf8)
        if let pointer, pointer.hash == StoredSnapshots.hash(text) { return true }
        return committed == text || committed.filter { $0 != 13 } == text.filter { $0 != 13 }
    }

    /// Whether this new file is, for the most part, one that went away in the same request.
    func isMoved(from gone: FileChange) -> Bool {
        guard created, gone.deleted, !gone.created else { return false }
        if let blob = gone.beforeBlob { return blob == afterBlob }
        let lines = (gone.before ?? "").split(whereSeparator: \.isNewline), here = Set(after.split(whereSeparator: \.isNewline))
        return lines.filter { here.contains($0) }.count * 2 > lines.count
    }
}
