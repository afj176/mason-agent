import Foundation

// The file tools as Codex and Claude shape them (docs/design/harness-speed.md §3): no hashes from the model, matches
// that forgive line endings and whitespace, a miss that shows the closest lines, and results that show the changed
// region numbered, so the model never needs to read a file again to see its own edit.

public enum FileTools {
    /// The context lines shown around a changed region.
    static let context = 3
    /// The most lines a changed region shows before it is clipped.
    static let regionLimit = 60
    /// The most lines the closest-lines hint shows.
    static let closestLimit = 20
    /// A file this short is shown whole when an edit is refused because it changed on disk.
    static let shortFile = 200

    public static let looseNote = "Matched ignoring whitespace."

    /// Where old_text matches in a file: the character ranges to replace, and whether only a forgiving pass matched.
    public struct Located {
        public var ranges: [Range<String.Index>]
        public var loose: Bool
        /// The extra indentation to give each new line, per range, when only the pass that ignores indentation
        /// matched: each match gets the indentation its own place in the file was missing.
        var indents: [String] = []
        /// True when a line-based pass matched: the ranges cover whole lines without their final line break.
        var lines = false
    }

    // MARK: matching

    /// Lines of a text with the character range of each line's content (without its line break).
    static func lineRanges(_ text: String) -> [Range<String.Index>] {
        var ranges: [Range<String.Index>] = []
        var start = text.startIndex
        var index = text.startIndex
        while index < text.endIndex {
            let character = text[index]
            if character == "\n" || character == "\r\n" {
                ranges.append(start..<index)
                index = text.index(after: index)
                start = index
            } else if character == "\r" {
                ranges.append(start..<index)
                index = text.index(after: index)
                start = index
            } else {
                index = text.index(after: index)
            }
        }
        ranges.append(start..<text.endIndex)
        return ranges
    }

    /// The old_text's lines for the line-based passes: CR dropped, and the empty line after a final newline left out.
    static func passageLines(_ old: String) -> [String] {
        var lines = old.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n").components(separatedBy: "\n")
        if lines.count > 1, lines.last == "" { lines.removeLast() }
        return lines
    }

    static func trailingTrimmed(_ line: Substring) -> Substring {
        var end = line.endIndex
        while end > line.startIndex, let previous = Optional(line.index(before: end)), line[previous] == " " || line[previous] == "\t" { end = previous }
        return line[line.startIndex..<end]
    }
    static func leadingWhitespace(_ line: Substring) -> Substring { line.prefix { $0 == " " || $0 == "\t" } }

    /// Every non-overlapping place `needle` occurs exactly. The bytes are compared first: a Mac takes a CRLF for one
    /// character, so a text search there doesn't find a bare line feed's passage behind a CR. The text search then finds
    /// a letter that is written in another way (é in one piece or in two).
    static func occurrences(of needle: String, in text: String) -> [Range<String.Index>] {
        guard !needle.isEmpty else { return [] }
        let written = text.utf8.ranges(of: needle.utf8)
        if !written.isEmpty { return written }
        var found: [Range<String.Index>] = []
        var from = text.startIndex
        while from < text.endIndex, let range = text.range(of: needle, range: from..<text.endIndex) {
            found.append(range)
            from = range.upperBound
        }
        return found
    }

    /// A passage that begins with a bare line feed begins at the CR when the file has one there, so the two are never parted.
    static func fromCR(_ range: Range<String.Index>, in text: String) -> Range<String.Index> {
        let scalars = text.unicodeScalars
        guard range.lowerBound > scalars.startIndex, scalars[range.lowerBound] == "\n" else { return range }
        let before = scalars.index(before: range.lowerBound)
        return scalars[before] == "\r" ? before..<range.upperBound : range
    }

