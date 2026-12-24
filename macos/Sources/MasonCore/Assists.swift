import Foundation

// What Mason does so a small model is not held back by its own slips: paths it names the project by, files too long to
// read at once, edits copied with line numbers, and a look at a finished page by a model that reads images.

extension Agent {
    /// The argument names that hold a path in the project.
    static let pathArguments = ["path", "directory"]

    /// Rewrites the ways small models name the project ("/", "/workspace/…", the absolute project folder) to relative
    /// paths, in place. Returns each change as (what the model wrote, what Mason read it as).
    static func correctPaths(_ arguments: inout [String: Any], workspace: Workspace) -> [(String, String)] {
        var changed: [(String, String)] = []
        func fix(_ given: String) -> String {
            guard let relative = workspace.alias(given), relative != given else { return given }
            // "./" already means the project; only a path that really changed is worth noting.
            if given != "./" { changed.append((given, relative)) }
            return relative
        }
        for key in pathArguments { if let given = arguments[key] as? String { arguments[key] = fix(given) } }
        if let paths = arguments["paths"] as? [String] { arguments["paths"] = paths.map(fix) }
        return changed
    }

    /// What read_file and a clipped read say about the rest of a file.
    static func readRest(from line: Int) -> String { "Read the rest with read_file offset=\(line) limit=200." }

    /// A whole number the model sent as a number or as text.
    static func integer(_ value: Any?) -> Int? {
        if let number = value as? Int { return Int(bounded: number) }
        if let number = value as? Double, number.isFinite { return Int(bounded: number) }
        if let text = value as? String { return Int(text.trimmingCharacters(in: .whitespaces)).map { Int(bounded: $0) } }
        return nil
    }

    /// read_file with offset and limit: numbered lines of a file of up to 64 MiB. `text` is the whole file when it is
    /// small enough to keep as what the model saw.
    static func readPart(_ path: String, offset: Int, limit: Int, workspace: Workspace) throws -> (result: String, text: String?) {
        guard let data = try workspace.data(path) else { throw MasonError("\(path) does not exist.") }
        guard data.count <= 64 * 1024 * 1024 else { throw MasonError("\(path) is larger than 64 MiB.") }
        let text = String(decoding: data, as: UTF8.self)
        var lines = text.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak)
        // The line break that ends the last line does not start another.
        if lines.count > 1, lines.last?.isEmpty == true { lines.removeLast() }
        guard offset <= lines.count else { throw MasonError("\(path) has \(lines.count) lines.") }
        let end = min(lines.count, offset + min(limit, 2000) - 1)
        var rows: [String] = [], size = 0
        var last = offset - 1
        for number in offset...end {
            let row = "\(number)\t\(lines[number - 1].prefix(2000))"
            if size + row.count + 1 > readLimit, !rows.isEmpty { break }
            rows.append(row); size += row.count + 1; last = number
        }
        let trailer = "[lines \(offset)–\(last) of \(lines.count)" + (last < lines.count ? ". " + readRest(from: last + 1) : "") + "]"
        return (rows.joined(separator: "\n") + "\n" + trailer, data.count <= Workspace.maxFileBytes ? text : nil)
    }

    /// What a write or edit returns: the path and +a −r line counts. An edit adds the changed region numbered with three
    /// lines of context, so the model never has to read the file again to see its edit; a write or a new file is that
    /// one line only, since the model wrote every line of it (small-model-harness.md §2).
    static func changeResult(_ verb: String, path: String, before: String?, after: String, loose: Bool = false, changes: Int? = nil, region showsRegion: Bool = true) -> String {
        let counts = Diff.counts(before: before, after: after)
        let head = "\(verb) \(path)" + (changes.map { " with \($0) change\($0 == 1 ? "" : "s")" } ?? "") + " (+\(counts.added) −\(counts.removed))." + (loose ? " " + FileTools.looseNote : "")
        guard showsRegion, before != nil else { return head }
        let region = FileTools.changedRegion(before: before, after: after)
        return region.isEmpty ? head : head + "\n" + region
    }

    /// The most text read_file returns at once.
    static let readLimit = 60_000

    /// A file's text with each line numbered, cut at a whole line when it is long, saying where to read on.
    static func numbered(_ content: String) -> String {
        let lines = content.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak)
        var shown: [String] = [], size = 0
        for (index, line) in lines.enumerated() {
            let row = "\(index + 1)\t\(line)"
            if size + row.count + 1 > readLimit, !shown.isEmpty {
                return shown.joined(separator: "\n") + "\n[Lines 1–\(shown.count) of \(lines.count) shown. " + readRest(from: shown.count + 1) + "]"
            }
            shown.append(size + row.count + 1 > readLimit ? String(row.prefix(readLimit)) : row)
            size += row.count + 1
        }
        return shown.joined(separator: "\n")
    }

    /// True when every line of a passage starts with a line number as read_file writes them ("12\t") or "12: ".
    static func lineNumbered(_ text: String) -> Bool {
        let lines = text.split(separator: "\n", omittingEmptySubsequences: true).filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        guard !lines.isEmpty else { return false }
        return lines.allSatisfy { $0.range(of: #"^\s*\d+(\t|: )"#, options: .regularExpression) != nil }
    }

    static let lineNumbersMessage = "old_text starts with line numbers from read_file; copy the text without them."

    /// Why an old_text did not match exactly once, and what to do about it.
    static func snippetProblem(_ old: String, occurrences: Int, path: String) -> String {
        if occurrences == 0, lineNumbered(old) { return lineNumbersMessage }
        return occurrences == 0 ? "old_text was not found in \(path). Read the file again and copy the passage exactly."
                                : "old_text matches \(occurrences) places in \(path). Include more surrounding lines so it matches once."
    }

    /// After a call ran: whatever in its outcome Mason caught and set right goes on the ledger.
    func noteCaught(_ call: ToolCall, _ activity: Activity, session: inout Session) {
        let result = activity.result
        if activity.state == .failed {
            if result.contains(Agent.escapedTwiceMessage) {
                caught("escaped_write", "Refused \(activity.subject): its line breaks were escaped twice.", activity: activity.id, session: &session)
            } else if rejectedPath {
                caught("path", "Rejected \(activity.subject.prefix(120)) and said to use a path inside the project.", activity: activity.id, session: &session)
            } else if result.contains(Agent.lineNumbersMessage) || result.contains("changed on disk since you last saw it") || (result.contains("old_text ") && (result.contains("was not found in") || result.contains(" places in "))) {
                caught("stale_edit", "The passage to replace in \(activity.subject) did not match the file, so it has to read it again.", activity: activity.id, session: &session)
            }
        }
        if ["check_page", "browse_page"].contains(call.name), let range = result.range(of: "\nScript errors:\n") {
            let first = result[range.upperBound...].split(separator: "\n").first.map { $0.trimmingCharacters(in: .whitespaces) } ?? ""
            caught("script_error", first.isEmpty ? "The page raised a script error." : first, activity: activity.id, session: &session)
        }
    }
}
