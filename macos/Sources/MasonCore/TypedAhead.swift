import Foundation

// docs/design/review-fixes.md §5, without a terminal: what is typed while Mason works or asks something is text for the
// next message until it is sent. A question takes none of it, and what is left goes back to the prompt.

/// What arrived from the keyboard: a character, a whole pasted text, or a key.
public struct KeyPress: Equatable {
    public enum Kind: Equatable { case text(String), enter, erase, escape, interrupt, other }
    public var kind: Kind
    /// The key's byte; nil for a pasted text and for keys that send more than one.
    public var key: UInt8?

    /// `first` is its first byte; `next` gives the bytes after it, or nil after a tenth of a second without one.
    public static func read(_ first: UInt8, next: () -> UInt8?) -> KeyPress {
        switch first {
        case 3: return KeyPress(kind: .interrupt, key: first)
        case 13, 10: return KeyPress(kind: .enter, key: first)
        case 127, 8: return KeyPress(kind: .erase, key: first)
        case 27:
            guard let second = next(), second != 27 else { return KeyPress(kind: .escape, key: first) }
            guard second == UInt8(ascii: "[") || second == UInt8(ascii: "O") else { return KeyPress(kind: .other) }
            // An arrow or a function key, or the mark in front of a pasted text.
            var parameters: [UInt8] = [], code = next()
            while let byte = code, (0x20...0x3F).contains(byte) { parameters.append(byte); code = next() }
            guard code == UInt8(ascii: "~"), parameters == Array("200".utf8) else { return KeyPress(kind: .other) }
            return KeyPress(kind: .text(pasted(next: next)))
        case 9, 32...:
            var bytes = [first]
            for _ in 0..<(first >= 0xF0 ? 3 : first >= 0xE0 ? 2 : first >= 0xC0 ? 1 : 0) {
                guard let byte = next() else { break }
                bytes.append(byte)
            }
            return KeyPress(kind: .text(String(decoding: bytes, as: UTF8.self)), key: first)
        default: return KeyPress(kind: .other, key: first)
        }
    }

    /// The text between the marks a terminal puts around a paste. Its line ends become line breaks, and nothing a terminal
    /// acts on stays.
    private static func pasted(next: () -> UInt8?) -> String {
        let end = Array("\u{1B}[201~".utf8)
        var bytes: [UInt8] = [], quiet = 0
        // A second without a byte: the closing mark was lost.
        while quiet < 10 {
            guard let byte = next() else { quiet += 1; continue }
            quiet = 0
            bytes.append(byte)
            if byte == end.last, bytes.suffix(end.count).elementsEqual(end) { bytes.removeLast(end.count); break }
        }
        let text = String(decoding: bytes, as: UTF8.self).replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
        return String(String.UnicodeScalarView(text.unicodeScalars.filter { $0.value >= 32 && $0.value != 127 || $0 == "\n" || $0 == "\t" }))
    }
}

/// What is typed for the next message.
public struct TypedText: Equatable {
    public private(set) var text: String
    public init(_ text: String = "") { self.text = text }
    public var isEmpty: Bool { text.isEmpty }
    /// As a message: without the blanks and line breaks around it.
    public var message: String { text.trimmingCharacters(in: .whitespacesAndNewlines) }
    public mutating func clear() { text = "" }

    /// Enter is a line break, Backspace takes the last character back, and a key that writes nothing is left out.
    public mutating func add(_ press: KeyPress) {
        switch press.kind {
        case .text(let typed): text += typed
        case .enter: text += "\n"
        case .erase: if !text.isEmpty { text.removeLast() }
        case .escape, .interrupt, .other: break
        }
    }

    /// Its end on one line of at most `columns` columns.
    public func tail(_ columns: Int) -> String {
        let line = Array(Visible.line(text.replacingOccurrences(of: "\n", with: " ")).unicodeScalars)
        var at = line.count, used = 0
        while at > 0 {
            used += DiscoverText.columns(line[at - 1])
            // One column is for the sign that says there is more.
            if used > columns || (used == columns && at > 1) { return "…" + String(String.UnicodeScalarView(line[at...])) }
            at -= 1
        }
        return String(String.UnicodeScalarView(line))
    }

    /// The prompt with this text, in rows of a window; `more` leads a line after a line break. A text longer than the
    /// window shows its end.
    public func rows(prompt: String, more: String, width: Int, height: Int) -> [String] {
        var rows = [prompt], used = DiscoverText.columns(prompt)
        for scalar in Visible.text(text).replacingOccurrences(of: "\t", with: "    ").unicodeScalars {
            if scalar == "\n" { rows.append(more); used = DiscoverText.columns(more); continue }
            let wide = DiscoverText.columns(scalar)
            if used + wide > width - 1 { rows.append(""); used = 0 }
            rows[rows.count - 1].unicodeScalars.append(scalar)
            used += wide
        }
        return Array(rows.suffix(max(1, height - 1)))
    }

    /// Takes back what was typed after `before` when it is one key and nothing else.
    fileprivate mutating func forget(after before: String, _ key: Character) {
        guard text.hasPrefix(before), text.dropFirst(before.count).allSatisfy({ $0 == "\n" || $0.lowercased() == String(key) }) else { return }
        text = before
    }
}

/// The keys of one question. They are text for the next message until the question has been in view for 0.7 seconds without
/// another key; then the first one that answers counts. An answer that came too early and was given again was no text.
public struct QuestionKeys {
    public static let moment: TimeInterval = 0.7
    public static let escape: Character = "\u{1B}"
    private let answers: String, before: String
    private var last: TimeInterval

    /// `answers` are the keys that answer, in lower case. Esc always does.
    public init(_ answers: String, after typed: TypedText, now: TimeInterval) { self.answers = answers; before = typed.text; last = now }

    public func inView(_ now: TimeInterval) -> Bool { now - last >= QuestionKeys.moment }

    /// The answer this press gives, or nil when it was text. Ctrl+C answers as Esc does, at any time.
    public mutating func take(_ press: KeyPress, into typed: inout TypedText, now: TimeInterval) -> Character? {
        let counts = inView(now)
        last = now
        if press.kind == .interrupt { return QuestionKeys.escape }
        let key = press.key.flatMap { $0 < 128 ? Character(UnicodeScalar($0)).lowercased().first : nil }
        guard counts, let key, press.kind == .escape || answers.contains(key) else { typed.add(press); return nil }
        typed.forget(after: before, key)
        return key
    }
}
