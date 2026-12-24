import Foundation

/// What a model server says about its own error, in its words (docs/design/review-fixes.md §7): the message of an error
/// object, or the plain text it answered with.
enum ServerWords {
    /// The words of an answer that came in place of a reply. A web page says nothing.
    static func of(_ answer: String) -> String {
        let said = answer.trimmingCharacters(in: .whitespacesAndNewlines)
        if said.hasPrefix("<") { return "" }
        let words = (try? JSONSerialization.jsonObject(with: Data(said.utf8), options: [.fragmentsAllowed])).map(Self.words) ?? ""
        return short(words.isEmpty ? said : words)
    }

    /// The error in one event of a reply, or nil when the event is part of the reply. Some servers send an object with an
    /// error, some only a message; events that say neither, such as a ping, are passed over.
    static func error(in event: [String: Any]) -> MasonError? {
        if let error = event["error"], !(error is NSNull) { return reported(words(error)) }
        guard event["choices"] == nil, case let said = words(event), !said.isEmpty else { return nil }
        return reported(said)
    }
    /// The error on a line that is no event of the stream: older llama.cpp servers write `error: {…}`, and some servers
    /// answer a streamed request with an error object alone.
    static func error(on line: String) -> MasonError? {
        if line.hasPrefix("error:") { return reported(of(String(line.dropFirst(6)))) }
        guard line.hasPrefix("{") else { return nil }
        return ((try? JSONSerialization.jsonObject(with: Data(line.utf8))) as? [String: Any]).flatMap(error(in:))
    }

    /// How an error a server sent inside a reply starts.
    static let start = "The model server reported: "
    static func reported(_ words: String) -> MasonError { MasonError(start + (words.isEmpty ? "an error" : short(words))) }

    private static func words(_ value: Any) -> String {
        if let text = value as? String { return text.trimmingCharacters(in: .whitespacesAndNewlines) }
        guard let object = value as? [String: Any] else { return "" }
        return ["error", "message", "detail"].lazy.compactMap { object[$0].map(words) }.first { !$0.isEmpty } ?? ""
    }
    private static func short(_ text: String) -> String { text.count <= 600 ? text : text.prefix(600) + "…" }
}
