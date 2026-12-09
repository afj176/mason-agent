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

    public var label: String {
        switch self {
        case .readOnly: return "read-only"
        case .reviewEdits: return "review edits"
        case .workspaceEdits: return "workspace edits"
        case .auto: return "auto (sandboxed)"
        }
    }
}

public struct ToolCall: Codable, Equatable {
    public var id: String
    public var name: String
    /// JSON object text, exactly as the model produced it.
    public var arguments: String
    public init(id: String, name: String, arguments: String) { self.id = id; self.name = name; self.arguments = arguments }
}

public struct ChatMessage: Codable, Equatable {
    public var role: String
    public var content: String
    public var toolCalls: [ToolCall]?
    public var toolCallId: String?
    /// Pictures that go with a chat message, each as a data: address. The model receives them beside the text.
    public var images: [String]? = nil
    /// The model's thinking before this reply, kept for the conversation to show (Chat). Never sent to the model.
    public var reasoning: String? = nil
    public init(role: String, content: String, toolCalls: [ToolCall]? = nil, toolCallId: String? = nil) {
        self.role = role; self.content = content; self.toolCalls = toolCalls; self.toolCallId = toolCallId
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
    /// A picture Mason took for this call, such as the page a visual check looked at.
    public var screenshot: String? = nil
    /// For delegate_task: what the helper was given, what it did and what it reported.
    public var helper: HelperTrace? = nil
    /// For check_page: the labels of the controls its steps clicked, in order, so the result card can say what was tried.
    public var clicked: [String]? = nil

    /// How a tool is named on screen: "write_file" reads "write file".
    public static func label(_ tool: String) -> String { tool.replacingOccurrences(of: "_", with: " ") }
}

/// Set when Mason stopped a request because the model kept making the same call and getting the same result.
/// Cleared when the next request starts.
public struct RepeatStop: Codable, Equatable {
    /// The raw tool name, as the model called it.
    public var tool: String
    /// What the call was about, as its activity row shows it: a path, a command…
    public var subject: String
    /// How many times in a row the model asked for the call, the skipped one included.
    public var times: Int
    /// The display name of the model that repeated itself, or empty when it is not known.
    public var model: String
    public init(tool: String, subject: String, times: Int = 3, model: String) { self.tool = tool; self.subject = subject; self.times = times; self.model = model }

    public static let headline = "The model repeated itself"
    public static let result = "Not run: the model already made this exact call twice in a row and got the same result both times."
    /// Added to what the model sees after the second identical call came back the same, so the stop is no surprise.
    public static let warning = "\n\n[Mason: this is the same result as your previous identical call. Use it, try something different, or finish. Mason will not run this exact call a third time.]"
    /// Added (after a blank line) when a read came back the same as the same read earlier, with other calls in between and
    /// nothing changed since: a cycle of reads is a loop too, so a third is not run.
    public static let unchangedReadWarning = "[Mason: you already made this exact call earlier and nothing in the workspace has changed since, so this is the same result. Use what you have, make the change, or finish. Mason will not run this call a third time until something changes.]"
    public static let origin = "This came from the model, not Mason."
    public static let next = "Send another message to continue, or choose a larger model with /model."

    var speaker: String { model.trimmingCharacters(in: .whitespaces).isEmpty ? "The model" : model }
    var call: String { Activity.label(tool) + (subject.isEmpty ? "" : " " + subject.replacingOccurrences(of: "\n", with: " ")) }
    static func ending(kept: Bool) -> String { kept ? "Your work so far is kept." : "Nothing was changed." }

