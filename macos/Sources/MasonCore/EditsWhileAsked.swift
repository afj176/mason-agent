import Foundation

// A file may be saved while the card that asks about an edit to it is open (docs/design/review-fixes.md §13).

extension FileTools {
    /// The file is no longer the one the card was made from. The model gets the text as it is now; `current` is nil when the
    /// file is gone or holds no text.
    public static func changedWhileWaiting(path: String, shown: String?, current: String?) -> String {
        let said = "\(path) changed while the edit was waiting for approval, so nothing was written."
        guard let current else { return said }
        let lines = current.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak).count
        let text: String
        if lines <= shortFile { text = " Its current text:\n" + numberedLines(current, from: 1, to: lines) }
        else { text = " The current text where it changed:\n" + changedRegion(before: shown, after: current) }
        return said + text + "\nMake your change against this text."
    }
}

extension Agent {
    /// Right before an approved edit is written: each file has to be the one its card was made from (nil: there was none).
    /// Otherwise nothing is written, your version stays, and the model has seen the current text from then on.
    func stillAsShown(_ files: [(path: String, shown: String?)], workspace: Workspace, session: inout Session) throws {
        var changed: [String] = []
        for (path, shown) in files {
            let there = workspace.exists(path), now = there ? try? workspace.read(path) : nil
            // Compared byte by byte: Swift takes two spellings of one letter for the same text.
            if let shown, let now, shown.utf8.elementsEqual(now.utf8) { continue }
            if shown == nil, !there { continue }
            let key = Agent.scopePath(path, workspace: workspace)
            seen[key] = now
            session.saved(key)
            changed.append(FileTools.changedWhileWaiting(path: path, shown: shown, current: now))
        }
        if !changed.isEmpty { throw MasonError(changed.joined(separator: "\n\n")) }
    }
}

extension Session {
    /// You saved this file while a card about it was open.
    mutating func saved(_ path: String) { if savedMeanwhile?.contains(path) != true { savedMeanwhile = (savedMeanwhile ?? []) + [path] } }

    /// The next change to a file you saved while a card about it was open: undoing it goes back to your version, not past it.
    mutating func startsOver(_ path: String) -> Bool? {
        guard let at = savedMeanwhile?.firstIndex(of: path) else { return nil }
        savedMeanwhile?.remove(at: at)
        if savedMeanwhile?.isEmpty == true { savedMeanwhile = nil }
        return true
    }
}
