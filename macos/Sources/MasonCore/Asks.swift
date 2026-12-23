import Foundation

/// A question the model asked with ask_user, or the access it asked for with request_access (docs/design/asks.md).
/// The session keeps it until the next user message, and saves it, so it survives a restart.
public struct OpenAsk: Codable, Equatable, Sendable {
    public enum Kind: String, Codable, Sendable { case question, access }
    public var kind: Kind
    /// The question, or for an access ask the model's reason.
    public var question: String
    /// 2–4 short answers the model gave, or nil when it asks in words only. Always nil for an access ask: its answers are fixed.
    public var options: [String]?
    /// The 1-based number of the answer the model suggests.
    public var recommended: Int?
    public init(kind: Kind = .question, question: String, options: [String]? = nil, recommended: Int? = nil) {
        self.kind = kind; self.question = question; self.options = options; self.recommended = recommended
    }
}

/// The answers panel on top of the message box and the CLI's numbered answers: the same words on every platform.
public enum Asks {
    /// One answer row: `Edit files · recommended · still asks before commands`.
    public struct Choice: Equatable, Sendable {
        public var number: Int
        public var title: String
        public var recommended: Bool
        /// The muted words after the title for an access answer; empty for a question's answer.
        public var detail: String
        /// What picking it sends as the user's next message.
        public var message: String
        /// The access level picking it sets, for access answers 1–3.
        public var level: AccessLevel?
    }

    public static let optionLimit = 80
    public static let reasonLimit = 300
    /// A question longer than this is titled `Mason is asking`; the reply already says it in full.
    public static let titleLimit = 90
    public static let askingTitle = "Mason is asking"
    public static let accessTitle = "Let Mason change files?"
    public static let accessNow = "Now: Plan"
    public static let ownWords = "Or answer in your own words…"
    public static let recommendedNote = " · recommended"
    /// The sidebar pill of a session waiting on an ask.
    public static let pill = "Needs you"
    public static let stayInPlan = "Stay in Plan: describe it instead, without changing files."

    public static let askDescription = "Ask the user one question when you cannot continue without their answer (a choice only they can make, or a missing fact). Give 2–4 short answers in options when the choice has clear answers; mark the one you suggest with recommended. The request stops and their reply continues it. Do not use it for things you can find out yourself."
    public static let accessDescription = "The access level is Plan, so you cannot change files or run commands. When the request needs that, call this with a short reason. The request stops; the user picks a level and their choice continues it."
    /// ask_user and request_access in `mason exec` and in background or scheduled runs (agent-loop.md §12).
    public static let nobodyToAsk = "No one can answer during this run; decide yourself and say what you assumed."
    public static let askedResult = "Asked the user. The request stops here; their reply will come as the next message."
    public static let accessResult = "Asked the user for more access. The request stops here; their choice will come as the next message."

