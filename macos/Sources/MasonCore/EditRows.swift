import Foundation

/// The changed lines of an edit as the question about it shows them. What it leaves out it says, in a line of its own
/// (docs/design/review-fixes.md §22).
public enum EditRows {
    /// The first `most` changed lines, each with its sign.
    static func of(before: String?, after: String, most: Int) -> [String] {
        let changed = Diff.lines(before: before, after: after).filter { $0.kind != .same }
        return cut(changed.map { "\($0.kind.rawValue) \($0.text)" }, most: most)
    }

    /// The same for the files of a patch: every file is named, the lines share the room.
    static func of(_ files: [(title: String, before: String?, after: String?)], each: Int = 40, most: Int = 120) -> [String] {
        var rows: [String] = [], room = most
        for file in files {
            rows.append(file.title)
            guard let after = file.after else { continue }
            let own = of(before: file.before, after: after, most: min(each, room))
            rows += own; room = max(0, room - own.count)
        }
        return rows
    }

    /// At most `most` of these lines, and what is missing then. Where there is less room they can be cut again: the
    /// numbers add up.
    public static func cut(_ rows: [String], most: Int) -> [String] {
        guard rows.count > most else { return rows }
        var lines = 0, files = 0
        for row in rows.dropFirst(most) {
            if row.hasPrefix("+ ") || row.hasPrefix("- ") { lines += 1 } else if let more = left(row) { lines += more } else { files += 1 }
        }
        let missing = [lines == 0 ? "" : "\(lines) more changed line\(lines == 1 ? "" : "s")", files == 0 ? "" : "\(files) more file\(files == 1 ? "" : "s")"]
        return rows.prefix(most) + ["… " + missing.filter { !$0.isEmpty }.joined(separator: " and ")]
    }

    /// What a card shows of what is asked about.
    public static func shown(_ request: ApprovalRequest, most: Int) -> [String] {
        EditRules.isEditTool(request.tool) ? cut(Visible.lines(request.detail), most: most) : Visible.lines(request.detail, most: most)
    }

    /// How many lines a line that `cut` added stands for.
    private static func left(_ row: String) -> Int? {
        let words = row.split(separator: " ")
        return words.count == 5 && words[0] == "…" && words[2] == "more" && words[3] == "changed" ? Int(words[1]) : nil
    }
}
