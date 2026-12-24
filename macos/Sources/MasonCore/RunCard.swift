import Foundation

/// The result card at the end of a run (docs/design/thread-first.md §2 and §4, docs/design/asks.md §3): only when the
/// run changed files. Its headline says what happened to the changes, and it lists them with Review, Keep and Undo.
/// A run that changed nothing ends with the model's reply alone. The app's card and the CLI's text both read from
/// here, with the same words as the Windows and Linux apps.
public struct RunCard: Equatable, Sendable {
    public enum State: String, Sendable { case kept, review }
    public enum Action: String, CaseIterable, Sendable {
        case seeChanges, undoRun, reviewChanges, keepAll, undoAll, commit, openPreview
        public var title: String {
            switch self {
            case .seeChanges: return "See changes"
            case .undoRun: return "Undo run"
            case .reviewChanges: return "Review changes"
            case .keepAll: return "Keep all"
            case .undoAll: return "Undo all"
            case .commit: return "Commit…"
            case .openPreview: return "Open preview"
            }
        }
    }

    public var state: State
    public var pose: Pose
    public var headline: String
    public var files: Int
    public var added: Int
    public var removed: Int
    public var actions: [Action]
    /// Each file the run changed, in the order it changed them, for the card's file list with Open
    /// (docs/design/rich-replies.md §7).
    public var changed: [ChangedFile] = []
    /// The page Open preview shows: a page the run changed.
    public var page: String?

    /// One changed file on the card: its path, its size and how Open shows it.
    public struct ChangedFile: Equatable, Sendable {
        public var path: String
        public var added: Int
        public var removed: Int
        /// Binary or too large to count lines; no size is shown.
        public var opaque: Bool
        /// The run deleted it, so there is nothing to open.
        public var deleted: Bool
        public init(path: String, added: Int, removed: Int, opaque: Bool = false, deleted: Bool = false) {
            self.path = path; self.added = added; self.removed = removed; self.opaque = opaque; self.deleted = deleted
        }
        /// A web page, which Open shows in Preview; any other file opens in the file viewer.
        public var isPage: Bool { ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) }
    }
    /// How many files the card lists before "N more files", which opens the Changes panel.
    public static let listedFiles = 3
    /// The files after the first three: how many, and "2 more files".
    public var moreFiles: Int { max(0, changed.count - RunCard.listedFiles) }
    public var moreText: String { moreFiles == 0 ? "" : "\(moreFiles) more \(moreFiles == 1 ? "file" : "files")" }
    /// The one accent button, when the state has one.
    public var primary: Action? { state == .review ? .reviewChanges : nil }
    /// "6 files changed +620 −0".
    public var filesText: String { "\(files) \(files == 1 ? "file" : "files") changed +\(added) −\(removed)" }

    // MARK: building

    /// The card for one finished run, or nil when it changed no file. `mode` is the session's mode for changes.
    public static func build(turn: Turn, mode: ChangesMode) -> RunCard? {
        let files = Agent.keptFiles(turn)
        guard files > 0 else { return nil }
        var added = 0, removed = 0
        var list: [ChangedFile] = []
        for change in turn.changes {
            if change.isOpaque { list.append(ChangedFile(path: change.path, added: 0, removed: 0, opaque: true, deleted: change.deleted)); continue }
            let counts = Diff.counts(before: change.before, after: change.deleted ? "" : change.after)
            added += counts.added; removed += counts.removed
            list.append(ChangedFile(path: change.path, added: counts.added, removed: counts.removed, deleted: change.deleted))
        }
        var card = RunCard(state: .kept, pose: .readyToReview, headline: "", files: files, added: added, removed: removed, actions: [])
        card.changed = list
        card.page = list.first { $0.isPage && !$0.deleted }?.path
        let preview: [Action] = card.page == nil ? [] : [.openPreview]
        if mode == .review {
            card.state = .review
            card.headline = "Ready to review"
            card.actions = [.reviewChanges, .keepAll, .undoAll, .commit] + preview
        } else {
            card.headline = "Kept \(files) \(files == 1 ? "file" : "files")"
            card.actions = [.seeChanges, .undoRun] + preview
        }
        return card
    }

    // MARK: text

    /// The card as text for the CLI: the headline with the files.
    public func text() -> String { headline + "  ·  " + filesText }
}

/// The folded line that stands for all of a run's tool steps: `Worked 1m 12s · created 6 files · ran 1 command ·
/// checked in a browser`.
public enum WorkLine {
    public static func text(turn: Turn, activities: [Activity], running: Bool = false, now: Date = Date()) -> String {
        let start = turn.started ?? activities.first?.at
        let end = running ? now : (turn.finished ?? activities.last?.at ?? start)
        var parts = [(running ? "Working " : "Worked ") + duration(start.flatMap { s in end.map { max(0, $0.timeIntervalSince(s)) } } ?? 0)]
        let changes = turn.undone ? [] : turn.changes
        let created = changes.filter { $0.created && !$0.deleted }.count
        let deleted = changes.filter { $0.deleted }.count
        let edited = changes.count - created - deleted
        if created > 0 { parts.append("created \(created) \(created == 1 ? "file" : "files")") }
        if edited > 0 { parts.append("changed \(edited) \(edited == 1 ? "file" : "files")") }
        if deleted > 0 { parts.append("deleted \(deleted) \(deleted == 1 ? "file" : "files")") }
        let commands = activities.filter { ["run_shell", "run_command", "run_workflow", "start_job", "start_terminal"].contains($0.tool) && $0.state != .skipped }.count
        if commands > 0 { parts.append("ran \(commands) \(commands == 1 ? "command" : "commands")") }
        if activities.contains(where: { ["check_page", "browse_page"].contains($0.tool) && $0.state != .skipped }) { parts.append("checked in a browser") }
        if changes.isEmpty, commands == 0 {
            let reads = activities.filter { ["read_file", "read_lines", "list_files", "search_files", "search_next"].contains($0.tool) }.count
            if reads > 0 { parts.append("read \(reads) \(reads == 1 ? "time" : "times")") }
        }
        return parts.joined(separator: " · ")
    }

    /// "45s", "1m 12s", "1h 3m".
    public static func duration(_ seconds: TimeInterval) -> String {
        let total = Int(bounded: seconds.rounded())
        if total < 60 { return "\(total)s" }
        if total < 3600 { return "\(total / 60)m \(total % 60)s" }
        return "\(total / 3600)h \((total % 3600) / 60)m"
    }
}