    /// Tries old_text exactly, then with CRLF/LF normalised, then ignoring trailing whitespace per line, then ignoring
    /// leading indentation too. The first pass that matches decides.
    public static func locate(_ old: String, in text: String) -> Located? {
        let exact = occurrences(of: old, in: text)
        if !exact.isEmpty {
            let whole = exact.map { fromCR($0, in: text) }
            return Located(ranges: whole, loose: whole != exact)
        }
        // Line endings as the file writes them.
        let crlf = text.contains("\r\n")
        let unified = old.replacingOccurrences(of: "\r\n", with: "\n")
        let endings = crlf ? unified.replacingOccurrences(of: "\n", with: "\r\n") : unified
        if endings != old {
            let found = occurrences(of: endings, in: text)
            if !found.isEmpty { return Located(ranges: found, loose: true) }
        }
        let wanted = passageLines(old)
        guard wanted.contains(where: { !$0.trimmingCharacters(in: .whitespaces).isEmpty }) else { return nil }
        let lines = lineRanges(text)
        guard wanted.count <= lines.count else { return nil }
        for pass in 0..<2 {
            let normalise: (Substring) -> Substring = pass == 0 ? trailingTrimmed : { trailingTrimmed($0).drop { $0 == " " || $0 == "\t" } }
            let target = wanted.map { normalise(Substring($0)) }
            var matches: [Range<String.Index>] = []
            var starts: [Int] = []
            var start = 0
            while start + wanted.count <= lines.count {
                var same = true
                for offset in 0..<wanted.count where normalise(text[lines[start + offset]]) != target[offset] { same = false; break }
                if same {
                    matches.append(lines[start].lowerBound..<lines[start + wanted.count - 1].upperBound)
                    starts.append(start)
                    start += wanted.count
                } else { start += 1 }
            }
            if !matches.isEmpty {
                var located = Located(ranges: matches, loose: true)
                located.lines = true
                // The model left out indentation the file has: its new lines get the extra indentation of each place
                // it matched. Indentation deeper than the file's, or tabs for spaces, cannot be put right that way:
                // the edit is refused with the closest lines instead of being written with the model's indentation.
                if pass == 1, let firstWanted = wanted.firstIndex(where: { !$0.trimmingCharacters(in: .whitespaces).isEmpty }) {
                    let givenIndent = String(leadingWhitespace(Substring(wanted[firstWanted])))
                    for first in starts {
                        let fileIndent = String(leadingWhitespace(text[lines[first + firstWanted]]))
                        guard fileIndent.hasPrefix(givenIndent) else { return nil }
                        located.indents.append(String(fileIndent.dropFirst(givenIndent.count)))
                    }
                }
                return located
            }
        }
        return nil
    }

    /// The 1-based line a character position is on.
    static func lineNumber(of index: String.Index, in text: String) -> Int {
        var count = 1
        var position = text.startIndex
        while position < index {
            let character = text[position]
            if character == "\n" || character == "\r\n" || character == "\r" { count += 1 }
            position = text.index(after: position)
        }
        return count
    }

    /// The text with every located range replaced by `new`. A forgiving line match keeps the file's line endings and
    /// gives the new lines the indentation the match was missing.
    static func replacing(_ located: Located, in text: String, with new: String, old: String) -> String {
        var replacement = new
        let crlf = text.contains("\r\n")
        // An exact match in a CRLF file is written with the file's line endings too, unless old_text itself used bare
        // line feeds (a file with mixed endings).
        let convert = crlf && (located.loose || !old.replacingOccurrences(of: "\r\n", with: "").unicodeScalars.contains("\n"))
        if located.loose {
            replacement = replacement.replacingOccurrences(of: "\r\n", with: "\n")
            // A line match covers whole lines without their final break; a passage that ended with one drops it here too.
            if located.lines, old.hasSuffix("\n"), replacement.hasSuffix("\n") { replacement.removeLast() }
        }
        var result = text
        for (index, range) in located.ranges.enumerated().reversed() {
            var placed = replacement
            let indent = index < located.indents.count ? located.indents[index] : ""
            if !indent.isEmpty {
                placed = placed.components(separatedBy: "\n").map { $0.isEmpty ? $0 : indent + $0 }.joined(separator: "\n")
            }
            if convert { placed = placed.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\n", with: "\r\n") }
            // Removing whole lines takes their line break too, so no blank line is left where they were.
            var target = range
            if located.lines, placed.isEmpty {
                if range.upperBound < result.endIndex { target = range.lowerBound..<result.index(after: range.upperBound) }
                else if range.lowerBound > result.startIndex { target = result.index(before: range.lowerBound)..<range.upperBound }
            }
            result.replaceSubrange(target, with: placed)
        }
        return result
    }

    // MARK: words

    /// The numbered lines first...last (1-based, inclusive) of a text.
    static func numberedLines(_ text: String, from first: Int, to last: Int) -> String {
        let lines = text.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak)
        guard !lines.isEmpty, first <= last else { return "" }
        let low = max(1, first), high = min(lines.count, last)
        guard low <= high else { return "" }
        return (low...high).map { "\($0)\t\(trailingCR(lines[$0 - 1]).prefix(2000))" }.joined(separator: "\n")
    }
    static func trailingCR(_ line: Substring) -> Substring { line }
    /// A line break as Swift sees it: CRLF is one character.
    static func isBreak(_ character: Character) -> Bool { character == "\n" || character == "\r\n" || character == "\r" }

