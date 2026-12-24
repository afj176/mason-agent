import Foundation

// Rewind to here (docs/design/steps-and-rewind.md §4–5): go back to before one of your messages. Files go back with
// the same restore and conflict rule as Undo run (a file changed outside Mason since is left as it is and named); the
// conversation loses that request and everything after it, model context included, and the request goes back in the
// box. Undo run / Redo on the result card stay: they are a rewind of the latest run, files only.

public enum RewindChoice: String, CaseIterable, Equatable, Sendable {
    case both, files, conversation

    public var title: String {
        switch self {
        case .both: return "Files and conversation"
        case .files: return "Files only"
        case .conversation: return "Conversation only"
        }
    }

    /// `/rewind N files`, `f`, `c`, `both`…; nil for anything else.
    public static func parse(_ word: String) -> RewindChoice? {
        switch word.lowercased() {
        case "", "both", "b", "all", "files-and-conversation": return .both
        case "files", "file", "f": return .files
        case "conversation", "conv", "c", "chat": return .conversation
        default: return nil
        }
    }
}

/// What a rewind to before one request would do, for the dialog and the command line's list.
public struct RewindPlan: Equatable, Sendable {
    public struct File: Equatable, Sendable {
        public let path: String
        /// Lines the rewind puts back and takes away.
        public let added: Int
        public let removed: Int
    }
    /// The request, as index into the session's turns.
    public let turn: Int
    public let request: String
    /// The files that change back, oldest change first.
    public let files: [File]
    /// How many replies (requests and what Mason did about them) go.
    public let replies: Int

    /// "Rewind to before this message?"
    public static let title = "Rewind to before this message?"
    /// "“Make the atmosphere slider bigger…” and everything after it."
    public var line: String { "“\(Rewind.clip(request, 34))” and everything after it." }
    public static let note = "Your message goes back in the box so you can change it and send again. Files you edited yourself since then are left alone."
    public static let running = "Stop the run first"

    /// The line under each choice.
    public func detail(_ choice: RewindChoice) -> String {
        switch choice {
        case .both:
            return "Undo \(files.count) \(files.count == 1 ? "file" : "files") and remove \(replies) \(replies == 1 ? "reply" : "replies")"
        case .files: return "Keep the conversation, put the files back"
        case .conversation: return "Keep the files as they are now"
        }
    }
}