    /// The session's detail line.
    public func detail(kept: Bool) -> String {
        "\(speaker) kept repeating \(call) with the same result, so Mason stopped it. " + RepeatStop.ending(kept: kept)
    }
    /// The sentences the terminal and the app show under the outcome.
    public func explanation(kept: Bool) -> String {
        "\(speaker) asked for \(call) \(times) times in a row and got the same result each time. Mason skipped the last one and stopped here instead of looping. " + RepeatStop.ending(kept: kept)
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
    public static let codes = ["done", "unverified", "question", "model_loop", "model_stuck", "step_limit", "time_limit", "model_dropped", "blocked", "stopped", "model_unavailable", "failed"]

    /// The one table of endings: glyph, tone, headline and cause for a code, or nil for an unknown one (an older
    /// session), which then shows as its state did before.
    public static func style(_ code: String) -> Style? {
        switch code {
        case "done": return Style(glyph: "✓", tone: .success, headline: "Done", cause: "model finished")
        case "unverified": return Style(glyph: "◐", tone: .warning, headline: "Needs a look", cause: "checks")
        case "question": return Style(glyph: "?", tone: .accent, headline: "Needs your answer", cause: "model asked")
        case "model_loop": return Style(glyph: "↻", tone: .warning, headline: "Model looped", cause: "model")
        case "model_stuck": return Style(glyph: "⊘", tone: .warning, headline: "Model stuck", cause: "model")
        case "step_limit": return Style(glyph: "⏸", tone: .warning, headline: "Paused at the step limit", cause: "Mason limit")
        case "time_limit": return Style(glyph: "⏸", tone: .warning, headline: "Paused at the time limit", cause: "Mason limit")
        case "model_dropped": return Style(glyph: "⏸", tone: .warning, headline: "Paused: the model server dropped", cause: "model server")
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
        case "model_unavailable": return terminal ? "Start it again with /models, or choose another with /model." : "Start it again in Models, or choose another model."
        default: return nil
        }
    }
    /// The endings that get a card at the end of their request in the app.
    public static let carded: Set<String> = ["model_loop", "model_stuck", "step_limit", "time_limit", "model_dropped", "model_unavailable", "blocked"]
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
}

/// A message sent while a request was running. A steering message interrupts the request and is handled next;
/// a queued one waits until the request completes.
public struct FollowUp: Codable, Equatable, Identifiable {
    public var id = UUID()
    public var text: String
    public var steer: Bool
    public init(text: String, steer: Bool) { self.text = text; self.steer = steer }
}

/// What Mason itself found when it ran the project's `verify` workflow around a request that changed files.
/// The model does not write this; it is the result of the command.
public struct Verification: Codable, Equatable {
    public enum Verdict: String, Codable {
        case passed            ///< It passes after the changes (and passed, or could not be run, before).
        case fixed             ///< It failed before the request and passes after it.
        case regression        ///< It passed before the request and fails after it.
        case failingBefore     ///< It failed before the request and still fails.
        case failed            ///< It fails after the changes; there is no result from before to compare with.
        case notRun            ///< The workflow exists but Mason was not allowed to run it.
    }
    public var workflow: String
    public var command: String
    public var verdict: Verdict
    public var exitCode: Int32?
    public var baselineExitCode: Int32?
    /// The end of the output of the run after the changes, or why it was not run.
    public var output: String
    /// How many times the model was handed a regression to repair.
    public var repairs: Int

    public var summary: String {
        switch verdict {
        case .passed: return "\(workflow) passed"
        case .fixed: return "\(workflow) passes now; it failed before this request"
        case .regression: return "\(workflow) fails now; it passed before this request"
        case .failingBefore: return "\(workflow) fails, as it did before this request"
        case .failed: return "\(workflow) failed"
        case .notRun: return "\(workflow) was not run"
        }
    }
}

public struct Turn: Codable, Equatable, Identifiable {
    public var id = UUID()
    public var request: String
    public var answer: String = ""
    public var changes: [FileChange] = []
    public var undone = false
    public var firstActivity = 0
    /// Set when the project has a `verify` workflow and the request changed files.
    public var verification: Verification?
    /// Set in Auto when Mason worked out checks from the request and ran them itself.
    public var checks: DerivedReceipt?
    /// What Mason caught and set right during this request.
    public var caught: [Caught]?
    /// The before-and-after test proof for this request (docs/design/test-proof.md), when the project has tests.
    public var testProof: TestProofResult?
    /// When the request started and ended, for the "Worked 1m 12s" line; nil in sessions saved before they were kept.
    public var started: Date?
    public var finished: Date?
    /// Things for you to try that you said look right, by their sentence.
    public var confirmed: [String]?
    /// What the model said before its tool calls, each at the call it came before (docs/design/live-runs.md).
    public var notes: [TurnNote]?
    /// Messages the user sent to steer this request while it ran, shown under the request (agent-loop.md §7).
    public var steering: [String]?
    /// How long the model thought during this request, in seconds.
    public var thought: Double?
    /// The model's thinking during this request, trimmed (Reasoning.keep), shown open above the reply (Codex and Claude
    /// keep it in the conversation).
    public var reasoning: String?
    /// The verify result taken before the request's first change, kept so a request resumed with Continue compares
    /// against the project as it was when the request started, not halfway (nil in older sessions and before a change).
    public var verifyBaseline: VerifyBaseline?
    /// The stored snapshot that is the test proof's "before" for this request, kept for the same reason.
    public var proofStart: UUID?

    public init(request: String, firstActivity: Int = 0) { self.request = request; self.firstActivity = firstActivity }
}

/// The verify run before a request's first change. `exitCode` nil: the baseline was taken but could not run.
public struct VerifyBaseline: Codable, Equatable {
    public var exitCode: Int32?
    public var timedOut: Bool
    public var output: String

