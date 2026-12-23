import Foundation

/// A reply that holds neither an answer nor a tool call is asked for again, and a run never ends as completed without an
/// answer (docs/design/review-fixes.md §7).
extension Agent {
    /// How many times in a row Mason asks again before the run pauses.
    static let emptyRetries = 2
    /// What the model reads when it is asked again. It goes with that one request and is never kept: the conversation
    /// holds only what the user and the model said.
    static let emptyReply = "Your reply was empty. Continue the request with a tool call, or answer in plain text."
    /// What the paused run says.
    static let emptyReplies = "The model sent an empty reply three times."
}

extension ModelReply {
    /// Whether it says nothing and calls nothing. Its thinking is not an answer.
    var isEmpty: Bool { toolCalls.isEmpty && text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
}
