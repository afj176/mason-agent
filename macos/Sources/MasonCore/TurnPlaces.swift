import Foundation

/// Where each request's messages begin in the conversation (docs/design/review-fixes.md §15). Rewind and fork cut there,
/// so mentions, pictures and messages sent during a run don't move the cut. Linux core/turn_places.cpp keeps the same
/// places; Windows keeps them as CodeTurn.MessageIndex and never takes messages out.
public enum TurnPlaces {
    /// The place of a request whose messages a summary replaced.
    static let gone = -1

    enum Place: Equatable {
        case at(Int)
        /// A summary stands where the request's messages were.
        case summarized
        /// The session was saved without places and the request can't be found for certain.
        case unknown
    }

    static func place(_ session: Session, turn index: Int) -> Place {
        guard session.turns.indices.contains(index) else { return .unknown }
        if let first = session.turns[index].firstMessage {
            if first == gone { return .summarized }
            if session.messages.count == first || session.messages.indices.contains(first) && session.messages[first].role == "user" { return .at(first) }
        }
        return search(session, turn: index)
    }

    /// The one message that carries the request's words, for a session saved without places. A request typed twice, or
    /// words that stand in two messages, could be either, so they count as not found.
    private static func search(_ session: Session, turn index: Int) -> Place {
        func words(_ text: String) -> String { text.trimmingCharacters(in: .whitespacesAndNewlines) }
        let request = words(session.turns[index].request)
        guard !request.isEmpty, session.turns.filter({ words($0.request) == request }).count == 1 else { return .unknown }
        var found: Int?
        for (position, message) in session.messages.enumerated() where message.role == "user" && !Compaction.carriesSummary(message.content) && carries(message.content, request) {
            if found != nil { return .unknown }
            found = position
        }
        return found.map(Place.at) ?? .unknown
    }

    /// Whether the request stands in the message on lines of its own; what goes with a request comes before or after it.
    private static func carries(_ content: String, _ request: String) -> Bool {
        var from = content.startIndex
        while let found = content.range(of: request, range: from..<content.endIndex) {
            let opens = found.lowerBound == content.startIndex || content[content.index(before: found.lowerBound)].isNewline
            if opens, found.upperBound == content.endIndex || content[found.upperBound].isNewline { return true }
            from = content.index(after: found.lowerBound)
        }
        return false
    }

    /// A message was put in at `index`: each request that begins there or later moves on by one.
    static func inserted(_ session: inout Session, at index: Int) {
        for turn in session.turns.indices { if let first = session.turns[turn].firstMessage, first >= index { session.turns[turn].firstMessage = first + 1 } }
    }

    /// A summary took the place of the messages after the instructions up to `start`; `added` when it stands in a message
    /// of its own.
    static func shortened(_ session: inout Session, keptFrom start: Int, added: Bool) {
        for turn in session.turns.indices {
            guard let first = session.turns[turn].firstMessage, first != gone else { continue }
            session.turns[turn].firstMessage = first < start ? gone : first - start + (added ? 2 : 1)
        }
    }

    /// Takes request `index` and all after it out of the conversation, which is cut at `place`. A summary in the first
    /// message that goes stays: it is returned, to travel with the next request. One in a message that stays no longer
    /// lists the requests that were taken back.
    static func cut(_ session: inout Session, turn index: Int, at place: Int) -> String? {
        let instructions = session.messages.first?.role == "system" ? 1 : 0
        session.messages = Array(session.messages.prefix(place))
        session.turns = Array(session.turns.prefix(index))
        // The count was of the conversation with what was taken back.
        session.promptTokens = nil
        guard let earlier = session.earlier else { return nil }
        let left = Earlier(summary: earlier.summary, requests: Compaction.requests(session))
        session.earlier = left
        if place <= instructions { return left.text }
        for position in session.messages.indices where session.messages[position].role == "user" {
            guard let range = session.messages[position].content.range(of: earlier.text) else { continue }
            session.messages[position].content.replaceSubrange(range, with: left.text)
            break
        }
        return nil
    }

    /// What stands for the messages that the latest compaction took out: the summary, and the list of the newest requests
    /// written after it. It is part of the first message after them.
    public struct Earlier: Codable, Equatable {
        public var summary: String
        public var requests: String
        var text: String { summary + requests }
    }

    static let summarizedWhy = "was replaced by a summary when the session was compacted."
    static let unknownWhy = "can't be found in this conversation, which an earlier version of Mason saved."
}
