import SwiftUI
import MasonCore

// Whether the user trusts a folder (docs/design/review-fixes.md §4): asked once, before Mason opens it or works in it.

/// The folder in question, what goes on once the user trusts it, and what a no has to put back.
struct TrustAsk: Identifiable {
    let id = UUID()
    let folder: String
    let then: @MainActor (AppModel) -> Void
    let kept: @MainActor (AppModel) -> Void
}

extension AppModel {
    /// True when the user trusts the folder. Otherwise the window asks and nothing else happens: `then` runs after a yes.
    /// After Cancel nothing was opened and nothing changed; `kept` is for what the caller has already taken.
    func trusts(_ folder: String, then: @escaping @MainActor (AppModel) -> Void, kept: @escaping @MainActor (AppModel) -> Void = { _ in }) -> Bool {
        // A folder that isn't there has nothing to trust: what it is for says that it is missing.
        var there: ObjCBool = false
        if Trust.trusted(folder, home: dataHome) || !FileManager.default.fileExists(atPath: folder, isDirectory: &there) || !there.boolValue { return true }
        // One question at a time. A background run's copy is trusted with its project, so that is what is asked about.
        guard trustOpen == nil else { kept(self); return false }
        let ask = TrustAsk(folder: Trust.projectOf(folder, home: dataHome), then: then, kept: kept)
        trustOpen = ask
        trustAsk = ask
        return false
    }

    func answerTrust(_ yes: Bool) {
        trustGiven = yes
        trustAsk = nil
    }

    /// The question has closed. What it was for goes on only now, because it may ask something of its own.
    func trustClosed() {
        guard let ask = trustOpen else { return }
        let yes = trustGiven
        trustOpen = nil
        trustGiven = false
        guard yes else { ask.kept(self); return }
        if let note = Trust.trust(ask.folder, home: dataHome) { notice = note }
        ask.then(self)
    }
}

/// The question itself, over the main window.
struct TrustDialog: ViewModifier {
    @EnvironmentObject var model: AppModel

    func body(content: Content) -> some View {
        content.sheet(item: $model.trustAsk, onDismiss: { model.trustClosed() }) { ask in
            TrustQuestion(folder: ask.folder).environmentObject(model)
        }
    }
}

private struct TrustQuestion: View {
    @EnvironmentObject var model: AppModel
    let folder: String
    /// Cancel has the focus and Return does nothing: a folder is trusted only by choosing that.
    @FocusState private var onCancel: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(Trust.title).font(.system(size: 15, weight: .semibold))
            Text(Visible.line(folder)).font(.system(size: Size.ui, weight: .semibold)).textSelection(.enabled).fixedSize(horizontal: false, vertical: true)
            Text(Trust.text).font(.system(size: Size.ui)).fixedSize(horizontal: false, vertical: true)
            HStack {
                Spacer()
                Button(Trust.cancel, role: .cancel) { model.answerTrust(false) }
                    .keyboardShortcut(.cancelAction)
                    .focused($onCancel)
                Button(Trust.accept) { model.answerTrust(true) }
            }
            .buttonStyle(ShellButtonStyle(size: 13))
        }
        .padding(20)
        .frame(width: 440)
        .onAppear { onCancel = true }
    }
}
