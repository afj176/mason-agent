import Foundation
import MasonCore

/// A live run in the terminal (docs/design/live-runs.md, "`mason`"): answer text joins the output line by line as it
/// arrives, tool rows show while they run and turn ✓ / ✗ in place, and one status line sits under everything. Each
/// redraw is one write. Events arrive from the engine on any thread; `tick` draws them from the terminal loop.
final class LiveScreen: @unchecked Sendable {
    private let lock = NSLock()
    private var waiting: [AgentEvent] = []
    private var finishedCalls: [UUID: Activity] = [:]
    private var transcript: LiveTranscript
    let started: Date
    /// Whether any answer text was printed, so the caller does not print the answer again.
    private(set) var answered = false
    /// The first half of a line break, when a piece of the answer ended with it: it waits for the second.
    private var returned = false
    /// The lines a finished call prints; by default its mark and words.
    var describe: ((Activity, LiveItem) -> [String])?
    private enum Printed { case nothing, text, row }
    private var last = Printed.nothing
    /// The phrase on the status line, which changes at most twice a second.
    private var phrase = ""
    private var phraseSince = Date.distantPast
    /// Where charts and diagrams in the answer are saved, under .mason/out: the project, or the folder mason runs in.
    var root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)

    init(started: Date = Date()) {
        self.started = started
        transcript = LiveTranscript(started: started, straight: !Term.tty)
    }

    /// From the engine, on any thread.
    func push(_ event: AgentEvent) {
        lock.lock(); defer { lock.unlock() }
        waiting.append(event)
        if case .activityFinished(let activity) = event { finishedCalls[activity.id] = activity }
    }

    /// Draws what arrived since the last tick. `extras` follow the time on the status line; `draft` replaces the
    /// status with what the user is typing.
    func tick(now: Date = Date(), extras: [String] = [], draft: String? = nil) {
        lock.lock(); let events = waiting; waiting = []; lock.unlock()
        // Answer rows are printed indented by two, so a row is full two columns early.
        if Term.tty { transcript.width = Term.width - 3 }
        show(transcript.take(events, now: now), live: liveArea(now: now, extras: extras, draft: draft), plan: LiveScreen.planLines(events))
    }

    /// The run ended: what is still open is printed as it stands and the live area goes.
    func finish(now: Date = Date()) {
        lock.lock(); let events = waiting; waiting = []; lock.unlock()
        var out = transcript.take(events, now: now)
        out += transcript.finish(now: now)
        show(out, live: [], plan: LiveScreen.planLines(events))
    }

    /// update_plan's list, printed whole each time it changes (harness-parity §10); the latest of these events.
    static func planLines(_ events: [AgentEvent]) -> [String] {
        guard let steps = events.reversed().lazy.compactMap({ event -> [PlanStep]? in if case .plan(let steps) = event { return steps } else { return nil } }).first else { return [] }
        return ["  " + Term.paint(Term.bold, "Plan")] + steps.map { step in
            let line = "  " + step.mark + " " + step.step
            return step.status == "in_progress" ? line : Term.paint(Term.dim, line)
        }
    }

    private func show(_ outputs: [LiveTranscript.Output], live: [String], plan: [String] = []) {
        var lines: [String] = []
        for output in outputs {
            switch output {
            case .raw(let text):
                // Output that is not a terminal: the text exactly as it arrived.
                if !lines.isEmpty { Term.frame(print: lines, live: []); lines = [] }
                if last != .text { Term.emit("\n") }
                let whole = (returned && last == .text ? "\r" : "") + text
                returned = whole.unicodeScalars.last == "\r"
                Term.emit(returned ? String(whole.unicodeScalars.dropLast()) : whole)
                last = .text; answered = true
            case .lines(let block):
                if last != .text { lines.append("") }
                lines += format(block)
                last = .text; answered = true
            case .thought(let seconds):
                lines.append(Term.paint(Term.dim, "  Thought for \(seconds)s"))
                last = .row
            case .reasoning(let thought):
                // The thinking, dim, before the reply (Codex and Claude keep it in front).
                for line in thought.split(separator: "\n", omittingEmptySubsequences: false) { lines.append(Term.paint(Term.dim, "    " + line)) }
                last = .row
            case .row(let item):
                if last == .text { lines.append("") }
                lines += finishedRow(item)
                last = .row
            case .marker(let text):
                // The same muted line as Windows: "  ── Context compacted · 26k → 14k ──".
                if last == .text { lines.append("") }
                // A whole sentence about a chat is wrapped and stands without the dashes.
                if text.count > 60 { lines += Term.wrap(text, max(30, Term.width - 4)).map { Term.paint(Term.dim, "  " + $0) } }
                else { lines.append(Term.paint(Term.dim, "  ── " + text + " ──")) }
                last = .row
            case .partial:
                break
            }
        }
        if !plan.isEmpty {
            lines.append("")
            lines += plan
            last = .row
        }
        Term.frame(print: lines, live: live)
    }

    /// One block of answer text: a table with its columns lined up, anything else with the usual Markdown styling.
    private func format(_ block: [String]) -> [String] {
        // A fence or a table that reads as one is printed the rich-replies way: aligned columns, coloured code, and a
        // chart or diagram saved as SVG with one line (docs/design/rich-replies.md §8).
        if let first = block.first?.trimmingCharacters(in: .whitespaces), first.hasPrefix("```") || (first.hasPrefix("|") && Tables.find(in: block.joined(separator: "\n")).count == 1) {
            return Term.reply(block.joined(separator: "\n"), root: root).map { "  " + $0 }
        }
        if block.count >= 2, block.allSatisfy({ $0.trimmingCharacters(in: .whitespaces).hasPrefix("|") }) {
            let rows = block.map { line -> [String] in
                let trimmed = line.trimmingCharacters(in: .whitespaces)
                return Array(trimmed.dropFirst().split(separator: "|", omittingEmptySubsequences: false).map { $0.trimmingCharacters(in: .whitespaces) }.dropLast(trimmed.hasSuffix("|") ? 1 : 0))
            }
            let columns = rows.map(\.count).max() ?? 0
            let widths = (0..<columns).map { column in rows.map { column < $0.count && !LiveScreen.rule($0[column]) ? $0[column].count : 0 }.max() ?? 0 }
            return rows.enumerated().map { index, row in
                if row.allSatisfy(LiveScreen.rule) { return Term.paint(Term.dim, "  " + widths.map { String(repeating: "─", count: max(3, $0)) }.joined(separator: "─┼─")) }
                let cells = (0..<columns).map { column -> String in
                    let cell = column < row.count ? row[column] : ""
                    return cell + String(repeating: " ", count: max(0, widths[column] - cell.count))
                }
                let text = cells.joined(separator: Term.paint(Term.dim, " │ "))
                return "  " + (index == 0 ? Term.paint(Term.bold, text) : Term.inline(text))
            }
        }
        return Term.markdown(block.joined(separator: "\n")).map { "  " + $0 }
    }

    static func rule(_ cell: String) -> Bool { !cell.isEmpty && cell.allSatisfy { "-:".contains($0) } }

    private func finishedRow(_ item: LiveItem) -> [String] {
        lock.lock(); let call = item.activity.flatMap { finishedCalls[$0] }; lock.unlock()
        if let call, let describe { return describe(call, item) }
        return ["  " + LiveScreen.mark(item.state) + " " + Term.clip(item.text, max(10, Term.width - 6))]
    }

    static func mark(_ state: Activity.State?) -> String {
        switch state {
        case .completed?: return Term.paint(Term.green, "✓")
        case .failed?: return Term.paint(Term.red, "✗")
        case .denied?: return Term.paint(Term.yellow, "⊘")
        case .skipped?: return Term.paint(Term.yellow, "↻")
        case .running?, nil: return Term.paint(Term.dim, "·")
        }
    }

    /// Seconds with a fixed width, so the line does not shift as they count.
    static func seconds(_ value: Int) -> String {
        let text = "\(value)s"
        return String(repeating: " ", count: max(0, 4 - text.count)) + text
    }

    private func spinner(_ now: Date) -> String {
        let frames = Array("⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏")
        return String(frames[Int(max(0, now.timeIntervalSince(started)) * 8) % frames.count])
    }

    private func liveArea(now: Date, extras: [String], draft: String?) -> [String] {
        guard Term.tty else { return [] }
        let width = Term.width - 1
        var lines: [String] = []
        var rowRunning = false
        for output in transcript.live() {
            switch output {
            case .partial(let text):
                lines.append(Term.clip("  " + text, width))
            case .row(let item):
                rowRunning = true
                let time = LiveScreen.seconds(item.elapsed(now: now))
                let words = Term.clip(item.text, max(10, width - 12))
                lines.append("  " + Term.paint(Term.accent, spinner(now)) + " " + words + Term.paint(Term.dim, "  " + time))
                // A program that draws its line again starts it over with a return.
                if let tail = item.output.split(whereSeparator: \.isNewline).last(where: { !$0.trimmingCharacters(in: .whitespaces).isEmpty }) {
                    lines.append(Term.paint(Term.dim, Term.clip("    │ " + String(tail), width)))
                }
            default: break
            }
        }
        if let draft, !draft.isEmpty {
            lines.append(Term.paint(Term.dim, Term.clip("  " + spinner(now) + " Enter queues · start with ! to steer  › " + draft, width)))
            return lines
        }
        // One phase phrase (live-runs.md, "One activity line"): Getting ready, Thinking, Writing, Working or Checking, never a row's
        // label or counts, changed at most every half second, with the whole run's time.
        let wanted = transcript.turn.status
        if wanted != phrase, phrase.isEmpty || now.timeIntervalSince(phraseSince) >= 0.5 {
            phraseSince = now
            phrase = wanted
        }
        let total = LiveScreen.seconds(Int(now.timeIntervalSince(started))).trimmingCharacters(in: .whitespaces)
        let marker = rowRunning ? " " : spinner(now)
        let status = (["  " + marker + " " + phrase + " · " + total] + extras).joined(separator: "  ·  ")
        lines.append(Term.paint(Term.dim, Term.clip(status, width)))
        return lines
    }
}
