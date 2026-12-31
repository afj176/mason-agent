import Foundation

/// One item of a turn as it happens (docs/design/live-runs.md, "The live turn: append-only items"): thinking, text,
/// a tool call or a check. Items are only ever appended or updated by id; text is never cleared, but for a reply that was
/// thrown away.
public struct LiveItem: Identifiable, Equatable {
    /// `marker` is a muted line of its own in the thread: "Context compacted · 26k → 14k" (small-model-harness.md §6).
    public enum Kind: String, Equatable { case thinking, text, tool, check, marker }
    public let id: Int
    public var kind: Kind
    /// Text and thinking: what arrived so far. Tool and check: the row's words.
    public var text: String
    public var started: Date
    /// When the item closed; nil while it is still growing or running.
    public var ended: Date?
    /// A tool or check's outcome; nil while it runs.
    public var state: Activity.State?
    /// The activity a tool row stands for, once Mason has started the call.
    public var activity: UUID?
    /// The tool's name and its place in the model's reply, while the model is still writing the call.
    public var tool: String?
    var callIndex: Int?
    var call: Int
    /// What the call is about once known: a path, a command.
    public var subject: String
    /// The running size of the call's arguments.
    public var lines: Int
    public var bytes: Int
    /// The end of a command's output, as it runs.
    public var output: String

    public var open: Bool { ended == nil }

    /// "Thinking · 12s" while live, "Thought for 12s" after.
    public func thinkingLabel(now: Date = Date()) -> String {
        let seconds = Int(bounded: ((ended ?? now).timeIntervalSince(started)).rounded(.down))
        return ended == nil ? "Thinking · \(max(0, seconds))s" : "Thought for \(max(1, seconds))s"
    }

    /// Seconds since the item started, or how long it took.
    public func elapsed(now: Date = Date()) -> Int { max(0, Int(bounded: (ended ?? now).timeIntervalSince(started))) }
}

/// The words for a tool row: `Writing index.html · 412 lines`, `Reading app.js`, `Running npm test`.
public enum LiveWords {
    public static let preparing = "Getting ready"
    public static let thinking = "Thinking"
    public static let working = "Working"
    public static let writing = "Writing"
    /// The activity line's phase while a check runs; the check's own label is on its row.
    public static let checkingPhase = "Checking"
    public static let compacting = "Compacting the conversation"

    /// A finished row's words when they differ from the running ones: a written frame reads `Drew home.html`.
    public static func finished(_ name: String, subject: String, state: Activity.State?) -> String? {
        guard state == .completed, DesignLive.isFrameWrite(tool: name, path: subject) else { return nil }
        return DesignWords.drewLive(DesignState.name(of: DesignState.normalize(subject)))
    }

    public static func tool(_ name: String, subject: String, lines: Int = 0) -> String {
        let about = subject.trimmingCharacters(in: .whitespacesAndNewlines)
        let file = about.isEmpty ? "a file" : about
        let size = lines > 1 ? " · \(lines) lines" : ""
        // A frame being written reads `Drawing home.html · 212 lines` (design-live.md §0).
        if DesignLive.isFrameWrite(tool: name, path: about) { return DesignWords.drawingLive(DesignState.name(of: DesignState.normalize(about)), lines: lines) }
        switch name {
        case "write_file": return "Writing \(file)\(size)"
        case "edit_file", "apply_edits", "apply_patch": return "Editing \(about.isEmpty ? "a file" : about)\(size)"
        case "read_file", "read_lines": return about.isEmpty ? "Reading a file" : "Reading \(about)"
        case "list_files": return about.isEmpty || about == "." ? "Listing the project" : "Listing \(about)"
        case "search_files", "search_next": return about.isEmpty ? "Searching" : "Searching for \(about)"
        case "run_shell", "run_command": return about.isEmpty ? "Running a command" : "Running \(about)"
        case "run_workflow": return about.isEmpty ? "Running a workflow" : "Running the \(about) workflow"
        case "check_page": return "Opening the page in a browser"
        case "browse_page": return about.isEmpty ? "Opening the page in a browser" : "Opening \(about) in a browser"
        case "find_symbol": return about.isEmpty ? "Looking through the code" : "Looking for \(about)"
        case "computer": return "Using the computer"
        case "app_find": return about.isEmpty ? "Reading an app's controls" : "Reading \(about)"
        case "app_act": return "Using an app"
        case "request_app_access": return about.isEmpty ? "Asking to use an app" : "Asking to use \(about)"
        case "web_search": return about.isEmpty ? "Searching the web" : "Searching the web for \(about)"
        case "web_fetch": return about.isEmpty ? "Reading a page" : "Reading \(about)"
        case "delegate_task": return about.isEmpty ? "Starting a helper" : "Helper: \(about)"
        default:
            let label = Activity.label(name)
            let words = label.prefix(1).uppercased() + label.dropFirst()
            return about.isEmpty ? words : words + " " + about
        }
    }
}

