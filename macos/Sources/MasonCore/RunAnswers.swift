import Foundation

/// What makes a question the same one again within a run, where its tool and its subject do not say it all
/// (docs/design/review-fixes.md §8): a "no" holds for exactly that edit, for that command in that folder, for that call.
enum SameQuestion {
    /// An edit: the file, however its path is written, and the text of the change.
    static func edit(_ path: String, _ arguments: [String: Any], workspace: Workspace) -> String {
        var given: [[String: Any]] = [arguments], changes: [[String]] = []
        if let several = arguments["edits"] as? [[String: Any]] { given = several }
        for change in given {
            var said: [String] = []
            for name in ["old_text", "new_text", "content"] { said.append(change[name] as? String ?? "") }
            if change["replace_all"] as? Bool == true || change["replace_all"] as? String == "true" { said.append("all") }
            changes.append(said)
        }
        return Agent.scopePath(path, workspace: workspace) + "\n" + text(changes)
    }
    /// A patch: its text.
    static func patch(_ patch: String) -> String { "patch\n" + patch.trimmingCharacters(in: .whitespacesAndNewlines) }
    /// A command: the folder it runs in and its line.
    static func command(_ line: String, in folder: String?, workspace: Workspace) -> String {
        Agent.scopePath(folder ?? "", workspace: workspace) + "\n" + line
    }
    /// A call of an MCP server: its tool and its arguments.
    static func call(_ name: String, _ arguments: [String: Any]) -> String { name + "\n" + text(arguments) }

    private static func text(_ value: Any) -> String {
        String(decoding: (try? JSONSerialization.data(withJSONObject: value, options: [.sortedKeys])) ?? Data(), as: UTF8.self)
    }
}

extension Agent {
    /// The user wrote something: what they said no to in this run may be asked about again (docs/design/review-fixes.md §8).
    func forgetRefusals() {
        runAnswers.clear()
        network?.forgetRefusals()
        web?.forgetRefusals()
    }
}