    /// The changed region of an edit, numbered, with three lines of context around it; clipped when it is long.
    public static func changedRegion(before: String?, after: String) -> String {
        let old = (before ?? "").split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak)
        let new = after.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak)
        if before == nil || before == "" {
            return clipped(after, from: 1, to: new.count)
        }
        var prefix = 0
        while prefix < old.count, prefix < new.count, old[prefix] == new[prefix] { prefix += 1 }
        var suffix = 0
        while suffix < old.count - prefix, suffix < new.count - prefix, old[old.count - 1 - suffix] == new[new.count - 1 - suffix] { suffix += 1 }
        let changedFirst = prefix + 1, changedLast = max(prefix + 1, new.count - suffix)
        return clipped(after, from: changedFirst - context, to: changedLast + context)
    }

    static func clipped(_ text: String, from first: Int, to last: Int) -> String {
        let low = max(1, first)
        let lineCount = text.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak).count
        let high = min(lineCount, last)
        guard low <= high else { return "" }
        if high - low + 1 <= regionLimit { return numberedLines(text, from: low, to: high) }
        let shownLast = low + regionLimit - 1
        return numberedLines(text, from: low, to: shownLast) + "\n[… lines \(shownLast + 1)–\(high) of the change are not shown. Read them with read_file offset=\(shownLast + 1).]"
    }

    /// Why old_text did not match, with the closest lines of the file numbered so the model can fix it.
    public static func missMessage(_ old: String, path: String, text: String) -> String {
        if Agent.lineNumbered(old) { return Agent.lineNumbersMessage }
        let wanted = passageLines(old).map { $0.trimmingCharacters(in: .whitespaces) }
        let lines = text.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak).map { trailingCR($0).trimmingCharacters(in: .whitespaces) }
        var best = 0, bestScore = 0.0
        let span = max(1, wanted.count)
        if !lines.isEmpty {
            for start in 0..<max(1, lines.count - span + 1) {
                var score = 0.0
                for offset in 0..<span where start + offset < lines.count {
                    score += similarity(wanted[min(offset, wanted.count - 1)], lines[start + offset])
                }
                if score > bestScore { bestScore = score; best = start }
            }
        }
        var message = "old_text was not found in \(path)."
        if bestScore > 0 {
            let shownFirst = max(1, best + 1 - 2)
            let shownLast = min(lines.count, shownFirst + min(closestLimit, span + 4) - 1)
            message += " The closest lines are:\n" + numberedLines(text, from: shownFirst, to: shownLast) + "\nCopy the passage exactly from these lines, without the line numbers."
        } else {
            message += " Nothing in it is close. Read the file and copy the passage exactly."
        }
        return message
    }

    /// How alike two lines are, from 0 to 1: equal lines 1, otherwise the share of the longer line's words they share.
    static func similarity(_ a: String, _ b: String) -> Double {
        if a == b { return a.isEmpty ? 0.2 : 1 }
        let left = Set(a.split(whereSeparator: { !$0.isLetter && !$0.isNumber && $0 != "_" })), right = Set(b.split(whereSeparator: { !$0.isLetter && !$0.isNumber && $0 != "_" }))
        guard !left.isEmpty, !right.isEmpty else { return 0 }
        return Double(left.intersection(right).count) / Double(max(left.count, right.count)) * 0.9
    }

    /// Several places matched: how many and where, and the way out.
    public static func manyMessage(_ located: Located, path: String, text: String) -> String {
        let numbers = located.ranges.prefix(12).map { String(lineNumber(of: $0.lowerBound, in: text)) }
        return "old_text matches \(located.ranges.count) places in \(path) (lines " + numbers.joined(separator: ", ") + (located.ranges.count > 12 ? ", …" : "")
            + "). Include more surrounding lines so it matches once, or set replace_all to true to change every one."
    }

    /// A file changed on disk since the model last saw it: the refusal shows its current text, whole when it is short.
    public static func staleMessage(path: String, current: String, near old: String?) -> String {
        let lines = current.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak).count
        var shown: String
        if lines <= shortFile { shown = numberedLines(current, from: 1, to: lines) }
        else if let old, let located = locate(old, in: current), let first = located.ranges.first {
            let line = lineNumber(of: first.lowerBound, in: current)
            shown = numberedLines(current, from: line - 10, to: line + passageLines(old).count + 10)
        } else { shown = numberedLines(current, from: 1, to: shortFile) + "\n[Lines 1–\(shortFile) of \(lines) shown.]" }
        return "\(path) changed on disk since you last saw it (the user or another program changed it), so nothing was written. Its current text:\n" + shown + "\nMake your change against this text."
    }

    /// write_file over an existing file the model has not seen in this request.
    public static func unseenMessage(path: String, current: String) -> String {
        let lines = current.split(omittingEmptySubsequences: false, whereSeparator: FileTools.isBreak).count
        let shown = lines <= shortFile ? numberedLines(current, from: 1, to: lines) : numberedLines(current, from: 1, to: shortFile) + "\n[Lines 1–\(shortFile) of \(lines) shown.]"
        return "\(path) already exists and you have not seen its current text in this request, so it was not replaced. write_file replaces a file only after you read or wrote it; use edit_file for a change. Its current text:\n" + shown
    }

    // MARK: globs

    /// A glob as a regular expression: ** crosses folders, * and ? do not, {a,b} is either.
    public static func globPattern(_ glob: String) -> String {
        var out = "^"
        var characters = Array(glob)
        if characters.first == "/" { characters.removeFirst() }
        var index = 0, braces = 0
        while index < characters.count {
            let character = characters[index]
            switch character {
            case "*":
                if index + 1 < characters.count, characters[index + 1] == "*" {
                    index += 1
                    if index + 1 < characters.count, characters[index + 1] == "/" { index += 1; out += "(?:.*/)?" } else { out += ".*" }
                } else { out += "[^/]*" }
            case "?": out += "[^/]"
            case "{": braces += 1; out += "(?:"
            case "}" where braces > 0: braces -= 1; out += ")"
            case "," where braces > 0: out += "|"
            default: out += NSRegularExpression.escapedPattern(for: String(character))
            }
            index += 1
        }
        return out + "$"
    }

    /// Whether a project path matches a glob. A glob without a slash matches the file name anywhere.
    public static func matches(_ path: String, glob: String?) -> Bool {
        guard let glob, !glob.trimmingCharacters(in: .whitespaces).isEmpty else { return true }
        let pattern = globPattern(glob.trimmingCharacters(in: .whitespaces))
        guard let expression = try? NSRegularExpression(pattern: pattern) else { return true }
        let target = glob.contains("/") ? path : (path as NSString).lastPathComponent
        return expression.firstMatch(in: target, range: NSRange(target.startIndex..., in: target)) != nil
    }
}