/// The live turn: an ordered list of items with stable ids, and the one phrase for the activity line.
public struct LiveTurn: Equatable {
    public private(set) var items: [LiveItem] = []
    /// The phrase under the last item: the phase Mason is in (Getting ready, Thinking, Writing, Working, Checking).
    /// Never a row's label or counts: the row carries those (live-runs.md, "One activity line").
    public private(set) var status: String
    public let started: Date
    /// The model's plan from update_plan, as it last sent it.
    public private(set) var plan: [PlanStep] = []
    private var nextId = 0
    /// Which model call of the turn is streaming, so a tool row is matched to the call that announced it.
    private var call = 0

    public init(started: Date = Date(), status: String = LiveWords.preparing) {
        self.started = started
        self.status = status
    }

    /// The answer streaming now or last streamed: the last text item.
    public var lastText: LiveItem? { items.last { $0.kind == .text } }

    private mutating func append(_ kind: LiveItem.Kind, _ text: String, now: Date, tool: String? = nil, callIndex: Int? = nil) {
        items.append(LiveItem(id: nextId, kind: kind, text: text, started: now, ended: nil, state: nil, activity: nil, tool: tool, callIndex: callIndex,
                              call: call, subject: "", lines: 0, bytes: 0, output: ""))
        nextId += 1
    }

    /// Closes the open text, thinking and check items: what streams next starts a new item.
    private mutating func closeStreams(_ now: Date, checks: Bool = true) {
        for index in items.indices where items[index].open && (items[index].kind == .text || items[index].kind == .thinking || (checks && items[index].kind == .check)) {
            items[index].ended = now
            if items[index].kind == .check, items[index].state == nil { items[index].state = .completed }
        }
    }

    /// Whether an item shows what the reply streaming now wrote, and nothing Mason did with it.
    fileprivate func streaming(_ item: LiveItem) -> Bool { item.call == call && item.activity == nil && [.text, .thinking, .tool].contains(item.kind) }

    public mutating func apply(_ event: AgentEvent, now: Date = Date()) {
        switch event {
        case .replyDiscarded:
            items.removeAll(where: streaming)
        case .modelCallStarted(let purpose):
            closeStreams(now, checks: purpose == "step")
            // A call the model wrote that Mason never started (refused, or cut short) stops counting here.
            if purpose == "step" {
                for index in items.indices where items[index].kind == .tool && items[index].open && items[index].activity == nil {
                    items[index].ended = now
                    items[index].state = .skipped
                }
            }
            call += 1
            if purpose == "step" { status = LiveWords.thinking }
        case .reasoning(let piece):
            if let last = items.indices.last, items[last].kind == .thinking, items[last].open { items[last].text += piece }
            else { closeStreams(now); append(.thinking, piece, now: now) }
            status = LiveWords.thinking
        case .text(let piece):
            if let last = items.indices.last, items[last].kind == .text, items[last].open { items[last].text += piece }
            else { closeStreams(now); append(.text, piece, now: now) }
            status = LiveWords.writing
        case .toolCallStarted(let index, let name):
            closeStreams(now)
            append(.tool, LiveWords.tool(name, subject: ""), now: now, tool: name, callIndex: index)
            status = LiveWords.working
        case .toolArgs(let index, let bytes, let lines, let subject, _):
            guard let row = items.lastIndex(where: { $0.kind == .tool && $0.call == call && $0.callIndex == index && $0.activity == nil }) else { return }
            items[row].bytes = bytes; items[row].lines = lines
            if let subject { items[row].subject = subject }
            items[row].text = LiveWords.tool(items[row].tool ?? "", subject: items[row].subject, lines: lines)
        case .activityStarted(let activity):
            closeStreams(now)
            let row: Int
            if let waiting = items.firstIndex(where: { $0.kind == .tool && $0.activity == nil && $0.tool == activity.tool && $0.call == call }) {
                row = waiting
            } else {
                append(.tool, "", now: now, tool: activity.tool)
                row = items.count - 1
            }
            items[row].activity = activity.id
            items[row].subject = activity.subject
            items[row].text = LiveWords.tool(activity.tool, subject: activity.subject, lines: items[row].lines)
            status = LiveWords.working
        case .activityFinished(let activity):
            guard let row = items.firstIndex(where: { $0.activity == activity.id }) else { return }
            items[row].state = activity.state
            items[row].ended = now
            // The finished frame's row reads `Drew home.html`.
            if let drew = LiveWords.finished(activity.tool, subject: activity.subject, state: activity.state) { items[row].text = drew }
            if let rule = activity.refusedBy { items[row].text += " · " + rule }
            status = LiveWords.working
        case .activityOutput(let id, let chunk):
            guard let row = items.firstIndex(where: { $0.activity == id }) else { return }
            items[row].output = String((items[row].output + chunk).suffix(LiveTurn.outputKept))
        case .helper(let activity):
            guard let row = items.firstIndex(where: { $0.activity == activity.id }), activity.helper != nil else { return }
            items[row].subject = activity.subject
        case .check(let label):
            closeStreams(now)
            append(.check, label, now: now)
            status = LiveWords.checkingPhase
        case .checkFinished(let passed):
            guard let row = items.lastIndex(where: { $0.kind == .check && $0.open }) else { return }
            items[row].state = passed ? .completed : .failed
            items[row].ended = now
        case .status(let text):
            // The line names only the phase; what the engine says (inside a call or around one) is Working.
            _ = text
            if status != LiveWords.preparing || !items.isEmpty { status = LiveWords.working }
        case .plan(let steps):
            // The step in progress is the run line's phrase (harness-parity §10).
            plan = steps
            if let running = steps.first(where: { $0.status == "in_progress" }) { status = running.step }
        case .compacted(let mark):
            // Sent again once the model counted the new prompt: the line changes in place.
            if let row = items.firstIndex(where: { $0.kind == .marker && $0.activity == mark.id }) { items[row].text = mark.line; return }
            closeStreams(now)
            append(.marker, mark.line, now: now)
            items[items.count - 1].ended = now
            items[items.count - 1].activity = mark.id
        case .leftOut:
            closeStreams(now)
            append(.marker, Trust.leftOut, now: now)
            items[items.count - 1].ended = now
        case .rulesUnread(let words):
            closeStreams(now)
            append(.marker, words, now: now)
            items[items.count - 1].ended = now
        case .followUp, .caught, .progress, .designChecks, .steered:
            break
        }
    }

