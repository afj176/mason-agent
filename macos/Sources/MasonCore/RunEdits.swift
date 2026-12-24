import Foundation

/// A session while a request runs in it (docs/design/review-fixes.md §19). The run works on a copy of its own and saves
/// it after every step, while the window shows another that the user goes on changing: its name, comments, marks, plan.
/// Every save is the two together, so neither wipes out what the other did, and so is the session when the run ends.
struct RunEdits {
    static let stopFirst = "Stop the run before deleting this session."
    /// What both started from: where the window's copy differs from it, the user changed something since.
    private var base: Session
    private(set) var window: Session
    private(set) var run: Session
    private(set) var edited = false

    init(_ shown: Session) { base = shown; window = shown; run = shown }

    mutating func ran(_ session: Session) { run = session }
    mutating func shows(_ session: Session) { window = session; edited = true }

    /// The run goes on with another request: `state` is the session as the last one left it, which the window shows now.
    mutating func follows(_ state: Session) -> Session {
        var then = self
        then.run = state
        window = then.together
        base = state
        return window
    }

    /// The run's session with what the user changed meanwhile.
    var together: Session {
        var session = run
        func keep<Value: Equatable>(_ field: WritableKeyPath<Session, Value>) {
            if window[keyPath: field] != base[keyPath: field] { session[keyPath: field] = window[keyPath: field] }
        }
        keep(\.title); keep(\.permission); keep(\.askOnly); keep(\.network); keep(\.agent); keep(\.reasoning)
        keep(\.automaticCompaction); keep(\.changesMode); keep(\.commitAfterRun)
        func list<Item: Equatable, Key: Hashable>(_ field: WritableKeyPath<Session, [Item]?>, _ key: (Item) -> Key) {
            let items = Self.list(base[keyPath: field] ?? [], window[keyPath: field] ?? [], run[keyPath: field] ?? [], key)
            session[keyPath: field] = items.isEmpty ? nil : items
        }
        list(\.comments) { $0.id }
        list(\.milestones) { $0.id }
        list(\.references) { $0 }
        list(\.pendingImages) { $0 }
        // A note the run suggested since is a new one: what the user did with the last says nothing about it.
        if run.suggestedNote == base.suggestedNote { session.suggestedNote = window.suggestedNote }
        // Of the design state the user draws marks, adjusts and answers the proposal; the rest is what the run saw.
        let before = base.designState, mine = window.designState
        var design = session.designState
        design.adjustments = Self.list(before.adjustments, mine.adjustments, design.adjustments) { $0.id }
        design.marks = Self.list(before.marks, mine.marks, design.marks) { $0.id }
        for item in Set(before.proposal.keys).union(mine.proposal.keys) where before.proposal[item] != mine.proposal[item] { design.proposal[item] = mine.proposal[item] }
        session.designState = design
        return session
    }

    /// A list both can change: the run's, without what the user took away, and with what the user added or changed.
    static func list<Item: Equatable, Key: Hashable>(_ base: [Item], _ window: [Item], _ run: [Item], _ key: (Item) -> Key) -> [Item] {
        if run == base { return window }
        let before = Dictionary(base.map { (key($0), $0) }, uniquingKeysWith: { first, _ in first })
        let shown = Set(window.map(key))
        var result = run.filter { before[key($0)] == nil || shown.contains(key($0)) }
        for item in window where before[key(item)] != item {
            if let index = result.firstIndex(where: { key($0) == key(item) }) { result[index] = item } else { result.append(item) }
        }
        return result
    }
}

/// The sessions a request runs in here. The window and the run save from different threads.
final class RunningSessions: @unchecked Sendable {
    private let lock = NSLock()
    private var edits: [UUID: RunEdits] = [:]

    func start(_ shown: Session) { lock.lock(); edits[shown.id] = RunEdits(shown); lock.unlock() }
    func has(_ id: UUID) -> Bool { lock.lock(); defer { lock.unlock() }; return edits[id] != nil }

    /// What to write when the run saved its copy, and when the user changed the window's.
    func ran(_ session: Session) -> Session { both(session) { $0.ran(session) } }
    func shows(_ session: Session) -> Session { both(session) { $0.shows(session) } }

    func follows(_ state: Session) -> Session {
        lock.lock(); defer { lock.unlock() }
        return edits[state.id]?.follows(state) ?? state
    }

    func end(_ result: Session) -> (session: Session, edited: Bool) {
        lock.lock(); defer { lock.unlock() }
        guard var last = edits.removeValue(forKey: result.id) else { return (result, false) }
        last.ran(result)
        return (last.together, last.edited)
    }

    private func both(_ session: Session, _ change: (inout RunEdits) -> Void) -> Session {
        lock.lock(); defer { lock.unlock() }
        guard edits[session.id] != nil else { return session }
        change(&edits[session.id]!)
        return edits[session.id]!.together
    }
}

public extension SessionStore {
    /// Said when a session is to be deleted while a request runs in it.
    static let stopFirst = RunEdits.stopFirst

    /// A request starts in this session, which the window shows like this. Until `runEnded`, what the run saves and what
    /// the user changes go together.
    func runStarts(_ shown: Session) { running.start(shown) }

    /// Saves the window's copy of a session, with the run's latest step while a request runs in it.
    func saveShown(_ session: Session) throws { try save(running.shows(session)) }

    /// The run went on with a message sent meanwhile: the session as the request before it ended, for the window.
    func runFollows(_ state: Session) -> Session { running.follows(state) }

    /// The run ended with this session: what it did together with what the user changed meanwhile.
    func runEnded(_ result: Session) -> Session {
        let end = running.end(result)
        if end.edited { saveSoon(end.session) }
        return end.session
    }
}