    /// Reads ask_user's options and recommended. Invalid ones throw, for the model to repair.
    public static func options(_ given: Any?, recommended: Any?) throws -> (options: [String]?, recommended: Int?) {
        let number: Int? = (recommended as? Int) ?? (recommended as? Double).flatMap { $0 == $0.rounded() ? Int(given: $0) : nil } ?? (recommended as? String).flatMap { Int($0) }
        if given == nil || given is NSNull {
            if recommended != nil, !(recommended is NSNull) { throw MasonError("ask_user: recommended goes with options; give options or leave recommended out.") }
            return (nil, nil)
        }
        let rule = "ask_user: options must be 2–4 different short answers, each a nonblank string of at most \(optionLimit) characters."
        guard let list = given as? [Any], (2...4).contains(list.count) else { throw MasonError(rule) }
        var answers: [String] = []
        for item in list {
            guard let text = (item as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty, text.count <= optionLimit, !text.contains("\n") else { throw MasonError(rule) }
            guard !answers.contains(where: { $0.lowercased() == text.lowercased() }) else { throw MasonError(rule) }
            answers.append(text)
        }
        if recommended != nil, !(recommended is NSNull) {
            guard let number, (1...answers.count).contains(number) else { throw MasonError("ask_user: recommended is the number of one of the options, 1 to \(answers.count).") }
            return (answers, number)
        }
        return (answers, nil)
    }

    /// Reads request_access's reason.
    public static func reason(_ given: Any?) throws -> String {
        guard let text = (given as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty else {
            // Never refused for its length (agent-loop.md §6); the card shortens it for display.
            throw MasonError("request_access needs a reason: what the request needs to change and why.")
        }
        return text
    }

    /// The four access answers, in order.
    public static let accessChoices: [Choice] = [
        Choice(number: 1, title: AccessLevel.edits.name, recommended: true, detail: "still asks before commands", message: accessMessage(.edits), level: .edits),
        Choice(number: 2, title: AccessLevel.ask.name, recommended: false, detail: "you OK each one", message: accessMessage(.ask), level: .ask),
        Choice(number: 3, title: AccessLevel.auto.name, recommended: false, detail: "sandboxed to this project", message: accessMessage(.auto), level: .auto),
        Choice(number: 4, title: "Stay in Plan", recommended: false, detail: "describe it instead", message: stayInPlan, level: nil),
    ]

    /// `Access is now Edit files. Go ahead.`
    public static func accessMessage(_ level: AccessLevel) -> String { "Access is now \(level.name). Go ahead." }

    /// The answers an ask offers; empty for a question asked in words only.
    public static func choices(_ ask: OpenAsk) -> [Choice] {
        if ask.kind == .access { return accessChoices }
        return (ask.options ?? []).enumerated().map { index, text in
            Choice(number: index + 1, title: text, recommended: ask.recommended == index + 1, detail: "", message: text, level: nil)
        }
    }

    /// Whether the message box shows the answers panel for it.
    public static func showsPanel(_ ask: OpenAsk?) -> Bool { ask.map { !choices($0).isEmpty } ?? false }

    /// The panel's title: the question when it is short, else `Mason is asking`; `Let Mason change files?` for access.
    public static func title(_ ask: OpenAsk) -> String {
        if ask.kind == .access { return accessTitle }
        let question = ask.question.trimmingCharacters(in: .whitespacesAndNewlines)
        return question.count <= titleLimit && !question.contains("\n") ? question : askingTitle
    }

    /// The hint at the right of the own-words field: `1–3 or Enter`, `1–4 or Enter · sets the access chip`.
    public static func hint(_ ask: OpenAsk) -> String {
        let count = choices(ask).count
        return "1–\(count) or Enter" + (ask.kind == .access ? " · sets the access chip" : "")
    }

    /// The row highlighted first (0-based): the recommended one, else the first.
    public static func highlighted(_ ask: OpenAsk) -> Int {
        let rows = choices(ask)
        return rows.firstIndex { $0.recommended } ?? 0
    }

    /// The pose the panel shows: listening for a question, awaiting approval for access.
    public static func pose(_ ask: OpenAsk) -> Pose { ask.kind == .access ? .awaitingApproval : .listening }

    /// One answer row's words after the title: ` · recommended` and the access detail.
    public static func note(_ choice: Choice) -> String {
        (choice.recommended ? recommendedNote : "") + (choice.detail.isEmpty ? "" : " · " + choice.detail)
    }

    /// What a reply to an open ask sends: a number from 1 to N picks that answer (and its level); anything else is
    /// sent as typed, level unchanged. Nil for an empty reply.
    public static func reply(_ typed: String, to ask: OpenAsk?) -> (message: String, level: AccessLevel?)? {
        let text = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return nil }
        if let ask, let number = Int(text) {
            let rows = choices(ask)
            if (1...max(1, rows.count)).contains(number), number <= rows.count { return (rows[number - 1].message, rows[number - 1].level) }
        }
        return (text, nil)
    }

    /// The CLI's lines for an ask with answers: `  1  Edit files · recommended · still asks before commands`.
    public static func lines(_ ask: OpenAsk) -> [(number: String, title: String, note: String)] {
        choices(ask).map { ("\($0.number)", $0.title, note($0)) }
    }
}
