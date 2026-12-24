import Foundation
import MasonCore

/// Resolve a connection before a turn starts, never partway through a request.
protocol ModelSelection: AnyObject {
    var endpoint: ModelEndpoint? { get set }
    var endpointName: String { get set }
    var pinned: Bool { get set }
    var needsModelChoice: Bool { get set }
}

extension ModelSelection {
    /// A model from a list by its number, or by its name or a part of it that only one has.
    func pickModel(_ text: String, names: [String]) throws -> Int {
        if let number = Int(text) {
            guard number >= 1, number <= names.count else { throw MasonError("Choose a number from 1 to \(names.count), or a name. /model lists them.") }
            return number - 1
        }
        let exact = names.indices.filter { names[$0].caseInsensitiveCompare(text) == .orderedSame }
        let matches = exact.isEmpty ? names.indices.filter { names[$0].localizedCaseInsensitiveContains(text) } : exact
        guard let first = matches.first else { throw MasonError("No running model matches \"\(text)\". /model lists them; /models start NAME loads one.") }
        guard matches.count == 1 else { throw MasonError("Multiple matches. Use the number from /model.") }
        return first
    }

    func use(_ target: ModelEndpoint, name: String, pinned: Bool = false) {
        endpoint = target
        endpointName = name
        self.pinned = pinned
        needsModelChoice = false
        var preferences = Preferences.load()
        preferences.lastEndpoint = target
        try? preferences.save()
    }

    private func listed(_ target: ModelEndpoint) async -> Bool {
        guard PortCheck.mayAnswer(target.url), !target.model.isEmpty,
              target.key.isEmpty || target.bearer(for: URL(string: target.url)) != nil else { return false }
        return await OpenAIClient.models(at: target.url, key: target.key)?.contains(target.model) == true
    }

    /// A server can change its model on the same port between two messages.
    @discardableResult
    func resolveModel(startup: Bool = false) async -> Bool {
        needsModelChoice = false
        if let current = endpoint {
            if await listed(current) { return true }
            if pinned || current.isRemote || !current.key.isEmpty {
                Term.line(Term.paint(Term.yellow, "  \(endpointName) is not answering at \(current.url). Start it again or choose another with /model."))
                return false
            }
        } else if startup, let last = Preferences.load().lastEndpoint, LocalModel.nonChatRole(last.model) == nil,
                  await listed(last), await ready(last) {
            endpoint = last
            endpointName = last.model
            return true
        }
        let available = await LocalServers.detect().filter {
            !$0.endpoint.model.isEmpty && LocalModel.nonChatRole($0.endpoint.model) == nil
        }
        guard let next = available.first else {
            if !startup { Term.line(Term.paint(Term.yellow, "  No model is running. Start one or choose a connection with /model.")) }
            return false
        }
        if available.contains(where: { $0.endpoint != next.endpoint }) {
            needsModelChoice = true
            Term.line(Term.paint(Term.yellow, "  Several local models are running. Choose one with /model NUMBER."))
            return false
        }
        guard await ready(next.endpoint) else {
            Term.line(Term.paint(Term.yellow, "  \(next.endpoint.model) is not ready. Choose another with /model."))
            return false
        }
        use(next.endpoint, name: next.endpoint.model + " (\(next.name))")
        Term.line(Term.paint(Term.dim, "  Using \(endpointName) at \(next.endpoint.url)"))
        return true
    }

    private func ready(_ target: ModelEndpoint) async -> Bool {
        if await ModelReadiness.health(target) == .loading {
            Term.line(Term.paint(Term.dim, "  Waiting for \(target.model) to finish loading…"))
        }
        do {
            try await ModelReadiness.wait(target, deadline: Date().addingTimeInterval(120), listed: true, warm: false, interval: ModelReadiness.pollInterval)
            return true
        } catch { return false }
    }
}
