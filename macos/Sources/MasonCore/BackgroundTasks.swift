import Foundation

/// A background run is one request run by a separate `mason` process that keeps going after the app or the terminal
/// that started it has closed. By default it works in its own Git worktree made from the project as it stands, on the
/// branch `mason/<slug>`, and the user applies the files they want when it is done. The worker is the only writer of
/// its own status; anyone else reads it, answers the approval it is waiting on, or asks it to stop, through files in
/// the run's folder. The same states and words as Windows and Linux.
public struct BackgroundTask: Codable, Equatable {
    public var id: String
    /// The project the run belongs to. It works here only when `runIn` is nil.
    public var workspace: String
    public var prompt: String
    public var endpoint: ModelEndpoint
    /// Auto: edits and sandboxed commands without asking. Kept for records written before `permission`.
    public var auto: Bool
    public var created: Date
    /// The worktree the run works in, its branch, and the commit it started from.
    public var runIn: String?
    public var branch: String?
    public var revision: String?
    public var permission: Permission?
    /// The schedule that started it, if one did.
    public var schedule: String?
    /// Said when the run could not have its own copy: "No git repository: …".
    public var warning: String?

    public init(id: String, workspace: String, prompt: String, endpoint: ModelEndpoint, auto: Bool, created: Date) {
        self.id = id; self.workspace = workspace; self.prompt = prompt; self.endpoint = endpoint; self.auto = auto; self.created = created
    }

    /// The folder the run works in.
    public var folder: String { runIn ?? workspace }
    /// Never Full access: a background run starts at Auto at most.
    public var mode: Permission { permission == .fullAccess ? .auto : permission ?? (auto ? .auto : .reviewEdits) }
    /// The request's first line, clipped: how lists name the run.
    public var name: String { HelperWords.firstLine(prompt, limit: 60) }
    /// The session's title and the notifications' subject: "Background: <request>".
    public var title: String { "Background: " + name }
}

public struct TaskApproval: Codable, Equatable {
    public var id: String
    public var tool: String
    public var title: String
    public var detail: String
    public var subject: String
    /// For a command: its shell and folder.
    public var place: String?
    /// The question, to show it as one that is asked here.
    public var request: ApprovalRequest { ApprovalRequest(tool: tool, title: title, detail: detail, subject: subject, place: place ?? "") }
}

public struct TaskStatus: Codable, Equatable {
    /// Starting, Running, Waiting for the GPU, Waiting for <model> to be free, Needs your OK, Done, Stopped, Failed.
    public var state: String
    public var detail: String
    public var pid: Int32
    public var started: Date
    public var session: String?
    public var approval: TaskApproval?
    /// Steps taken and what Mason caught, as the run goes.
    public var step: Int?
    public var caught: Int?
    /// At the end: files still changed and the ending code.
    public var filesChanged: Int?
    public var ending: String?
    public var active: Bool { ["Starting", "Running", BackgroundTasks.needsOK, "Waiting for approval"].contains(state) || state.hasPrefix("Waiting for ") }
}

/// What the user did with a finished run: the files they applied, and whether they discarded it.
public struct TaskOutcome: Codable, Equatable {
    public var applied: [String] = []
    public var discarded = false
    public init() {}
}

/// One file a background run changed in its worktree.
public struct BackgroundFile: Equatable {
    public let path: String
    public let added: Int
    public let removed: Int
    public let hunks: Int
}

public enum BackgroundTasks {
    public static let needsOK = "Needs your OK"
    public static let explainer = "Works in its own copy of the project (a worktree). You review and apply its changes when it's done."
    public static let noRepository = "No git repository: this run edits your project folder directly."
    public static let notGitQuestion = "This project is not a Git repository, so a background run cannot have its own copy."
    /// How long a run waits for its model to be running before it gives up.
    public static var modelWait: TimeInterval = 30 * 60

    public enum Isolation: Equatable { case worktree, sameFolder }

    static func folder(_ id: String, _ home: URL) -> URL { home.appendingPathComponent("background-tasks").appendingPathComponent(id) }
    static func checked(_ id: String) throws -> String {
        guard id.range(of: "^[a-f0-9]{8,32}$", options: .regularExpression) != nil else { throw MasonError("That is not a task id.") }
        return id
    }
    static var encoder: JSONEncoder { let made = JSONEncoder(); made.dateEncodingStrategy = .iso8601; made.outputFormatting = [.sortedKeys]; return made }
    static var decoder: JSONDecoder { let made = JSONDecoder(); made.dateDecodingStrategy = .iso8601; return made }
    static func read<T: Decodable>(_ type: T.Type, _ file: URL) -> T? {
        guard let data = try? Data(contentsOf: file), data.count <= 2 * 1024 * 1024 else { return nil }
        return try? decoder.decode(type, from: data)
    }
    static func write<T: Encodable>(_ value: T, _ file: URL) { try? encoder.encode(value).write(to: file, options: .atomic) }

    public static func task(_ id: String, home: URL = DataHome.url) throws -> BackgroundTask {
        guard let found = read(BackgroundTask.self, folder(try checked(id), home).appendingPathComponent("request.json")) else { throw MasonError("No background run \(id).") }
        return found
    }

    public static func outcome(_ id: String, home: URL = DataHome.url) -> TaskOutcome {
        read(TaskOutcome.self, folder(id, home).appendingPathComponent("outcome.json")) ?? TaskOutcome()
    }
    static func saveOutcome(_ outcome: TaskOutcome, _ id: String, home: URL) { write(outcome, folder(id, home).appendingPathComponent("outcome.json")) }

