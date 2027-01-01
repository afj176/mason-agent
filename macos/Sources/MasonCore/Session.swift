import Foundation

/// What Mason may do without asking.
public enum Permission: String, Codable, CaseIterable {
    /// Reads and answers; no edits, no commands.
    case readOnly
    /// Asks before each edit and each command.
    case reviewEdits
    /// Edits apply without asking; commands still ask.
    case workspaceEdits
    /// Edits apply and commands run without asking, inside the macOS sandbox limited to the project.
    case auto
    /// Full access (docs/design/access.md, board A): everything Auto may do, without asking and outside the sandbox.
    /// Saved "Always deny" rules still refuse, and project hooks still ask.
    case fullAccess = "full"

    public var label: String {
        switch self {
        case .readOnly: return "read-only"
        case .reviewEdits: return "review edits"
        case .workspaceEdits: return "workspace edits"
        case .auto: return "auto (sandboxed)"
        case .fullAccess: return "full access"
        }
    }

    /// Whether it may do what Auto may: Auto and Full access.
    public var allowsAuto: Bool { self == .auto || self == .fullAccess }
}

public struct ToolCall: Codable, Equatable {
    public var id: String
    public var name: String
    /// JSON object text, as the model produced it; for a call the reply stopped inside of, the part that is complete.
    public var arguments: String
    /// Set when the call can't be run, to what the model is told instead (ModelReply.readCalls). Not saved.
    var notRun: String?
    enum CodingKeys: String, CodingKey { case id, name, arguments }
    public init(id: String, name: String, arguments: String) { self.id = id; self.name = name; self.arguments = arguments }
}

public struct ChatMessage: Codable, Equatable {
    public var role: String
    public var content: String
    public var toolCalls: [ToolCall]?
    public var toolCallId: String?
    /// Pictures that go with a chat message, each as a data: address. The model receives them beside the text.
    public var images: [String]? = nil
    /// The model's thinking before this reply. Chat shows it from here. It goes back to the model when the model's template
    /// keeps it (docs/design/agent-loop.md §16).
    public var reasoning: String? = nil
    public init(role: String, content: String, toolCalls: [ToolCall]? = nil, toolCallId: String? = nil, reasoning: String? = nil) {
        self.role = role; self.content = content; self.toolCalls = toolCalls; self.toolCallId = toolCallId; self.reasoning = reasoning
    }
}

public struct Activity: Codable, Equatable, Identifiable {
    /// `skipped`: Mason did not run the call because the model had already made it twice in a row with the same result.
    public enum State: String, Codable { case running, completed, failed, denied, skipped }
    public var id = UUID()
    public var tool: String
    public var subject: String
    public var state: State
    public var result: String
    public var at = Date()
    /// For delegate_task: what the helper was given, what it did and what it reported.
    public var helper: HelperTrace? = nil
    /// For check_page: the labels of the controls its steps clicked, in order, so the step can say what was tried.
    public var clicked: [String]? = nil
    /// Set when Mason answered the call's ask itself: "Allowed by Full access" or "Allowed for this session", or the
    /// saved rule that did: "Denied by project rule · git push".
    public var allowedBy: String? = nil
    /// The saved rule that refused the call; nil when the user said no.
    public var refusedBy: String? { state == .denied ? allowedBy : nil }
    /// For computer, app_act and request_app_access: one line per action as the thread shows it.
    public var computer: [ComputerStep]? = nil
    /// The app those actions were in, for "Used Paint · 4 steps".
    public var app: String? = nil

    /// How a tool is named on screen: "write_file" reads "write file".
    public static func label(_ tool: String) -> String { tool.replacingOccurrences(of: "_", with: " ") }
}

/// Set when Mason stopped a request because the model kept making the same call and getting the same result, or kept writing
/// the same text (docs/design/repeating-replies.md §1).
/// Cleared when the next request starts.
public struct RepeatStop: Codable, Equatable {
    /// The raw tool name, as the model called it; empty when it was its reply that repeated itself.
    public var tool: String
    /// What the call was about, as its activity row shows it: a path, a command…
    public var subject: String
    /// How many times in a row the model asked for the call, the skipped one included; or how many replies in a row were stopped.
    public var times: Int
    /// The display name of the model that repeated itself, or empty when it is not known.
    public var model: String
    public init(tool: String, subject: String, times: Int = 3, model: String) { self.tool = tool; self.subject = subject; self.times = times; self.model = model }

