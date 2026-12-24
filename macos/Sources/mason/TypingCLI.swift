import Foundation
import MasonCore
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// What is typed in the terminal while Mason works or asks something (docs/design/review-fixes.md §5).
enum Typing {
    /// What is typed for the next message. There is one terminal, so there is one.
    static var message = TypedText()
    /// It on the status line.
    static var line: String { message.isEmpty ? "" : "› " + message.tail(max(20, Term.width - 40)) + "  · for your next message" }

    private static var now: TimeInterval { ProcessInfo.processInfo.systemUptime }

    /// Keys one by one until `Term.raw(false)`. The terminal marks a pasted text, so its line breaks are told from Enter.
    static func listen() { Term.raw(true); Term.markPastes() }
    /// The next press while listening, or nil after a tenth of a second without one.
    static func press() -> TypedKey? { Term.key().map { TypedKey.read($0, next: Term.key) } }
    static func stops(_ press: TypedKey) -> Bool { press.kind == .escape || press.kind == .interrupt }
    /// Whether an Enter just read is a line break of a pasted text that has no marks: the next line is there at once.
    static func moreFollows(_ milliseconds: Int = 25) -> Bool {
        var input = fd_set()
        #if canImport(Darwin)
        input.fds_bits.0 = 1
        #else
        input.__fds_bits.0 = 1
        #endif
        var time = timeval(tv_sec: 0, tv_usec: suseconds_t(milliseconds * 1000))
        return select(1, &input, nil, nil, &time) > 0
    }

    /// Whether Esc or Ctrl+C was pressed while Mason works. Anything else that is typed is kept for the prompt.
    static func stopPressed() -> Bool {
        guard let press = press() else { return false }
        if stops(press) { return true }
        message.add(press)
        return false
    }

    /// Whether more came with a line that was just read at the prompt, as with a pasted text of several lines. Keys are read
    /// one by one then.
    static func cameWithMore() -> Bool {
        guard Term.interactive else { return false }
        Term.raw(true)
        if moreFollows() { return true }
        Term.raw(false)
        return false
    }

    /// The answer to the question in view, while listening: one of `answers`, `QuestionKeys.escape` for Esc and Ctrl+C, or
    /// nil once `waits` says that nobody waits for it.
    static func answer(_ answers: String, while waits: () -> Bool = { true }) -> Character? {
        var question = QuestionKeys(answers, after: message, now: now)
        while waits() {
            guard let press = press() else { continue }
            if let key = question.take(press, into: &message, now: now) { return key }
        }
        return nil
    }

    /// The same moment for a question that is answered with a line: Enter pressed for something else doesn't answer it.
    /// `below`: the question's line has ended, so what is typed meanwhile shows under it.
    static func comesIntoView(below: Bool = false) {
        guard Term.interactive else { return }
        listen()
        var question = QuestionKeys("", after: message, now: now)
        while !question.inView(now) {
            guard moreFollows(50), let press = press() else { continue }
            _ = question.take(press, into: &message, now: now)
            if below { Term.setStatus("  " + line) }
        }
        if below { Term.setStatus("") }
        Term.raw(false)
    }

    /// The answer to a question that is answered with a line; nil when the input ended. One that came too early and was
    /// given again was no text for the next message.
    static func answerLine() -> String? {
        comesIntoView()
        guard let line = readLine()?.trimmingCharacters(in: .whitespaces) else { return nil }
        if message.message.lowercased() == line.lowercased() { message.clear() }
        return line
    }

    /// The prompt with `start` typed already: Backspace, Ctrl+U and Esc edit it, Enter sends, Ctrl+C or Ctrl+D leaves it.
    static func edit(prompt: String, start: String) -> String {
        var text = TypedText(start), drawn = 1
        func draw() {
            let window = Term.window, narrow = Term.columns(prompt) + 20 > window.width
            let rows = text.rows(prompt: narrow ? Term.paint(Term.accent + Term.bold, "› ") : prompt, more: Term.paint(Term.dim, "  … "), width: window.width, height: window.height)
            Term.redrawRows(rows, previous: drawn)
            drawn = rows.count
        }
        listen()
        defer { Term.raw(false); Term.line() }
        draw()
        while true {
            guard let press = press() else { continue }
            if press.kind == .enter, !moreFollows() { return text.message }
            if press.kind == .interrupt || press.key == 4 { return "" }
            if press.kind == .escape || press.key == 21 { text.clear() } else { text.add(press) }
            // Text that arrives at once is drawn once.
            if !moreFollows(0) { draw() }
        }
    }
}
