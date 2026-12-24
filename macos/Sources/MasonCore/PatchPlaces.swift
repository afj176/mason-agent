import Foundation

/// A diff's changes, put into a file (docs/design/review-fixes.md §24). Both are read as bytes and split at line feeds only,
/// so a file may have any encoding.
enum PatchPlaces {
    /// Where each hunk of a diff starts. A line inside a hunk starts with a space, +, - or \, so "@@ " always starts one.
    static func starts(_ diff: Data) -> [Data.Index] {
        var found: [Data.Index] = [], line = diff.startIndex
        while line < diff.endIndex {
            if diff[line...].starts(with: Data("@@ ".utf8)) { found.append(line) }
            line = diff[line...].firstIndex(of: 10).map { $0 + 1 } ?? diff.endIndex
        }
        return found
    }

    /// Whether a diff is one piece: of a file that was added, deleted or changed mode, or that is no text.
    static func isOnePiece(_ diff: Data) -> Bool {
        guard let first = starts(diff).first else { return true }
        let about = String(decoding: diff[..<first], as: UTF8.self)
        return ["\nnew file mode ", "\ndeleted file mode ", "\nold mode "].contains(where: about.contains)
    }

    /// A hunk without its file's header, for a patch that leaves some of the file's hunks out: `moved` counts the lines that
    /// the ones before it add. Git looks for a hunk first where it would be in the new file, and among equal lines it would
    /// change others.
    static func placed(_ hunk: Data, moved: inout Int) -> Data? {
        // "@@ -12,7 +14,9 @@"
        guard let start = starts(hunk).first, let end = hunk[(start + 3)...].range(of: Data(" @@".utf8))?.lowerBound else { return nil }
        let sides = String(decoding: hunk[(start + 3)..<end], as: UTF8.self).split(separator: " ")
        func numbers(_ side: Substring) -> (at: Int, lines: Int) {
            let both = side.dropFirst().split(separator: ",").compactMap { Int($0) }
            return (both.first ?? 0, both.count > 1 ? both[1] : 1)
        }
        guard sides.count == 2 else { return nil }
        let old = numbers(sides[0]), new = numbers(sides[1])
        // A file that is empty before or after has one hunk only, and its place is said another way.
        let at = old.lines == 0 || new.lines == 0 ? new.at : old.at + moved
        moved += new.lines - old.lines
        return Data("@@ \(sides[0]) +\(at),\(new.lines)".utf8) + hunk[end...]
    }

    /// How many lines a diff adds and takes away, and how many hunks it has.
    static func counts(_ diff: Data) -> (added: Int, removed: Int, hunks: Int) {
        let begin = starts(diff)
        var added = 0, removed = 0
        for hunk in split(diff, at: begin) { for row in hunk.rows { if row.sign == 43 { added += 1 } else if row.sign == 45 { removed += 1 } } }
        return (added, removed, begin.count)
    }

    /// A line of a file or of a hunk: what is on it, and how it ends.
    private struct Line {
        let text: Data
        let cr: Bool
        var ends = true

        init(_ line: Data) { cr = line.last == 13; text = cr ? line.dropLast() : line }
        /// Git may keep line endings another way than the folder does, so a CR makes no other line.
        func isSame(_ other: Line) -> Bool { ends == other.ends && text == other.text }
        func written(crlf: Bool) -> Data {
            var whole = text
            if ends ? crlf : cr { whole.append(13) }
            if ends { whole.append(10) }
            return whole
        }
        var asItIs: Data { written(crlf: cr) }
    }
    private struct Hunk {
        /// The first line it covers, counted from 0.
        let at: Int
        var rows: [(sign: UInt8, line: Line)] = []
        var old: [Line] { rows.filter { $0.sign != 43 }.map(\.line) }
    }

    /// The file with every change of a diff in it, or nil when one of them has no place there. The other lines stay as they
    /// are. A new line comes as the diff has it, or with the file's usual ending where the lines around it end another way
    /// than in the diff. `asFound` says that the file is still the one the diff was made from.
    static func applied(_ diff: Data, to file: Data, asFound: Bool) -> Data? {
        let lines = split(file), hunks = split(diff, at: starts(diff))
        guard !hunks.isEmpty, let places = places(hunks, in: lines, asFound: asFound) else { return nil }
        let crlf = lines.filter { $0.ends && $0.cr }.count * 2 > lines.filter(\.ends).count
        var built = Data(), next = 0
        for (hunk, place) in zip(hunks, places) {
            for line in lines[next..<place] { built += line.asItIs }
            next = place
            let isAlike = zip(hunk.old, lines[place...]).allSatisfy { $0.cr == $1.cr }
            for (sign, line) in hunk.rows {
                if sign == 43 { built += isAlike ? line.asItIs : line.written(crlf: crlf); continue }
                if sign != 45 { built += lines[next].asItIs }
                next += 1
            }
        }
        for line in lines[next...] { built += line.asItIs }
        return built
    }

    /// The line each hunk starts at: where the diff says in a file that is still as it was found. In one that changed since,
    /// a hunk's lines have to be there once only, below the hunk before it. Of several equal places the nearest need not be
    /// the one that was changed.
    private static func places(_ hunks: [Hunk], in lines: [Line], asFound: Bool) -> [Int]? {
        func isAt(_ old: [Line], _ place: Int) -> Bool { place + old.count <= lines.count && zip(old, lines[place...]).allSatisfy { $0.isSame($1) } }
        if asFound { return hunks.allSatisfy { isAt($0.old, $0.at) } ? hunks.map(\.at) : nil }
        var found: [Int] = [], from = 0
        for hunk in hunks {
            let old = hunk.old
            guard !old.isEmpty, old.count <= lines.count else { return nil }
            let places = Array((0...(lines.count - old.count)).lazy.filter { isAt(old, $0) }.prefix(2))
            guard places.count == 1, let place = places.first, place >= from else { return nil }
            found.append(place); from = place + old.count
        }
        return found
    }

    private static func split(_ file: Data) -> [Line] {
        var lines = file.split(separator: 10, omittingEmptySubsequences: false).map { Line($0) }
        // What follows the last line feed is a line without one, or nothing.
        if file.isEmpty || file.last == 10 { lines.removeLast() } else { lines[lines.count - 1].ends = false }
        return lines
    }

    private static func split(_ diff: Data, at starts: [Data.Index]) -> [Hunk] {
        starts.enumerated().map { index, start -> Hunk in
            let end = index + 1 < starts.count ? starts[index + 1] : diff.endIndex
            var rows = diff[start..<end].split(separator: 10, omittingEmptySubsequences: false)
            if rows.last?.isEmpty == true { rows.removeLast() }
            // "@@ -12,7 +12,9 @@"
            let title = String(decoding: rows.removeFirst(), as: UTF8.self)
            var hunk = Hunk(at: max(0, (Int(title.dropFirst(4).prefix { $0.isNumber }) ?? 0) - 1))
            for row in rows {
                // A file that became a link is two diffs in one, and here the second begins.
                if row.first == 100 { break }
                // "\ No newline at end of file" is about the line before it.
                if row.first == 92 { if !hunk.rows.isEmpty { hunk.rows[hunk.rows.count - 1].line.ends = false }; continue }
                // Git can be set to leave out the space in front of a blank line.
                hunk.rows.append((row.first ?? 32, Line(row.dropFirst())))
            }
            return hunk
        }
    }
}
