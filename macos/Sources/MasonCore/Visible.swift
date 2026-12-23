import Foundation

/// Text from the model or a project as it can be shown (docs/design/review-fixes.md §22). A terminal acts on control
/// characters, and some marks turn the text after them around, so a line could look like another one. Each of them shows as
/// a sign of its own; line breaks, tabs and all other text stay as they are.
public enum Visible {
    public static func text(_ text: String) -> String {
        var text = text
        let shown: String? = text.withUTF8 { bytes in
            var shown: [UInt8] = [], from = 0, at = 0
            while at < bytes.count {
                let c = bytes[at]
                // Nearly every byte needs no look: only two of the longer characters' first bytes can start a mark.
                if c >= 0x20 && c < 0x7F || c == 0x0A || c == 0x09 || c > 0x7F && c != 0xC2 && c != 0xE2 { at += 1; continue }
                var length = 1, sign: String?
                if c == 0x0D, at + 1 < bytes.count, bytes[at + 1] == 0x0A { /* a line break */ }
                else if c < 0x20 { sign = Unicode.Scalar(0x2400 + UInt32(c)).map(String.init) }
                else if c == 0x7F { sign = "\u{2421}" }
                else {
                    length = c == 0xC2 ? 2 : 3
                    let code = c == 0xC2 ? UInt32(bytes[at + 1]) : 0x2000 | UInt32(bytes[at + 1] & 0x3F) << 6 | UInt32(bytes[at + 2] & 0x3F)
                    if code < 0xA0 || (0x202A...0x202E).contains(code) || (0x2066...0x2069).contains(code) {
                        let digits = String(code, radix: 16, uppercase: true)
                        sign = "<U+" + String(repeating: "0", count: 4 - digits.count) + digits + ">"
                    }
                }
                if let sign { shown += bytes[from..<at]; shown += sign.utf8; from = at + length }
                at += length
            }
            guard from > 0 else { return nil }
            shown += bytes[from...]
            return String(decoding: shown, as: UTF8.self)
        }
        return shown ?? text
    }

    /// The same on one line: line breaks and tabs show as signs too. For a name or a label.
    public static func line(_ text: String) -> String {
        var line = String.UnicodeScalarView()
        for scalar in Visible.text(text).unicodeScalars where scalar != "\r" { line.append(scalar == "\n" ? "\u{240A}" : scalar == "\t" ? " " : scalar) }
        return String(line)
    }

    /// The same for a line of JSON, with JSON's own escapes: whoever reads it gets the text as it was.
    static func json(_ line: String) -> String {
        guard Visible.text(line) != line else { return line }
        return line.unicodeScalars.map { scalar in Visible.text(String(scalar)) == String(scalar) ? String(scalar) : String(format: "\\u%04x", scalar.value) }.joined()
    }

    /// The same in its own lines. After `most` of them, one says how many are left out.
    public static func lines(_ text: String, most: Int = .max) -> [String] {
        let all = Visible.text(text).unicodeScalars.split(omittingEmptySubsequences: false) { ["\n", "\u{2028}", "\u{2029}"].contains($0) }
        let lines = all.prefix(most).map { String($0.last == "\r" ? $0.dropLast() : $0) }, more = all.count - most
        return more > 0 ? lines + ["… \(more) more line\(more == 1 ? "" : "s")"] : lines
    }

    /// The same in lines of at most this many columns, broken at a blank where there is one. Nothing is left out, and a
    /// line that goes on is indented.
    public static func wrap(_ text: String, width: Int) -> [String] {
        var lines: [String] = []
        for line in Visible.lines(text) {
            let characters = Array(line)
            var from = 0
            while true {
                let lead = from > 0 ? "  " : ""
                var at = from, used = lead.count, blank = 0
                while at < characters.count {
                    let columns = columns(characters[at])
                    if used + columns > width, at > from { break }
                    if characters[at] == " " { blank = at }
                    used += columns; at += 1
                }
                if at == characters.count { lines.append(lead + String(characters[from...])); break }
                let end = characters[at] == " " ? at + 1 : blank > from ? blank + 1 : at
                lines.append(lead + String(characters[from..<end])); from = end
            }
        }
        return lines
    }

    /// The columns a terminal gives a character: two for Chinese, Japanese, Korean and most pictures.
    private static func columns(_ character: Character) -> Int {
        switch character.unicodeScalars.first!.value {
        case 9: return 8
        case ..<0x1100: return 1
        case 0x1100...0x115F, 0x2E80...0xA4CF, 0xAC00...0xD7A3, 0xF900...0xFAFF, 0xFE30...0xFE6F, 0xFF00...0xFF60, 0xFFE0...0xFFE6, 0x1F300...0x1FAFF, 0x20000...0x3FFFD: return 2
        default: return 1
        }
    }

    /// Stands for the escape character in the colours `mason` writes, until they are printed. It is another one on every
    /// start, so no text can know it.
    public static let mark = Unicode.Scalar(UInt32.random(in: 0xE000..<0xF900))!

    /// Text on its way to a terminal: of what a terminal acts on, only the colours written with `mark` are left.
    public static func print(_ text: String, mark: Unicode.Scalar = Visible.mark) -> String {
        let shown = Visible.text(text).unicodeScalars
        guard shown.contains(mark) else { return String(shown) }
        var printed = String.UnicodeScalarView(), at = shown.startIndex
        while at < shown.endIndex {
            let next = shown.index(after: at)
            var escape = false
            if shown[at] == mark, next < shown.endIndex, shown[next] == "[" {
                var end = shown.index(after: next)
                while end < shown.endIndex, ("0"..."9").contains(shown[end]) || shown[end] == ";" { end = shown.index(after: end) }
                escape = end < shown.endIndex && shown[end] == "m"
            }
            printed.append(escape ? "\u{1B}" : shown[at])
            at = next
        }
        return String(printed)
    }
}