    // MARK: starting

    /// True when the project folder is the top of a Git repository, so a run can have its own worktree.
    public static func isRepository(_ workspace: Workspace) -> Bool {
        FileManager.default.fileExists(atPath: workspace.root.appendingPathComponent(".git").path)
    }

    /// Makes the project a Git repository with a first commit of everything in it, so background runs can have
    /// their own copies. Only when the user said yes.
    public static func initialise(_ workspace: Workspace) async throws {
        guard !isRepository(workspace) else { return }
        try await OwnGit(workspace.root).ask(["init", "-q"])
        let git = try await OwnGit(workspace.root)
        try await git.stage(try await git.open().files.map(\.path), use: .add)
        try await git.ask(["commit", "-q", "--allow-empty", "-m", "First commit, made by Mason for background runs"], options: Experiments.ownIdentity)
    }

    /// A short branch name from the request: "fix-the-login-form-1a2b".
    public static func slug(_ prompt: String, id: String) -> String {
        let words = prompt.lowercased().split { !$0.isLetter && !$0.isNumber }.map { String($0.unicodeScalars.filter { $0.isASCII }) }.filter { !$0.isEmpty }
        var slug = ""
        for word in words.prefix(5) {
            if slug.count + word.count + 1 > 28 { break }
            slug += (slug.isEmpty ? "" : "-") + word
        }
        return (slug.isEmpty ? "run" : slug) + "-" + String(id.prefix(4))
    }

    /// Records a run and, with `.worktree`, makes its worktree from the project as it stands. Does not start it.
    public static func create(workspace: Workspace, prompt: String, endpoint: ModelEndpoint, permission: Permission, isolation: Isolation,
                              schedule: String? = nil, home: URL = DataHome.url) async throws -> BackgroundTask {
        let prompt = prompt.trimmingCharacters(in: .whitespacesAndNewlines)
        // Background runs and schedules never start at Full access (docs/design/access.md): Auto at most.
        let permission = permission == .fullAccess ? .auto : permission
        guard (1...16_000).contains(prompt.count) else { throw MasonError("Describe the request in 1–16,000 characters.") }
        _ = try ModelEndpoint.validated(endpoint.url)
        if isolation == .worktree, !isRepository(workspace) { throw MasonError(notGitQuestion) }
        let id = String(UUID().uuidString.lowercased().replacingOccurrences(of: "-", with: "").prefix(12))
        let place = folder(id, home)
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        var task = BackgroundTask(id: id, workspace: realPath(workspace.root.path), prompt: prompt, endpoint: endpoint, auto: permission == .auto, created: Date())
        task.permission = permission
        task.schedule = schedule
        if isolation == .worktree {
            let branch = "mason/" + slug(prompt, id: id)
            let revision = try await Experiments.capture(workspace, message: "Mason background run starting state")
            task.runIn = try await Experiments.createWorktree(workspace, destination: place.appendingPathComponent("worktree").path, branch: branch, revision: revision, locked: true)
            task.branch = branch
            task.revision = revision
        } else if permission != .readOnly {
            task.warning = noRepository
        }
        write(task, place.appendingPathComponent("request.json"))
        write(TaskStatus(state: "Starting", detail: "", pid: 0, started: Date()), place.appendingPathComponent("status.json"))
        return task
    }

    /// Starts the worker, `program task-run --id ID`, detached from this process.
    public static func launch(program: String, _ task: BackgroundTask, home: URL = DataHome.url) throws {
        guard FileManager.default.isExecutableFile(atPath: program) else { throw MasonError("The mason program that would run it was not found at \(program).") }
        let place = folder(task.id, home)
        // The shell starts the worker and leaves at once; the worker then takes its own session, so closing this
        // terminal or app does not reach it.
        let launcher = Process()
        launcher.executableURL = URL(fileURLWithPath: "/bin/sh")
        launcher.arguments = ["-c", "\"$0\" task-run --id \"$1\" --task-home \"$2\" </dev/null >>\"$3\" 2>&1 &", program, task.id, home.path, place.appendingPathComponent("worker.log").path]
        launcher.environment = LoginPath.shared.environment
        launcher.standardInput = FileHandle.nullDevice; launcher.standardOutput = FileHandle.nullDevice; launcher.standardError = FileHandle.nullDevice
        do { try launcher.run() } catch { throw MasonError("The background run could not start: \(error.localizedDescription)") }
    }

    /// Records a run, makes its worktree and starts its worker. `launch` replaces starting a process in tests.
    public static func start(program: String, workspace: Workspace, prompt: String, endpoint: ModelEndpoint, permission: Permission, isolation: Isolation,
                             schedule: String? = nil, home: URL = DataHome.url, launch starter: ((BackgroundTask) throws -> Void)? = nil) async throws -> BackgroundTask {
        let task = try await create(workspace: workspace, prompt: prompt, endpoint: endpoint, permission: permission, isolation: isolation, schedule: schedule, home: home)
        if let starter { try starter(task) } else { try launch(program: program, task, home: home) }
        return task
    }

    /// What starting a run says.
    public static func startedWords(_ task: BackgroundTask) -> String {
        "Started in the background: \(task.name)\n"
            + (task.branch.map { "Works in its own copy of the project (a worktree) on \($0). You review and apply its changes when it's done." } ?? (task.warning ?? "It works in this project folder."))
    }

