import Foundation

/// The Codex patch format apply_patch takes (docs/design/harness-parity.md §6):
///
///     *** Begin Patch
///     *** Add File: path      (every line starts with +)
///     *** Update File: path
///     *** Move to: new/path   (optional)
///     @@ an anchor line       (optional; the hunk is found after it)
///      context
///     -removed
///     +added
///     *** End of File         (optional: the hunk ends the file)
///     *** Delete File: path
///     *** End Patch
public enum ApplyPatch {
    public enum Kind: String { case add, update, delete }

    public struct Hunk: Equatable {
        public var anchors: [String] = []
        public var old: [String] = []
        public var new: [String] = []
        /// For each line of `new`: which line of `old` it is, or nil for an added one.
        var kept: [Int?] = []
        public var atEnd = false

        mutating func keep(_ line: String) { kept.append(old.count); old.append(line); new.append(line) }
        mutating func add(_ line: String) { kept.append(nil); new.append(line) }
    }

    public struct FileOp: Equatable {
        public var kind: Kind
        public var path: String
        public var moveTo: String?
        /// The new file's lines, for add.
        public var lines: [String] = []
        public var hunks: [Hunk] = []
    }

    public struct Invalid: Error, CustomStringConvertible { public let description: String }

    public static let schemaDescription = "Edit files with a patch in the Codex format: *** Begin Patch, then for each file *** Add File: path (lines starting with +), *** Delete File: path, or *** Update File: path (optionally *** Move to: new/path) followed by hunks that start with @@ (optionally @@ followed by a line to find first) and hold context lines starting with a space, removed lines with - and added lines with +; then *** End Patch. Give 3 lines of context around each change. Nothing is written unless every file applies."

    public static func parse(_ patch: String) throws -> [FileOp] {
        var lines = patch.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
        // A heredoc wrapper (apply_patch <<'EOF' … EOF) or surrounding blank lines are tolerated.
        while let first = lines.first, first.trimmingCharacters(in: .whitespaces).isEmpty || first.hasPrefix("apply_patch") { lines.removeFirst() }
        while let last = lines.last, last.trimmingCharacters(in: .whitespaces).isEmpty || last.trimmingCharacters(in: .whitespaces) == "EOF" { lines.removeLast() }
        guard lines.first?.trimmingCharacters(in: .whitespaces) == "*** Begin Patch" else { throw Invalid(description: "The patch must start with *** Begin Patch.") }
        guard lines.last?.trimmingCharacters(in: .whitespaces) == "*** End Patch" else { throw Invalid(description: "The patch must end with *** End Patch.") }
        lines = Array(lines.dropFirst().dropLast())
        var ops: [FileOp] = []
        var index = 0
        func header(_ line: String, _ prefix: String) -> String? {
            guard line.hasPrefix(prefix) else { return nil }
            let path = line.dropFirst(prefix.count).trimmingCharacters(in: .whitespaces)
            return path.isEmpty ? nil : path
        }
        while index < lines.count {
            let line = lines[index]
            if let path = header(line, "*** Add File: ") {
                var op = FileOp(kind: .add, path: path)
                index += 1
                while index < lines.count, !lines[index].hasPrefix("*** ") {
                    guard lines[index].hasPrefix("+") else { throw Invalid(description: "Every line of an added file starts with + (\(path), line: \(lines[index].prefix(80))).") }
                    op.lines.append(String(lines[index].dropFirst()))
                    index += 1
                }
                ops.append(op)
            } else if let path = header(line, "*** Delete File: ") {
                ops.append(FileOp(kind: .delete, path: path))
                index += 1
            } else if let path = header(line, "*** Update File: ") {
                var op = FileOp(kind: .update, path: path)
                index += 1
                if index < lines.count, let to = header(lines[index], "*** Move to: ") { op.moveTo = to; index += 1 }
                var hunk: Hunk?
                func close() { if let done = hunk, !(done.old.isEmpty && done.new.isEmpty) { op.hunks.append(done) }; hunk = nil }
                while index < lines.count {
                    let body = lines[index]
                    if body.hasPrefix("*** End of File") { hunk?.atEnd = true; index += 1; continue }
                    if body.hasPrefix("*** ") { break }
                    if body.hasPrefix("@@") {
                        let anchor = body.dropFirst(2).trimmingCharacters(in: .whitespaces)
                        // "@@ a" right after "@@ b" with no lines between narrows further: both are anchors.
                        if let open = hunk, open.old.isEmpty, open.new.isEmpty { hunk?.anchors.append(contentsOf: anchor.isEmpty ? [] : [anchor]) }
                        else { close(); hunk = Hunk(anchors: anchor.isEmpty ? [] : [anchor]) }
                        index += 1
                        continue
                    }
                    if hunk == nil { hunk = Hunk() }
                    if body.hasPrefix("+") { hunk!.add(String(body.dropFirst())) }
                    else if body.hasPrefix("-") { hunk!.old.append(String(body.dropFirst())) }
                    else if body.hasPrefix(" ") { hunk!.keep(String(body.dropFirst())) }
                    else if body.isEmpty { hunk!.keep("") }
                    else { throw Invalid(description: "In \(path), each hunk line starts with a space, - or +: \(body.prefix(80))") }
                    index += 1
                }
                close()
                guard !op.hunks.isEmpty || op.moveTo != nil else { throw Invalid(description: "*** Update File: \(path) has no hunks.") }
                ops.append(op)
            } else if line.trimmingCharacters(in: .whitespaces).isEmpty {
                index += 1
            } else {
                throw Invalid(description: "Expected *** Add File:, *** Update File: or *** Delete File:, found: \(line.prefix(80))")
            }
        }
        guard !ops.isEmpty else { throw Invalid(description: "The patch changes no files.") }
        return ops
    }

