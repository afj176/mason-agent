import Foundation
import MasonCore

// What is typed in each message box, and messages that wait for the model (docs/design/review-fixes.md §18). The rules
// are MasonCore's Drafts and HeldMessages.

extension AppModel {
    /// The open session's message box, and the open chat's.
    var box: Drafts.Box? { selection.map { .session($0) } }
    var chatBox: Drafts.Box? { chatSelection.map { .chat($0) } }

    /// What is typed in the open session, and in the open chat with the files attached there.
    var draft: String { get { drafts[box] } set { drafts[box] = newValue } }
    var chatDraft: String { get { drafts[chatBox] } set { drafts[chatBox] = newValue } }
    var chatAttachments: [ChatAttachment] { get { drafts[files: chatBox] } set { drafts[files: chatBox] = newValue } }

    /// Written a moment after the last key and as Mason quits, with the messages that still wait for a model.
    func draftsChanged() {
        draftsSaving?.cancel()
        draftsSaving = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 800_000_000)
            if !Task.isCancelled { self?.keepDrafts() }
        }
    }

    func keepDrafts() {
        var kept = drafts, waiting = held
        waiting.giveBack(to: &kept)
        kept.save(home: dataHome)
    }

    /// The project picked on the new-session screen; what is typed there goes along.
    func pickProject(_ project: String?) {
        guard let project = project ?? chooseFolder(), trusts(project, then: { $0.pickProject(project) }) else { return }
        let from = box
        newSession(in: project)
        drafts.move(from: from, to: box)
    }

    // MARK: messages that wait for the model

    /// A model is ready, or a request has ended: the next held message is sent in its own session or chat, whatever is
    /// open. One that can't be sent there keeps none of the others waiting.
    func sendHeld() {
        guard endpoint != nil, !modelChip.isLoading else { return }
        while !running, let message = held.next(chat: false) {
            if case .session(let id) = message.box, begin(message.text, in: id, design: message.design) { continue }
            held.giveBack(message, to: &drafts)
        }
        while !chatRunning, let message = held.next(chat: true) {
            if case .chat(let id) = message.box, beginChat(message.text, files: message.files, in: id) { continue }
            held.giveBack(message, to: &drafts)
        }
    }

    /// The load failed or was cancelled: every held message goes back to its own box.
    func giveBackHeld() { held.giveBack(to: &drafts) }

    /// What the line above a message box says while a message waits there.
    func holdLine(chat: Bool) -> String {
        if modelChip.isLoading { return ModelChipState.holdLine }
        return chat ? HeldMessages.afterAnswer : HeldMessages.afterRequest(runningTitle)
    }

    /// Cancel on that line: the model stops loading, which gives every held message back. With a model ready, only what
    /// waits for this box comes back.
    func cancelHold(chat: Bool) {
        if modelChip.isLoading { cancelModelWork() } else { held.giveBack(to: &drafts, only: chat ? chatBox : box) }
    }
}