    /// A finished run's line in /task show and open: the model's final answer, with the run's state beside it when
    /// it did not end Done; the state alone only when there is no answer (agent-loop.md §11).
    public static func finishedLine(_ data: [String: Any]) -> String {
        let state = data["state"] as? String ?? ""
        let answer = (data["answer"] as? String).map { String($0.prefix(1200)) } ?? ""
        if answer.isEmpty { return "finished: " + state }
        return state.isEmpty || state == "Done" ? answer : "[" + state + "] " + answer
    }

    // MARK: reading and answering

    /// A run's state. A worker that has gone without finishing is reported as such.
    public static func status(_ id: String, home: URL = DataHome.url) throws -> TaskStatus {
        guard var found = read(TaskStatus.self, folder(try checked(id), home).appendingPathComponent("status.json")) else { throw MasonError("No background run \(id).") }
        if found.active, found.state != "Starting", found.pid > 0, kill(found.pid, 0) != 0, errno == ESRCH {
            found.state = "Stopped"; found.detail = "The worker is no longer running and did not finish."; found.approval = nil
        } else if found.state == "Starting", Date().timeIntervalSince(found.started) > 30 {
            found.state = "Failed"; found.detail = "The worker did not start. See worker.log in the run's folder."
        }
        return found
    }

    /// Every run, newest first; only one project's when `workspace` is given.
    public static func all(workspace: Workspace? = nil, home: URL = DataHome.url) -> [(task: BackgroundTask, status: TaskStatus)] {
        let root = workspace.map { realPath($0.root.path) }
        let ids = (try? FileManager.default.contentsOfDirectory(atPath: home.appendingPathComponent("background-tasks").path)) ?? []
        var found: [(task: BackgroundTask, status: TaskStatus)] = []
        for id in ids {
            guard let task = read(BackgroundTask.self, folder(id, home).appendingPathComponent("request.json")), root == nil || task.workspace == root, let state = try? status(id, home: home) else { continue }
            found.append((task, state))
        }
        return found.sorted { $0.task.created > $1.task.created }
    }

    /// The end of what the run has done so far, one JSON object per line.
    public static func tail(_ id: String, lines: Int = 40, home: URL = DataHome.url) throws -> [String] {
        let text = (try? String(contentsOf: folder(try checked(id), home).appendingPathComponent("events.jsonl"), encoding: .utf8)) ?? ""
        return Array(text.split(separator: "\n").suffix(lines).map(String.init))
    }

    /// Answers the approval the run is waiting on. `request` must be that approval's id, so an answer meant for an
    /// earlier question cannot allow a later one.
    public static func decide(_ id: String, request: String, allow: Bool, home: URL = DataHome.url) throws {
        let found = try status(id, home: home)
        guard [needsOK, "Waiting for approval"].contains(found.state), let approval = found.approval else { throw MasonError("That run is not waiting for your OK.") }
        guard approval.id == request else { throw MasonError("That run is now waiting on something else (\(approval.id)). Look at it again.") }
        write(["request": request, "decision": allow ? "allow" : "deny"], folder(id, home).appendingPathComponent("decision.json"))
    }

    public static func cancel(_ id: String, home: URL = DataHome.url) throws {
        _ = try status(id, home: home)
        _ = FileManager.default.createFile(atPath: folder(id, home).appendingPathComponent("cancel").path, contents: nil)
    }

    // MARK: the words every list uses

    /// The state as its pill says it.
    public static func pill(_ status: TaskStatus) -> String {
        switch status.state {
        case "Waiting for approval": return needsOK
        case "Completed": return "Done"
        case "Cancelled": return "Stopped"
        default: return status.state
        }
    }

    /// The line under a run's name: "step 4 · Mason caught 1", what it wants to do, how it ended.
    public static func stateLine(_ task: BackgroundTask, _ status: TaskStatus, outcome: TaskOutcome = TaskOutcome()) -> String {
        var parts: [String] = []
        let caught: String? = (status.caught ?? 0) > 0 ? "Mason caught \(status.caught ?? 0)" : nil
        switch pill(status) {
        case "Running", "Starting":
            parts.append("step \(status.step ?? 0)")
            if let caught { parts.append(caught) }
        case needsOK:
            parts.append("wants to: " + (status.approval.map { Visible.line($0.title) } ?? "continue"))
        case "Done":
            let files = status.filesChanged ?? 0
            parts.append("\(files) file\(files == 1 ? "" : "s") changed")
            if let caught { parts.append(caught) }
        default:
            if status.state.hasPrefix("Waiting for "), (status.step ?? 0) > 0 { parts.append("step \(status.step ?? 0)") }
            if !status.detail.isEmpty { parts.append(status.detail) }
        }
        if outcome.discarded { parts.append("discarded") }
        else if !outcome.applied.isEmpty { parts.append("applied \(outcome.applied.count) file\(outcome.applied.count == 1 ? "" : "s")") }
        parts.append(workplace(task))
        return parts.joined(separator: " · ")
    }

    /// Where a run works: "in worktree mason/fix-the-form".
    public static func workplace(_ task: BackgroundTask) -> String { task.branch.map { "in worktree " + $0 } ?? "in the project folder" }

