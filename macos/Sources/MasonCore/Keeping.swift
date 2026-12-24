import Foundation

// Keeping and undoing (docs/design/thread-first.md §4–5): what happens to the files a session changed. A change is
// kept or undone a file at a time, a part of a file at a time, or a whole run at a time. Nothing on disk changes when a
// file is kept; undoing puts the file back as you last had it. A file edited by someone else after Mason
// changed it is a conflict: it is left alone, and the result says so in plain words.

/// What happens to changed files when a run is done: the access menu's "Review changes when done" switch (on is review,
/// off is keep), per session, with a default in Settings (docs/design/access.md). Asking before each edit is the
/// Ask before changes access level (AccessLevel), not a mode of its own.
public enum ChangesMode: String, Codable, CaseIterable, Sendable {
    /// Stored by earlier versions for "Ask before each edit". Read as the Ask before changes level, never shown.
    case ask
    /// Edits land, then you keep or undo each file.
    case review
    /// No review step; every run can be undone from its card.
    case keep

    public var title: String {
        switch self {
        case .ask: return "Ask before each edit"
        case .review: return "Review when done"
        case .keep: return "Keep automatically"
        }
    }
    public var detail: String {
        switch self {
        case .ask: return "You approve every file before it's written."
        case .review: return "Edits land, then you keep or undo each file."
        case .keep: return "No review step. Every run can still be undone from its summary."
        }
    }
    /// The two modes the switch chooses between.
    public static let switchable: [ChangesMode] = [.review, .keep]
    public static let switchTitle = "Review changes when done"
    public static let switchOnDetail = "The result card offers Review."
    public static let switchOffDetail = "Changes are kept automatically, and each run can still be undone."
    public static let commitTitle = "Also commit after each run"

    /// Puts the mode on a session. Review and keep set the switch and leave the access level as it is; the old word
    /// `ask` sets the Ask before changes level.
    public static func apply(_ mode: ChangesMode, to session: inout Session) {
        if mode == .ask { AccessLevel.apply(.ask, to: &session); return }
        session.changesMode = mode
    }
}

extension Session {
    /// What happens when a run is done: review or keep. A session that never chose (or chose `ask` in an earlier
    /// version) keeps automatically while it asks before each edit, as it did before, and otherwise reviews.
    public var changes: ChangesMode {
        switch changesMode {
        case .review?: return .review
        case .keep?: return .keep
        default: return permission == .reviewEdits ? .keep : .review
        }
    }

    /// The "Review changes when done" switch (docs/design/access.md): the session's own choice, else the default from
    /// Settings. Like Windows and Linux, it does not depend on the access level.
    public func reviewsWhenDone(_ defaults: ChangesDefaults) -> Bool {
        switch changesMode {
        case .review?: return true
        case .keep?: return false
        default: return defaults.reviewsWhenDone
        }
    }
}

/// The default for new sessions, kept in changes-mode.json in Mason's data folder for the app and the command line.
/// `mode` is the "Review changes when done" switch (review or keep; `ask` from an earlier version reads as review).
public struct ChangesDefaults: Codable, Equatable, Sendable {
    public var mode: ChangesMode = .review
    public var commit: Bool = false
    public init(mode: ChangesMode = .review, commit: Bool = false) { self.mode = mode; self.commit = commit }
    /// The switch new sessions start with (default on).
    public var reviewsWhenDone: Bool {
        get { mode != .keep }
        set { mode = newValue ? .review : .keep }
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("changes-mode.json") }
    static func saved(_ home: URL) -> SavedFile<ChangesDefaults> { SavedFile(file(home), "The settings for reviewing changes") }
    public static func load(home: URL = DataHome.url) -> ChangesDefaults { (try? saved(home).read()) ?? ChangesDefaults() }
    /// Why they can't be read, for where they are shown; nil when they can be.
    public static func problem(home: URL = DataHome.url) -> String? { saved(home).problem }
    public func save(home: URL = DataHome.url) throws { try ChangesDefaults.saved(home).write(JSONEncoder().encode(self)) }
    /// A new session takes the review switch and the commit switch; its access level is left as it is.
    public func apply(to session: inout Session) {
        session.changesMode = reviewsWhenDone ? .review : .keep
        session.commitAfterRun = commit ? true : nil
    }
}

