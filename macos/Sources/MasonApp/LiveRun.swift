import SwiftUI
import Observation
import MasonCore

/// The turn that is streaming, kept apart from AppModel so a token redraws only the live tail of the thread, never the
/// window (docs/design/live-runs.md, "Rendering"). Events arrive from the engine on any thread into a locked inbox;
/// a main-thread timer moves them into `turn` at most once per frame, as one change.
@MainActor
@Observable
final class LiveRun {
    /// The live turn's items and the activity line's phrase.
    private(set) var turn = LiveTurn()
    /// Counts flushes, so the thread can follow the bottom once per frame.
    private(set) var version = 0
    /// Whether a run is streaming into this object now.
    private(set) var active = false

    @ObservationIgnored private let inbox = LiveInbox()
    @ObservationIgnored private var timer: Timer?

    /// The engine's side: any thread, no main-actor hop per token.
    nonisolated func push(_ event: AgentEvent) { inbox.push(event) }

    /// A new run starts: the turn is empty and the timer flushes at about 30 frames a second.
    func begin(started: Date = Date(), status: String = LiveWords.preparing) {
        _ = inbox.take()
        turn = LiveTurn(started: started, status: status)
        active = true
        version += 1
        guard timer == nil else { return }
        let ticking = Timer(timeInterval: 1.0 / 30.0, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.flush() }
        }
        RunLoop.main.add(ticking, forMode: .common)
        timer = ticking
    }

    /// Moves what arrived since the last frame into the turn, as one change.
    func flush() {
        let events = inbox.take()
        guard !events.isEmpty else { return }
        var next = turn
        let now = Date()
        for event in events { next.apply(event, now: now) }
        turn = next
        version += 1
    }

    /// The run ended: the last events land, open items close, and the timer stops.
    func end() {
        flush()
        var next = turn
        next.finish()
        turn = next
        active = false
        timer?.invalidate()
        timer = nil
    }
}

/// Events waiting for the next frame. Locked, because the engine pushes from its own threads.
final class LiveInbox: @unchecked Sendable {
    private let lock = NSLock()
    private var events: [AgentEvent] = []
    func push(_ event: AgentEvent) { lock.lock(); events.append(event); lock.unlock() }
    func take() -> [AgentEvent] { lock.lock(); defer { events = []; lock.unlock() }; return events }
}

extension AgentEvent {
    /// Events only the live tail shows. The others also change what the window knows: the calls, what Mason caught.
    var streamsOnly: Bool {
        switch self {
        case .text, .reasoning, .toolCallStarted, .toolArgs, .modelCallStarted, .replyDiscarded, .activityOutput, .status, .check, .checkFinished, .plan, .compacted, .leftOut, .rulesUnread: return true
        case .activityStarted, .activityFinished, .followUp, .caught, .helper, .progress, .designChecks, .steered: return false
        }
    }
}

// MARK: views

/// The live turn as it happens: thinking, text, tool rows and checks in order, then the one activity line.
struct LiveTurnView: View {
    let live: LiveRun
    /// Chat leaves out the activity line's hint words; sessions keep them.
    var showsLine = true

    var body: some View {
        let turn = live.turn
        VStack(alignment: .leading, spacing: 10) {
            ForEach(turn.items) { item in
                LiveItemView(item: item).equatable()
            }
            // update_plan's steps, live above the run line (harness-parity §10).
            if live.active, !turn.plan.isEmpty { PlanStepsView(steps: turn.plan) }
            if showsLine, live.active { ActivityLine(started: turn.started, phrase: turn.status) }
        }
    }
}

/// The model's plan: each step with its state, the one in progress in the ink colour.
struct PlanStepsView: View {
    let steps: [PlanStep]

