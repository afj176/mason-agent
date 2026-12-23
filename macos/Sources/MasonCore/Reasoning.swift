import Foundation

/// The model's thinking kept with each reply, so the conversation shows it the way Codex and Claude do.
public enum Reasoning {
    /// How much thinking one reply keeps; longer thinking keeps its end, which leads into the reply.
    public static let limit = 24_000
    /// The header over finished thinking.
    public static let caption = "Thought"
    /// Thinking starts folded, live and finished, in Code sessions and Chat, as Codex and Claude show it: one header
    /// line that opens it (run-fixes.md §1).
    public static let startsOpen = false

    /// The header of finished thinking: `Thought for 12s`, or `Thought` when how long it took is not known.
    public static func header(seconds: Double?) -> String {
        guard let seconds, seconds > 0 else { return caption }
        return "Thought for \(max(1, Int(bounded: seconds.rounded())))s"
    }

    public static func keep(_ reasoning: String?) -> String {
        let text = (reasoning ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return text.count <= limit ? text : "…" + String(text.suffix(limit))
    }

    /// Adds one model call's thinking to what a reply already kept, trimmed as one.
    public static func adding(_ reasoning: String, to kept: String?) -> String? {
        let piece = reasoning.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !piece.isEmpty else { return kept }
        let before = kept ?? ""
        let joined = before.isEmpty ? piece : (before.hasPrefix("…") ? String(before.dropFirst()) : before) + "\n\n" + piece
        let kept = keep(joined)
        return kept.isEmpty ? nil : kept
    }
}

/// What the app and the command line say when a session has no model of its own: none at all, or one Mason picked.
public enum ModelWords {
    public static let noModelTitle = "Choose a model first"
    public static let noModel = "This session has no model to run. Add or start one in Models, then send again."
    public static let pickRunning = "it is the model running now"
    public static let pickRecent = "you used it last"
    public static let pickFirst = "it is the first saved model"

    /// "Using Qwen4 · this session had no model, so Mason picked it because it is the model running now. Change it under ⋯ › More › Model."
    public static func picked(_ model: String, why: String) -> String {
        "Using " + model + " · this session had no model, so Mason picked it because " + why + ". Change it under ⋯ › More › Model."
    }
}