    public static let headline = "The model repeated itself"
    public static let result = "Not run: the model already made this exact call several times in a row and got the same result each time."
    /// Added to the result of the 3rd and the 4th identical call in a row that came back the same (harness-like-codex-claude.md §5).
    public static func repeatNote(_ times: Int) -> String {
        "You have made this exact call \(times) times with the same result. Try a different approach, or ask the user."
    }
    public static let note = repeatNote(3)
    /// What Mason asks before a 5th identical call in an attended run, and its answers; Keep going starts the count again.
    public static func question(_ step: String) -> String { "The model keeps repeating \(step)." }
    public static let choices = ["Keep going", "Stop"]
    /// Added (after a blank line) when a read came back the same as the same read earlier, with other calls in between and
    /// nothing changed since: a third is answered with the same result instead of being run.
    public static let unchangedReadWarning = "[Mason: you already made this exact call earlier and nothing in the workspace has changed since, so this is the same result. Use what you have, make the change, or finish. Mason will not run this call a third time until something changes.]"
    /// What such a third read is answered with, before the earlier result.
    public static let sameAnswer = "Not run again: nothing in the workspace has changed since this exact call came back the same twice. Here is the same result."
    public static let origin = "This came from the model, not Mason."
    public static let next = "Send another message to continue, or choose a larger model with /model."

    var speaker: String { model.trimmingCharacters(in: .whitespaces).isEmpty ? "The model" : model }
    var call: String { Activity.label(tool) + (subject.isEmpty ? "" : " " + subject.replacingOccurrences(of: "\n", with: " ")) }
    static func ending(kept: Bool) -> String { kept ? "Your work so far is kept." : "Nothing was changed." }

    /// The session's detail line.
    public func detail(kept: Bool) -> String {
        if tool.isEmpty { return "\(speaker) kept repeating itself, so Mason stopped it. " + RepeatStop.ending(kept: kept) }
        return "\(speaker) kept repeating \(call) with the same result, so Mason stopped it. " + RepeatStop.ending(kept: kept)
    }
    /// The sentences the terminal and the app show under the outcome.
    public func explanation(kept: Bool) -> String {
        if tool.isEmpty { return "\(speaker) wrote the same text over and over" + (times > 1 ? ", \(times) replies in a row" : "") + ". Mason stopped here instead of looping. " + RepeatStop.ending(kept: kept) }
        return "\(speaker) asked for \(call) \(times) times in a row and got the same result each time. Mason skipped the last one and stopped here instead of looping. " + RepeatStop.ending(kept: kept)
    }
}

/// How a request ended, saved with the session and cleared when the next request starts. `code` is one of
/// `RunEnding.codes`; `kept` is how many files the request changed that are still changed when it ended.
public struct RunEnding: Codable, Equatable {
    public var code: String
    public var kept: Int
    public init(code: String, kept: Int = 0) { self.code = code; self.kept = kept }

    public enum Tone: String, Sendable { case success, warning, accent, neutral, danger }
    public struct Style: Equatable, Sendable {
        public let glyph: String
        public let tone: Tone
        public let headline: String
        /// Who or what ended the request, in a few words.
        public let cause: String
    }

    /// Every code, in the order of the table.
    public static let codes = ["done", "question", "model_loop", "model_stuck", "step_limit", "time_limit", "model_dropped", "empty_reply", "blocked", "stopped", "model_unavailable", "failed"]

    /// The one table of endings: glyph, tone, headline and cause for a code, or nil for an unknown one (an older
    /// session), which then shows as its state did before.
    public static func style(_ code: String) -> Style? {
        switch code {
        case "done": return Style(glyph: "✓", tone: .success, headline: "Done", cause: "model finished")
        case "question": return Style(glyph: "?", tone: .accent, headline: "Needs your answer", cause: "model asked")
        case "model_loop": return Style(glyph: "↻", tone: .warning, headline: "Model looped", cause: "model")
        case "model_stuck": return Style(glyph: "⊘", tone: .warning, headline: "Model stuck", cause: "model")
        case "step_limit": return Style(glyph: "⏸", tone: .warning, headline: "Paused at the step limit", cause: "Mason limit")
        case "time_limit": return Style(glyph: "⏸", tone: .warning, headline: "Paused at the time limit", cause: "Mason limit")
        case "model_dropped": return Style(glyph: "⏸", tone: .warning, headline: "Paused: the model server dropped", cause: "model server")
        case "empty_reply": return Style(glyph: "⏸", tone: .warning, headline: "Paused: the model sent no answer", cause: "model")
        case "blocked": return Style(glyph: "⊘", tone: .warning, headline: "Blocked by checks", cause: "project")
        case "stopped": return Style(glyph: "■", tone: .neutral, headline: "Stopped by you", cause: "you")
        case "model_unavailable": return Style(glyph: "✗", tone: .danger, headline: "Model unavailable", cause: "model server")
        case "failed": return Style(glyph: "✗", tone: .danger, headline: "Failed", cause: "Mason")
        default: return nil
        }
    }
    public var style: Style? { RunEnding.style(code) }

