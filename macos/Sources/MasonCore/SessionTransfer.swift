import Foundation

// Forking a session from an earlier request, and moving a session between computers or projects as a file.

public enum SessionTransfer {
    public static let format = 1
    public static let maxBytes = 24 * 1024 * 1024

    public struct Fork {
        public var session: Session
        /// The request the fork stops before, for the user to edit and send again.
        public var request: String
        public var restored: [String] = []
        public var skipped: [String] = []
        public var left: [NotPutBack] = []
    }

    struct Exported: Codable {
        var format: Int
        var app: String
        var at: Date
        var sanitized: Bool
        var session: Session
    }

    /// A new session holding the conversation before request number `index` (from 0). With `restoreFiles`, the project
    /// goes back to how it was before that request: each later request's changes are undone, newest first. A file
    /// changed since is left alone and reported.
    public static func fork(_ source: inout Session, store: SessionStore, turn index: Int, restoreFiles: Bool) throws -> Fork {
        guard source.state != "Running" else { throw MasonError("Stop the request that is running before forking.") }
        guard source.turns.indices.contains(index) else { throw MasonError("Give the number of a request in this session.") }
        let cut: Int
        switch TurnPlaces.place(source, turn: index) {
        case .at(let place): cut = place
        case .summarized: throw MasonError("That request \(TurnPlaces.summarizedWhy) Fork from a later one.")
        case .unknown: throw MasonError("That request \(TurnPlaces.unknownWhy) Fork from another one.")
        }
        let turn = source.turns[index]
        var restored: [String] = [], skipped: [String] = [], left: [NotPutBack] = [], saved: [String] = []
        if restoreFiles {
            while let latest = source.nextToUndo(), latest >= index {
                guard let result = try Agent.undoLatest(&source, store: store) else { break }
                // Several requests may have changed the same file: it counts once.
                for path in result.restored where !restored.contains(path) { restored.append(path) }
                for path in result.skipped where !skipped.contains(path) { skipped.append(path) }
                for file in result.left where !left.contains(where: { $0.path == file.path }) { left.append(file) }
                saved = saved.filter { !result.restored.contains($0) } + result.saved
            }
        }
        var fork = try store.create(workspace: source.workspace, permission: source.permission.allowsAuto ? .reviewEdits : source.permission)
        fork.title = (source.title.count > 46 ? String(source.title.prefix(46)) + "…" : source.title) + " · fork"
        fork.askOnly = source.askOnly
        fork.agent = source.agent
        fork.messages = source.messages
        fork.turns = source.turns
        fork.earlier = source.earlier
        fork.pendingNote = TurnPlaces.cut(&fork, turn: index, at: cut)
        fork.activities = Array(source.activities.prefix(min(turn.firstActivity, source.activities.count)))
        fork.archived = source.archived
        fork.compactions = source.compactions
        fork.milestones = source.milestones
        let request = turn.request.count > 50 ? String(turn.request.prefix(50)) + "…" : turn.request
        fork.detail = "Forked before “\(request)”. Edit the request and send it."
        if restoreFiles {
            fork.detail += " Files put back: \(restored.count)"
            fork.detail += skipped.isEmpty ? "." : "; changed since and left alone: \(skipped.joined(separator: ", "))."
            if !saved.isEmpty { fork.detail += " " + Keeping.savedWords(saved) }
            if !left.isEmpty { fork.detail += " " + NotPutBack.words(left) }
        }
        try store.save(fork)
        return Fork(session: fork, request: turn.request, restored: restored, skipped: skipped, left: left)
    }

    /// What was typed after /export: a file's name, which can have spaces in it, and "sanitized" as the last or the first
    /// word. Nil when no file is named.
    public static func exportWords(_ typed: String) -> (name: String, sanitized: Bool)? {
        let name = typed.trimmingCharacters(in: .whitespaces), words = name.split(whereSeparator: \.isWhitespace)
        guard let first = words.first, let last = words.last else { return nil }
        let rest: Substring
        if last.lowercased() == "sanitized" { rest = name.dropLast(last.count) } else if first.lowercased() == "sanitized" { rest = name.dropFirst(first.count) } else { return (name, false) }
        let file = rest.trimmingCharacters(in: .whitespaces)
        return file.isEmpty ? nil : (file, true)
    }

    /// The session as a file. With `sanitize` it is `SanitizedCopy`.
    public static func export(_ session: Session, sanitize: Bool) throws -> Data {
        var copy = sanitize ? SanitizedCopy.of(session) : session
        copy.pendingInput = nil
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        return try encoder.encode(Exported(format: format, app: "Mason Agent", at: Date(), sanitized: sanitize, session: copy))
    }

    /// Adds an exported session to a project under a new identity. File history and undo stay with the original.
    public static func importSession(_ data: Data, store: SessionStore, workspace: String) throws -> Session {
        guard data.count <= maxBytes else { throw MasonError("The session file is larger than 24 MiB.") }
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        guard let exported = try? decoder.decode(Exported.self, from: data) else { throw MasonError("That file is not a Mason session export.") }
        guard exported.format == format else { throw MasonError("That session export is in a format this version does not read.") }
        var target = try store.create(workspace: workspace)
        let source = exported.session
        target.title = source.title + " · imported"
        target.messages = source.messages
        target.activities = source.activities
        target.turns = source.turns.map { var turn = $0; turn.changes = []; turn.design = nil; turn.unread = nil; turn.commitStart = nil; turn.undone = false; turn.undoNumber = nil; return turn }
        target.askOnly = source.askOnly
        target.agent = source.agent
        target.archived = source.archived
        target.compactions = source.compactions
        target.earlier = source.earlier
        target.detail = "Imported \(exported.sanitized ? "a sanitized" : "a") session. File history and undo stay with the original."
        try store.save(target)
        return target
    }

    public static let help = """
    /fork NUMBER [files]     A new session from before request NUMBER; "files" also puts the project back as it was then
    /export FILE [sanitized] Save this session as a file; "sanitized" leaves out the project's path, likely secrets, pictures and the text of files
    /import FILE             Add an exported session to this project
    """
}
