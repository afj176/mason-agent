import Foundation

/// The sessions a window has open, so another mason can have the rest (docs/design/review-fixes.md §14). A window opens
/// the session it shows and the one whose request runs. A session that another program has open shows for reading; when
/// that program is done with it, the window opens it and shows what was done there.
public final class OpenSessions {
    public struct View {
        /// Another program has the session open: it can be read here, not changed.
        public var elsewhere = false
        /// The session as that program left it, when it changed since this window last had it.
        public var changed: Session?
    }

    private let store: SessionStore
    private var shared: Set<UUID> = []
    /// Each session's file as this window last knew it.
    private var known: [UUID: String] = [:]

    public init(_ store: SessionStore) { self.store = store }

    /// Called when another session comes into view, and every second. `running` is the session a request runs in here.
    public func show(_ id: UUID?, running: UUID?) -> View {
        var stay = Set([running].compactMap { $0 })
        if let id, !shared.contains(id) { stay.insert(id) }
        // As this window left them: what differs later was done by another program.
        for left in store.leave(except: stay) { known[left] = print(left) }
        var view = View()
        guard let id, id != running, !store.has(id) else { return view }
        view.elsewhere = store.elsewhere(id)
        if !view.elsewhere, !shared.contains(id) {
            view.elsewhere = !claim(id, changed: &view.changed)
            return view
        }
        view.changed = readIfChanged(id, opened: false)
        return view
    }

    /// Opens a session to change it: false while another program has it. `changed` as in View.
    public func claim(_ id: UUID, changed: inout Session?) -> Bool {
        if store.has(id) { return true }
        guard store.take(id) else { return false }
        changed = readIfChanged(id, opened: true)
        return true
    }

    /// A terminal handed the session over with /design open and goes on with it too. Such a session is open here only
    /// while something is done in it, so each side can go on when the other is at rest.
    public func share(_ id: UUID) { shared.insert(id) }

    private func print(_ id: UUID) -> String {
        let file = (try? FileManager.default.attributesOfItem(atPath: store.folder.appendingPathComponent(id.uuidString + ".json").path)) ?? [:]
        let saved = (file[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0
        return "\(saved) \(file[.size] ?? 0) \(file[.systemFileNumber] ?? 0)"
    }

    private func readIfChanged(_ id: UUID, opened: Bool) -> Session? {
        let now = print(id)
        guard known[id] != now else { return nil }
        known[id] = now
        return opened ? try? store.open(id) : store.reload(id)
    }
}
