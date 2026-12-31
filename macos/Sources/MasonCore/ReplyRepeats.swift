import Foundation

/// Notices while a text arrives that its end is the same piece over and over (docs/design/repeating-replies.md §1). A model
/// that got into that does not get out by itself, and the reply may be as long as the context. Characters are UTF-16 units, as
/// on Windows and Linux, so the same text is stopped at the same place everywhere.
struct ReplyRepeats {
    /// How much of the end is looked at, and after how many new characters.
    static let window = 12_000, every = 400
    /// The copies and the characters together that stop words, the letters a piece of them has at least, and what stops
    /// written text.
    static let copies = 4, characters = 800, letters = 12, writtenCopies = 20, writtenCharacters = 4_000
    /// The same call with the same arguments this often in one reply.
    static let sameCalls = 5
    /// How often a step is asked again before the run ends.
    static let retries = 2
    /// What the model reads then. The request it goes with has a repeat penalty.
    static let askAgain = "Your last response was rejected before any tool ran: it repeated the same text over and over, so it was stopped. Take the next step now with one tool call, or answer in a few sentences. Say everything once."
    static let penalty = 1.18
    /// What Chat says, and a session whose model isn't asked again.
    static let words = "The model kept repeating itself, so Mason stopped the reply. Try again, or choose another model."

    /// The error a stopped reply ends with. It is never asked again as a dropped connection.
    static var stopped: MasonError { var error = MasonError(words); error.repeated = true; return error }

    /// Text that may hold copies on purpose, such as a file.
    private let written: Bool
    private var tail: [UInt16] = []
    private var fresh = 0, total = 0, kept = 0
    /// The end repeats: nothing that comes after it is looked at.
    private(set) var found = false

    init(written: Bool) { self.written = written }

    /// How many characters at the end of the text so far come after the first copy.
    var excess: Int { found ? total - kept : 0 }

    /// Takes the next part of the text. Throws once the end repeats.
    mutating func watch(_ part: String) throws { if add(part) { throw ReplyRepeats.stopped } }

    /// Takes the next part of the text. True once the end repeats.
    @discardableResult
    mutating func add(_ part: String) -> Bool {
        for unit in part.utf16 {
            total += 1
            if found { continue }
            if tail.count == 2 * ReplyRepeats.window { tail.removeFirst(ReplyRepeats.window) }
            tail.append(unit)
            // The looks come at the same places however the text was cut into parts.
            fresh += 1
            if fresh == ReplyRepeats.every { fresh = 0; look() }
        }
        return found
    }

    private mutating func look() {
        let held = tail.count, length = min(held, ReplyRepeats.window), last = held - 1, written = written
        guard length >= ReplyRepeats.characters else { return }
        // Where the first copy ends, among the characters held; nil when nothing repeats.
        let end = tail.withUnsafeBufferPointer { text -> Int? in
            // same[p]: for how many characters, from the end, the text equals itself p characters earlier (the Z function).
            var same = [Int](repeating: 0, count: length / ReplyRepeats.copies + 1), from = 0, to = 0
            for piece in 1..<same.count {
                var run = piece < to ? min(to - piece, same[piece - from]) : 0
                while piece + run < length, text[last - run] == text[last - piece - run] { run += 1 }
                same[piece] = run
                if piece + run > to { from = piece; to = piece + run }
                let span = piece + run
                if span < ReplyRepeats.characters || span < ReplyRepeats.copies * piece { continue }
                // The shortest piece decides: a longer one is only several of it.
                let words = !written && ReplyRepeats.lettered(text[(held - piece)..<held])
                if !words, span < ReplyRepeats.writtenCharacters || span < ReplyRepeats.writtenCopies * piece { return nil }
                let first = held - span + piece
                return first + ReplyRepeats.toEnd(text, first, piece)
            }
            return nil
        }
        guard let end else { return }
        found = true
        kept = total - held + end
    }

    private static func lettered(_ piece: Slice<UnsafeBufferPointer<UInt16>>) -> Bool {
        var count = 0
        for unit in piece {
            switch unit {
            case 0x41...0x5A, 0x61...0x7A, 0x00C0..<0x2000, 0x3040..<0xD800: count += 1
            default: continue
            }
            if count == letters { return true }
        }
        return false
    }

    /// The copies seem to begin early when the text before them ends the same way. The first one is kept to the end of its
    /// line, or of its sentence when it has no line break.
    private static func toEnd(_ text: UnsafeBufferPointer<UInt16>, _ first: Int, _ piece: Int) -> Int {
        for more in 0..<piece where text[first + more - 1] == 0x0A { return more }
        for more in 0..<piece where first + more >= 2 && text[first + more - 1] == 0x20 {
            let before = text[first + more - 2]
            if before == 0x2E || before == 0x21 || before == 0x3F { return more }
        }
        return 0
    }
}
