import AppKit
import Foundation
import MasonCore

// What the running request asks (docs/design/review-fixes.md §5, §16): one question at a time, in the order they came,
// shown and answered only in the session that asked. The line itself is MasonCore's QuestionLine.

/// An approval the running request waits on, shown as a card above the message box.
struct PendingApproval: Identifiable {
    let id: UUID
    /// The session that asks: "Always allow" is saved for its project.
    let session: UUID
    let request: ApprovalRequest
}

/// A question with named answers from the running request (the sandbox question, harness-speed.md §6).
struct PendingChoice: Identifiable {
    let id: UUID
    let request: ApprovalRequest
}

extension AppModel {
    /// The question on screen. Another session shows nothing of it, so Return, Escape and the shortcuts there answer
    /// nothing.
    var question: QuestionLine.Question? {
        guard let asking, asking.isShown(in: selection) else { return nil }
        return asking
    }

    var approval: PendingApproval? {
        guard let question, case .approval(let request) = question.kind else { return nil }
        return PendingApproval(id: question.id, session: question.session, request: request)
    }

    var choice: PendingChoice? {
        guard let question, case .choice(let request) = question.kind else { return nil }
        return PendingChoice(id: question.id, request: request)
    }

    /// "NAME can't read images", while the running request waits for the answer.
    var imageAsk: ImageAsk? {
        guard let question, case .images(let card) = question.kind else { return nil }
        return ImageAsk(id: question.id, card: card, loading: imageModelLoading)
    }

    /// The same question whatever session is open: a model that comes into use answers it too.
    var imageQuestion: QuestionLine.Question? {
        questions?.waiting.first { waiting in
            if case .images = waiting.kind { return true }
            return false
        }
    }

    /// Whether a session waits for the user, which the sidebar marks.
    func needsYou(_ session: Session) -> Bool {
        session.ask != nil || asking?.session == session.id || backgroundRun(of: session)?.status.approval != nil
    }

    /// The line moved: the card and the sidebar follow, and a question that is asked now says so when Mason is not in
    /// front.
    func questionsChanged() {
        let before = asking?.id
        asking = questions?.current
        guard let asking, asking.id != before else { return }
        NSApp.requestUserAttention(.informationalRequest)
        switch asking.kind {
        case .approval(let request): notify("Mason needs your approval", Visible.line(request.title))
        case .choice(let request): notify("Mason needs your answer", Visible.line(request.title))
        case .images(let card): notify("Mason needs your answer", card.title)
        }
    }

    /// Whether the user answers the card they see: it has been there for a moment, and a key was pressed for it rather
    /// than held down since the last one.
    func answers(_ id: UUID) -> Bool {
        !keyHeldDown && questions?.canAnswer(id) == true
    }

    var keyHeldDown: Bool {
        guard let event = NSApp.currentEvent, event.type == .keyDown else { return false }
        return event.isARepeat
    }
}
