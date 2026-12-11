import Foundation

// Changes: This run · Whole session · Not committed (docs/design/steps-and-rewind.md §3), and the side panel's saved
// value (§1: there is no Moments panel any more; a value saved with it opens on Changes).

public enum ChangesFilter: String, CaseIterable, Equatable, Sendable {
    case thisRun, wholeSession, notCommitted

    public var title: String {
        switch self {
        case .thisRun: return "This run"
        case .wholeSession: return "Whole session"
        case .notCommitted: return "Not committed"
        }
    }

    /// "Undo these" / "Keep these" for This run, "Undo all" / "Keep all" otherwise.
    public var undoTitle: String { self == .thisRun ? "Undo these" : "Undo all" }
    public var keepTitle: String { self == .thisRun ? "Keep these" : "Keep all" }

    /// The filters to offer: Not committed only in a Git repository.
    public static func offered(git: Bool) -> [ChangesFilter] { git ? allCases : [.thisRun, .wholeSession] }

    /// This run when the latest request changed files, otherwise the whole session.
    public static func preferred(_ session: Session) -> ChangesFilter {
        guard let last = session.turns.last, !last.undone, !last.changes.isEmpty else { return .wholeSession }
        return .thisRun
    }

    /// The files the latest request changed (as the session recorded them).
    public static func latestPaths(_ session: Session) -> Set<String> {
        guard let last = session.turns.last, !last.undone else { return [] }
        return Set(last.changes.map(\.path))
    }

    /// The session's files the filter shows. Not committed is read from Git with `uncommitted`.
    public static func files(_ files: [Keeping.File], filter: ChangesFilter, session: Session, uncommitted: Set<String> = []) -> [Keeping.File] {
        switch filter {
        case .wholeSession: return files
        case .thisRun:
            let latest = latestPaths(session)
            return files.filter { latest.contains($0.path) }
        case .notCommitted: return files.filter { uncommitted.contains($0.path) }
        }
    }

    /// `From “Make the atmosphere slider bigger…” · 2 files` (This run), `N files in this session`, `N files not committed`.
    public static func caption(_ session: Session, filter: ChangesFilter, count: Int) -> String {
        let files = "\(count) \(count == 1 ? "file" : "files")"
        switch filter {
        case .thisRun:
            guard let request = session.turns.last?.request else { return files }
            return "From “\(Rewind.clip(request, 40))” · " + files
        case .wholeSession: return files + " in this session"
        case .notCommitted: return files + " not committed"
        }
    }

    /// What the file list says under the files: how many are left to decide and what the filter leaves out.
    /// "2 to go. The 6 files from the first run were kept earlier — see them under Whole session."
    public static func footer(_ session: Session, filter: ChangesFilter, all: [Keeping.File], shown: [Keeping.File]) -> String {
        guard !shown.isEmpty else {
            switch filter {
            case .thisRun: return all.isEmpty ? "Files this session changes appear here." : "The latest request changed no files — see the others under Whole session."
            case .wholeSession: return "Files this session changes appear here."
            case .notCommitted: return "Every file is committed."
            }
        }
        var text = Keeping.tally(shown)
        guard filter != .wholeSession else { return text }
        let inside = Set(shown.map(\.path))
        let outside = all.filter { !inside.contains($0.path) }
        guard !outside.isEmpty else { return text }
        text = text.replacingOccurrences(of: " " + Keeping.notFinal, with: "")
        let turns = Set(outside.map(\.turn))
        let from = turns.count == 1 && session.turns.first?.id == turns.first ? "from the first run" : "from earlier runs"
        let count = outside.count == 1 ? "The 1 file" : "The \(outside.count) files"
        let verb: String
        if outside.allSatisfy({ $0.state == .kept }) { verb = outside.count == 1 ? "was kept earlier" : "were kept earlier" }
        else if outside.allSatisfy({ $0.state == .undone }) { verb = outside.count == 1 ? "was undone earlier" : "were undone earlier" }
        else { verb = outside.count == 1 ? "is not in this list" : "are not in this list" }
        return text + " \(count) \(from) \(verb) — see them under Whole session."
    }