    /// The run ended: every item still open closes where it stands.
    public mutating func finish(now: Date = Date()) {
        for index in items.indices where items[index].open {
            items[index].ended = now
            if items[index].kind == .tool || items[index].kind == .check, items[index].state == nil { items[index].state = items[index].kind == .check ? .completed : .skipped }
        }
    }

    /// How much command output a row keeps.
    public static let outputKept = 1600

    /// The items of a finished turn, from what was saved: the thinking, what the model said before each call, and
    /// the calls. The answer is shown on its own below them.
    public static func finished(_ turn: Turn, activities: [Activity]) -> [LiveItem] {
        var items: [LiveItem] = []
        let start = turn.started ?? activities.first?.at ?? Date()
        func add(_ kind: LiveItem.Kind, _ text: String, at: Date, state: Activity.State? = nil, activity: Activity? = nil) {
            items.append(LiveItem(id: items.count, kind: kind, text: text, started: at, ended: at, state: state, activity: activity?.id, tool: activity?.tool,
                                  callIndex: nil, call: 0, subject: activity?.subject ?? "", lines: 0, bytes: 0, output: ""))
        }
        if let thought = turn.thought, thought > 0 {
            add(.thinking, "", at: start)
            items[items.count - 1].ended = start.addingTimeInterval(thought)
        }
        let notes = turn.notes ?? [], marks = turn.compacted ?? []
        var used = 0, marked = 0
        for (offset, activity) in activities.enumerated() {
            let position = turn.firstActivity + offset
            while marked < marks.count, marks[marked].at <= position { add(.marker, marks[marked].line, at: activity.at); marked += 1 }
            while used < notes.count, notes[used].at <= position { add(.text, notes[used].text, at: activity.at); used += 1 }
            add(.tool, LiveWords.finished(activity.tool, subject: activity.subject, state: activity.state) ?? LiveWords.tool(activity.tool, subject: activity.subject),
                at: activity.at, state: activity.state, activity: activity)
        }
        while marked < marks.count { add(.marker, marks[marked].line, at: turn.finished ?? start); marked += 1 }
        while used < notes.count { add(.text, notes[used].text, at: turn.finished ?? start); used += 1 }
        return items
    }
}

/// What the model said before a tool call, kept with the turn so a finished turn shows it where it was said.
public struct TurnNote: Codable, Equatable {
    /// The index in the session's activities of the call it came before.
    public var at: Int
    public var text: String
    public init(at: Int, text: String) { self.at = at; self.text = text }
}