/// What the user decided about one changed file, against the request that last changed it. A later request that
/// changes the file again makes the decision stale, so the file is to decide again.
public struct FileDecision: Codable, Equatable, Sendable {
    public var path: String
    public var turn: UUID
    /// "kept" or "undone".
    public var state: String
    public init(path: String, turn: UUID, state: String) { self.path = path; self.turn = turn; self.state = state }
}

public enum Keeping {
    public enum State: String, Sendable { case open, kept, undone }

    /// One file the session changed, for the Changes panel.
    public struct File: Equatable, Sendable {
        public var path: String
        /// The request that last changed it.
        public var turn: UUID
        public var state: State
        public var created: Bool
        public var deleted: Bool
        /// Binary or too large to show as text.
        public var opaque: Bool
        /// The text before this session (nil when Mason created it) and as it is on disk now (nil when it is gone).
        public var before: String?
        public var current: String?
        public var added: Int
        public var removed: Int
    }

    /// One part of a file's diff, as the panel shows it: `Function render · lines 62–73` with Undo this part.
    public struct Hunk: Equatable, Sendable {
        public var index: Int
        /// The first and last line in the file as it is now (for a removal, where the lines were).
        public var first: Int
        public var last: Int
        public var added: Int
        public var removed: Int
        /// The changed lines, kept so an Undo this part on a file that changed since is refused.
        public var lines: [String]
        /// What the part is: the function, class, heading, element or rule it touches, else New, Removed or Changed lines.
        public var what: String = ""
        /// `<what it is> · lines a–b`.
        public var label: String {
            let name = what.isEmpty ? (removed == 0 ? "New lines" : added == 0 ? "Removed lines" : "Changed lines") : what
            return name + " · " + (first == last ? "line \(first)" : "lines \(first)–\(last)")
        }
    }