    /// One numbered row of `/bg`: "1  Running  Fix the login form" and its state line below.
    public static func listRow(_ number: Int, _ task: BackgroundTask, _ status: TaskStatus, outcome: TaskOutcome = TaskOutcome()) -> String {
        "\(number)  \(pill(status))  ·  \(task.name)\n     " + stateLine(task, status, outcome: outcome)
    }

    /// What a notification says when a run becomes Done or starts waiting for an OK; nil otherwise.
    public static func notification(_ task: BackgroundTask, _ status: TaskStatus) -> (title: String, body: String)? {
        switch pill(status) {
        case "Done": return ("\(task.title) is done", stateLine(task, status))
        case needsOK: return ("\(task.title) needs your OK", status.approval.map { Visible.line($0.title) } ?? "It is waiting for your answer.")
        default: return nil
        }
    }

    /// The first line of the Done card: "In worktree mason/fix-1a2b · Mason caught 2".
    public static func doneHeader(_ task: BackgroundTask, _ status: TaskStatus) -> String {
        [task.branch.map { "In worktree " + $0 } ?? "In the project folder", "Mason caught \(status.caught ?? 0)"].joined(separator: " · ")
    }

    // MARK: the worker

    /// Waits until the run's model answers. It never starts or stops a model: when the server lists another model,
    /// it uses that one only if it is the same file. `list` replaces asking the server in tests.
    static func waitForModel(_ endpoint: ModelEndpoint, home: URL, list: (String) async -> [String]?, waiting: (String) -> Void) async throws -> ModelEndpoint {
        let deadline = Date().addingTimeInterval(modelWait)
        let wanted = ModelKeys.file(for: endpoint, home: home)
        var told = false
        while true {
            if let listed = await list(endpoint.url) {
                if listed.contains(endpoint.model) { return endpoint }
                if let wanted, let same = listed.first(where: { ModelKeys.file(for: ModelEndpoint(url: endpoint.url, model: $0, key: endpoint.key), home: home) == wanted }) {
                    return ModelEndpoint(url: endpoint.url, model: same, key: endpoint.key)
                }
            }
            guard Date() < deadline else { throw MasonError("\(endpoint.model) was not running at \(endpoint.url), so the run did not start. Start it, then run this again.") }
            if !told { told = true; waiting("Waiting for \(endpoint.model) to be free") }
            try await Task.sleep(nanoseconds: 3_000_000_000)
        }
    }

    /// Runs the request to its end. This is what `mason task-run` does. `model` replaces the endpoint in tests.
    public static func work(_ id: String, home: URL = DataHome.url, model: ChatModel? = nil) async -> Int32 {
        guard let id = try? checked(id), let task = read(BackgroundTask.self, folder(id, home).appendingPathComponent("request.json")) else { return 1 }
        let place = folder(id, home)
        var first = TaskStatus(state: "Running", detail: "", pid: getpid(), started: Date())
        first.step = 0; first.caught = 0
        let record = StatusRecord(first, place.appendingPathComponent("status.json"))
        let events = place.appendingPathComponent("events.jsonl")
        func log(_ type: String, _ data: [String: Any]) {
            guard let line = try? JSONSerialization.data(withJSONObject: ["type": type, "data": data, "at": ISO8601DateFormatter().string(from: Date())], options: [.sortedKeys, .withoutEscapingSlashes]) else { return }
            if let handle = try? FileHandle(forWritingTo: events) { _ = try? handle.seekToEnd(); try? handle.write(contentsOf: line + Data("\n".utf8)); try? handle.close() }
            else { try? (line + Data("\n".utf8)).write(to: events) }
        }
        let cancelFile = place.appendingPathComponent("cancel").path
        let main = Task { () -> Int32 in
            do {
                let chosen: ChatModel
                if let model { chosen = model } else {
                    // Every model call of this process waits its turn behind the foreground.
                    GpuLock.priority = .background
                    GpuLock.onWait = { waiting in record.change { $0.state = waiting ? GpuLock.waitingWords : "Running" } }
                    let endpoint = try await waitForModel(task.endpoint, home: home, list: { await OpenAIClient.models(at: $0, key: task.endpoint.key) },
                                                          waiting: { words in record.change { $0.state = words } })
                    record.change { $0.state = "Running" }
                    chosen = try OpenAIClient(endpoint)
                }
                let workspace = try Workspace(path: task.folder)
                let store = try SessionStore(home: home)
                var session = try store.create(workspace: workspace.root.path, permission: task.mode)
                session.askOnly = task.mode == .readOnly
                session.title = task.title
                session.background = task.id
                session.project = task.workspace
                try store.save(session)
                record.change { $0.session = session.id.uuidString }
                log("task.started", ["session": session.id.uuidString, "workspace": task.folder, "mode": task.mode.rawValue, "branch": task.branch ?? ""])
                let questions = QuestionLine(session: session.id)
                let agent = Agent(store: store, model: chosen, approve: questions.approve, emit: { change in
                    switch change {
                    case .activityFinished(let activity):
                        record.change { $0.step = ($0.step ?? 0) + 1 }
                        log("tool.result", ["tool": activity.tool, "subject": activity.subject, "state": "\(activity.state)", "result": String(activity.result.prefix(2000))])
                    case .caught(let entry):
                        record.change { $0.caught = ($0.caught ?? 0) + 1 }
                        log("caught", ["kind": entry.kind, "detail": entry.detail])
                    default: break
                    }
                })
                // Nobody watches a background or scheduled run: a question gets Asks.nobodyToAsk (agent-loop.md §12).
                agent.unattended = true
                let asking = Task { await ask(questions, record: record, place: place, log: log) }
                await agent.run(&session, request: task.prompt)
                // The record is the run's own again before its last state goes in.
                questions.close(); asking.cancel()
                await asking.value
                let stopped = FileManager.default.fileExists(atPath: cancelFile)
                let state = stopped ? "Stopped" : session.state == "Completed" ? "Done" : session.state == "Failed" ? "Failed" : "Stopped"
                let ending = stopped ? "stopped" : session.ending?.code
                let words = ending.flatMap(RunEnding.style).map(\.headline) ?? ""
                let detail = state == "Done" ? "" : [words, session.detail].filter { !$0.isEmpty }.joined(separator: ": ")
                record.change {
                    $0.state = state; $0.detail = detail; $0.approval = nil; $0.ending = ending
                    $0.filesChanged = session.ending?.kept ?? 0
                }
                log("task.finished", ["state": state, "detail": detail, "answer": session.turns.last?.answer ?? ""])
                return state == "Done" ? 0 : 2
            } catch {
                // Stopped while it waited for its model or the GPU: the user's stop, not a failure.
                if error is CancellationError || FileManager.default.fileExists(atPath: cancelFile) {
                    let words = RunEnding.style("stopped")?.headline ?? "Stopped by you"
                    record.change { $0.state = "Stopped"; $0.detail = words; $0.approval = nil; $0.ending = "stopped" }
                    log("task.finished", ["state": "Stopped", "detail": words])
                    return 2
                }
                let message = (error as? MasonError)?.description ?? error.localizedDescription
                record.change { $0.state = "Failed"; $0.detail = message; $0.approval = nil; $0.ending = "failed" }
                log("task.finished", ["state": "Failed", "detail": message])
                return 1
            }
        }
        let watcher = Task {
            while !Task.isCancelled {
                if FileManager.default.fileExists(atPath: cancelFile) { main.cancel(); return }
                try? await Task.sleep(nanoseconds: 300_000_000)
            }
        }
        let code = await main.value
        watcher.cancel()
        return code
    }

