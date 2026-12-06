import SwiftUI
import MasonCore

// A stand-in until the updates and models work lands (PR #82, docs/design/updates-models.md "Shared contracts").
// The names match that branch exactly: UpdateCard, runtimeUpdate, modelChip (ModelChipState), heldMessage,
// cancelHeldMessage() and dismissModelFailure(). When #82 is merged, delete this whole file: its
// MasonApp/UpdateCard.swift, AppModel+Models.swift and MasonCore/ModelReadiness.swift replace everything here.

/// The update card at the foot of the sidebar. It hides itself when there is nothing to say.
struct UpdateCard: View {
    var body: some View { EmptyView() }
}

/// The title-bar model chip's state (updates-models.md D), as #82 defines it in MasonCore.
enum ModelChipState: Equatable {
    case none
    case loading(model: String, percent: Int?)
    case warmingUp(model: String)
    case ready(model: String, source: String)
    case failed(model: String, reason: String)

    enum Dot: Equatable { case none, accentRing, amber, green, red }

    var dot: Dot {
        switch self {
        case .none: return .none
        case .loading: return .accentRing
        case .warmingUp: return .amber
        case .ready: return .green
        case .failed: return .red
        }
    }

    var text: String {
        switch self {
        case .none: return "No model"
        case .loading(let model, let percent): return "Loading \(model)" + (percent.map { " · \($0)%" } ?? "")
        case .warmingUp(let model): return "Warming up \(model)"
        case .ready(let model, let source): return "\(model) · \(source)"
        case .failed(let model, _): return "Couldn't load \(model)"
        }
    }

    var reason: String? { if case .failed(_, let reason) = self { return reason }; return nil }
    static let why = "Why?"
    static let holdLine = "Your message will send when the model is ready."

    var isLoading: Bool {
        switch self {
        case .loading, .warmingUp: return true
        default: return false
        }
    }
}

/// A message sent while the model loads, sent when it is ready.
struct HeldMessage: Equatable {
    let text: String
    let chat: Bool
    let conversation: UUID?
}

extension AppModel {
    /// A newer llama.cpp for the one Mason manages: the shell draws a dot on the Models row.
    var runtimeUpdate: LlamaRuntime.Release? { nil }

    /// Until #82: loading while a model starts, ready when an endpoint answers, otherwise no model.
    var modelChip: ModelChipState {
        if let busy = modelBusy { return .loading(model: busy, percent: nil) }
        guard let endpoint else { return .none }
        let host = URL(string: endpoint.url)?.host?.lowercased() ?? ""
        let local = ["localhost", "127.0.0.1", "::1", "[::1]"].contains(host)
        return .ready(model: endpointName, source: local ? "local" : endpointName)
    }

    var modelReady: Bool { if case .ready = modelChip { return true }; return false }
    var heldMessage: HeldMessage? { nil }
    func cancelHeldMessage() {}
    func dismissModelFailure() {}
}