    /// The line said after the detail, by code, in the terminal and on the end card; nil when there is none.
    /// The app has no slash commands, so with `terminal` false the hints name the place instead.
    public static func hint(_ code: String, terminal: Bool = true) -> String? {
        let larger = terminal ? "choose a larger model with /model." : "choose a larger model."
        switch code {
        case "model_loop": return RepeatStop.origin + " Send another message to continue, or " + larger
        case "model_stuck": return RepeatStop.origin + " Try rephrasing, or " + larger
        case "step_limit", "time_limit": return terminal ? "/continue goes on from here with a fresh budget, or send another message." : "Continue goes on from here with a fresh budget, or send another message."
        case "model_dropped": return terminal ? "Type /continue when the model server is back to ask for the same step again." : "Continue asks for the same step again once the model server is back."
        case "empty_reply": return terminal ? "Type /continue to ask again, or choose another model with /model." : "Continue asks again, or choose another model."
        case "model_unavailable": return terminal ? "Start it again with /models, or choose another with /model." : "Start it again in Models, or choose another model."
        default: return nil
        }
    }
    /// The endings that get a card at the end of their request in the app.
    public static let carded: Set<String> = ["model_loop", "model_stuck", "step_limit", "time_limit", "model_dropped", "empty_reply", "model_unavailable", "blocked"]
    /// "1 file kept", "3 files kept".
    public static func keptText(_ count: Int) -> String { "\(count) file\(count == 1 ? "" : "s") kept" }
}

/// One step of the model's working plan from update_plan: pending, in_progress or completed (harness-parity §10).
public struct PlanStep: Codable, Equatable, Sendable {
    public var step: String
    public var status: String
    public init(step: String, status: String) { self.step = step; self.status = status }
    public static let statuses = ["pending", "in_progress", "completed"]
    /// [ ] pending, [~] in progress, [x] completed, as Linux and Windows show it.
    public var mark: String { status == "completed" ? "[x]" : status == "in_progress" ? "[~]" : "[ ]" }
    public static func text(_ steps: [PlanStep]) -> String { steps.map { $0.mark + " " + $0.step }.joined(separator: "\n") }