    /// Puts a run's questions in its record one after another, and gives each the answer the user writes there. The
    /// record holds one question, and more can come at once: a command's connection asks while the run does
    /// (docs/design/review-fixes.md §16).
    static func ask(_ questions: QuestionLine, record: StatusRecord, place: URL, log: (String, [String: Any]) -> Void) async {
        let cancelFile = place.appendingPathComponent("cancel").path, decisionFile = place.appendingPathComponent("decision.json")
        while !Task.isCancelled {
            guard let question = questions.current else { try? await Task.sleep(nanoseconds: 50_000_000); continue }
            guard case .approval(let request) = question.kind else { questions.resolve(question.id, .no); continue }
            let left = request.detail.count - 4000
            let approval = TaskApproval(id: String(UUID().uuidString.lowercased().prefix(8)), tool: request.tool, title: request.title, detail: String(request.detail.prefix(4000)) + (left > 0 ? "\n… \(left) more characters" : ""), subject: request.subject, place: request.place.isEmpty ? nil : request.place)
            record.change { $0.state = needsOK; $0.approval = approval }
            log("approval.required", ["id": approval.id, "tool": approval.tool, "title": approval.title, "subject": approval.subject])
            var allowed = false
            while questions.current?.id == question.id, !Task.isCancelled, !FileManager.default.fileExists(atPath: cancelFile) {
                if let answer = read([String: String].self, decisionFile) {
                    try? FileManager.default.removeItem(at: decisionFile)
                    if answer["request"] == approval.id { allowed = answer["decision"] == "allow"; break }
                }
                try? await Task.sleep(nanoseconds: 200_000_000)
            }
            record.change { $0.state = "Running"; $0.approval = nil }
            log("approval.decided", ["id": approval.id, "allowed": allowed])
            questions.resolve(question.id, allowed ? .yes : .no)
        }
    }

    /// The worker's own record, changed and written under a lock because approvals and tool results arrive on different tasks.
    final class StatusRecord: @unchecked Sendable {
        private let lock = NSLock()
        private var value: TaskStatus
        private let file: URL
        init(_ value: TaskStatus, _ file: URL) { self.value = value; self.file = file; BackgroundTasks.write(value, file) }
        func change(_ body: (inout TaskStatus) -> Void) { lock.lock(); body(&value); BackgroundTasks.write(value, file); lock.unlock() }
    }

    /// The worker leaves the terminal or app that started it: its own session, and no hang-up when that one closes.
    public static func detach() {
        _ = setsid()
        signal(SIGHUP, SIG_IGN)
    }

    // MARK: when it is done: what changed, apply, discard

    static func experiment(_ task: BackgroundTask) throws -> Experiment {
        guard let path = task.runIn, let branch = task.branch, let revision = task.revision else {
            throw MasonError("This run worked in the project folder itself, so its changes are already there.")
        }
        return Experiment(name: branch, parent: task.workspace, path: path, branch: branch, revision: revision, created: task.created)
    }

