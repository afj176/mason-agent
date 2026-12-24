import SwiftUI
import MasonCore

// Deleting a session or a chat (docs/design/review-fixes.md §19): it always asks first, wherever it was chosen, and
// never takes one whose request runs, whatever is open.

/// What "Delete …?" asks about.
enum DeleteAsk {
    case session(Session), chat(ChatConversation)

    var title: String {
        switch self {
        case .session(let session): return "Delete \(session.title)?"
        case .chat: return "Delete this chat?"
        }
    }
    var action: String {
        switch self {
        case .session: return "Delete Session"
        case .chat: return "Delete Chat"
        }
    }
    var words: String {
        switch self {
        case .session: return "The session's conversation is removed. Files in the project stay as they are."
        case .chat(let chat): return "“\(chat.title)” and its messages will be removed from this computer."
        }
    }
}

extension AppModel {
    func askToDelete(_ session: Session) { if mayDelete(session) { deleteAsk = .session(session) } }
    func askToDelete(_ chat: ChatConversation) { if mayDelete(chat) { deleteAsk = .chat(chat) } }

    /// The dialog's Delete.
    func delete(_ asked: DeleteAsk) {
        switch asked {
        case .session(let session): delete(session)
        case .chat(let chat): deleteChat(chat)
        }
    }

    /// Looked at when it is asked and again when it is confirmed: a request can start in between.
    func mayDelete(_ session: Session) -> Bool {
        guard !(running && session.id == runningSession), backgroundRun(of: session)?.status.active != true else { notice = SessionStore.stopFirst; return false }
        return true
    }

    func mayDelete(_ chat: ChatConversation) -> Bool {
        guard !(chatRunning && chat.id == runningChat) else { notice = "Stop the answer before deleting this chat."; return false }
        return true
    }
}

/// The question itself, over the main window.
struct DeleteDialog: ViewModifier {
    @EnvironmentObject var model: AppModel

    func body(content: Content) -> some View {
        content.confirmationDialog(model.deleteAsk?.title ?? "", isPresented: Binding(get: { model.deleteAsk != nil }, set: { if !$0 { model.deleteAsk = nil } }), presenting: model.deleteAsk) { asked in
            Button(asked.action, role: .destructive) { model.delete(asked) }
        } message: { asked in
            Text(asked.words)
        }
    }
}