    /// The steps from update_plan's arguments. "done" and "in progress" are read as completed and in_progress.
    public static func parse(_ arguments: [String: Any]) throws -> [PlanStep] {
        guard let items = arguments["plan"] as? [Any], (1...30).contains(items.count) else { throw MasonError("update_plan needs plan: 1 to 30 steps, each {step, status}.") }
        var steps: [PlanStep] = []
        for item in items {
            guard let object = item as? [String: Any], let step = (object["step"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !step.isEmpty else {
                throw MasonError("Each plan step needs step (text) and status.")
            }
            var status = ((object["status"] as? String) ?? "pending").lowercased()
            if status == "in progress" || status == "in-progress" { status = "in_progress" }
            if status == "done" { status = "completed" }
            guard statuses.contains(status) else { throw MasonError("A step's status is pending, in_progress or completed.") }
            steps.append(PlanStep(step: String(step.prefix(200)), status: status))
        }
        guard steps.filter({ $0.status == "in_progress" }).count <= 1 else { throw MasonError("At most one step is in_progress at a time.") }
        return steps
    }
}

/// One file as it was before a request first touched it, so the request can be undone.
public struct FileChange: Codable, Equatable {
    public var path: String
    /// nil when the request created the file.
    public var before: String?
    public var after: String
    /// Set when a side is binary or too large to keep as text; the content is in the blob store under this SHA-256.
    public var beforeBlob: String? = nil
    public var afterBlob: String? = nil
    /// True when a command deleted the file.
    public var afterMissing: Bool? = nil
    /// True when a command, not an edit tool, made the change.
    public var byCommand: Bool? = nil
    /// For a file that was not there before: true when Mason knows that the request made it, so Undo may delete it; false
    /// when it may have been somewhere else. nil in the sessions of earlier versions (docs/design/review-fixes.md §2).
    public var made: Bool? = nil
    /// True when you saved the file while the request worked: `before` is your version, and undoing goes back to that, not
    /// past it (§2 and §13).
    public var startsOver: Bool? = nil
    /// True for a file that could be run when it went away, or when the request made it: bringing it back makes it so again.
    public var executable: Bool? = nil
    /// Set when the last step was your own, in the Design tab: what Mason does to the file after it is a change of its own
    /// (§2). True when there was no other step, so that it belongs with a change of yours before it.
    public var yours: Bool? = nil
    /// True once a commit that was made during the request holds the file: what is uncommitted in it after that is only the
    /// run's (§3).
    var committed: Bool? = nil
}

/// A message sent while a request was running. A steering message interrupts the request and is handled next;
/// a queued one waits until the request completes.
public struct FollowUp: Codable, Equatable, Identifiable {
    public var id = UUID()
    public var text: String
    public var steer: Bool
    public init(text: String, steer: Bool) { self.text = text; self.steer = steer }
}

/// Steering messages the user sent during a run that the model has not been given yet (run-fixes.md §2). Each shows
/// in the thread at once as the user's bubble with `Mason reads this at its next step` under it; the caption goes
/// once the engine hands it to the model (`.steered`), or once it became the next request because the run ended first.
public struct WaitingSteers: Equatable {
    public private(set) var texts: [String] = []
    public init() {}

    /// Send: the message shows at once.
    public mutating func sent(_ text: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmed.isEmpty { texts.append(trimmed) }
    }

    /// The model was given it, or it became the next request. Returns true when it was waiting.
    @discardableResult
    public mutating func given(_ text: String) -> Bool {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let index = texts.firstIndex(of: trimmed) else { return false }
        texts.remove(at: index)
        return true
    }

    /// The run is over: nothing waits on it any more.
    public mutating func ended() { texts = [] }

    public var isEmpty: Bool { texts.isEmpty }
}

public struct Turn: Codable, Equatable, Identifiable {
    public var id = UUID()
    public var request: String
    public var answer: String = ""
    public var changes: [FileChange] = []
    public var undone = false
    /// Counts up with every undo in the session, so that Redo can begin with the last one (docs/design/review-fixes.md §2);
    /// nil when it is not undone, or was undone by an earlier version.
    public var undoNumber: Int?
    public var firstActivity = 0
    /// Where this request's messages begin in the conversation (TurnPlaces); nil in sessions saved before it was kept.
    public var firstMessage: Int?
    /// What Mason caught and set right during this request.
    public var caught: [Caught]?
    /// When the request started and ended, for the "Worked 1m 12s" line; nil in sessions saved before they were kept.
    public var started: Date?
    public var finished: Date?
    /// What the model said before its tool calls, each at the call it came before (docs/design/live-runs.md).
    public var notes: [TurnNote]?
    /// Messages the user sent to steer this request while it ran, shown under the request (agent-loop.md §7).
    public var steering: [String]?
    /// The built-in skills added to this request's context because their test matched (harness-like-codex-claude.md §2).
    public var skills: [String]?
    /// How long the model thought during this request, in seconds.
    public var thought: Double?
    /// The model's thinking during this request, trimmed (Reasoning.keep), shown open above the reply (Codex and Claude
    /// keep it in the conversation).
    public var reasoning: String?
    /// Where the conversation was compacted during this request, each shown as one muted line in the thread
    /// (small-model-harness.md §6). Not a "Mason caught" entry.
    public var compacted: [Compacted]?
    /// The comments on design frames this request answers: their pins stay on the frames while it runs and clear when
    /// it ends (design-tools.md §4.7).
    public var answering: [ReviewComment]?
    /// Set when parts of the project were left out because its folder isn't trusted: the thread says Trust.leftOut.
    public var leftOut: Bool?
    /// What the thread says when the project's saved rules or its workflows couldn't be read as this request began.
    public var rulesUnread: String?
    /// Files this request may have changed and Mason could not read after it: Undo leaves them and names them.
    public var unread: [UnreadFile]?
    /// What you changed in the Design tab after this request. The list of changed files has it, but it is not the request's:
    /// undoing or rewinding that leaves these files as they are (docs/design/review-fixes.md §2).
    public var design: [FileChange]?
    /// What was uncommitted when it began; only kept while "Also commit after each run" is on (docs/design/review-fixes.md §3).
    var commitStart: CommitStart?

    public init(request: String, firstActivity: Int = 0) { self.request = request; self.firstActivity = firstActivity }
}

/// One compaction in a request: where it happened and how large the prompt was before and after it.
public struct Compacted: Codable, Equatable, Identifiable {
    public var id = UUID()
    /// The index in the session's activities of the call it came before.
    public var at: Int
    /// Prompt tokens before the compaction, and after it: estimated at once, then the model's own count once it answers.
    public var before: Int?
    public var after: Int?
    /// True when clearing old tool results made enough room, so no summary was written (run-fixes.md §3).
    public var cleared: Bool?
    /// True when old thinking alone made enough room (agent-loop.md §16).
    public var thinking: Bool? = nil
    /// What a chat says about how a message was sent, in place of the sizes (ChatContext).
    public var said: String?
    public init(at: Int, before: Int?, after: Int?, cleared: Bool = false, thinking: Bool = false) {
        self.at = at; self.before = before; self.after = after; self.cleared = cleared ? true : nil; self.thinking = thinking ? true : nil
    }
    init(said: String) { at = 0; self.said = said }

    public static let label = "Context compacted"
    /// "Context compacted · 26k → 14k", or "Context compacted" when the sizes are not known; "Cleared old tool results
    /// to make room" when no summary was needed.
    public var line: String {
        if let said { return said }
        if thinking == true { return Compaction.thinkingLine }
        if cleared == true { return Compaction.clearedLine }
        // What the last steps added is not in the count before, so a summary can come out larger than it.
        guard let before, let after, after > 0, before > after else { return Compacted.label }
        return Compacted.label + " · " + LiveStrip.compact(before) + " → " + LiveStrip.compact(after)
    }
    /// The prompt after a compaction, estimated from how much of the conversation's text is left.
    public static func estimate(before: Int?, textBefore: Int, textAfter: Int) -> Int? {
        guard let before, before > 0, textBefore > 0 else { return nil }
        return max(1, Int((Double(before) * Double(textAfter) / Double(textBefore)).rounded()))
    }
}

public struct Session: Codable, Identifiable {
    public var id = UUID()
    public var title = "New session"
    public var workspace: String
    /// A new session starts at Ask before changes (AccessLevel.ask).
    public var permission: Permission = .reviewEdits
    /// On at the Plan access level: Mason reads and answers whatever the permission says.
    public var askOnly = false
    /// What Auto does about the network in this session: "ask", "off", or nil to follow the computer's setting.
    public var network: String?
    public var state = "Ready"
    public var detail = ""
    public var updated = Date()
    public var messages: [ChatMessage] = []
    public var activities: [Activity] = []
    public var turns: [Turn] = []
    public var promptTokens: Int?
    /// How many messages that count covers; what came after them is estimated (PromptSize).
    public var countedMessages: Int?
    /// Told to the model with the next request: what the user undid or redid outside the conversation.
    public var pendingNote: String?
    /// The custom agent whose instructions frame each request, if one is selected.
    public var agent: String?
    /// Messages a compaction replaced with a summary, oldest first.
    public var archived: [ChatMessage]?
    public var compactions: Int?
    /// What the latest compaction put in their place. It stands in the first message after them, and is kept here for a
    /// rewind that takes that message away.
    public var earlier: TurnPlaces.Earlier?
    /// Follow-ups waiting their turn, oldest first. "/queue" resumes them after a stop.
    public var pendingInput: [FollowUp]?
    /// Comments on lines of the project, sent with the next request.
    public var comments: [ReviewComment]?
    /// Project files named with @ in a request (at most FileMentions.referenceLimit); their contents go with each
    /// request until removed.
    public var references: [String]?
    /// The saved plan, if the user made one.
    public var milestones: [Milestone]?
    /// The model's working plan from update_plan (docs/design/harness-parity.md §10). Kept through compaction and Continue.
    public var planSteps: [PlanStep]?
    /// The files the model has seen in this session, by project path, with a hash of the text it saw. It carries across
    /// requests and is dropped for a file that changed outside the model's own tools (agent-loop.md §9).
    public var seenFiles: [String: String]?
    /// The files you saved while a card about them was open, until Mason changes them again (docs/design/review-fixes.md §13).
    public var savedMeanwhile: [String]?
    /// Pictures to send with the next request, as file paths (`mason exec -i FILE`, the app's attach button).
    public var pendingImages: [String]?
    /// The next request is design work: set by Start a design and `/design new`, so the design skill and view_design
    /// are offered from its first step (run-fixes.md §6). Cleared when that request starts.
    public var designNext: Bool?
    /// The session's part of the design state (design-live.md): frame checks, pending adjustments, drawn marks, the
    /// last Compare and the design system review. Read and written through `designState`.
    public var design: DesignSessionState?
    /// A note the model suggested with suggest_note, until the user remembers or dismisses it.
    public var suggestedNote: NoteSuggestion?
    /// Set when the latest request ended because the model repeated one call; cleared when the next request starts.
    public var repeatStop: RepeatStop?
    /// How the latest request ended; nil while one runs and in sessions saved before endings existed.
    public var ending: RunEnding?
    /// How much the model thinks in this session (off, low, medium, high); nil is Auto. See ThinkingLevel.
    public var reasoning: String?
    /// True once the user was asked about a model that can't read images; it is asked once per session.
    public var askedAboutImages: Bool?
    /// Whether a long conversation is summarized when the context fills up. Nil, as in sessions saved before the
    /// setting existed, is on.
    public var automaticCompaction: Bool?
    public var compactsAutomatically: Bool { automaticCompaction ?? true }
    /// Everything Mason caught and set right in this session, oldest first.
    public var caught: [Caught]?
    /// The context window the model had loaded during the latest request, when the server said.
    public var contextWindow: Int?
    /// How fast the model wrote its latest reply, from the tokens it reported and the time it took.
    public var tokensPerSecond: Double?
    /// For a background run: the task's id, and the project its worktree was made from (the session's workspace is
    /// the worktree). The session list groups it under that project.
    public var background: String?
    public var project: String?
    /// The project the session belongs to in the session list.
    public var listedProject: String { project ?? workspace }
    /// The "Review changes when done" switch (docs/design/access.md): review (on) or keep (off). Nil, or `ask` from an
    /// earlier version, keeps automatically under review edits and otherwise reviews (see `changes`).
    public var changesMode: ChangesMode?
    /// Also commit after each run (off by default).
    public var verification: String?
    public var commitAfterRun: Bool?
    /// What the user decided about each changed file: kept or undone, against the request that last changed it.
    public var decisions: [FileDecision]?
    /// The question or access ask the latest request stopped on (docs/design/asks.md), until the next user message.
    public var ask: OpenAsk?
    public init(workspace: String) { self.workspace = workspace }
}

/// Where Mason keeps sessions and settings. `MASON_DATA_HOME` overrides the platform location.
public enum DataHome {
    public static var url: URL {
        if let custom = ProcessInfo.processInfo.environment["MASON_DATA_HOME"], !custom.isEmpty { return URL(fileURLWithPath: custom) }
        #if os(macOS)
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first ?? URL(fileURLWithPath: NSHomeDirectory() + "/Library/Application Support")
        #else
        let base = ProcessInfo.processInfo.environment["XDG_DATA_HOME"].map { URL(fileURLWithPath: $0) } ?? URL(fileURLWithPath: NSHomeDirectory() + "/.local/share")
        #endif
        return base.appendingPathComponent("MasonAgent")
    }
}

/// What the session list needs of a session, kept in a small index beside the session files (harness-speed.md §9):
/// the app and the command line read it first and open a session's full file only when it is opened.
public struct SessionSummary: Codable, Equatable, Identifiable {
    public var id: UUID
    public var title: String
    public var state: String
    public var updated: Date
    public var workspace: String
    public var project: String?
    public var background: String?
    /// How many requests the session has; 0 for a new, empty one.
    public var turns: Int
    /// The session file's modified time when this entry was made, so an entry another process outdated is read again.
    public var saved: Double?

    public var listedProject: String { project ?? workspace }

    public init(_ session: Session, saved: Double? = nil) {
        id = session.id; title = session.title; state = session.state; updated = session.updated; workspace = session.workspace
        project = session.project; background = session.background; turns = session.turns.count; self.saved = saved
    }
}

/// Sessions as one JSON file each, written atomically, and an index of them (sessions.index). A session interrupted
/// mid-run is marked so on load; nothing is replayed.
public final class SessionStore: @unchecked Sendable {
    public let folder: URL
    /// The index file: every session's summary.
    public var indexFile: URL { folder.appendingPathComponent("sessions.index") }
    /// The sessions, newest first. Reads and writes go through a lock: a run saves from its own task while the window
    /// or the command line reads. A store opened `lazily` reads every session file the first time this is asked for;
    /// `summaries` and `session(_:)` do not.
    public var sessions: [Session] {
        loadAll()
        lock.lock(); defer { lock.unlock() }
        return order.compactMap { loaded[$0.id] }
    }
    /// Every session's summary, in the order of `sessions`.
    public var summaries: [SessionSummary] { lock.lock(); defer { lock.unlock() }; return order }
    /// The names of the files that can't be read as a session. They stay as they are, and are left out of every list
    /// (docs/design/review-fixes.md §25).
    public var unreadable: [String] { lock.lock(); defer { lock.unlock() }; return damaged.sorted() }
    /// What a list of sessions says about them: "1 session could not be read: NAME.json". Nil when there are none.
    public var unreadableWords: String? {
        let names = unreadable
        return names.isEmpty ? nil : (names.count == 1 ? "1 session" : "\(names.count) sessions") + " could not be read: " + names.joined(separator: ", ")
    }
    private var damaged: Set<String> = []
    private var order: [SessionSummary] = []
    private var loaded: [UUID: Session] = [:]
    private var allLoaded = false
    private let lock = NSLock()
    /// Each session's latest save; a queued write that is no longer the latest is skipped (newest wins).
    private var generations: [UUID: Int] = [:]
    private var indexPending = false
    /// The sessions a request runs in, with what the user changes in them meanwhile (RunEdits.swift).
    let running = RunningSessions()
    /// One writer, in order: saves during a run are encoded and written here, off the run's own path.
    private let writer = DispatchQueue(label: "mason.sessions.writer", qos: .utility)
    // Compact JSON: a session is written after every tool call, and spaces only cost time (harness-speed.md §9).
    let encoder: JSONEncoder = { let e = JSONEncoder(); e.dateEncodingStrategy = .iso8601; return e }()
    let decoder: JSONDecoder = { let d = JSONDecoder(); d.dateDecodingStrategy = .iso8601; return d }()

    /// Opens the store. `lazily` reads the index (and only the session files changed since it was written) instead
    /// of every session file.
    public init(home: URL = DataHome.url, lazily: Bool = false) throws {
        folder = home.appendingPathComponent("sessions")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let files = (try FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey])).filter { $0.pathExtension == "json" }
        let indexed: [UUID: SessionSummary] = lazily ? Dictionary(((try? decoder.decode([SessionSummary].self, from: Data(contentsOf: indexFile))) ?? []).map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a }) : [:]
        var rebuilt = !lazily
        for file in files {
            let modified = (try? file.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate?.timeIntervalSince1970
            if lazily, let id = UUID(uuidString: file.deletingPathExtension().lastPathComponent), var entry = indexed[id],
               let saved = entry.saved, let modified, abs(saved - modified) < 0.001 {
                if Self.interrupts(entry.state), !elsewhere(id) { entry.state = "Interrupted" }
                order.append(entry)
                continue
            }
            guard let data = try? Data(contentsOf: file), let session = try? decoder.decode(Session.self, from: data) else {
                damaged.insert(file.lastPathComponent)
                continue
            }
            let adjusted = asShown(session)
            loaded[adjusted.id] = adjusted
            var entry = SessionSummary(session, saved: modified)
            entry.state = adjusted.state
            order.append(entry)
            rebuilt = true
        }
        order.sort { $0.updated > $1.updated }
        allLoaded = !lazily
        if lazily, indexed.count != order.count { rebuilt = true }
        if rebuilt { scheduleIndex() }
        // A change an older version set aside for a test run, and never put back, is put back as Mason starts.
        StoredSnapshots.putBackInterrupted(home: home, workspaces: order.map(\.workspace))
    }

