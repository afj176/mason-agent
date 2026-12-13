import SwiftUI
import MasonCore

// Two pieces of the conversation that belong to the model in use (docs/design/models-page.md): the Thinking button on
// the message box in chat and code, and the card shown when the model can't read images.

/// "Thinking: Auto ⌄", shown only while the model in use declares that it thinks. The choice stays with the
/// conversation and never reloads the model.
struct ThinkingChip: View {
    @EnvironmentObject var model: AppModel
    let level: ThinkingLevel
    /// True in a chat, where Auto leaves it to the model.
    let chat: Bool
    @State private var open = false

    var body: some View {
        if model.modelThinks {
            Button { open = true } label: { label }
                .buttonStyle(.plain)
                .fixedSize()
                .disabled(chat ? model.chatRunning : model.running)
                .help("How much the model thinks before it answers")
                .accessibilityLabel(level.chip)
                .popover(isPresented: $open, arrowEdge: .top) { menu }
        }
    }

    var label: some View {
        let shape = RoundedRectangle(cornerRadius: 7)
        return HStack(spacing: 6) {
            Text(level.chip).font(.system(size: Size.ui))
            Image(systemName: "chevron.down").font(.system(size: 8, weight: .semibold))
        }
        .lineLimit(1)
        .foregroundStyle(Brand.muted)
        .padding(.horizontal, 10).frame(height: Size.control)
        .overlay(shape.strokeBorder(Brand.seam))
        .contentShape(shape)
    }

    var menu: some View {
        VStack(alignment: .leading, spacing: 2) {
            ForEach(ThinkingLevel.allCases, id: \.self) { choice in
                ChoiceRow(name: choice.name, hint: choice.hint(code: !chat), selected: choice == level) {
                    open = false
                    model.setThinking(choice, chat: chat)
                }
            }
        }
        .padding(5)
        .frame(width: 330)
    }
}

/// "NAME can't read images": the running request waits here. Keep going without, or switch and carry on.
struct ImageAskCard: View {
    @EnvironmentObject var model: AppModel
    let ask: ImageAsk

    var body: some View {
        HStack(alignment: .center, spacing: 16) {
            if ask.loading { PoseImage(pose: .loadingModel, height: 42) }
            VStack(alignment: .leading, spacing: 3) {
                // Asked by a request in another session: say which.
                if !model.runningHere, let other = model.runningTitle {
                    Text("For " + other).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.caution).lineLimit(1)
                }
                Text(title).font(.system(size: Size.chat, weight: .semibold)).foregroundStyle(Brand.ink)
                Text(ask.loading ? "This request carries on when it's ready." : ask.card.text)
                    .font(.system(size: Size.ui)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 8)
            if !ask.loading { buttons }
        }
        .padding(.horizontal, 18).padding(.vertical, 16)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Brand.seam))
        .frame(maxWidth: Size.thread)
        .padding(.horizontal, 24).padding(.top, 8)
        .frame(maxWidth: .infinity)
        .accessibilityElement(children: .contain)
        .accessibilityLabel(title)
    }

    var title: String {
        guard ask.loading, let name = ask.card.suggestion?.name else { return ask.card.title }
        return "Loading " + name
    }

    var buttons: some View {
        HStack(spacing: 8) {
            Button(ImageCard.keepGoing) { model.answerImages(switching: false) }
                .buttonStyle(ShellButtonStyle(height: 30, size: 13, padding: 12))
                .keyboardShortcut(.cancelAction)
            Button(ask.card.action) { model.answerImages(switching: true) }
                .buttonStyle(ShellButtonStyle(primary: true, height: 30, size: 13, padding: 12))
                .keyboardShortcut(.defaultAction)
                .disabled(ask.card.suggestion != nil && model.modelBusy != nil)
        }
        .fixedSize()
    }
}