public enum Rewind {
    static func clip(_ text: String, _ limit: Int) -> String {
        let line = text.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespaces)
        return line.count > limit ? String(line.prefix(limit)).trimmingCharacters(in: .whitespaces) + "…" : line
    }

    /// The plan for rewinding to before request `index` (from 0).
    public static func plan(_ session: Session, turn index: Int) -> RewindPlan? {
        guard session.turns.indices.contains(index) else { return nil }
        var earliest: [String: FileChange] = [:], latest: [String: FileChange] = [:], order: [String] = []
        for turn in session.turns[index...] {
            for change in turn.undone ? [] : turn.changes {
                if latest[change.path] == nil { order.append(change.path) }
                // Going back ends where you changed the file yourself.
                if latest[change.path].map(change.follows) != true { earliest[change.path] = change }
                latest[change.path] = change
            }
            // What you changed in the Design tab after it stays as it is, unless you brought back there what the request left.
            for yours in turn.design ?? [] where latest[yours.path]?.left(yours.deleted ? nil : Data(yours.after.utf8)) != true {
                order.removeAll { $0 == yours.path }
                latest[yours.path] = nil
            }
        }
        let files = order.map { path -> RewindPlan.File in
            guard let first = earliest[path], let last = latest[path], !first.isOpaque, !last.isOpaque else { return RewindPlan.File(path: path, added: 0, removed: 0) }
            let counts = Diff.counts(before: last.deleted ? nil : last.after, after: first.created ? "" : (first.before ?? ""))
            return RewindPlan.File(path: path, added: counts.added, removed: counts.removed)
        }
        return RewindPlan(turn: index, request: session.turns[index].request, files: files, replies: session.turns.count - index)
    }

    /// The rows of the command line's `/rewind` list: number, request, files it changed.
    public static func list(_ session: Session, width: Int = 80) -> [(number: Int, request: String, files: String)] {
        session.turns.enumerated().map { index, turn in
            let count = Set(turn.changes.map(\.path)).count
            return (index + 1, clip(turn.request, max(16, width - 24)), count == 0 ? "" : "\(count) \(count == 1 ? "file" : "files")")
        }
    }

    public struct Result: Equatable, Sendable {
        /// The request that went back in the box.
        public var request: String
        public var restored: [String] = []
        /// Files changed outside Mason since, left as they are.
        public var skipped: [String] = []
        /// Files that could not go back, or that may be the user's own.
        public var left: [NotPutBack] = []
        /// Of `restored`, the files that are now as the user saved them while a request worked.
        public var saved: [String] = []
        public var removedReplies = 0
    }

    /// Rewinds the session to before request `index` (from 0). Refused while a run is going.
    @discardableResult
    public static func apply(_ session: inout Session, turn index: Int, choice: RewindChoice, store: SessionStore) throws -> Result {
        guard session.state != "Running" else { throw MasonError(RewindPlan.running + ".") }
        guard session.turns.indices.contains(index) else { throw MasonError("Give the number of one of your messages in this session.") }
        let request = session.turns[index].request
        var result = Result(request: request)
        // The conversation's cut is found first, so nothing changes when it cannot be made.
        var cut: Int?
        if choice != .files {
            switch TurnPlaces.place(session, turn: index) {
            case .at(let place): cut = place
            case .summarized: throw MasonError("That message \(TurnPlaces.summarizedWhy) The conversation stays as it is. Rewind to a later one, or the files only.")
            case .unknown: throw MasonError("That message \(TurnPlaces.unknownWhy) The conversation stays as it is. Rewind to another one, or the files only.")
            }
        }
        if choice != .conversation {
            // Newest first, each later run's changes go back, with Undo run's conflict rule.
            while let latest = session.nextToUndo(), latest >= index {
                guard let undone = try Agent.undoRun(&session, turn: session.turns[latest].id, store: store) else { break }
                for path in undone.restored where !result.restored.contains(path) { result.restored.append(path) }
                // An earlier request may take a file further back than the version saved in a later one.
                result.saved = result.saved.filter { !undone.restored.contains($0) } + undone.saved
                for file in undone.left where !result.left.contains(where: { $0.path == file.path }) { result.left.append(file) }
                for path in undone.skipped where !result.skipped.contains(path) && !result.left.contains(where: { $0.path == path }) { result.skipped.append(path) }
            }
        }
        if let cut {
            let turn = session.turns[index]
            let removed = Set(session.turns[index...].map(\.id))
            result.removedReplies = session.turns.count - index
            let summary = TurnPlaces.cut(&session, turn: index, at: cut)
            session.activities = Array(session.activities.prefix(min(turn.firstActivity, session.activities.count)))
            session.decisions = session.decisions?.filter { !removed.contains($0.turn) }
            if session.decisions?.isEmpty == true { session.decisions = nil }
            if let turn = session.suggestedNote?.turn, removed.contains(turn) { session.suggestedNote = nil }
            session.ask = nil
            session.ending = nil
            session.repeatStop = nil
            session.state = "Ready"
            session.detail = ""
            if choice == .conversation, !(session.turns.isEmpty && turn.changes.isEmpty) {
                session.pendingNote = "The user rewound the conversation to before an earlier request but kept the files as they are now. Read files again before relying on what you saw earlier."
            } else if choice == .both {
                let yours = result.saved + result.skipped.filter { !result.saved.contains($0) }
                let changed = yours.isEmpty ? "" : " These files were changed outside Mason and left as they are: " + yours.joined(separator: ", ") + "."
                let left = result.left.isEmpty ? "" : " " + NotPutBack.words(result.left)
                session.pendingNote = (changed + left).isEmpty ? nil : "The user rewound to before an earlier request." + changed + left
            }
            if let summary { session.pendingNote = summary + (session.pendingNote.map { "\n\n" + $0 } ?? "") }
        }
        session.updated = Date()
        try store.save(session)
        return result
    }

    /// What the app and the command line say after a rewind.
    public static func summary(_ result: Result, choice: RewindChoice) -> String {
        var parts: [String] = []
        if choice != .conversation {
            parts.append(result.restored.isEmpty ? "No files to put back" : "Put back \(result.restored.count) \(result.restored.count == 1 ? "file" : "files")")
        }
        if choice != .files { parts.append("removed \(result.removedReplies) \(result.removedReplies == 1 ? "reply" : "replies")") }
        var text = Steps.sentence(parts.joined(separator: " and ")) + "."
        if !result.saved.isEmpty { text += " " + Keeping.savedWords(result.saved) }
        if !result.skipped.isEmpty { text += " " + Keeping.conflictWords(result.skipped) }
        if !result.left.isEmpty { text += " " + NotPutBack.words(result.left) }
        return text
    }
}
