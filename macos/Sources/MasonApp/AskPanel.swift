import SwiftUI
import MasonCore

// The answers panel on top of the message box (docs/design/asks.md §1–2, boards Q1–Q2): the short answers the model
// gave with ask_user, or the four access answers of request_access. Picking one sends it as the next message.

extension AppModel {
    /// Which ask of which session the answers panel is for: closing it with ✕ hides that one only.
    func askKey(_ session: Session) -> String? { session.ask.map { session.id.uuidString + "\n" + $0.kind.rawValue + "\n" + $0.question } }

    /// Whether the message box shows the answers panel: the session waits on an ask with answers, nothing runs, the
    /// answer isn't waiting for a model already, and the user has not closed it.
    func showsAskPanel(_ session: Session) -> Bool {
        Asks.showsPanel(session.ask) && !running && !held.holds(.session(session.id)) && closedAsk != askKey(session)
    }

    /// ✕ or Esc: the panel goes; the normal message box is there to type in.
    func closeAsk(_ session: Session) { closedAsk = askKey(session) }

    /// Picking an answer sends it as the user's next message, exactly as if typed. An access answer 1–3 first sets the
    /// session's level, as the access chip does.
    func answerAsk(_ choice: Asks.Choice) {
        guard let current = session, trusts(current.workspace, then: { $0.answerAsk(choice) }) else { return }
        if let level = choice.level { setLevel(level) }
        answerAsk(text: choice.message)
    }

    /// Sends an answer through the same path as typing; what was in the message box stays there.
    func answerAsk(text: String) {
        guard let current = session, trusts(current.workspace, then: { $0.answerAsk(text: text) }) else { return }
        let kept = draft
        draft = text
        send()
        if draft.isEmpty || draft == text { draft = kept }
    }
}

/// The panel: the pose and the title with ✕, one 40 point row per answer, then the own-words field and the keys hint.
/// It is as wide as the message box (720 points), with a 14 point radius and an accent-tinted edge.
struct AskPanel: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let ask: OpenAsk
    @State private var highlighted = 0
    @State private var typed = ""
    @FocusState private var focused: Bool

    var choices: [Asks.Choice] { Asks.choices(ask) }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            AskPanelHeader(ask: ask) { model.closeAsk(session) }
            AskRows(choices: choices, highlighted: highlighted) { model.answerAsk($0) }
            Rectangle().fill(Brand.seam).frame(height: 1)
            ownWords
        }
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 14))
        .overlay(RoundedRectangle(cornerRadius: 14).stroke(Brand.accent.opacity(0.35), lineWidth: 1))
        .onAppear {
            highlighted = Asks.highlighted(ask)
            // After the message box has taken focus on appearing, so the keys reach the panel. Not while a message is being
            // written: the rest of it would go into the answer.
            DispatchQueue.main.async { if model.draft.isEmpty { focused = true } }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(Asks.title(ask))
    }

    /// `Or answer in your own words…` and, at the right, `1–N or Enter`. The keys work while the field has focus.
    var ownWords: some View {
        HStack(spacing: 8) {
            TextField(Asks.ownWords, text: $typed)
                .textFieldStyle(.plain)
                .font(.system(size: Size.ui))
                .focused($focused)
                .accessibilityLabel("Answer in your own words")
                .onKeyPress(.return) { enter() }
                .onKeyPress(.escape) { close() }
                .onKeyPress(.upArrow) { move(-1) }
                .onKeyPress(.downArrow) { move(1) }
                .onKeyPress(characters: .decimalDigits, phases: .down) { digit($0) }
            Text(Asks.hint(ask)).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
        }
        .padding(.horizontal, 14).padding(.vertical, 10)
    }

    func close() -> KeyPress.Result {
        model.closeAsk(session)
        return .handled
    }

    /// ↑/↓ move the highlight, staying within the rows.
    func move(_ step: Int) -> KeyPress.Result {
        guard !choices.isEmpty else { return .ignored }
        highlighted = min(max(highlighted + step, 0), choices.count - 1)
        return .handled
    }

    /// 1–N pick that answer while nothing is typed; once the field has text a digit is just text.
    func digit(_ press: KeyPress) -> KeyPress.Result {
        guard typed.isEmpty, let number = Int(press.characters), number >= 1, number <= choices.count else { return .ignored }
        model.answerAsk(choices[number - 1])
        return .handled
    }

    /// Enter sends the typed text when there is some, else the highlighted answer.
    func enter() -> KeyPress.Result {
        let text = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        if !text.isEmpty {
            typed = ""
            model.answerAsk(text: text)
            return .handled
        }
        guard choices.indices.contains(highlighted) else { return .ignored }
        model.answerAsk(choices[highlighted])
        return .handled
    }
}