    static func interrupts(_ state: String) -> Bool { state == "Running" || state == "Awaiting review" }

    /// A session that was running when it was last saved is shown as interrupted; nothing is replayed.
    static func adjusted(_ session: Session) -> Session {
        var session = session
        if interrupts(session.state) {
            session.state = "Interrupted"
            session.detail = "The previous run was interrupted. Check the changes before continuing; nothing has been replayed."
            for index in session.activities.indices where session.activities[index].state == .running { session.activities[index].state = .failed }
        }
        return session
    }

    /// The session as this program shows it: a run going on in another program is not an interrupted one.
    private func asShown(_ session: Session) -> Session { Self.interrupts(session.state) && elsewhere(session.id) ? session : Self.adjusted(session) }

    /// Reads every session not read yet (a lazily opened store, asked for all of them).
    private func loadAll() {
        lock.lock()
        if allLoaded { lock.unlock(); return }
        let missing = order.map(\.id).filter { loaded[$0] == nil }
        lock.unlock()
        for id in missing { _ = session(id) }
        lock.lock(); allLoaded = true; lock.unlock()
    }

    /// One session, read from its file the first time it is asked for.
    public func session(_ id: UUID) -> Session? {
        lock.lock()
        if let known = loaded[id] { lock.unlock(); return known }
        lock.unlock()
        guard let data = try? Data(contentsOf: folder.appendingPathComponent(id.uuidString + ".json")), let session = try? decoder.decode(Session.self, from: data) else {
            leaveOut(id)
            return nil
        }
        let adjusted = asShown(session)
        lock.lock(); defer { lock.unlock() }
        if let known = loaded[id] { return known }
        loaded[id] = adjusted
        return adjusted
    }

