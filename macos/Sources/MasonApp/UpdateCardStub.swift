import SwiftUI
import MasonCore

// A stand-in until the updates and models work lands (docs/design/updates-models.md, "Shared contracts"): the shell
// places UpdateCard() at the sidebar foot and draws a dot on the Models row from runtimeUpdate. The real
// MasonApp/UpdateCard.swift and AppModel+Models.swift replace this file; delete it when they arrive.

/// The update card at the foot of the sidebar. It hides itself when there is nothing to say.
struct UpdateCard: View {
    var body: some View { EmptyView() }
}

extension AppModel {
    /// A newer llama.cpp for the one Mason manages: the shell draws a dot on the Models row.
    var runtimeUpdate: LlamaRuntime.Release? { nil }
}