    /// The files the run changed in its worktree, each with lines added and removed and how many hunks.
    public static func changes(_ task: BackgroundTask) async throws -> [BackgroundFile] {
        let fork = try experiment(task)
        guard FileManager.default.fileExists(atPath: fork.path) else { throw MasonError("The worktree is gone, so there is nothing to apply.") }
        var files: [BackgroundFile] = []
        let now = try await Experiments.changedNow(fork)
        for path in now.paths {
            let diff = try await Experiments.fileDiff(fork, now, path: path), counts = PatchPlaces.counts(diff)
            // A new, deleted or binary file is one piece, as an experiment's hunks are.
            files.append(BackgroundFile(path: path, added: counts.added, removed: counts.removed, hunks: PatchPlaces.isOnePiece(diff) ? 1 : counts.hunks))
        }
        return files
    }

    /// Copies the chosen files' changes (every one when `paths` is nil) from the worktree into the project. A file
    /// that changed in the project since does not fit, is left alone and is reported.
    public static func apply(_ task: BackgroundTask, paths: [String]? = nil, home: URL = DataHome.url) async throws -> (applied: [String], refused: [String]) {
        guard !(try status(task.id, home: home)).active else { throw MasonError("This run is still working. Wait until it is done, or stop it.") }
        let fork = try experiment(task)
        let now = try await Experiments.changedNow(fork), parent = try await OwnGit(Workspace(path: fork.parent).root)
        let chosen = paths ?? now.paths, known = Set(now.paths), gone = Set(now.files.filter { $0.ended == nil }.map(\.path))
        var reasons: [String: String] = [:]
        // What is gone makes room first: for a file in a folder's place, and for a name that changed only its letter case.
        for path in chosen.filter({ gone.contains($0) }) + chosen.filter({ !gone.contains($0) }) {
            guard known.contains(path) else { reasons[path] = path + ": not changed by this run"; continue }
            do { try await Experiments.applyFile(fork, path: path, now: now, to: parent) }
            catch { reasons[path] = (error as? MasonError)?.description ?? path }
        }
        let applied = chosen.filter { reasons[$0] == nil }, refused = chosen.compactMap { reasons[$0] }
        var outcome = outcome(task.id, home: home)
        outcome.applied = Array(Set(outcome.applied + applied)).sorted()
        saveOutcome(outcome, task.id, home: home)
        return (applied, refused)
    }

    /// Removes the run's worktree and its branch. Its record stays, marked discarded.
    public static func discard(_ task: BackgroundTask, home: URL = DataHome.url) async throws {
        guard !(try status(task.id, home: home)).active else { throw MasonError("This run is still working. Stop it first.") }
        let fork = try experiment(task)
        // Only a worktree Mason made for this run, inside its own folder, is ever removed.
        guard fork.path.hasPrefix(realPath(folder(task.id, home).path) + "/") || fork.path.hasPrefix(folder(task.id, home).path + "/") else {
            throw MasonError("The worktree is not where Mason made it, so it was left alone.")
        }
        let git = try await OwnGit(Workspace(path: task.workspace).root)
        // A locked one takes both.
        let remove = ["worktree", "remove", "--force", "--force", fork.path]
        if FileManager.default.fileExists(atPath: fork.path) { try await git.ask(remove) } else { _ = try? await git.ask(remove) }
        _ = try? await git.ask(["branch", "-D", fork.branch])
        var outcome = outcome(task.id, home: home)
        outcome.discarded = true
        saveOutcome(outcome, task.id, home: home)
    }

    // MARK: the /bg command, shared by the command line and the app

    public static let usage = """
        /bg REQUEST            Run a request in the background, in its own copy of the project (a worktree)
        /bg here REQUEST       Run it in this project folder instead
        /bg init REQUEST       Make this folder a Git repository first, then run it in its own copy
        /bg                    The background runs of this project, newest first, numbered
        /bg allow N · deny N   Answer what run N is waiting on; /bg allow 1 2 answers both
        /bg open N             What run N has done; its session is in /resume and the app's session list
        /bg apply N [all|1 3]  The files run N changed; apply all of them or the ones you choose
        /bg discard N [yes]    Remove run N's worktree and branch, and their changes
        /bg stop N             Stop run N
        """

    /// The file list `/bg apply N` shows before applying.
    public static func fileList(_ files: [BackgroundFile]) -> String {
        files.enumerated().map { index, file in
            "\(index + 1)  \(file.path)  +\(file.added) −\(file.removed)  ·  \(file.hunks) hunk\(file.hunks == 1 ? "" : "s")"
        }.joined(separator: "\n")
    }

    /// Carries out `/bg …` and returns what to say. `launch` replaces starting a worker process in tests.
    public static func command(_ rest: String, workspace: Workspace, endpoint: ModelEndpoint?, permission: Permission, program: String,
                               home: URL = DataHome.url, launch: ((BackgroundTask) throws -> Void)? = nil) async throws -> String {
        let runs = all(workspace: workspace, home: home)
        let command = try BackgroundCommand.read(rest, of: runs.count)
        return try await carryOut(command, on: runs, workspace: workspace, endpoint: endpoint, permission: permission, program: program, home: home, launch: launch)
    }

