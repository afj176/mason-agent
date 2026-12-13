import Foundation

// Thinking (docs/design/models-page.md, "Thinking"): how much the model thinks in a conversation. It belongs to the
// session, in chat and in code, and is sent with each request, so changing it never reloads the model. Servers Mason
// starts always have thinking available.

public enum ThinkingLevel: String, CaseIterable, Equatable, Sendable {
    case auto, off, low, medium, high

    /// A saved session's level. Sessions hold nothing for Auto; "default" and "max" are words earlier versions saved.
    public init(saved: String?) {
        switch saved?.lowercased() {
        case "max": self = .high
        case "none": self = .off
        case let word?: self = ThinkingLevel(rawValue: word) ?? .auto
        case nil: self = .auto
        }
    }

    /// A level as typed after /thinking or --reasoning; nil for anything else.
    public init?(typed: String) {
        let word = typed.trimmingCharacters(in: .whitespaces).lowercased()
        guard ThinkingLevel(rawValue: word) != nil || ["default", "max"].contains(word) else { return nil }
        self.init(saved: word)
    }

    public static let choices = "auto, off, low, medium or high"

    /// What a session saves: nothing for Auto.
    public var saved: String? { self == .auto ? nil : rawValue }
    public var name: String { rawValue.prefix(1).uppercased() + rawValue.dropFirst() }
    /// The button on the message box.
    public var chip: String { "Thinking: " + name }

    /// The line under the choice in the menu.
    public func hint(code: Bool) -> String {
        switch self {
        case .auto: return code ? "Thinks to plan, skips it on small steps" : "Lets the model decide"
        case .off: return "Answers straight away"
        case .low: return "A short think first"
        case .medium: return "More care, a bit slower"
        case .high: return "Most care, slowest"
        }
    }
}

/// Auto in code: planning calls think, the steps of the agent's working loop do not. The switch is llama.cpp's
/// per-request `chat_template_kwargs: {"enable_thinking": false}`, which overrides the server's default for that request.
public enum PlanningThinking {
    /// A planning call is every request that does not answer a tool result: the first call of a request, a call after
    /// Mason handed back a failed check, and Mason's own planning (checks to run, milestones, summaries). A request
    /// whose last message is a tool result is a tool-call step.
    public static func isPlanningCall(_ messages: [ChatMessage]) -> Bool { messages.last?.role != "tool" }

    /// Adds the switch to a request body. A thinking switch the caller already set is left as it is.
    ///
    /// The switch is decided once per request, never flipped per step (docs/design/harness-speed.md §1): a call that
    /// offers tools is the agent's working loop, and every step of it runs with thinking off, so the prompt the server
    /// cached stays the same. Mason's own planning calls offer no tools and think.
    public static func apply(messages: [ChatMessage], tools: Bool = false, to body: inout [String: Any]) {
        var kwargs = body["chat_template_kwargs"] as? [String: Any] ?? [:]
        guard kwargs["enable_thinking"] == nil else { return }
        kwargs["enable_thinking"] = !tools && isPlanningCall(messages)
        body["chat_template_kwargs"] = kwargs
    }
}