    /// A session that can't be read is listed no more, and its file is named when it is there.
    private func leaveOut(_ id: UUID) {
        let there = FileManager.default.fileExists(atPath: folder.appendingPathComponent(id.uuidString + ".json").path)
        lock.lock(); defer { lock.unlock() }
        if there { damaged.insert(id.uuidString + ".json") }
        if loaded[id] == nil { order.removeAll { $0.id == id } }
    }

    public func sessions(in workspace: String) -> [Session] { sessions.filter { $0.workspace == workspace } }
    /// The summaries of a folder's sessions, newest first, without reading their files.
    public func summaries(in workspace: String) -> [SessionSummary] { summaries.filter { $0.workspace == workspace } }

    public func create(workspace: String, permission: Permission = .reviewEdits) throws -> Session {
        var session = Session(workspace: workspace)
        session.permission = permission
        try save(session)
        return session
    }

    /// Records the session in memory and returns its save number.
    private func remember(_ copy: Session) -> Int {
        lock.lock(); defer { lock.unlock() }
        loaded[copy.id] = copy
        var entry = SessionSummary(copy)
        if let index = order.firstIndex(where: { $0.id == copy.id }) { entry.saved = order[index].saved; order[index] = entry } else { order.insert(entry, at: 0) }
        let generation = (generations[copy.id] ?? 0) + 1
        generations[copy.id] = generation
        return generation
    }
    private func isLatest(_ id: UUID, _ generation: Int) -> Bool { lock.lock(); defer { lock.unlock() }; return generations[id] == generation }

