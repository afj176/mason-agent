import SwiftUI
import MasonCore

// Keeping and undoing from the result card and the Changes panel (docs/design/thread-first.md §3–5): the engine's
// Keep, KeepAll, Undo, UndoPart and UndoRun, the mode for changes, and the for-you-to-try answers.

extension AppModel {
    /// Runs one keeping operation on the session in view, saves it, and says what happened when there is a conflict.
    private func keeping(_ work: (inout Session, SessionStore) throws -> Keeping.Outcome) {
        guard var current = session, let store, !running else { return }
        do {
            let outcome = try work(&current, store)
            replace(current)
            reviewRevision += 1
            if !outcome.conflicts.isEmpty { notice = outcome.message }
            if !outcome.done.isEmpty, outcome.message.hasPrefix("Put") || outcome.message.hasPrefix("Removed") || outcome.message.hasPrefix("Undid") { restoredAt = Date() }
        } catch { notice = describe(error) }
    }

    func keepFile(_ path: String) { keeping { try Keeping.keep(&$0, path: path, store: $1) } }
    func keepAllFiles() { keeping { try Keeping.keepAll(&$0, store: $1) } }
    func undoFile(_ path: String) { keeping { try Keeping.undo(&$0, path: path, store: $1) } }
    func undoAllFiles() { keeping { try Keeping.undoAll(&$0, store: $1) } }
    /// Keep these / Undo these: the files the latest run changed (docs/design/steps-and-rewind.md §3).
    func keepFiles(_ paths: Set<String>) { keeping { try Keeping.keep(&$0, paths: paths, store: $1) } }
    func undoFiles(_ paths: Set<String>) { keeping { try Keeping.undo(&$0, paths: paths, store: $1) } }

    /// Rewind to here (docs/design/steps-and-rewind.md §4): files, conversation or both go back to before `turn`, and
    /// the request goes back in the box. Refused while a run goes.
    func rewind(to turn: Turn, choice: RewindChoice) {
        guard var current = session, let store, !running, let index = current.turns.firstIndex(where: { $0.id == turn.id }) else { return }
        do {
            let result = try Rewind.apply(&current, turn: index, choice: choice, store: store)
            replace(current)
            reviewRevision += 1
            if choice != .conversation, !result.restored.isEmpty { restoredAt = Date() }
            if choice != .files { draft = result.request }
            notice = Rewind.summary(result, choice: choice)
        } catch { notice = describe(error) }
        rewinding = nil
    }
    func undoPart(_ path: String, _ hunk: Keeping.Hunk) { keeping { try Keeping.undoPart(&$0, path: path, hunk: hunk, store: $1) } }

    /// The result card's Undo run: everything one request changed goes back.
    func undoRun(_ turn: UUID) {
        guard var current = session, let store, !running else { return }
        do {
            guard let result = try Agent.undoRun(&current, turn: turn, store: store) else { notice = "Nothing to undo in this run."; return }
            replace(current)
            reviewRevision += 1
            restoredAt = Date()
            if !result.skipped.isEmpty { notice = Keeping.conflictWords(result.skipped) }
        } catch { notice = describe(error) }
    }

    /// The access menu's "Review changes when done" switch, for the session in view.
    func setReviewsWhenDone(_ on: Bool) { setChangesMode(on ? .review : .keep) }

    /// Review or keep when a run is done, for the session in view.
    func setChangesMode(_ mode: ChangesMode) {
        guard var current = session, !running else { return }
        ChangesMode.apply(mode, to: &current)
        save(current)
        reviewRevision += 1
    }

    func setCommitAfterRun(_ on: Bool) {
        guard var current = session, !running else { return }
        current.commitAfterRun = on ? true : nil
        save(current)
    }

    /// Settings: the mode new sessions start with, and whether they also commit after each run.
    var changesDefaults: ChangesDefaults { ChangesDefaults.load(home: dataHome) }
    func setChangesDefaults(_ defaults: ChangesDefaults) {
        do { try defaults.save(home: dataHome); objectWillChange.send() } catch { notice = describe(error) }
    }

    /// Opens the side panel on Changes, optionally on one file.
    func openChanges(_ path: String? = nil) {
        if let path { reviewPath = path }
        panel = "changes"
        showChanges = true
    }

    /// Opens the side panel on Preview, on a page when one is named.
    func openPreview(_ page: String? = nil) {
        if let page { pageShown = page; previewItem = nil }
        panel = "website"
        showChanges = true
    }

    /// The first web page a run made or changed, for Open preview.
    func previewPage(of turn: Turn, rows: [RunCard.Row] = []) -> String? {
        if let page = rows.compactMap(\.page).first { return page }
        return turn.changes.map(\.path).first { ["html", "htm"].contains(($0 as NSString).pathExtension.lowercased()) }
    }

    /// "Looks right": a thing to try that the user tried is checked, by them.
    func confirmTried(_ turn: UUID, _ what: String) {
        guard var current = session, let index = current.turns.firstIndex(where: { $0.id == turn }) else { return }
        var confirmed = current.turns[index].confirmed ?? []
        if !confirmed.contains(what) { confirmed.append(what) }
        current.turns[index].confirmed = confirmed
        save(current)
    }

    /// "Not quite…": the item goes into the request box, so Mason fixes it next.
    func notQuite(_ what: String) {
        let line = "Not quite: \(what) — "
        draft = draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? line : draft + "\n" + line
    }

    /// "Fix it": what failed, with what was expected and what was seen, sent as the next request.
    func fixFailures(_ card: RunCard) {
        let failed = card.rows.filter { $0.mark == .failed }
        guard !failed.isEmpty else { return }
        let lines = failed.map { row -> String in
            var line = "- " + row.what
            if let expected = row.expected { line += " (expected: \(expected)" + (row.saw.map { "; saw: \($0)" } ?? "") + ")" }
            return line
        }
        draft = "These checks failed. Fix them:\n" + lines.joined(separator: "\n")
        send()
    }

    /// The Git branch the project is on, read from .git/HEAD; nil outside a repository or on a detached head.
    static func branch(of workspace: String) -> String? {
        let root = URL(fileURLWithPath: workspace)
        var git = root.appendingPathComponent(".git")
        var isFolder: ObjCBool = false
        guard FileManager.default.fileExists(atPath: git.path, isDirectory: &isFolder) else { return nil }
        if !isFolder.boolValue {
            // A worktree: ".git" names the folder that holds its HEAD.
            guard let text = try? String(contentsOf: git, encoding: .utf8), let line = text.split(separator: "\n").first, line.hasPrefix("gitdir:") else { return nil }
            let target = line.dropFirst("gitdir:".count).trimmingCharacters(in: .whitespaces)
            git = target.hasPrefix("/") ? URL(fileURLWithPath: target) : root.appendingPathComponent(target)
        }
        guard let head = try? String(contentsOf: git.appendingPathComponent("HEAD"), encoding: .utf8) else { return nil }
        let trimmed = head.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.hasPrefix("ref: refs/heads/") else { return nil }
        return String(trimmed.dropFirst("ref: refs/heads/".count))
    }
}