    public init(_ result: CommandResult?) {
        exitCode = result?.exitCode; timedOut = result?.timedOut ?? false; output = String((result?.output ?? "").suffix(4000))
    }
    /// The result to compare against, or nil when the baseline could not run.
    public var result: CommandResult? {
        exitCode.map { CommandResult(exitCode: $0, output: output, truncated: false, timedOut: timedOut) }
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
    /// Told to the model with the next request: what the user undid or redid outside the conversation.
    public var pendingNote: String?
    /// The custom agent whose instructions frame each request, if one is selected.
    public var agent: String?
    /// Messages a compaction replaced with a summary, oldest first.
    public var archived: [ChatMessage]?
    public var compactions: Int?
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
    /// Pictures to send with the next request, as file paths (`mason exec -i FILE`, the app's attach button).
    public var pendingImages: [String]?
    /// The window of another app the user attached, which Mason may read and, with approval, operate.
    public var desktop: DesktopWindow?
    /// A note the model suggested with suggest_note, until the user remembers or dismisses it.
    public var suggestedNote: NoteSuggestion?
    /// Set when the latest request ended because the model repeated one call; cleared when the next request starts.
    public var repeatStop: RepeatStop?
    /// How the latest request ended; nil while one runs and in sessions saved before endings existed.
    public var ending: RunEnding?
    /// The reasoning level sent with this session's requests (off, low, medium, high); nil leaves it to the server.
    public var reasoning: String?
    /// Whether a long conversation is summarized when the context fills up. Nil, as in sessions saved before the
    /// setting existed, is on.
    public var automaticCompaction: Bool?
    public var compactsAutomatically: Bool { automaticCompaction ?? true }
    /// Everything Mason caught and set right in this session, oldest first.
    public var caught: [Caught]?
    /// The before-and-after test proof for this request (docs/design/test-proof.md), when the project has tests.
    public var testProof: TestProofResult?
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
    private var order: [SessionSummary] = []
    private var loaded: [UUID: Session] = [:]
    private var allLoaded = false
    private let lock = NSLock()
    /// Each session's latest save; a queued write that is no longer the latest is skipped (newest wins).
    private var generations: [UUID: Int] = [:]
    private var indexPending = false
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
                if Self.interrupts(entry.state) { entry.state = "Interrupted" }
                order.append(entry)
                continue
            }
            guard let data = try? Data(contentsOf: file), let session = try? decoder.decode(Session.self, from: data) else { continue }
            let adjusted = Self.adjusted(session)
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
        // A test proof stopped while the original code was back is put back as Mason starts (docs/design/test-proof.md).
        TestProof.recoverAll(home: home, workspaces: order.map(\.workspace))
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
        guard let data = try? Data(contentsOf: folder.appendingPathComponent(id.uuidString + ".json")), let session = try? decoder.decode(Session.self, from: data) else { return nil }
        let adjusted = Self.adjusted(session)
        lock.lock(); defer { lock.unlock() }
        if let known = loaded[id] { return known }
        loaded[id] = adjusted
        return adjusted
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
        try data.write(to: file, options: .atomic)
        let modified = ((try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date)?.timeIntervalSince1970
        lock.lock()
        if let index = order.firstIndex(where: { $0.id == id }) { order[index].saved = modified }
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

    /// Saves now: the file is written before this returns, after any queued save of the same session.
    public func save(_ session: Session) throws {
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
        var copy = session
        copy.updated = Date()
        let generation = remember(copy)
        let encoder = encoder
        writer.async { [weak self] in
            guard let self, self.isLatest(copy.id, generation), let data = try? encoder.encode(copy) else { return }
            try? self.write(data, for: copy.id)
        }
    }

    /// Waits until every save so far, and the index, is on disk.
    public func flush() { writer.sync {} }

    /// Reads one session again from its file, as another process (a background run) may have saved it since.
    /// Unlike opening the store, a session that is running is left as it is.
    @discardableResult
    public func reload(_ id: UUID) -> Session? {
        flush()
        let file = folder.appendingPathComponent(id.uuidString + ".json")
        guard let data = try? Data(contentsOf: file), let session = try? decoder.decode(Session.self, from: data) else { return nil }
        let modified = ((try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date)?.timeIntervalSince1970
        lock.lock()
        loaded[id] = session
        let entry = SessionSummary(session, saved: modified)
        if let index = order.firstIndex(where: { $0.id == id }) { order[index] = entry } else { order.insert(entry, at: 0) }
        lock.unlock()
        scheduleIndex()
        return session
    }

    public func delete(_ id: UUID) throws {
        lock.lock()
        loaded[id] = nil
        order.removeAll { $0.id == id }
        generations[id] = (generations[id] ?? 0) + 1
        lock.unlock()
        flush()
        try? FileManager.default.removeItem(at: folder.appendingPathComponent(id.uuidString + ".json"))
        scheduleIndex()
    }
}