    var body: some View {
        VStack(alignment: .leading, spacing: 3) {
            ForEach(Array(steps.enumerated()), id: \.offset) { _, step in
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Image(systemName: step.status == "completed" ? "checkmark.circle.fill" : step.status == "in_progress" ? "circle.dotted" : "circle")
                        .font(.system(size: 11))
                        .foregroundStyle(step.status == "pending" ? Brand.muted : Brand.ink)
                    Text(step.step)
                        .font(.system(size: 12))
                        .foregroundStyle(step.status == "in_progress" ? Brand.ink : Brand.muted)
                        .strikethrough(step.status == "completed", color: Brand.muted)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityLabel("Plan: " + steps.map { $0.step + ", " + $0.status.replacingOccurrences(of: "_", with: " ") }.joined(separator: "; "))
    }
}

/// One item. Equatable, so an item that did not change is not laid out again when another one grows.
struct LiveItemView: View, Equatable {
    let item: LiveItem

    var body: some View {
        switch item.kind {
        case .thinking: ThinkingRow(item: item)
        case .text:
            StreamingMarkdown(text: item.text, final: !item.open).font(.system(size: Size.chat)).lineSpacing(5)
            // An ```svg block draws as it streams (design-tools.md §4.1).
            if item.text.contains("```svg") || item.text.contains("```xml") { DesignInlineBlocks(answer: item.text, live: true) }
        case .tool, .check: LiveToolRow(item: item)
        case .marker: Text(item.text).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(maxWidth: .infinity, alignment: .leading)
        }
    }
}

/// `Thinking · 12s` while the model thinks, `Thought for 12s` after; it starts folded, and the header opens it
/// (run-fixes.md §1). The choice lasts for this row until the thread is rebuilt.
struct ThinkingRow: View {
    let item: LiveItem
    @State private var open = Reasoning.startsOpen

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Button { open.toggle() } label: {
                HStack(spacing: 6) {
                    Image(systemName: "chevron.right").font(.system(size: 9, weight: .semibold)).rotationEffect(.degrees(open ? 90 : 0))
                    if item.open {
                        TimelineView(.periodic(from: .now, by: 1)) { context in Text(item.thinkingLabel(now: context.date)).monospacedDigit() }
                    } else {
                        Text(item.thinkingLabel()).monospacedDigit()
                    }
                }
                .font(.system(size: 12))
                .foregroundStyle(Brand.muted)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(item.text.isEmpty)
            .help(open ? "Fold the thinking" : "Show the thinking")
            if open, !item.text.isEmpty {
                Text(item.text)
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).lineSpacing(3)
                    .textSelection(.enabled)
                    .padding(.leading, 15)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}

/// A finished reply's thinking above the reply, folded under a quiet `Thought for 12s` header (Codex and Claude show it
/// in the conversation this way). The header opens it; the choice lasts until the thread is rebuilt.
struct ThoughtView: View {
    let text: String
    /// How long the model thought, when it is known.
    var seconds: Double? = nil
    @State private var open = Reasoning.startsOpen

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Button { open.toggle() } label: {
                HStack(spacing: 6) {
                    Image(systemName: "chevron.right").font(.system(size: 9, weight: .semibold)).rotationEffect(.degrees(open ? 90 : 0))
                    Text(Reasoning.header(seconds: seconds)).monospacedDigit()
                }
                .font(.system(size: 12))
                .foregroundStyle(Brand.muted)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(open ? "Fold the thinking" : "Show the thinking")
            if open {
                Text(text)
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).lineSpacing(3)
                    .textSelection(.enabled)
                    .padding(.leading, 15)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}

/// A tool or check row: running, then ✓ / ✗ in place. A command shows the end of its output while it runs.
struct LiveToolRow: View {
    let item: LiveItem

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                mark.frame(width: 14)
                Text(item.text).lineLimit(1).truncationMode(.middle)
                if item.open {
                    TimelineView(.periodic(from: .now, by: 1)) { context in
                        Text(WorkLine.duration(Double(item.elapsed(now: context.date)))).monospacedDigit().foregroundStyle(Brand.muted)
                    }
                }
                Spacer(minLength: 0)
            }
            .font(.system(size: 12))
            .foregroundStyle(Brand.ink.opacity(0.85))
            .frame(height: 22)
            // A frame being drawn: its picture, 96×60, growing as it is written; a click focuses it (design-live.md §0).
            if let tool = item.tool, DesignLive.isFrameWrite(tool: tool, path: item.subject), item.state != .failed {
                DesignLiveThumbnail(path: DesignState.normalize(item.subject)).padding(.leading, 22)
            }
            if item.open, let tail = LiveToolRow.tail(item.output) {
                Text(tail)
                    .font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted)
                    .lineLimit(3)
                    .padding(.leading, 22)
            }
        }
        .accessibilityElement(children: .combine)
    }

