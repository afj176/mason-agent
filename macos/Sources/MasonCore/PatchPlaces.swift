import Foundation

/// Where the changes of a diff go in a file (docs/design/review-fixes.md §24).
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

    /// Whether every hunk has its place in a file: where the diff says, as in a file that did not change since, or else in one
    /// place only and below the hunk before it. A diff without hunks (a new, deleted or binary file) is left to Git.
    static func fits(_ diff: Data, in read: () -> Data?) -> Bool {
        let begin = starts(diff)
        guard let first = begin.first else { return true }
        let about = String(decoding: diff[..<first], as: UTF8.self)
        if about.contains("\nnew file mode ") || about.contains("\ndeleted file mode ") { return true }
        guard let file = read() else { return false }
        // Line endings are Git's to compare: it may keep them another way than the folder does.
        func bare(_ line: Data) -> Data { line.last == 13 ? line.dropLast() : line }
        var lines = file.split(separator: 10, omittingEmptySubsequences: false).map(bare)
        if lines.last?.isEmpty == true { lines.removeLast() }
        let hunks = begin.enumerated().map { index, start -> (at: Int, old: [Data]) in
            let end = index + 1 < begin.count ? begin[index + 1] : diff.endIndex
            var rows = diff[start..<end].split(separator: 10, omittingEmptySubsequences: false)
            if rows.last?.isEmpty == true { rows.removeLast() }
            let title = String(decoding: rows.removeFirst(), as: UTF8.self)
            // "@@ -12,7 +12,9 @@": the first line it covers.
            let at = Int(title.dropFirst(4).prefix { $0.isNumber }) ?? 0
            // Git can be set to leave out the space in front of a blank line.
            let old = rows.filter { row in row.first.map { $0 == 32 || $0 == 45 } ?? true }
            return (max(0, at - 1), old.map { bare($0.dropFirst()) })
        }
        func isAt(_ old: [Data], _ place: Int) -> Bool { place + old.count <= lines.count && lines[place..<(place + old.count)].elementsEqual(old) }
        if hunks.allSatisfy({ isAt($0.old, $0.at) && (!$0.old.isEmpty || lines.isEmpty) }) { return true }
        var from = 0
        for hunk in hunks {
            guard !hunk.old.isEmpty, hunk.old.count <= lines.count else { return false }
            let places = Array((0...(lines.count - hunk.old.count)).lazy.filter { isAt(hunk.old, $0) }.prefix(2))
            guard places.count == 1, let place = places.first, place >= from else { return false }
            from = place + hunk.old.count
        }
        return true
    }
}