/// The header row: the listening or awaiting-approval pose (30 × 26), the title, `Now: Plan` for access, and ✕.
struct AskPanelHeader: View {
    let ask: OpenAsk
    let close: () -> Void

    var body: some View {
        HStack(spacing: 10) {
            PoseImage(pose: Asks.pose(ask), height: 26)
                .frame(width: 30, height: 26)
            Text(Asks.title(ask))
                .font(.system(size: 14, weight: .semibold))
                .foregroundStyle(Brand.ink)
                .lineLimit(2)
            Spacer(minLength: 8)
            if ask.kind == .access {
                Text(Asks.accessNow).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            closeButton
        }
        .padding(.horizontal, 14).padding(.top, 12).padding(.bottom, 6)
    }

    var closeButton: some View {
        Button(action: close) {
            Text("✕")
                .font(.system(size: 13))
                .foregroundStyle(Brand.muted)
                .frame(width: 22, height: 22)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("Close and type your answer in the message box")
        .accessibilityLabel("Close")
    }
}

/// The answer rows, numbered from 1.
struct AskRows: View {
    let choices: [Asks.Choice]
    let highlighted: Int
    let pick: (Asks.Choice) -> Void

    var body: some View {
        VStack(spacing: 0) {
            ForEach(Array(choices.enumerated()), id: \.offset) { index, choice in
                AskRow(choice: choice, highlighted: index == highlighted) { pick(choice) }
            }
        }
        .padding(.horizontal, 6).padding(.bottom, 6)
    }
}

/// One 40 point row: the number (11 point mono, accent when highlighted), the answer, ` · recommended` and the access
/// detail in muted 12 point, and `→` at the right of the highlighted row, which has a light fill.
struct AskRow: View {
    let choice: Asks.Choice
    let highlighted: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) { label }
            .buttonStyle(.plain)
            .accessibilityLabel("\(choice.number). " + choice.title + Asks.note(choice))
    }

    var label: some View {
        HStack(spacing: 10) {
            Text("\(choice.number)")
                .font(.system(size: 11, design: .monospaced))
                .foregroundStyle(highlighted ? Brand.accent : Brand.muted)
                .frame(width: 14)
            Text(choice.title)
                .font(.system(size: 14, weight: .medium))
                .foregroundStyle(Brand.ink)
                .lineLimit(1)
            Text(Asks.note(choice))
                .font(.system(size: 12))
                .foregroundStyle(Brand.muted)
                .lineLimit(1)
            Spacer(minLength: 8)
            if highlighted { Text("→").font(.system(size: 13)).foregroundStyle(Brand.accent) }
        }
        .padding(.horizontal, 10)
        .frame(height: 40)
        .background(fill, in: RoundedRectangle(cornerRadius: 8))
        .contentShape(Rectangle())
    }

    var fill: Color { highlighted ? Brand.accent.opacity(0.08) : Color.clear }
}

/// The sidebar's `Needs you` pill (10 point semibold, accent tint) for a session waiting on an ask.
struct AsksPill: View {
    var body: some View {
        Text(Asks.pill)
            .font(.system(size: 10, weight: .semibold))
            .foregroundStyle(Brand.accent)
            .padding(.horizontal, 6).padding(.vertical, 1)
            .background(Brand.accent.opacity(0.12), in: Capsule())
            .accessibilityLabel("Waiting for your answer")
    }
}
