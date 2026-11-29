import SwiftUI
import MasonCore

/// The request box's control row (docs/design/run-screen.md §3): Build/Ask, the model, Access and Tools, a flexible
/// gap, then Background and Send. Every control is 32 points high with 13 point text. Under 640 points the four
/// choices fold into an even 2 × 2 grid and Background and Send sit on their own right-aligned row, never clipped.
struct ComposerControls: View {
    let session: Session
    let nothingToSend: Bool
    @State private var width: CGFloat = 900

    static let foldWidth: CGFloat = 640

    var body: some View {
        Group {
            if width < ComposerControls.foldWidth {
                FoldedControls(session: session, nothingToSend: nothingToSend)
            } else {
                WideControls(session: session, nothingToSend: nothingToSend)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            GeometryReader { proxy in
                Color.clear
                    .onAppear { width = proxy.size.width }
                    .onChange(of: proxy.size.width) { _, measured in width = measured }
            }
        )
    }
}

/// Everything on one line.
struct WideControls: View {
    let session: Session
    let nothingToSend: Bool

    var body: some View {
        HStack(spacing: 8) {
            ModeSwitch(session: session)
            ModelChip()
            // After the model: what Mason can touch (the session permission and internet) and what it can use.
            AccessChip(session: session)
            ToolsChip(session: session)
            WindowMenu(session: session)
            SessionStatusChips(session: session)
            Spacer(minLength: 8)
            ComposerActions(session: session, nothingToSend: nothingToSend)
        }
    }
}

/// The four choices in an even 2 × 2 grid, then the window and status chips with Background and Send at the right.
struct FoldedControls: View {
    let session: Session
    let nothingToSend: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                ModeSwitch(session: session)
                ModelChip()
            }
            .environment(\.composerFill, true)
            HStack(spacing: 8) {
                AccessChip(session: session)
                ToolsChip(session: session)
            }
            .environment(\.composerFill, true)
            HStack(spacing: 8) {
                WindowMenu(session: session)
                SessionStatusChips(session: session)
                Spacer(minLength: 8)
                ComposerActions(session: session, nothingToSend: nothingToSend)
            }
        }
    }
}

/// Build or Ask: Ask answers without changing the project.
struct ModeSwitch: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.composerFill) private var fill: Bool
    let session: Session

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 8)
        let width: CGFloat? = fill ? CGFloat.infinity : nil
        HStack(spacing: 2) {
            ModeSegment(title: "Build", selected: !session.askOnly, fill: fill) { model.setAskOnly(false) }
            ModeSegment(title: "Ask", selected: session.askOnly, fill: fill) { model.setAskOnly(true) }
        }
        .padding(2)
        .frame(maxWidth: width, minHeight: 32, maxHeight: 32)
        .background(Color.primary.opacity(0.07), in: shape)
        .overlay(shape.stroke(Brand.seam, lineWidth: 1))
        .disabled(model.running)
        .help("Build changes the project; Ask only reads it and answers")
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Mode")
    }
}

struct ModeSegment: View {
    let title: String
    let selected: Bool
    let fill: Bool
    let action: () -> Void

