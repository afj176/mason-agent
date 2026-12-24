import Foundation

/// A server found running that Mason starts using by itself: which one, and whether it is ready
/// (docs/design/review-fixes.md §18, §25).
public struct ServerTakeover {
    /// The addresses whose check the user cancelled. They stay in the list to be picked by hand.
    private var declined: Set<String> = []
    public init() {}

    public mutating func decline(_ endpoint: ModelEndpoint) { declined.insert(endpoint.url) }
    /// Picked by hand: it may be taken over again.
    public mutating func accept(_ endpoint: ModelEndpoint) { declined.remove(endpoint.url) }

    /// The server used last when it runs, else the first one found.
    public func candidate(in found: [(name: String, endpoint: ModelEndpoint)], last: ModelEndpoint?) -> (name: String, endpoint: ModelEndpoint)? {
        let free = found.filter { !declined.contains($0.endpoint.url) }
        return free.first { $0.endpoint == last } ?? free.first
    }

    /// True once the server's /health is ok. False when it is not in time, when it stopped answering (it has gone), and
    /// when the check is cancelled.
    public static func ready(_ endpoint: ModelEndpoint, limit: TimeInterval = 120, silence: TimeInterval = 5, interval: TimeInterval = ModelReadiness.pollInterval) async -> Bool {
        let started = Date()
        var answered = started
        while !Task.isCancelled, Date().timeIntervalSince(started) < limit {
            switch await ModelReadiness.health(endpoint) {
            case .ok, .absent: return !Task.isCancelled
            case .loading: answered = Date()
            case .noAnswer: if Date().timeIntervalSince(answered) >= silence { return false }
            }
            try? await Task.sleep(nanoseconds: UInt64(interval * 1_000_000_000))
        }
        return false
    }
}

/// The servers this program told to stop. One answers for a moment longer, even while it still loads, so it is kept out
/// of what is found running. Every start has a name of its own, so none of them comes back.
final class StoppedServers: @unchecked Sendable {
    static let shared = StoppedServers()
    private let lock = NSLock()
    private var names: Set<String> = []

    func add(_ endpoint: ModelEndpoint) { lock.lock(); names.insert(endpoint.url + "\n" + endpoint.model); lock.unlock() }
    func contains(_ endpoint: ModelEndpoint) -> Bool { lock.lock(); defer { lock.unlock() }; return names.contains(endpoint.url + "\n" + endpoint.model) }
}
