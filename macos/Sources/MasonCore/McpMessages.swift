import Foundation

/// What goes back and forth with an MCP server, whichever way it is reached (docs/design/review-fixes.md §20): replies to
/// Mason's requests, and between them the server's own requests and notifications.
enum McpMessages {
    /// The most one message may hold. A server may send any number of them.
    static let limit = 1024 * 1024
    /// The versions Mason goes on with when a server answers with one, newest first. 2026-07-28 is not among them: it has
    /// no initialize, and servers that speak it still answer the older handshake.
    static let versions = [Mcp.protocolVersion, "2025-06-18", "2025-03-26", "2024-11-05"]

    /// One message as text. Without an id it is a notification.
    static func text(_ method: String, _ parameters: [String: Any], id: Int?) throws -> Data {
        var message: [String: Any] = ["jsonrpc": "2.0", "method": method, "params": parameters]
        if let id { message["id"] = id }
        return try JSONSerialization.data(withJSONObject: message)
    }

    /// The messages in a piece of text: one, or several in an array (2025-03-26). Text that is no message, such as a line a
    /// server printed for people, gives none.
    static func read(_ text: Data) -> [[String: Any]] {
        guard !text.isEmpty, let parsed = try? JSONSerialization.jsonObject(with: text) else { return [] }
        if let message = parsed as? [String: Any] { return [message] }
        return (parsed as? [Any])?.compactMap { $0 as? [String: Any] } ?? []
    }

    /// Whether the message answers this request of Mason's. A request of the server's may carry the same number, so a
    /// message with a method never does.
    static func answers(_ message: [String: Any], _ id: Int) -> Bool { message["method"] == nil && message["id"] as? Int == id }

    /// What an answer holds. An error the server answered with is thrown: it is about this one request.
    static func result(of answer: [String: Any], server: String) throws -> Any {
        if let error = answer["error"], !(error is NSNull) { throw McpAnswerError(server: server, error: error) }
        guard let result = answer["result"] else { throw MasonError("\(server) sent an answer without a result.") }
        return result
    }

    /// What Mason says to a request of the server's own: it is still there (ping), and it offers nothing else. Nothing for
    /// a notification.
    static func reply(to message: [String: Any]) -> Data? {
        guard let method = message["method"], let id = message["id"], !(id is NSNull) else { return nil }
        var reply: [String: Any] = ["jsonrpc": "2.0", "id": id]
        if method as? String == "ping" { reply["result"] = [String: Any]() }
        else { reply["error"] = ["code": -32601, "message": "Mason does not offer this."] as [String: Any] }
        return try? JSONSerialization.data(withJSONObject: reply)
    }

    /// Whether a message that was cut at the limit is an answer, from its beginning.
    static func startsAnswer(_ beginning: Data) -> Bool {
        let bytes = [UInt8](beginning)
        func next(_ from: Int) -> Int? { bytes[min(from, bytes.count)...].firstIndex { $0 != 0x20 && $0 != 0x09 } }
        guard var at = next(0), bytes[at] == UInt8(ascii: "{") || bytes[at] == UInt8(ascii: "[") else { return false }
        var depth = 0
        while at < bytes.count {
            switch bytes[at] {
            case UInt8(ascii: "{"), UInt8(ascii: "["): depth += 1
            case UInt8(ascii: "}"), UInt8(ascii: "]"): depth -= 1
            case UInt8(ascii: "\""):
                let from = at + 1
                at = from
                while at < bytes.count, bytes[at] != UInt8(ascii: "\"") { at += bytes[at] == UInt8(ascii: "\\") ? 2 : 1 }
                // A name of the message itself: a string directly inside it, before a colon.
                if depth == 1, at < bytes.count, let colon = next(at + 1), bytes[colon] == UInt8(ascii: ":") {
                    let name = String(decoding: bytes[from..<at], as: UTF8.self)
                    if name == "method" { return false }
                    if name == "result" || name == "error" { return true }
                }
            default: break
            }
            at += 1
        }
        return true
    }

    static func tooLarge(_ server: String) -> MasonError { MasonError("The reply from \(server) is larger than 1 MiB.") }

    /// Agrees on a version with a server that has just been reached. `agreed` hears it before anything else is sent.
    static func greet(_ send: (String, [String: Any], Int?) async throws -> Any, agreed: (String) -> Void = { _ in }) async throws {
        var offer = versions[0], answered = ""
        while true {
            do {
                let hello = try await send("initialize", ["protocolVersion": offer, "capabilities": [String: Any](), "clientInfo": ["name": "Mason Agent", "version": "2.0"]], 1)
                answered = (hello as? [String: Any])?["protocolVersion"] as? String ?? ""
            } catch let refused as McpAnswerError {
                // Some servers refuse instead of answering with the version they know.
                let others = refused.versions.filter { $0 != offer }
                guard !others.isEmpty else { throw refused }
                if offer == versions[0], let known = versions.first(where: others.contains) { offer = known; continue }
                answered = others.joined(separator: ", ")
            }
            break
        }
        guard versions.contains(answered) else { throw MasonError("This server speaks a version of MCP that Mason doesn't know" + (answered.isEmpty ? "." : " (\(answered)).")) }
        agreed(answered)
        _ = try await send("notifications/initialized", [:], nil)
    }
}

/// A server answered one request with an error. The server goes on.
struct McpAnswerError: Error {
    let words: String
    /// The versions of MCP the error names: its list, or else what its words say.
    let versions: [String]

    init(server: String, error: Any) {
        let fields = error as? [String: Any], said = (fields?["message"] as? String ?? error as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        words = said.isEmpty ? "\(server) answered with an error." : "\(server) answered with an error: \(said)"
        if let listed = (fields?["data"] as? [String: Any])?["supported"] as? [Any] { versions = listed.compactMap { $0 as? String }; return }
        var found: [String] = [], from = said.startIndex
        if said.lowercased().contains("version") || said.lowercased().contains("protocol") {
            while let match = said.range(of: #"\b20\d\d-\d\d-\d\d\b"#, options: .regularExpression, range: from..<said.endIndex) {
                if !found.contains(String(said[match])) { found.append(String(said[match])) }
                from = match.upperBound
            }
        }
        versions = found
    }
}

/// The program had ended before it could take a request in, so the request can go to a new one.
struct McpEnded: Error { let words: String }

/// Cuts what a server writes into lines. A line longer than one message may be is handed over cut at the limit, and the
/// rest of it is passed over.
struct McpLines {
    typealias Line = (text: Data, cut: Bool)
    private var line = Data()
    private var cut = false

    mutating func add(_ data: Data) -> [Line] {
        var whole: [Line] = [], from = data.startIndex
        while from < data.endIndex {
            let end = data[from...].firstIndex(of: 0x0A), stop = end ?? data.endIndex, room = McpMessages.limit - line.count
            cut = cut || stop - from > room
            line.append(data[from..<min(stop, from + room)])
            guard let end else { break }
            whole.append(rest())
            from = end + 1
        }
        return whole
    }

    /// What came after the last line break.
    mutating func rest() -> Line {
        defer { line = Data(); cut = false }
        return (line.last == 0x0D ? line.dropLast() : line, cut)
    }
}