    /// The file's text after the hunks, in order. Each hunk's old lines are found after the previous hunk: exactly,
    /// then ignoring trailing whitespace, then ignoring surrounding whitespace. Every line keeps its own line ending, and an
    /// added one takes the one that most of the file has (docs/design/review-fixes.md §24).
    public static func apply(_ op: FileOp, to text: String) throws -> String {
        var (lines, ends) = split(text)
        let crlf = ends.filter { $0 == "\r\n" }.count, lf = ends.filter { $0 == "\n" }.count
        let usual = crlf > lf ? "\r\n" : "\n", unfinished = ends.last == ""
        var cursor = 0
        for hunk in op.hunks {
            for anchor in hunk.anchors {
                guard let found = find([anchor], in: lines, from: cursor, atEnd: false) else {
                    throw Invalid(description: "In \(op.path), the @@ line was not found: \(anchor.prefix(120))")
                }
                cursor = found.at + 1
            }
            var old = hunk.old, new = hunk.new, kept = hunk.kept
            // A trailing empty context line from the patch's own last newline is not part of the file.
            while old.last == "", new.last == "", !old.isEmpty { old.removeLast(); new.removeLast(); kept.removeLast() }
            if old.isEmpty {
                // Pure addition: after the anchor, or at the end.
                let at = hunk.anchors.isEmpty || hunk.atEnd ? lines.count : cursor
                lines.insert(contentsOf: new, at: at); ends.insert(contentsOf: new.map { _ in usual }, at: at)
                cursor = at + new.count
                continue
            }
            guard let (at, loose) = find(old, in: lines, from: cursor, atEnd: hunk.atEnd) ?? find(old, in: lines, from: 0, atEnd: hunk.atEnd) else {
                throw Invalid(description: "In \(op.path), these lines were not found:\n" + old.prefix(12).joined(separator: "\n") + "\nRead the file again and copy the context exactly.")
            }
            // A kept line is the file's own. Only when it was found by its text alone does it take the patch's indentation.
            var text: [String] = [], endings: [String] = []
            for (line, from) in zip(new, kept) {
                guard let from, from < old.count else { text.append(line); endings.append(usual); continue }
                text.append(loose ? line : lines[at + from]); endings.append(ends[at + from])
            }
            let place = at..<(at + old.count)
            lines.replaceSubrange(place, with: text); ends.replaceSubrange(place, with: endings)
            cursor = at + new.count
        }
        var whole = ""
        for (index, line) in lines.enumerated() {
            whole += line
            if index < lines.count - 1 || !unfinished { whole += ends[index].isEmpty ? usual : ends[index] }
        }
        return whole
    }

    /// A file's lines, and how each ends: "\n", "\r\n", or "" for a last line without an ending. Read byte by byte, since Swift
    /// takes a CR and an LF together for one character.
    static func split(_ text: String) -> (lines: [String], ends: [String]) {
        var lines: [String] = [], ends: [String] = [], rest = Substring(text).utf8
        while !rest.isEmpty {
            guard let stop = rest.firstIndex(of: 10) else { lines.append(String(Substring(rest))); ends.append(""); break }
            let line = rest[..<stop], crlf = line.last == 13, text = crlf ? line.dropLast() : line
            lines.append(String(Substring(text))); ends.append(crlf ? "\r\n" : "\n")
            rest = rest[rest.index(after: stop)...]
        }
        return (lines, ends)
    }

    /// Where these lines are, and whether they were found only by ignoring the whitespace around them.
    static func find(_ wanted: [String], in lines: [String], from start: Int, atEnd: Bool) -> (at: Int, loose: Bool)? {
        guard !wanted.isEmpty, wanted.count <= lines.count else { return nil }
        let normalizers: [(String) -> String] = [{ $0 }, { $0.replacingOccurrences(of: #"\s+$"#, with: "", options: .regularExpression) }, { $0.trimmingCharacters(in: .whitespaces) }]
        for (level, normal) in normalizers.enumerated() {
            let target = wanted.map(normal), loose = level == 2
            if atEnd {
                let at = lines.count - wanted.count
                if at >= start, lines[at...].map(normal) == target { return (at, loose) }
                continue
            }
            guard start <= lines.count - wanted.count else { continue }
            for at in start...(lines.count - wanted.count) where normal(lines[at]) == target[0] {
                if lines[at..<(at + wanted.count)].map(normal) == target { return (at, loose) }
            }
        }
        return nil
    }
}