    /// Writes a session file and notes its modified time in the index entry. Runs on the writer.
    private func write(_ data: Data, for id: UUID) throws {
        let file = folder.appendingPathComponent(id.uuidString + ".json")
        do { try data.write(to: file, options: .atomic) }
        catch { writeFailures[id] = error; throw error }
        writeFailures[id] = nil
        let modified = ((try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date)?.timeIntervalSince1970
        lock.lock()
        if let index = order.firstIndex(where: { $0.id == id }) { order[index].saved = modified }
        damaged.remove(id.uuidString + ".json")
        lock.unlock()
        scheduleIndex()
    }

    /// Writes the index after the writes queued so far; several saves in a row write it once.
    private func scheduleIndex() {
        lock.lock()
        if indexPending { lock.unlock(); return }
        indexPending = true
        lock.unlock()
        writer.async { [weak self] in
            guard let self else { return }
            self.lock.lock(); let entries = self.order; self.indexPending = false; self.lock.unlock()
            if let data = try? self.encoder.encode(entries) { try? data.write(to: self.indexFile, options: .atomic) }
        }
    }

    // Accessed only on the serial writer. A successful retry clears only its own session.
    private var writeFailures: [UUID: Error] = [:]

    public func flush(_ id: UUID) throws {
        try writer.sync {
            if let error = writeFailures[id] { throw error }
        }
    }

    /// Saves now: the file is written before this returns, after any queued save of the same session.
    public func save(_ session: Session) throws {
        guard take(session.id) else { throw MasonError(SessionLock.elsewhereWords) }
        var copy = session
        copy.updated = Date()
        let data = try encoder.encode(copy)
        let generation = remember(copy)
        try writer.sync {
            guard isLatest(copy.id, generation) else { return }
            try write(data, for: copy.id)
        }
    }

    /// Saves soon: the session is current in memory at once and written by the store's writer, in order; when several
    /// saves of a session wait, only the newest is written. `flush()` waits for the writes.
    public func saveSoon(_ session: Session) {
        guard take(session.id) else {
            writer.async { [weak self] in self?.writeFailures[session.id] = MasonError(SessionLock.elsewhereWords) }
            return
        }
        var copy = running.ran(session)
        copy.updated = Date()
        let generation = remember(copy)
        let encoder = encoder
        writer.async { [weak self] in
            guard let self, self.isLatest(copy.id, generation) else { return }
            do { try self.write(encoder.encode(copy), for: copy.id) }
            catch { self.writeFailures[copy.id] = error }
        }
    }

    /// Waits until every save so far, and the index, is on disk.
    public func flush() {
        writer.sync {}
        writer.sync {}  // a session written just now queues the index behind the first wait
    }

    /// Reads one session again from its file, as another process (a background run) may have saved it since.
    /// Unlike opening the store, a session that is running is left as it is.
    @discardableResult
    public func reload(_ id: UUID) -> Session? { readAgain(id) { $0 } }

    private func readAgain(_ id: UUID, _ change: (Session) -> Session) -> Session? {
        flush()
        let file = folder.appendingPathComponent(id.uuidString + ".json")
        guard let data = try? Data(contentsOf: file), let session = (try? decoder.decode(Session.self, from: data)).map(change) else {
            leaveOut(id)
            return nil
        }
        let modified = ((try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date)?.timeIntervalSince1970
        lock.lock()
        loaded[id] = session
        damaged.remove(id.uuidString + ".json")
        let entry = SessionSummary(session, saved: modified)
        if let index = order.firstIndex(where: { $0.id == id }) { order[index] = entry } else { order.insert(entry, at: 0) }
        lock.unlock()
        scheduleIndex()
        return session
    }

    // MARK: one program at a time (docs/design/review-fixes.md §14)

    private func lockFile(_ id: UUID) -> URL { folder.appendingPathComponent(id.uuidString + ".lock") }

    /// Makes a session this program's to change: false while another program has it open. It stays so until `leave`, and
    /// at the latest until the program ends. Saving a session takes it too.
    public func take(_ id: UUID) -> Bool { SessionLock.take(lockFile(id)) }
    /// Whether this program has the session.
    public func has(_ id: UUID) -> Bool { SessionLock.has(lockFile(id)) }
    /// Whether another program has it.
    public func elsewhere(_ id: UUID) -> Bool { SessionLock.elsewhere(lockFile(id)) }

    /// Leaves every session but these to other programs, once what was saved is on disk. Returns the ones it left.
    @discardableResult
    public func leave(except keep: Set<UUID> = []) -> [UUID] {
        let leaving = SessionLock.held(in: folder).compactMap { UUID(uuidString: $0.deletingPathExtension().lastPathComponent) }.filter { !keep.contains($0) }
        guard !leaving.isEmpty else { return [] }
        flush()
        // A session that could not be written is newer here than its file, so nobody else may open it.
        let unwritten = writer.sync { Set(writeFailures.keys) }
        let left = leaving.filter { !unwritten.contains($0) }
        for id in left { SessionLock.release(lockFile(id)) }
        return left
    }

    /// Takes a session and reads it from disk again, as the program that had it before may have changed it. Throws while
    /// another program has it open; nil when it can't be read.
    public func open(_ id: UUID) throws -> Session? {
        let had = has(id)
        guard take(id) else { throw MasonError(SessionLock.elsewhereWords) }
        // No other program has it, so a run it says is going on ended with its program.
        let found = readAgain(id, Self.adjusted)
        if found == nil, !had { SessionLock.release(lockFile(id)) }
        return found
    }

    /// The newest session of a folder that no other program has open, opened: with `used` the last one with requests,
    /// otherwise one that waits for its first. `skipped` gets the titles of the newer ones that are open elsewhere.
    public func openNewest(in workspace: String, used: Bool, skipped: inout [String]) -> Session? {
        // A background run's session can be gone on with, but is never the start of something new.
        for item in summaries(in: workspace) where (item.turns > 0) == used && (used || item.background == nil) {
            guard take(item.id) else { skipped.append(item.title); continue }
            // The program that had it may have used it since the list was read.
            if let found = readAgain(item.id, Self.adjusted), found.turns.isEmpty != used { return found }
            SessionLock.release(lockFile(item.id))
        }
        return nil
    }

    public func delete(_ id: UUID) throws {
        guard !running.has(id) else { throw MasonError(RunEdits.stopFirst) }
        guard take(id) else { throw MasonError(SessionLock.elsewhereWords) }
        lock.lock()
        loaded[id] = nil
        order.removeAll { $0.id == id }
        generations[id] = (generations[id] ?? 0) + 1
        lock.unlock()
        flush()
        try? FileManager.default.removeItem(at: folder.appendingPathComponent(id.uuidString + ".json"))
        SessionLock.release(lockFile(id))
        scheduleIndex()
    }
}
