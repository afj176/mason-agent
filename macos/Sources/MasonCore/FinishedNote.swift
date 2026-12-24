import Foundation

extension Session {
    /// What a finished request has to say besides its answer and the project's check, on one line: what became of "Also
    /// commit after each run", for one. Empty when there is nothing, and for a request that ended in another way.
    public var finishedNote: String {
        guard state == "Completed", ending?.code == "done" else { return "" }
        var note = Substring(detail)
        for said in [Agent.cutShortNote, verification ?? ""] where !said.isEmpty && note.hasPrefix(said) {
            note = note.dropFirst(said.count).drop { $0 == " " }
        }
        return Visible.line(String(note))
    }
}

extension RunCommit {
    /// What became of the commit, in the words the session keeps: how many files it holds and what stayed out, or why there
    /// is none. Empty when nothing was left to commit. `stopped` is said when the request was ended while it finished.
    func words(_ session: inout Session, held: String?, stopped: () -> String) async -> String {
        do {
            let said = try await finish(&session, held: held) ?? ""
            session.turns[session.turns.count - 1].keepOwnNames()
            return said
        } catch is CancellationError {
            return stopped()
        } catch {
            return RunCommit.reason(error)
        }
    }

    /// Why a finished run may not be committed: a JSON file it broke, or the project's own check.
    static func unchecked(invalidJSON: Bool, verification: String?) -> String {
        if invalidJSON { return "Not committed: a JSON file the run changed can't be read." }
        switch verification {
        case "Project verification failed": return "Not committed: the project's check did not pass."
        case "Project verification stale or incomplete": return "Not committed: files changed after the project's check."
        default: return "Not committed: the project's check was not run."
        }
    }

    /// "a.txt", "a.txt and b.txt", or the first two of more than three and how many there are besides.
    static func names(_ files: [String]) -> String {
        let named = files.prefix(3).map { Visible.line($0) }
        if files.count > 3 { return "\(named[0]), \(named[1]) and \(files.count - 2) more" }
        return named.count < 2 ? named.joined() : named.dropLast().joined(separator: ", ") + " and " + named[named.count - 1]
    }

    /// Git may explain at length why it does not commit. The last thing it says is the reason.
    private static func reason(_ error: Error) -> String {
        let said = ToolFailure.words(error).replacingOccurrences(of: #"^git \S+ failed: ?"#, with: "", options: .regularExpression)
        let last = said.split(whereSeparator: \.isNewline).last.map { String($0) }
        return "Couldn't commit: " + Steps.clip(last ?? "Git stopped", 120)
    }
}