    /// The same for a command that has been read. Its numbers mean `runs`, the list it was read with: a run that starts
    /// while the user is asked something moves the others down.
    public static func carryOut(_ command: BackgroundCommand, on runs: [(task: BackgroundTask, status: TaskStatus)], workspace: Workspace, endpoint: ModelEndpoint?,
                                permission: Permission, program: String, home: URL = DataHome.url, launch: ((BackgroundTask) throws -> Void)? = nil) async throws -> String {
        typealias Run = (number: Int, task: BackgroundTask, status: TaskStatus)
        let several = command.runs.count > 1
        /// Run N of the list, as it is now.
        func numbered(_ number: Int) throws -> Run {
            guard number >= 1, number <= runs.count else { throw MasonError("Choose a run from 1 to \(runs.count). /bg lists them.") }
            let run = runs[number - 1]
            return (number, run.task, (try? status(run.task.id, home: home)) ?? run.status)
        }
        /// Does one thing to each run the command names: what to say about them, and the ones it was done to. What can't be
        /// done to one is said and the others go on; when it can't be done to any, that is an error.
        func each(_ act: (Run) async throws -> String) async throws -> (said: String, done: [Int]) {
            var said: [String] = [], done: [Int] = []
            for number in command.runs {
                do { said.append(try await act(try numbered(number))); done.append(number) } catch {
                    let words = (error as? MasonError)?.description ?? error.localizedDescription
                    said.append(several && !words.hasPrefix("Run \(number) ") ? "Run \(number): " + words : words)
                }
            }
            guard !done.isEmpty else { throw MasonError(said.joined(separator: "\n")) }
            return (said.joined(separator: "\n"), done)
        }
        func begin(_ request: String, _ isolation: Isolation) async throws -> String {
            guard let endpoint else { throw MasonError("Choose a model first; a background run uses the one this session uses.") }
            let task = try await start(program: program, workspace: workspace, prompt: request, endpoint: endpoint, permission: permission, isolation: isolation, home: home, launch: launch)
            return startedWords(task) + "\n/bg lists background runs."
        }
        switch command.verb {
        case .list:
            if runs.isEmpty { return "No background runs in this project. /bg REQUEST starts one. " + explainer }
            return runs.prefix(20).enumerated().map { listRow($0.offset + 1, $0.element.task, $0.element.status, outcome: outcome($0.element.task.id, home: home)) }.joined(separator: "\n")
        case .help: return usage
        case .allow, .deny:
            let allow = command.verb == .allow
            return try await each { run in
                // It may have been answered in the app, or have ended, since it was read.
                guard let approval = run.status.approval, (try? decide(run.task.id, request: approval.id, allow: allow, home: home)) != nil else {
                    throw MasonError("Run \(run.number) is not waiting for an OK.")
                }
                return (several ? "Run \(run.number) · " : "") + (allow ? "Allowed: " : "Denied: ") + Visible.line(approval.title)
            }.said
        case .stop:
            return try await each { run in
                guard run.status.active else { throw MasonError("Run \(run.number) is not running.") }
                try cancel(run.task.id, home: home)
                return "Asked run \(run.number) to stop."
            }.said
        case .open:
            let run = try numbered(command.runs.first ?? 0)
            var lines = [listRow(run.number, run.task, run.status, outcome: outcome(run.task.id, home: home))]
            if let approval = run.status.approval { lines += [approval.place, approval.detail].compactMap { $0 }.filter { !$0.isEmpty } }
            for line in try tail(run.task.id, lines: 16, home: home) {
                guard let object = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any], let type = object["type"] as? String, let data = object["data"] as? [String: Any] else { continue }
                switch type {
                case "tool.result": lines.append("  \(data["tool"] as? String ?? "") \(data["subject"] as? String ?? "")  →  \(data["state"] as? String ?? "")")
                case "caught": lines.append("  ◈ " + CaughtKinds.label(data["kind"] as? String ?? ""))
                case "task.finished": lines.append("  " + finishedLine(data))
                default: break
                }
            }
            if run.status.session != nil { lines.append("Its session is \"\(run.task.title)\": /resume lists it, and the app shows it in the session list.") }
            return lines.joined(separator: "\n")
        case .apply:
            let run = try numbered(command.runs.first ?? 0)
            guard pill(run.status) == "Done" || !run.status.active else { throw MasonError("Run \(run.number) is still working. Wait until it is done.") }
            let files = try await changes(run.task)
            guard !files.isEmpty else { return "Run \(run.number) changed no files." }
            let choice = command.files
            if choice.isEmpty {
                return "Run \(run.number) changed \(files.count) file\(files.count == 1 ? "" : "s") in worktree \(run.task.branch ?? ""):\n" + fileList(files)
                    + "\nApply all with /bg apply \(run.number) all, or some with /bg apply \(run.number) 1 3."
            }
            var chosen: [String] = []
            if choice == ["all"] { chosen = files.map(\.path) } else {
                for word in choice {
                    guard let index = Int(word), index >= 1, index <= files.count else { throw MasonError("Choose files by their numbers, 1 to \(files.count), or all.") }
                    if !chosen.contains(files[index - 1].path) { chosen.append(files[index - 1].path) }
                }
            }
            let result = try await apply(run.task, paths: chosen, home: home)
            return (result.applied.isEmpty ? "Applied nothing." : "Applied \(result.applied.count) file\(result.applied.count == 1 ? "" : "s") to this project: " + result.applied.joined(separator: ", ") + ".")
                + (result.refused.isEmpty ? "" : "\nNot applied: " + result.refused.joined(separator: "; "))
        case .discard:
            let (said, done) = try await each { run in
                guard let branch = run.task.branch else { throw MasonError("Run \(run.number) worked in the project folder itself; there is no worktree to discard.") }
                guard !run.status.active else { throw MasonError("Run \(run.number) is still working. Stop it first with /bg stop \(run.number).") }
                guard command.confirmed else { return "This removes the worktree of run \(run.number) and the branch \(branch), with every change in them." }
                try await discard(run.task, home: home)
                return "Discarded run \(run.number): removed its worktree and the branch \(branch)."
            }
            if command.confirmed { return said }
            let numbers = done.map { String($0) }.joined(separator: " ")
            return said + (several ? "\n" : " ") + "Type /bg discard \(numbers) yes to do it."
        case .here: return try await begin(command.request, .sameFolder)
        case .initialise:
            try await initialise(workspace)
            return "Made this folder a Git repository with a first commit of everything in it.\n" + (try await begin(command.request, .worktree))
        case .start:
            guard !command.doubtful else { throw MasonError(command.unknown + " " + BackgroundCommand.notStarted) }
            guard isRepository(workspace) else {
                throw MasonError(notGitQuestion + " /bg init REQUEST makes it one (git init and a first commit of everything here) and starts the run; /bg here REQUEST runs in this folder and edits your project directly.")
            }
            return try await begin(command.request, .worktree)
        }
    }

    // MARK: /task, kept for scripts and habits; the same runs as /bg

    public static let taskUsage = """
        /task                     This project's background runs (the same as /bg)
        /task start REQUEST       Run a request in the background, in its own worktree when the project is a Git repository
        /task show ID             What a run has done, and what it is waiting on
        /task allow ID            Allow what the run is waiting on (deny: /task deny ID)
        /task cancel ID           Stop a run
        """

    public static func taskCommand(_ rest: String, workspace: Workspace, endpoint: ModelEndpoint?, permission: Permission, program: String, home: URL = DataHome.url,
                                   launch: ((BackgroundTask) throws -> Void)? = nil) async throws -> String {
        let trimmed = rest.trimmingCharacters(in: .whitespaces)
        let verb = trimmed.split(separator: " ").first.map { $0.lowercased() } ?? ""
        let argument = String(trimmed.dropFirst(verb.count)).trimmingCharacters(in: .whitespaces)
        func row(_ task: BackgroundTask, _ status: TaskStatus) -> String {
            "\(task.id)  \(pill(status))  ·  \(task.name)\n    " + stateLine(task, status, outcome: outcome(task.id, home: home))
                + (status.approval != nil ? "  ·  /task allow \(task.id) or /task deny \(task.id)" : "")
        }
        switch verb {
        case "", "list":
            let mine = all(workspace: workspace, home: home)
            return mine.isEmpty ? "No background runs in this project. /task start REQUEST runs one." : mine.prefix(20).map { row($0.task, $0.status) }.joined(separator: "\n")
        case "start":
            guard let endpoint else { throw MasonError("Choose a model first; a background run uses the one this session uses.") }
            // Without a Git repository there is nobody to ask here, so the run works in the folder and says so.
            let task = try await start(program: program, workspace: workspace, prompt: argument, endpoint: endpoint, permission: permission,
                                       isolation: isRepository(workspace) ? .worktree : .sameFolder, home: home, launch: launch)
            return startedWords(task) + "\n/task show \(task.id) follows it."
        case "show":
            let state = try status(argument, home: home), found = try task(argument, home: home)
            var lines = [row(found, state)]
            if let approval = state.approval { lines += [approval.place, approval.detail].compactMap { $0 }.filter { !$0.isEmpty } }
            for line in try tail(argument, lines: 12, home: home) {
                guard let object = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any], let type = object["type"] as? String, let data = object["data"] as? [String: Any] else { continue }
                switch type {
                case "tool.result": lines.append("  \(data["tool"] as? String ?? "") \(data["subject"] as? String ?? "")  →  \(data["state"] as? String ?? "")")
                case "task.finished": lines.append("  " + finishedLine(data))
                default: break
                }
            }
            if let session = state.session, !state.active { lines.append("Its session is \(session); /resume shows it.") }
            return lines.joined(separator: "\n")
        case "allow", "deny":
            guard let approval = try status(argument, home: home).approval else { throw MasonError("That run is not waiting for your OK.") }
            try decide(argument, request: approval.id, allow: verb == "allow", home: home)
            return (verb == "allow" ? "Allowed: " : "Denied: ") + approval.title
        case "cancel", "stop":
            try cancel(argument, home: home)
            return "Asked run \(argument) to stop."
        default:
            return taskUsage
        }
    }
}

/// Watches the background runs and says when one becomes Done or starts waiting for an OK. The app and the command
/// line call `poll` every second or so; the first look only learns what is already there.
public final class BackgroundWatch {
    private var known: [String: String] = [:]
    private var primed = false
    let notify: (_ id: String, _ title: String, _ body: String) -> Void
    public init(notify: @escaping (_ id: String, _ title: String, _ body: String) -> Void) { self.notify = notify }

    public func poll(_ runs: [(task: BackgroundTask, status: TaskStatus)]) {
        for run in runs {
            let state = BackgroundTasks.pill(run.status)
            let before = known[run.task.id]
            known[run.task.id] = state
            guard primed || before != nil, before != state, let said = BackgroundTasks.notification(run.task, run.status) else { continue }
            // A run that was new to this look and is already done was done before Mason was watching.
            if before == nil, !primed { continue }
            notify(run.task.id, said.title, said.body)
        }
        primed = true
    }

    public func poll(home: URL = DataHome.url) { poll(BackgroundTasks.all(home: home)) }
}