/// What a terminal prints of a live turn (docs/design/live-runs.md, "`mason`"): finished lines go to scrollback as
/// they complete, in order; the open items stay in the live area under them until they finish.
public struct LiveTranscript {
    public enum Output: Equatable {
        /// Lines of answer text to print together: one line, or a whole code fence or table.
        case lines([String])
        /// Answer text exactly as it arrived, for output that is not a terminal.
        case raw(String)
        /// `Thought for 8s`.
        case thought(Int)
        /// What the model thought, printed after its `Thought for 8s` line and before the reply.
        case reasoning(String)
        /// A finished tool or check row, or one still running in the live area.
        case row(LiveItem)
        /// The unfinished last line of the answer, in the live area.
        case partial(String)
        /// A muted line of its own: "Context compacted · 26k → 14k".
        case marker(String)
    }

    public private(set) var turn: LiveTurn
    /// Items before this index are in scrollback.
    private var printed = 0
    /// How much of the streaming text item has gone to `lines`.
    private var consumed = 0
    private var lines = StreamLines()
    /// Output that is not a terminal gets the text exactly as it arrives.
    public let straight: Bool
    /// The terminal's width: a long line is printed a row at a time as it fills, not held until it ends.
    public var width: Int?

    public init(started: Date = Date(), straight: Bool = false) {
        turn = LiveTurn(started: started)
        self.straight = straight
    }

    /// Applies the events that arrived and returns what is now ready for scrollback.
    public mutating func take(_ events: [AgentEvent], now: Date = Date()) -> [Output] {
        var out: [Output] = []
        for event in events {
            if case .replyDiscarded = event { out += discard() }
            turn.apply(event, now: now)
        }
        return out + drain(now: now)
    }

    /// The reply's items go. What was printed of it stays in the scrollback: its last line ends there, and what was held back
    /// is not printed.
    private mutating func discard() -> [Output] {
        var out: [Output] = []
        if printed < turn.items.count, turn.streaming(turn.items[printed]), consumed > 0 {
            if straight, !turn.items[printed].text.prefix(consumed).hasSuffix("\n") { out.append(.raw("\n")) }
            consumed = 0; lines = StreamLines()
        }
        printed -= turn.items.prefix(printed).filter(turn.streaming).count
        return out
    }

    /// The run ended: everything still open is printed as it stands.
    public mutating func finish(now: Date = Date()) -> [Output] {
        turn.finish(now: now)
        return drain(now: now)
    }

    private mutating func drain(now: Date) -> [Output] {
        var out: [Output] = []
        while printed < turn.items.count {
            let item = turn.items[printed]
            switch item.kind {
            case .text:
                let fresh = String(item.text.dropFirst(consumed))
                consumed = item.text.count
                if straight {
                    if !fresh.isEmpty { out.append(.raw(fresh)) }
                    guard !item.open else { return out }
                    if !item.text.hasSuffix("\n") { out.append(.raw("\n")) }
                } else {
                    out += lines.feed(fresh).map(Output.lines)
                    if let width { out += lines.takeRows(width).map { Output.lines([$0]) } }
                    guard !item.open else { return out }
                    out += lines.finish().map(Output.lines)
                }
                consumed = 0
            case .thinking:
                guard !item.open else { return out }
                out.append(.thought(max(1, item.elapsed(now: now))))
                let thought = item.text.trimmingCharacters(in: .whitespacesAndNewlines)
                if !thought.isEmpty { out.append(.reasoning(Reasoning.keep(thought))) }
            case .tool, .check:
                guard !item.open else { return out }
                out.append(.row(item))
            case .marker:
                out.append(.marker(item.text))
            }
            printed += 1
        }
        return out
    }

    /// The live area: the unfinished line of the answer and the rows still running.
    public func live() -> [Output] {
        var out: [Output] = []
        for item in turn.items.dropFirst(printed) {
            switch item.kind {
            case .text: if !straight, item.open, !lines.tail.isEmpty, !lines.holding, !MarkdownBlocks.tableLine(lines.tail), !MarkdownBlocks.fence(lines.tail) { out.append(.partial(lines.tail)) }
            case .tool, .check: if item.open { out.append(.row(item)) }
            case .thinking, .marker: break
            }
        }
        return out
    }

    /// The thinking item streaming now, for the status line's `Thinking 8s`.
    public var thinking: LiveItem? { turn.items.last.flatMap { $0.kind == .thinking && $0.open ? $0 : nil } }
}