    @ViewBuilder var mark: some View {
        switch item.state {
        case .completed?: Image(systemName: "checkmark.circle.fill").foregroundStyle(Brand.success)
        case .failed?: Image(systemName: "xmark.circle.fill").foregroundStyle(Brand.critical)
        case .denied?: Image(systemName: "nosign").foregroundStyle(Brand.caution)
        case .skipped?: Image(systemName: "arrow.triangle.2.circlepath").foregroundStyle(Brand.caution)
        case .running?, nil: Circle().fill(Brand.muted.opacity(0.5)).frame(width: 6, height: 6)
        }
    }

    /// The last three non-empty lines of a command's output.
    static func tail(_ output: String) -> String? {
        let lines = output.split(separator: "\n").map(String.init).filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        return lines.isEmpty ? nil : lines.suffix(3).joined(separator: "\n")
    }
}

/// The one activity line under a live turn: a small spinner, a phrase that changes at most twice a second, and the
/// elapsed time in tabular digits. Mounted for the whole run, at a fixed height.
struct ActivityLine: View {
    let started: Date
    let phrase: String
    @State private var shown = ""
    @State private var changed = Date.distantPast
    @State private var pending: String?

    var body: some View {
        HStack(spacing: 8) {
            ProgressView().controlSize(.small).scaleEffect(0.8).frame(width: 16, height: 16)
            // The phase and the whole run's time (`Working · 9s`); a row's own label and counts stay on the row.
            TimelineView(.periodic(from: .now, by: 1)) { context in
                Text(shown.isEmpty ? phrase : shown) + Text(" · ") + Text(WorkLine.duration(max(0, context.date.timeIntervalSince(started)))).monospacedDigit()
            }
            .lineLimit(1)
            Spacer(minLength: 0)
        }
        .font(.system(size: 12))
        .foregroundStyle(Brand.muted)
        .frame(height: 20)
        .onAppear { shown = phrase; changed = Date() }
        .onChange(of: phrase) { _, next in show(next) }
    }

    /// A phrase that changed within half a second of the last change waits for the rest of that half second.
    private func show(_ next: String) {
        let wait = 0.5 - Date().timeIntervalSince(changed)
        guard wait > 0 else { shown = next; changed = Date(); return }
        pending = next
        DispatchQueue.main.asyncAfter(deadline: .now() + wait) {
            guard let waiting = pending else { return }
            shown = waiting; pending = nil; changed = Date()
        }
    }
}

/// Follows the bottom of a scrolling thread once per flush, only while the reader is at the bottom.
struct LiveFollower: View {
    let live: LiveRun
    let proxy: ScrollViewProxy
    let pinned: Bool

    var body: some View {
        Color.clear.frame(width: 0, height: 0)
            .onChange(of: live.version) { _, _ in
                if pinned { proxy.scrollTo("end", anchor: .bottom) }
            }
    }
}

/// `Jump to latest`, shown while the reader has scrolled up from a thread that is still growing.
struct JumpToLatest: View {
    let action: () -> Void
    var body: some View {
        Button(action: action) {
            Label("Jump to latest", systemImage: "arrow.down")
                .font(.system(size: 12, weight: .medium))
                .padding(.horizontal, 12).padding(.vertical, 6)
                .background(Brand.surface, in: Capsule())
                .overlay(Capsule().stroke(Brand.seam, lineWidth: 1))
        }
        .buttonStyle(.plain)
        .padding(.bottom, 10)
    }
}

/// The bottom of a thread. It is on screen when the reader is within 40 points of the end.
struct BottomMarker: View {
    @Binding var pinned: Bool
    var body: some View {
        Color.clear.frame(height: 40).padding(.top, -40)
            .onAppear { pinned = true }
            .onDisappear { pinned = false }
    }
}