    /// What a part of a diff is, from its changed lines and the unchanged lines just above it (nearest first): the
    /// function or class it sits in or touches, a heading, an element, an id, a style rule or a declared name. The same
    /// words as Linux.
    public static func whatPart(added: [String], removed: [String], above: [String]) -> String {
        func first(_ lines: [String], _ pattern: String) -> String? {
            guard let regex = try? NSRegularExpression(pattern: pattern) else { return nil }
            for line in lines {
                let range = NSRange(line.startIndex..., in: line)
                if let match = regex.firstMatch(in: line, range: range), let found = Range(match.range(at: 1), in: line) {
                    let text = line[found].trimmingCharacters(in: .whitespaces)
                    if !text.isEmpty { return text }
                }
            }
            return nil
        }
        func clip(_ text: String, _ limit: Int) -> String { text.count <= limit ? text : String(text.prefix(limit - 1)).trimmingCharacters(in: .whitespaces) + "…" }
        let function = #"(?:function\s+|def\s+|fn\s+)([A-Za-z_$][\w$]*)"#, type = #"class\s+([A-Za-z_$][\w$]*)"#
        // The function or class the part sits in, when the lines just above it declare one.
        for line in above {
            let atMargin = line.first.map { !$0.isWhitespace } ?? false
            if atMargin, line.range(of: #"(?:function\s+|def\s+|fn\s+|class\s+)[A-Za-z_$]"#, options: .regularExpression) == nil { break }
            if let name = first([line], function) { return "Function " + name }
            if let name = first([line], type) { return "Class " + name }
        }
        for lines in [added, removed] {
            if let name = first(lines, function) { return "Function " + name }
            if let name = first(lines, type) { return "Class " + name }
            if let name = first(lines, #"<h[1-6][^>]*>([^<]{1,60})"#) { return "Heading “" + clip(name, 40) + "”" }
            if let name = first(lines, #"<(section|nav|header|footer|main|form|canvas|script|style|table)\b"#) { return "The <" + name + "> element" }
            if let name = first(lines, #"\bid="([^"]{1,40})""#) { return "#" + name }
            if let name = lines.lazy.compactMap(styleRule).first { return "Style " + clip(name, 40) }
            if let name = first(lines, #"(?:const|let|var)\s+([A-Za-z_$][\w$]*)"#) { return clip(name, 40) }
        }
        if !added.isEmpty, removed.isEmpty { return "New lines" }
        if added.isEmpty, !removed.isEmpty { return "Removed lines" }
        return "Changed lines"
    }

    /// The selector on a line that opens a style rule: `  .nav a {` → ".nav a"; nil for any other line. Read in one pass:
    /// a line can be all dashes, and a pattern that lets a dash belong to a name or stand between two tries every way of
    /// sharing them out.
    static func styleRule(_ line: String) -> String? {
        var text = line.unicodeScalars[...]
        func trimEnd() { while let last = text.last, last.properties.isWhitespace { text.removeLast() } }
        trimEnd()
        guard text.last == "{" else { return nil }
        text.removeLast(); trimEnd()
        text = text.drop { $0.properties.isWhitespace }
        func word(_ scalar: Unicode.Scalar) -> Bool {
            if scalar == "-" || scalar == "_" || scalar.properties.isAlphabetic { return true }
            switch scalar.properties.generalCategory {
            case .decimalNumber, .connectorPunctuation, .nonspacingMark, .spacingMark, .enclosingMark: return true
            default: return false
            }
        }
        let name = text.first == "." || text.first == "#" ? text.dropFirst() : text
        guard let first = name.first, first.isASCII, first.properties.isAlphabetic, let last = name.last, word(last),
              name.allSatisfy({ word($0) || $0.properties.isWhitespace || ">+~:.#".unicodeScalars.contains($0) }) else { return nil }
        return String(String.UnicodeScalarView(text))
    }

    /// What an operation did. `message` is the sentence to show; conflicts are named there in plain words.
    public struct Outcome: Equatable, Sendable {
        public var done: [String] = []
        public var conflicts: [String] = []
        public var message: String = ""
        /// Of `done`, the files that are now as you saved them while a request worked. The message names them.
        public var saved: [String] = []
    }

    public static let notFinal = "Nothing is final until you commit."
    public static func conflictWords(_ paths: [String]) -> String {
        guard !paths.isEmpty else { return "" }
        let named = paths.prefix(3).joined(separator: ", ") + (paths.count > 3 ? " and \(paths.count - 3) more" : "")
        return paths.count == 1 ? named + " changed after Mason edited it, so it was left as it is."
            : named + " changed after Mason edited them, so they were left as they are."
    }

    /// For files that went back to a version of yours, not to how they were before the request (docs/design/review-fixes.md §2).
    public static func savedWords(_ paths: [String]) -> String {
        guard paths.count > 1 else { return paths.first.map { $0 + " went back to the version you saved during the run." } ?? "" }
        let named = Array(paths.prefix(3)) + (paths.count > 3 ? ["\(paths.count - 3) more"] : [])
        return named.dropLast().joined(separator: ", ") + " and " + named[named.count - 1] + " went back to the versions you saved during the run."
    }

    // MARK: reading

    static func blobs(_ store: SessionStore) -> BlobStore { BlobStore(home: store.folder.deletingLastPathComponent()) }

    /// Each path the session changed in requests that were not undone: the first "before", the latest "after" and the
    /// latest request that touched it, in the order the files were first changed. `started` is when the request began
    /// that the file's "before" is from. What you did to a file between two requests is yours, so its change begins after
    /// that (docs/design/review-fixes.md §2).
    static func merged(_ session: Session) -> [(change: FileChange, turn: UUID, started: Date?)] {
        var merged: [String: (change: FileChange, turn: UUID, started: Date?)] = [:], order: [String] = []
        for turn in session.turns {
            for change in turn.listed {
                let earlier = merged[change.path]
                if earlier == nil { order.append(change.path) }
                if let earlier, change.goesOn(from: earlier.change) {
                    merged[change.path] = (earlier.change.then(change), turn.id, change.created ? turn.started : earlier.started)
                } else { merged[change.path] = (change, turn.id, turn.started) }
            }
        }
        return order.compactMap { merged[$0] }
    }

    /// The decision that still holds for a path: made against the request that last changed it.
    public static func decision(_ session: Session, path: String, turn: UUID) -> State? {
        guard let found = session.decisions?.last(where: { $0.path == path && $0.turn == turn }) else { return nil }
        return State(rawValue: found.state)
    }

    /// The session's changed files with their state. In review when done an undecided file is open; in the other modes
    /// an undecided file counts as kept. `workspace` reads the files as they are now.
    public static func files(_ session: Session, workspace: Workspace?) -> [File] {
        merged(session).map { entry in
            let change = entry.change
            let decided = decision(session, path: change.path, turn: entry.turn)
            let state: State = decided ?? (session.changes == .review ? .open : .kept)
            var current: String? = change.deleted ? nil : change.after
            if !change.isOpaque, let workspace {
                if let read = try? workspace.data(change.path) { current = String(data: read, encoding: .utf8) } else { current = nil }
            }
            let counts = change.isOpaque || state == .undone ? (added: 0, removed: 0) : Diff.counts(before: change.before, after: current ?? "")
            return File(path: change.path, turn: entry.turn, state: state, created: change.created, deleted: change.deleted, opaque: change.isOpaque,
                        before: change.before, current: current, added: counts.added, removed: counts.removed)
        }
    }

    /// "1 kept · 1 undone · 4 to go. Nothing is final until you commit."
    public static func tally(_ files: [File]) -> String {
        let kept = files.filter { $0.state == .kept }.count, undone = files.filter { $0.state == .undone }.count, open = files.filter { $0.state == .open }.count
        var parts: [String] = []
        if kept > 0 { parts.append("\(kept) kept") }
        if undone > 0 { parts.append("\(undone) undone") }
        if open > 0 || parts.isEmpty { parts.append("\(open) to go") }
        return parts.joined(separator: " · ") + ". " + notFinal
    }

    /// True when the session left files to keep or undo: the sidebar's "something to review" dot.
    public static func needsReview(_ session: Session) -> Bool {
        guard session.changes == .review else { return false }
        return merged(session).contains { decision(session, path: $0.change.path, turn: $0.turn) == nil }
    }

    /// The parts of a diff, numbered from 0 in file order.
    public static func hunks(before: String?, current: String) -> [Hunk] {
        let rows = Diff.lines(before: before, after: current)
        var hunks: [Hunk] = []
        var index = 0
        var lastNew = 0
        while index < rows.count {
            if rows[index].kind == .same { lastNew = rows[index].number; index += 1; continue }
            var added = 0, removed = 0, first = Int.max, last = 0, lines: [String] = []
            var addedText: [String] = [], removedText: [String] = []
            // The unchanged lines just above, nearest first.
            var above: [String] = []
            var back = index
            while back > 0, above.count < 40 {
                back -= 1
                let row = rows[back]
                if row.kind == .removed || row.text.trimmingCharacters(in: .whitespaces).isEmpty { continue }
                above.append(row.text)
            }
            while index < rows.count, rows[index].kind != .same {
                let row = rows[index]
                if row.kind == .added {
                    added += 1; first = min(first, row.number); last = max(last, row.number); lastNew = row.number; addedText.append(row.text)
                } else {
                    removed += 1; removedText.append(row.text)
                }
                lines.append(String(row.kind.rawValue) + row.text)
                index += 1
            }
            if added == 0 { first = lastNew + (lastNew == 0 ? 1 : 0); last = first }
            hunks.append(Hunk(index: hunks.count, first: first, last: last, added: added, removed: removed, lines: lines,
                              what: whatPart(added: addedText, removed: removedText, above: above)))
        }
        return hunks
    }

    /// The text with one part of its diff put back as it was. Every other line keeps its own ending.
    public static func revert(before: String?, current: String, hunk: Int) -> String {
        let rows = Diff.lines(before: before, after: current)
        let now = Diff.split(current).ends, was = Diff.split(before ?? "").ends
        // A line that comes back takes the ending the whole file has now, or its own when the file has both kinds.
        let kinds = Set(now).subtracting([""]), only = kinds.count == 1 ? kinds.first : nil
        var output: [(text: String, end: String)] = [], part = -1, inChange = false
        for row in rows {
            if row.kind == .same { inChange = false; output.append((row.text, now[row.number - 1])); continue }
            if !inChange { part += 1; inChange = true }
            let undoing = part == hunk
            switch row.kind {
            case .added: if !undoing { output.append((row.text, now[row.number - 1])) }
            case .removed: if undoing { output.append((row.text, only ?? was[row.number - 1])) }
            case .same: break
            }
        }
        let usual = only ?? Diff.usual(kinds.isEmpty ? was : now)
        let endsWithNewline = current.utf8.last == 10 || (current.isEmpty && before?.utf8.last == 10)
        var text = ""
        for (index, line) in output.enumerated() {
            text += line.text
            if index < output.count - 1 || endsWithNewline { text += line.end.isEmpty ? usual : line.end }
        }
        return text
    }

    // MARK: deciding

    static func decide(_ session: inout Session, paths: [(String, UUID)], state: State) {
        var list = session.decisions ?? []
        for (path, turn) in paths {
            list.removeAll { $0.path == path }
            list.append(FileDecision(path: path, turn: turn, state: state.rawValue))
        }
        session.decisions = list
    }

    /// Keep(file): the change is decided; nothing on disk changes.
    public static func keep(_ session: inout Session, path: String, store: SessionStore) throws -> Outcome {
        guard let entry = merged(session).first(where: { $0.change.path == path }) else { throw MasonError("This session did not change \(path).") }
        decide(&session, paths: [(path, entry.turn)], state: .kept)
        try store.save(session)
        return Outcome(done: [path], message: "Kept \(path). " + notFinal)
    }

    /// KeepAll(): every file not yet decided is kept.
    public static func keepAll(_ session: inout Session, store: SessionStore) throws -> Outcome {
        let open = merged(session).filter { decision(session, path: $0.change.path, turn: $0.turn) == nil }
        decide(&session, paths: open.map { ($0.change.path, $0.turn) }, state: .kept)
        try store.save(session)
        let count = open.count
        return Outcome(done: open.map(\.change.path), message: count == 0 ? "Every file is already decided." : "Kept \(count) \(count == 1 ? "file" : "files"). " + notFinal)
    }

    /// Undo(file): the file goes back to how it was before this session, or to the version you last edited yourself; a
    /// file Mason created is deleted. A file that changed after Mason's last edit is left alone.
    public static func undo(_ session: inout Session, path: String, store: SessionStore) throws -> Outcome {
        guard let entry = merged(session).first(where: { $0.change.path == path }) else { throw MasonError("This session did not change \(path).") }
        if decision(session, path: path, turn: entry.turn) == .undone { return Outcome(message: "\(path) is already undone.") }
        let moved = try putBack(&session, where: { $0 == path }, store: store)
        if let left = moved.left.first { return Outcome(conflicts: [path], message: "\(path) could not be put back: \(left.why).") }
        guard moved.changed.isEmpty else { return Outcome(conflicts: [path], message: conflictWords([path])) }
        return Outcome(done: [path], message: (entry.change.created ? "Removed \(path), which Mason created." : "Put \(path) back as it was."))
    }

    /// Undo all: every file not already undone goes back; conflicts are left alone and named.
    public static func undoAll(_ session: inout Session, store: SessionStore) throws -> Outcome {
        let unread = session.turns.filter { !$0.undone }.flatMap { $0.unread ?? [] }
        return try undoEach(&session, where: { _ in true }, unread: unread, store: store)
    }

    /// `unread` are the files these requests may have changed unseen: those that are not as they were at first are named.
    static func undoEach(_ session: inout Session, where chosen: (String) -> Bool, unread: [UnreadFile], store: SessionStore) throws -> Outcome {
        var moved = try putBack(&session, where: chosen, store: store)
        var named = Set(moved.changed + moved.left.map(\.path))
        moved.left += PutBack.changed(unread.filter { named.insert($0.path).inserted }, in: session.workspace)
        let count = moved.done.count, words = [savedWords(moved.saved), conflictWords(moved.changed), NotPutBack.words(moved.left)].filter { !$0.isEmpty }
        return Outcome(done: moved.done, conflicts: moved.changed + moved.left.map(\.path),
                       message: ([count == 0 && words.isEmpty ? "Nothing to undo." : "Put back \(count) \(count == 1 ? "file" : "files")."] + words).joined(separator: " "), saved: moved.saved)
    }

    /// Puts the chosen files that are not undone yet back as you last had them, and keeps what came of it.
    private static func putBack(_ session: inout Session, where chosen: (String) -> Bool, store: SessionStore) throws -> PutBack.Result {
        let workspace = try Workspace(path: session.workspace)
        let entries = merged(session).filter { chosen($0.change.path) && decision(session, path: $0.change.path, turn: $0.turn) != .undone }
        let moved = PutBack.move(entries.map { ($0.change, $0.started) }, blobs: blobs(store), in: workspace)
        guard !moved.done.isEmpty else { return moved }
        decide(&session, paths: entries.filter { moved.done.contains($0.change.path) }.map { ($0.change.path, $0.turn) }, state: .undone)
        for path in moved.done {
            session.pendingNote = (session.pendingNote.map { $0 + " " } ?? "") + "The user undid your changes to \(path). Read it again before relying on what you saw earlier."
        }
        try store.save(session)
        return moved
    }

    /// UndoPart(file, hunk): one part of the file's current diff goes back as it was. `hunk` is the part as the panel
    /// showed it; when the file no longer has that part there, nothing changes. A file that changed after Mason's last edit
    /// is left alone, as Undo file leaves it: what is written here counts as Mason's from then on. The only part is the
    /// whole change, so it goes back as Undo file does it.
    public static func undoPart(_ session: inout Session, path: String, hunk: Hunk, store: SessionStore) throws -> Outcome {
        let workspace = try Workspace(path: session.workspace)
        guard let entry = merged(session).first(where: { $0.change.path == path }) else { throw MasonError("This session did not change \(path).") }
        guard !entry.change.isOpaque else { throw MasonError("\(path) is binary or too large to undo a part of. Use Undo file.") }
        let data = try? workspace.data(path)
        guard entry.change.left(data) else { return Outcome(conflicts: [path], message: conflictWords([path])) }
        // Where the run deleted the file, its text is gone and the only part is all of it.
        let current = data.map { String(decoding: $0, as: UTF8.self) } ?? ""
        let parts = hunks(before: entry.change.before, current: current)
        guard hunk.index < parts.count, parts[hunk.index] == hunk else { return Outcome(conflicts: [path], message: "\(path) changed since you looked at it. Look again, then undo the part.") }
        // Line endings and the end of the file too.
        if parts.count == 1 { return try undo(&session, path: path, store: store) }
        let reverted = revert(before: entry.change.before, current: current, hunk: hunk.index)
        try workspace.write(path, data: Data(reverted.utf8))
        // The latest record of the file follows it, so undoing the run or the file later still matches it.
        func follow(_ change: inout FileChange) { change.after = reverted; change.afterBlob = nil; change.afterMissing = nil }
        if let at = session.turns.firstIndex(where: { $0.id == entry.turn }) {
            if let index = session.turns[at].design?.firstIndex(where: { $0.path == path }) { follow(&session.turns[at].design![index]) }
            else if let index = session.turns[at].changes.firstIndex(where: { $0.path == path }) { follow(&session.turns[at].changes[index]) }
        }
        session.pendingNote = (session.pendingNote.map { $0 + " " } ?? "") + "The user put back part of your change to \(path) (lines \(hunk.first)–\(hunk.last)). Read it again before relying on what you saw earlier."
        try store.save(session)
        return Outcome(done: [path], message: "Undid “\(hunk.what.isEmpty ? hunk.label : hunk.what)” in \(path).")
    }

    // MARK: committing

    /// A short commit message from the run's own answer and file list (agent-loop.md §10): the answer's first sentence
    /// as the subject (the request when there is no answer), then the files.
    public static func commitMessage(answer: String?, request: String, paths: [String]) -> String {
        let source = (answer?.trimmingCharacters(in: .whitespacesAndNewlines)).flatMap { $0.isEmpty ? nil : $0 } ?? request
        var subject = source.components(separatedBy: "\n").first { !$0.trimmingCharacters(in: .whitespaces).isEmpty } ?? ""
        subject = subject.replacingOccurrences(of: #"^[#>*\-\s]+"#, with: "", options: .regularExpression).replacingOccurrences(of: "**", with: "").replacingOccurrences(of: "`", with: "")
        if let end = subject.range(of: #"[.!?](\s|$)"#, options: .regularExpression) { subject = String(subject[..<end.lowerBound]) }
        subject = subject.trimmingCharacters(in: .whitespaces)
        if subject.count > 72 { subject = String(subject.prefix(71)).trimmingCharacters(in: .whitespaces) + "…" }
        if subject.isEmpty { subject = "Mason run" }
        let listed = paths.sorted().prefix(20).map { "- " + $0 }.joined(separator: "\n") + (paths.count > 20 ? "\n- and \(paths.count - 20) more" : "")
        return subject + "\n\n" + listed
    }

    /// The paths a run changed whose content is still what the run left: a file the user edited meanwhile is not
    /// committed (agent-loop.md §10). Files a command changed are included.
    public static func stillAsRunLeft(_ turn: Turn, workspace: Workspace) -> (paths: [String], skipped: [String]) {
        var last: [String: FileChange] = [:]
        for change in turn.changes { last[change.path] = change }
        var paths: [String] = [], skipped: [String] = []
        for (path, change) in last.sorted(by: { $0.key < $1.key }) {
            let file = workspace.root.appendingPathComponent(path)
            let data = FileManager.default.contents(atPath: file.path)
            let same: Bool
            if change.afterMissing == true { same = !OwnGit.isFile(file) }
            else if let blob = change.afterBlob { same = data.map { StoredSnapshots.hash($0) == blob } ?? false }
            else { same = data == Data(change.after.utf8) }
            if same { paths.append(path) } else { skipped.append(path) }
        }
        return (paths, skipped)
    }
}