    var body: some View {
        let width: CGFloat? = fill ? CGFloat.infinity : nil
        Button(action: action) {
            Text(title)
                .font(.system(size: 13, weight: selected ? .semibold : .regular))
                .foregroundStyle(selected ? Brand.ink : Brand.muted)
                .padding(.horizontal, 12)
                .frame(maxWidth: width, maxHeight: .infinity)
                .background(selected ? Brand.surface : Color.clear, in: RoundedRectangle(cornerRadius: 6))
                .contentShape(RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

/// The model this session runs on; it opens Models to choose or start another.
struct ModelChip: View {
    @EnvironmentObject var model: AppModel

    var title: String { model.endpoint == nil ? "No model running" : model.endpointName }
    var helpText: String {
        guard let endpoint = model.endpoint else { return "No model is running. Open Models to start one." }
        return "Running at \(endpoint.url). Open Models to choose another."
    }

    var body: some View {
        Button { model.pane = .models } label: { Label(title, systemImage: "cpu").lineLimit(1) }
            .buttonStyle(.plain)
            .controlChip()
            .help(helpText)
    }
}

/// Background and Send, or, while a request runs here, Steer, Queue and Stop.
struct ComposerActions: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let nothingToSend: Bool

    var body: some View {
        HStack(spacing: 8) {
            if model.runningHere {
                RunningActions()
            } else {
                IdleActions(session: session, nothingToSend: nothingToSend)
            }
        }
        .fixedSize()
    }
}

struct RunningActions: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        let blocked: Bool = model.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || model.approval != nil
        if model.waitingFollowUps > 0 {
            Text("\(model.waitingFollowUps) waiting").font(.system(size: 12)).foregroundStyle(Brand.muted)
        }
        Button { model.followUp(steer: true) } label: { Label("Steer", systemImage: "arrow.uturn.right") }
            .buttonStyle(.plain).controlChip()
            .disabled(blocked).opacity(blocked ? 0.45 : 1)
            .help("Interrupt what Mason is doing and handle this message next (⇧⌘↩)")
        Button { model.followUp(steer: false) } label: { Label("Queue", systemImage: "text.badge.plus") }
            .buttonStyle(.plain).controlChip()
            .disabled(blocked).opacity(blocked ? 0.45 : 1)
            .help("Handle this message after the current request completes (⌘↩)")
        Button { model.stop() } label: { Label("Stop", systemImage: "stop.fill") }
            .buttonStyle(.plain).controlChip()
            .help("Stop this request (⌘.)")
    }
}

struct IdleActions: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let nothingToSend: Bool

    var body: some View {
        let backgroundBlocked: Bool = nothingToSend || model.draft.hasPrefix("/")
        if let waiting = session.pendingInput, !waiting.isEmpty {
            Button { model.runQueued() } label: { Label("Run \(waiting.count) Queued", systemImage: "play") }
                .buttonStyle(.plain).controlChip()
                .help("Run the messages that were waiting when the last request stopped")
        }
        // The second action: the request goes to a background run in its own copy of the project.
        Button { model.sendBackground() } label: { Label("Background", systemImage: "arrow.triangle.branch") }
            .buttonStyle(.plain).controlChip()
            .disabled(backgroundBlocked).opacity(backgroundBlocked ? 0.45 : 1)
            .help("Run in the background (⇧⌘↩). " + BackgroundTasks.explainer)
            .accessibilityLabel("Run in the background")
        SendButton(disabled: nothingToSend) { model.send() }
    }
}

/// The accent-filled Send: arrow and label, 32 points high.
struct SendButton: View {
    let disabled: Bool
    let action: () -> Void

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 8)
        Button(action: action) {
            Label("Send", systemImage: "arrow.up")
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(Brand.onAccent)
                .lineLimit(1)
                .padding(.horizontal, 12)
                .frame(height: 32)
                .background(Brand.accent, in: shape)
                .contentShape(shape)
        }
        .buttonStyle(.plain)
        .disabled(disabled)
        .opacity(disabled ? 0.45 : 1)
        .accessibilityLabel("Run here")
        .help("Run here (⌘↩)")
    }
}

/// The quiet footer: the keyboard hint at the left; "Context", a 70 × 4 point bar and "5.4k / 32k" at the right.
struct ComposerFooter: View {
    let session: Session

    var body: some View {
        HStack(spacing: 8) {
            Text("⌘↩ to send · ⇧⌘↩ in the background")
                .lineLimit(1)
                .truncationMode(.tail)
            Spacer(minLength: 8)
            Text("Context")
            ContextBar(fraction: LiveStrip.contextFraction(session))
            Text(LiveStrip.contextCount(session))
                .monospacedDigit()
                .fixedSize()
        }
        .font(.system(size: 12))
        .foregroundStyle(Brand.muted)
    }
}

struct ContextBar: View {
    let fraction: Double

    var body: some View {
        let filled: CGFloat = 70 * CGFloat(max(0, min(1, fraction)))
        let tint: Color = fraction > 0.85 ? Brand.caution : Brand.accent
        ZStack(alignment: .leading) {
            Capsule().fill(Color.primary.opacity(0.12))
            Capsule().fill(tint).frame(width: filled)
        }
        .frame(width: 70, height: 4)
        .accessibilityElement()
        .accessibilityLabel("Context used")
        .accessibilityValue("\(Int((fraction * 100).rounded())) percent")
    }
}