    /// The paths `git status --porcelain=v1 -z` names (renames by their new path).
    public static func porcelain(_ output: String) -> [String] {
        var paths: [String] = []
        let fields = output.split(separator: "\0", omittingEmptySubsequences: true).map(String.init)
        var index = 0
        while index < fields.count {
            let field = fields[index]
            guard field.count > 3 else { index += 1; continue }
            let status = field.prefix(2)
            paths.append(String(field.dropFirst(3)))
            // A rename or copy is followed by the path it came from.
            index += status.contains("R") || status.contains("C") ? 2 : 1
        }
        return paths
    }

    /// The files that differ from Git's HEAD, as files to review: the session's own where it changed them, the others
    /// against HEAD. nil when the project is not a Git repository.
    public static func uncommitted(_ session: Session, files: [Keeping.File], workspace: Workspace) async -> [Keeping.File]? {
        guard FileManager.default.fileExists(atPath: workspace.root.appendingPathComponent(".git").path),
              let status = try? await Experiments.git(workspace, ["status", "--porcelain=v1", "-z", "--untracked-files=all"]) else { return nil }
        let own = Dictionary(files.map { ($0.path, $0) }, uniquingKeysWith: { first, _ in first })
        var made: [Keeping.File] = []
        let fallback = session.turns.last?.id ?? UUID()
        for path in porcelain(status).prefix(400) {
            if let file = own[path] { made.append(file); continue }
            let head = try? await Experiments.git(workspace, ["show", "HEAD:" + path])
            let current = (try? workspace.data(path)).flatMap { String(data: $0, encoding: .utf8) }
            let counts = Diff.counts(before: head, after: current ?? "")
            made.append(Keeping.File(path: path, turn: fallback, state: .open, created: head == nil, deleted: current == nil, opaque: false,
                                     before: head, current: current, added: counts.added, removed: counts.removed))
        }
        return made
    }
}

extension Keeping {
    /// Keep these (This run): the named files still to decide are kept.
    public static func keep(_ session: inout Session, paths: Set<String>, store: SessionStore) throws -> Outcome {
        let open = merged(session).filter { paths.contains($0.change.path) && decision(session, path: $0.change.path, turn: $0.turn) == nil }
        decide(&session, paths: open.map { ($0.change.path, $0.turn) }, state: .kept)
        try store.save(session)
        let count = open.count
        return Outcome(done: open.map(\.change.path), message: count == 0 ? "These files are already decided." : "Kept \(count) \(count == 1 ? "file" : "files"). " + notFinal)
    }

    /// Undo these (This run): each named file goes back as Undo file puts it; a file changed since is left alone.
    public static func undo(_ session: inout Session, paths: Set<String>, store: SessionStore) throws -> Outcome {
        var outcome = Outcome()
        for entry in merged(session) where paths.contains(entry.change.path) && decision(session, path: entry.change.path, turn: entry.turn) != .undone {
            let one = try undo(&session, path: entry.change.path, store: store)
            outcome.done += one.done; outcome.conflicts += one.conflicts
        }
        let count = outcome.done.count
        outcome.message = (count == 0 && outcome.conflicts.isEmpty ? "Nothing to undo." : "Put back \(count) \(count == 1 ? "file" : "files").")
            + (outcome.conflicts.isEmpty ? "" : " " + conflictWords(outcome.conflicts))
        return outcome
    }
}

/// The side panel's value: changes, website (Preview), files, plan or commit. Moments is gone (steps-and-rewind.md §1).
public enum SidePanelChoice {
    public static let standard = "changes"
    static let known: Set<String> = ["changes", "website", "files", "plan", "commit", "design"]

    /// A saved panel value as it opens now: "moments", "moment" and "activity" open Changes, and so does anything unknown.
    public static func migrate(_ saved: String?) -> String {
        guard let saved, known.contains(saved) else { return standard }
        return saved
    }
}
