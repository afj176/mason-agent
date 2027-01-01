import Foundation

// Mason's own record of how each model did here: runs, tools, what Mason caught, and each context size it ran at.
// Kept in model-records.json in the data home, with the same field names as Windows and Linux, so the app and the
// command line (and a copy made on another platform) read the same history.

/// Decodes a field that may be missing, as a file written by an older or another platform may leave it.
extension KeyedDecodingContainer {
    func value<T: Decodable>(_ key: Key, _ fallback: T) -> T { ((try? decodeIfPresent(T.self, forKey: key)) ?? nil) ?? fallback }
}

public struct ModelRecord: Codable, Equatable {
    public struct Coding: Codable, Equatable {
        public var runs = 0, completed = 0, stopped = 0, failed = 0
        public init() {}
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            runs = c.value(.runs, 0); completed = c.value(.completed, 0); stopped = c.value(.stopped, 0); failed = c.value(.failed, 0)
        }
    }
    public struct Visual: Codable, Equatable {
        public var looks = 0, yes = 0, no = 0, unsure = 0
        public init() {}
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            looks = c.value(.looks, 0); yes = c.value(.yes, 0); no = c.value(.no, 0); unsure = c.value(.unsure, 0)
        }
    }
    /// Actions run, actions that worked and failed, and runs that used the computer and reached the goal.
    public struct ComputerUse: Codable, Equatable {
        public var steps = 0, worked = 0, failed = 0, runs = 0, reached = 0
        public init() {}
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            steps = c.value(.steps, 0); worked = c.value(.worked, 0); failed = c.value(.failed, 0); runs = c.value(.runs, 0); reached = c.value(.reached, 0)
        }
    }
    /// Tasks the main run handed to a helper with delegate_task, and how many the helper finished.
    public struct Helper: Codable, Equatable {
        public var runs = 0, done = 0
        public init() {}
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            runs = c.value(.runs, 0); done = c.value(.done, 0)
        }
    }
    /// A file written while Mason still had its coding test may hold a "test" entry here. It is not read, and it is gone
    /// the next time the record is written.
    public struct Jobs: Codable, Equatable {
        public var coding = Coding(), visual = Visual(), computerUse = ComputerUse(), helper = Helper()
        public init() {}
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            coding = c.value(.coding, Coding()); visual = c.value(.visual, Visual()); computerUse = c.value(.computerUse, ComputerUse()); helper = c.value(.helper, Helper())
        }
    }
    /// How fast the model answers on this computer: the speed of its last reply, from a run or from Test speed. The
    /// same JSON shape on every platform: {"tokensPerSecond","at"}.
    public struct Speed: Codable, Equatable {
        public var tokensPerSecond = 0.0
        /// When it was measured, ISO 8601.
        public var at = ""
        public init(tokensPerSecond: Double = 0, at: String = "") { self.tokensPerSecond = tokensPerSecond; self.at = at }
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            tokensPerSecond = c.value(.tokensPerSecond, 0.0); at = c.value(.at, "")
        }
    }
    public struct Tool: Codable, Equatable {
        public var ok = 0, failed = 0
        public init() {}
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            ok = c.value(.ok, 0); failed = c.value(.failed, 0)
        }
    }
    public struct Context: Codable, Equatable {
        public var starts = 0, startFailures = 0
        public var lastStartError = ""
        /// Memory measured after the model loaded, when this computer can read it; null otherwise.
        public var memoryGiB: Double?
        public var runs = 0, peakPromptTokens = 0, compactions = 0, ranOutOfRoom = 0
        /// Times clearing old tool results made room without a summary; `compactions` counts the summaries (run-fixes.md §3).
        public var cleared = 0
        public init() {}
        enum CodingKeys: String, CodingKey { case starts, startFailures, lastStartError, memoryGiB, runs, peakPromptTokens, compactions, ranOutOfRoom, cleared }
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            starts = c.value(.starts, 0); startFailures = c.value(.startFailures, 0); lastStartError = c.value(.lastStartError, "")
            memoryGiB = (try? c.decodeIfPresent(Double.self, forKey: .memoryGiB)) ?? nil
            runs = c.value(.runs, 0); peakPromptTokens = c.value(.peakPromptTokens, 0); compactions = c.value(.compactions, 0); ranOutOfRoom = c.value(.ranOutOfRoom, 0)
            cleared = c.value(.cleared, 0)
        }
        public func encode(to encoder: Encoder) throws {
            var c = encoder.container(keyedBy: CodingKeys.self)
            try c.encode(starts, forKey: .starts); try c.encode(startFailures, forKey: .startFailures); try c.encode(lastStartError, forKey: .lastStartError)
            // Written as null when unknown, the same shape on every platform.
            if let memoryGiB { try c.encode(memoryGiB, forKey: .memoryGiB) } else { try c.encodeNil(forKey: .memoryGiB) }
            try c.encode(runs, forKey: .runs); try c.encode(peakPromptTokens, forKey: .peakPromptTokens); try c.encode(compactions, forKey: .compactions); try c.encode(ranOutOfRoom, forKey: .ranOutOfRoom)
            try c.encode(cleared, forKey: .cleared)
        }
    }
    public var name = ""
    public var jobs = Jobs()
    /// By family: read, search, edit, command, page, desktop, web, other.
    public var tools: [String: Tool] = [:]
    /// By ledger kind.
    public var caught: [String: Int] = [:]
    /// By context size in tokens, as text.
    public var contexts: [String: Context] = [:]
    /// By built-in skill: the runs it was added to and how they ended, to see later whether small models need it.
    public var skills: [String: Coding] = [:]
    /// The speed measured here; absent until the model has answered here.
    public var speed: Speed?
    public var updated = ""
    public init(name: String = "") { self.name = name }
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        name = c.value(.name, ""); jobs = c.value(.jobs, Jobs()); tools = c.value(.tools, [:]); caught = c.value(.caught, [:]); contexts = c.value(.contexts, [:]); updated = c.value(.updated, "")
        skills = c.value(.skills, [:])
        speed = (try? c.decodeIfPresent(Speed.self, forKey: .speed)) ?? nil
    }

    /// False once the record holds anything at all.
    public var isEmpty: Bool { jobs.coding.runs == 0 && jobs.visual.looks == 0 && jobs.computerUse.steps == 0 && speed == nil && contexts.isEmpty }
}

public struct ModelRecordFile: Codable, Equatable {
    public var version = 1
    public var models: [String: ModelRecord] = [:]
    public init() {}
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = c.value(.version, 1); models = try c.decodeIfPresent([String: ModelRecord].self, forKey: .models) ?? [:]
    }
}

public enum ModelRecords {
    public static let filename = "model-records.json"
    static let lock = NSLock()

    static func saved(_ home: URL) -> SavedFile<ModelRecordFile> { SavedFile(home.appendingPathComponent(filename)) }

    public static func load(home: URL = DataHome.url) -> ModelRecordFile { (try? saved(home).read()) ?? ModelRecordFile() }

    public static func record(_ key: String, home: URL = DataHome.url) -> ModelRecord? { load(home: home).models[key.lowercased()] }

    /// Changes one model's record. The file is read again just before, so what the app and the command line wrote in
    /// the meantime is kept, and written whole to a temporary file that then replaces it.
    public static func update(_ key: String, name: String, home: URL = DataHome.url, _ change: (inout ModelRecord) -> Void) {
        lock.lock(); defer { lock.unlock() }
        guard var all = try? saved(home).toChange() ?? ModelRecordFile() else { return }
        let id = key.lowercased()
        var record = all.models[id] ?? ModelRecord(name: name)
        if !name.isEmpty { record.name = name }
        change(&record)
        record.updated = ISO8601DateFormatter().string(from: Date())
        all.models[id] = record
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? encoder.encode(all) else { return }
        try? saved(home).write(data)
    }

    // MARK: keys

    /// A local model's key: its GGUF file name, lowercased (a Transformers folder's name).
    public static func key(file path: String) -> String { URL(fileURLWithPath: path).lastPathComponent.lowercased() }

    /// A connection's key: "endpoint|model id".
    public static func key(endpoint: ModelEndpoint) -> String { (endpoint.url + "|" + endpoint.model).lowercased() }

    /// The key of the model behind `model`: the file a Mason-started server runs, else its connection, else its name.
    public static func key(for model: ChatModel, home: URL = DataHome.url) -> String {
        guard let endpoint = (model as? OpenAIClient)?.endpoint else { return model.name.lowercased() }
        return ModelKeys.file(for: endpoint, home: home) ?? key(endpoint: endpoint)
    }

    // MARK: what a run adds

    /// The family a tool is counted under.
    public static func family(_ tool: String) -> String {
        switch tool {
        case "search_files", "search_next": return "search"
        case "edit_file", "write_file", "apply_edits", "apply_patch": return "edit"
        case "check_page", "browse_page", "open_preview": return "page"
        case "web_fetch", "web_search": return "web"
        default:
            if ActivityScenes.computerTools.contains(tool) { return "desktop" }
            if ToolRows.commandTools.contains(tool) { return "command" }
            if ActivityScenes.reads.contains(tool) { return "read" }
            return "other"
        }
    }

    /// True when a run "ran out of room": compacted more than three times, or stopped because the context was full.
    public static func ranOutOfRoom(compactions: Int, detail: String) -> Bool { compactions > 3 || detail == Compaction.fullMessage }

    /// Adds one finished request to the record of the model that did it. `tokensPerSecond` is the speed of the
    /// request's last reply; a request whose replies did not say keeps the speed recorded before.
    public static func recordRun(_ session: Session, turn index: Int, key: String, name: String, peakPromptTokens: Int, tokensPerSecond: Double? = nil, home: URL = DataHome.url) {
        guard session.turns.indices.contains(index) else { return }
        let turn = session.turns[index]
        let calls = session.activities.dropFirst(turn.firstActivity)
        let caught = turn.caught ?? []
        let speed = measured(tokensPerSecond)
        update(key, name: name, home: home) { record in
            if let speed { record.speed = speed }
            record.jobs.coding.runs += 1
            switch session.ending?.code ?? "" {
            case "done": record.jobs.coding.completed += 1
            case "failed", "model_unavailable": record.jobs.coding.failed += 1
            default: record.jobs.coding.stopped += 1
            }
            for call in calls {
                let family = family(call.tool)
                switch call.state {
                case .completed: record.tools[family, default: ModelRecord.Tool()].ok += 1
                case .failed: record.tools[family, default: ModelRecord.Tool()].failed += 1
                default: break
                }
                // Computer use counts each action it ran, and the ones that worked (computer-use.md §8).
                for step in call.computer ?? [] {
                    record.jobs.computerUse.steps += 1
                    if step.ok { record.jobs.computerUse.worked += 1 } else { record.jobs.computerUse.failed += 1 }
                }
            }
            if calls.contains(where: { ActivityScenes.computerTools.contains($0.tool) }) {
                record.jobs.computerUse.runs += 1
                if session.ending?.code == "done" { record.jobs.computerUse.reached += 1 }
            }
            for entry in caught { record.caught[entry.kind, default: 0] += 1 }
            for skill in turn.skills ?? [] {
                var runs = record.skills[skill] ?? ModelRecord.Coding()
                runs.runs += 1
                switch session.ending?.code ?? "" {
                case "done": runs.completed += 1
                case "failed", "model_unavailable": runs.failed += 1
                default: runs.stopped += 1
                }
                record.skills[skill] = runs
            }
            if let window = session.contextWindow, window > 0 {
                var context = record.contexts[String(window)] ?? ModelRecord.Context()
                // Compactions are thread lines now; older sessions kept them on the ledger. Clearing old tool results
                // without a summary is counted on its own (run-fixes.md §3).
                let cleared = (turn.compacted ?? []).filter { $0.cleared == true }.count
                let compactions = (turn.compacted?.count ?? 0) - cleared + caught.filter { $0.kind == "compaction" }.count
                context.runs += 1
                context.peakPromptTokens = max(context.peakPromptTokens, peakPromptTokens, session.promptTokens ?? 0)
                context.compactions += compactions
                context.cleared += cleared
                if ranOutOfRoom(compactions: compactions, detail: session.detail) { context.ranOutOfRoom += 1 }
                record.contexts[String(window)] = context
            }
        }
    }

    /// One helper's task: its steps count toward the model's record under the job "helper", and its tool families and
    /// what Mason caught add to the model's totals. The helper's own session is never saved, so it is counted here.
    public static func recordHelper(_ helper: Session, done: Bool, key: String, name: String, home: URL = DataHome.url) {
        update(key, name: name, home: home) { record in
            record.jobs.helper.runs += 1
            if done { record.jobs.helper.done += 1 }
            for call in helper.activities {
                let family = family(call.tool)
                switch call.state {
                case .completed: record.tools[family, default: ModelRecord.Tool()].ok += 1
                case .failed: record.tools[family, default: ModelRecord.Tool()].failed += 1
                default: break
                }
            }
            for entry in helper.caught ?? [] { record.caught[entry.kind, default: 0] += 1 }
        }
    }

    // MARK: the speed measured here

    /// A speed worth keeping: a real number above zero, to one decimal. nil for anything else.
    static func measured(_ tokensPerSecond: Double?, at: Date = Date()) -> ModelRecord.Speed? {
        guard let speed = tokensPerSecond, speed > 0, speed < 100_000 else { return nil }
        let rounded = (speed * 10).rounded() / 10
        guard rounded > 0 else { return nil }
        return ModelRecord.Speed(tokensPerSecond: rounded, at: ISO8601DateFormatter().string(from: at))
    }

    /// Called when Test speed measured the model. A reply that did not say how fast keeps the speed recorded before.
    public static func recordSpeed(key: String, name: String, tokensPerSecond: Double?, home: URL = DataHome.url) {
        guard let speed = measured(tokensPerSecond) else { return }
        update(key, name: name, home: home) { $0.speed = speed }
    }

    public static let notMeasured = "Not measured"

    /// The Speed cell of a list of models: what was measured here, or that nothing was yet.
    public static func speedCell(_ record: ModelRecord?) -> String {
        guard let speed = record?.speed?.tokensPerSecond, speed > 0 else { return notMeasured }
        return ModelsWords.speed(speed)
    }

    /// Discover's "On your computer" line for a model whose file is here: "11 of 14 runs finished, 131 tok/s." or
    /// "Not used yet."
    public static func here(_ record: ModelRecord?) -> String {
        var parts: [String] = []
        if let coding = record?.jobs.coding, coding.runs > 0 {
            parts.append("\(coding.completed) of \(coding.runs) \(coding.runs == 1 ? "run" : "runs") finished")
        }
        if let speed = record?.speed?.tokensPerSecond, speed > 0 { parts.append(ModelsWords.speed(speed)) }
        return parts.isEmpty ? "Not used yet." : parts.joined(separator: ", ") + "."
    }

    /// One start of a model at a context size: whether it started, why not, and the memory it took when known.
    public static func recordStart(key: String, name: String, context: Int, error: String? = nil, memoryGiB: Double? = nil, home: URL = DataHome.url) {
        update(key, name: name, home: home) { record in
            var entry = record.contexts[String(context)] ?? ModelRecord.Context()
            if let error { entry.startFailures += 1; entry.lastStartError = String(error.prefix(300)) }
            else { entry.starts += 1; if let memoryGiB { entry.memoryGiB = memoryGiB } }
            record.contexts[String(context)] = entry
        }
    }
}

/// Which model file a server Mason started is running, by its address and alias, so a run on it is recorded under
/// the file and not under a name that changes with every start.
public enum ModelKeys {
    static func saved(_ home: URL) -> SavedFile<[String: String]> { SavedFile(home.appendingPathComponent("model-keys.json")) }
    static func load(_ home: URL) -> [String: String] { (try? saved(home).read()) ?? [:] }

    public static func register(_ endpoint: ModelEndpoint, file path: String, home: URL = DataHome.url) {
        guard var all = try? saved(home).toChange() ?? [:] else { return }
        all[ModelRecords.key(endpoint: endpoint)] = ModelRecords.key(file: path)
        // Only the latest starts matter; the list stays short.
        if all.count > 200 { all = Dictionary(uniqueKeysWithValues: all.sorted { $0.key < $1.key }.suffix(100).map { ($0.key, $0.value) }) }
        if let data = try? JSONEncoder().encode(all) { try? saved(home).write(data) }
    }

    public static func file(for endpoint: ModelEndpoint, home: URL = DataHome.url) -> String? { load(home)[ModelRecords.key(endpoint: endpoint)] }
}

/// Models Mason downloaded: where from, and what the Hugging Face card said they are for.
public struct DownloadRecord: Codable, Equatable {
    public var repository: String
    public var file: String
    public var path: String
    public var task: String
    public var tags: [String]
    public var completed: Date
    /// What the file was checked against when it came. Records from before Mason kept it have none.
    public var sha256: String?
    public init(repository: String, file: String, path: String, task: String, tags: [String], completed: Date = Date(), sha256: String? = nil) {
        self.repository = repository; self.file = file; self.path = path; self.task = task; self.tags = tags; self.completed = completed; self.sha256 = sha256
    }
}

public enum DownloadRecords {
    static func saved(_ home: URL) -> SavedFile<[DownloadRecord]> {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        return SavedFile(home.appendingPathComponent("model-downloads.json"), decoder: decoder)
    }
    public static func load(home: URL = DataHome.url) -> [DownloadRecord] { (try? saved(home).read()) ?? [] }

    public static func add(_ record: DownloadRecord, home: URL = DataHome.url) { change(adding: [record], home: home) }

    /// Writes down several files at once, and forgets those that are gone.
    static func change(adding: [DownloadRecord], removing: [String] = [], home: URL = DataHome.url) {
        guard var all = try? saved(home).toChange() ?? [] else { return }
        let replaced = Set(adding.map(\.path)).union(removing)
        all.removeAll { replaced.contains($0.path) }
        all += adding
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]; encoder.dateEncodingStrategy = .iso8601
        if let data = try? encoder.encode(all) { try? saved(home).write(data) }
    }

    /// The card of a downloaded file, by its path, or of another file in the same download folder.
    public static func card(for path: String, home: URL = DataHome.url) -> (task: String, tags: [String])? {
        let all = load(home: home)
        if let exact = all.last(where: { $0.path == path }) { return (exact.task, exact.tags) }
        let folder = URL(fileURLWithPath: path).deletingLastPathComponent().path
        return all.last { URL(fileURLWithPath: $0.path).deletingLastPathComponent().path == folder }.map { ($0.task, $0.tags) }
    }
}

/// Hugging Face cards of models found in the Hugging Face cache, fetched once per repository and kept in
/// model-cards.json, so a cached model shows what its card says it is for.
public enum HubCards {
    struct Card: Codable { var task: String; var tags: [String] }
    static func file(_ home: URL) -> URL { home.appendingPathComponent("model-cards.json") }

    static func load(_ home: URL) -> [String: Card] {
        (try? Data(contentsOf: file(home))).flatMap { try? JSONDecoder().decode([String: Card].self, from: $0) } ?? [:]
    }

    /// The saved card of a repository, or nil when none was fetched (or it had nothing to say).
    public static func cached(_ repository: String, home: URL = DataHome.url) -> (task: String, tags: [String])? {
        guard let card = load(home)[repository.lowercased()], !card.task.isEmpty || !card.tags.isEmpty else { return nil }
        return (card.task, card.tags)
    }

    public static func store(_ repository: String, task: String, tags: [String], home: URL = DataHome.url) {
        var all = load(home)
        all[repository.lowercased()] = Card(task: task, tags: tags)
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? encoder.encode(all) { try? data.write(to: file(home), options: .atomic) }
    }

    /// The card fields of a Hugging Face model entry.
    public static func parse(_ object: [String: Any]) -> (task: String, tags: [String]) {
        (object["pipeline_tag"] as? String ?? "", object["tags"] as? [String] ?? [])
    }

    /// Fetches the card of each cached model's repository that has none saved yet, once. A repository that could not
    /// be read is saved empty so it is not asked again on every scan.
    public static func refresh(_ models: [LocalModel], home: URL = DataHome.url) async {
        let known = load(home)
        let wanted = Set(models.compactMap { model in model.repository.map { $0 } }.filter { repository in
            known[repository.lowercased()] == nil && !DownloadRecords.load(home: home).contains { $0.repository.lowercased() == repository.lowercased() }
        })
        for repository in wanted.sorted().prefix(20) {
            let entry = (try? await Hub.get("models/\(try Hub.checked(repository))?expand%5B%5D=pipeline_tag&expand%5B%5D=tags")) as? [String: Any]
            let card: (task: String, tags: [String]) = entry.map(parse) ?? ("", [])
            store(repository, task: card.task, tags: card.tags, home: home)
        }
    }
}

// MARK: the track record, as the model detail shows it

public struct TrackRow: Equatable {
    public var label: String
    public var text: String
    /// The bar's fill from 0 to 1; nil when there is nothing to show yet.
    public var fraction: Double?
}

public enum TrackRecord {
    public static let empty = "No runs yet. This fills in as you use the model."
    public static let noneYet = "none yet"

    /// "Track record here · from your last 12 runs", or the empty line when the model has no runs.
    public static func title(_ record: ModelRecord?) -> String {
        guard let runs = record?.jobs.coding.runs, runs > 0 else { return empty }
        return "Track record here · from your last \(runs) run\(runs == 1 ? "" : "s")"
    }

    public static func rows(_ record: ModelRecord?) -> [TrackRow] {
        guard let record, record.jobs.coding.runs > 0 || record.jobs.visual.looks > 0 else { return [] }
        func share(_ label: String, _ ok: Int, _ total: Int) -> TrackRow {
            total == 0 ? TrackRow(label: label, text: noneYet, fraction: nil) : TrackRow(label: label, text: "\(ok) of \(total)", fraction: Double(ok) / Double(total))
        }
        func tool(_ family: String) -> (Int, Int) { let t = record.tools[family] ?? ModelRecord.Tool(); return (t.ok, t.ok + t.failed) }
        let edits = tool("edit"), commands = tool("command"), pages = tool("page")
        let runs = record.jobs.coding.runs, caught = record.caught.values.reduce(0, +)
        let perRun: TrackRow = runs == 0 ? TrackRow(label: "Mason caught per run", text: noneYet, fraction: nil)
            : TrackRow(label: "Mason caught per run", text: String(format: "%.1f", Double(caught) / Double(runs)), fraction: min(1, Double(caught) / Double(runs) / 5))
        return [
            share("Edits applied", edits.0, edits.1),
            share("Commands passed", commands.0, commands.1),
            share("Page checks passed", pages.0, pages.1),
            share("Computer use steps", record.jobs.computerUse.worked, record.jobs.computerUse.steps),
            perRun,
        ]
    }
}

// MARK: context sizes

/// One context size as the ladder shows it for the agent.
public struct ContextRow: Equatable {
    public var tokens: Int
    public var note: String
    public var tooSmall: Bool
    public var suggested: Bool
}

public enum ContextAdvice {
    public static let tooSmall = "small for coding"
    public static let measuredWhenStarted = "memory measured when started"

    /// "21.4K" tokens.
    static func thousands(_ tokens: Int) -> String { String(format: "%.1fK", Double(tokens) / 1000) }

    /// True when the record shows a run at this size that did not run out of room.
    static func workedThere(_ context: ModelRecord.Context?) -> Bool { (context?.runs ?? 0) > (context?.ranOutOfRoom ?? 0) }

    /// What the record says about a size, or nil when it says nothing.
    public static func recorded(_ context: ModelRecord.Context?) -> String? {
        guard let context else { return nil }
        let memory = context.memoryGiB.map { " · " + ModelMemory.one($0) + " GiB measured" } ?? ""
        if context.runs > 0 {
            let worked = context.runs - context.ranOutOfRoom
            var parts: [String] = []
            if worked > 0 { parts.append("worked in \(worked) run\(worked == 1 ? "" : "s") · peak \(thousands(context.peakPromptTokens))" + memory) }
            if context.ranOutOfRoom > 0 { parts.append("ran out of room in \(context.ranOutOfRoom) run\(context.ranOutOfRoom == 1 ? "" : "s")") }
            return parts.joined(separator: " · ")
        }
        if context.starts == 0, context.startFailures > 0 { return "didn't start: " + (context.lastStartError.isEmpty ? "no reason given" : context.lastStartError) }
        if context.starts > 0 { return "started · no runs yet" + memory }
        return nil
    }

    /// True when the record shows a start or a run at this size.
    static func started(_ context: ModelRecord.Context?) -> Bool { (context?.starts ?? 0) > 0 || (context?.runs ?? 0) > 0 }

    /// True when the record shows starts at this size that failed and none that worked.
    static func failed(_ context: ModelRecord.Context?) -> Bool { !started(context) && (context?.startFailures ?? 0) > 0 }

    /// True when a size failed to start, or a smaller size did and this one never started (run-fixes.md §3).
    static func failedAtOrBelow(_ tokens: Int, record: ModelRecord?) -> Bool {
        guard let record else { return false }
        if started(record.contexts[String(tokens)]) { return false }
        return record.contexts.contains { key, context in (Int(key) ?? .max) <= tokens && failed(context) }
    }

    /// True when a size is known or estimated to sit wholly in the memory the graphics can use (run-fixes.md §3): known
    /// from Mason's record; else estimated to fit; else, when the architecture has no estimate of its own, estimated
    /// from the size of its weights (PickSizing.needed) and not yet recorded as failing to start. A recorded start at a
    /// smaller size says that size fits, not that more does not.
    ///
    /// Fit never goes backwards: a size also fits when any larger size does (a ladder size, one in the record, or one
    /// with an earlier start), so a smaller size is never shown as tighter than a larger one.
    static func fits(_ tokens: Int, profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> Bool {
        if fitsAlone(tokens, profile: profile, memory: memory, record: record) { return true }
        let seen = (record?.contexts.keys.compactMap { Int($0) } ?? []) + profile.observations.map(\.tokens)
        return Set(ContextSizes.ladder(profile) + seen).contains { $0 > tokens && fitsAlone($0, profile: profile, memory: memory, record: record) }
    }

    /// The lower estimate of a size fits with no reserve left, and it isn't known not to start.
    static func justFits(_ tokens: Int, profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> Bool {
        assess(tokens, profile: profile, memory: memory, record: record).state == .tight && !failedAtOrBelow(tokens, record: record)
    }

    /// The estimate for one size as the command line words it, read through `fits`: a size that is known to fit, or sits
    /// below one that does, never reads "Just fits" or "Too large".
    public static func assess(_ tokens: Int, profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> FitAssessment {
        var fit = ModelMemory.assess(profile, memory: memory, context: tokens)
        if fit.state == .tight || fit.state == .tooLarge, fits(tokens, profile: profile, memory: memory, record: record) { fit.state = .likelyFits }
        return fit
    }

    /// One size judged by itself, without what larger sizes say.
    static func fitsAlone(_ tokens: Int, profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> Bool {
        guard !profile.contextDeclared || tokens <= profile.maxContext else { return false }
        // With no memory reading at all nothing is said to fit, whatever the record says.
        guard let memory, memory.usable else { return false }
        let fit = ModelMemory.assess(profile, memory: memory, context: tokens).state
        guard fit != .tooLarge, !profile.scoped || fit != .tight else { return false }
        let previous = record?.contexts[String(tokens)]
        if let previous, previous.runs > 0 { return workedThere(previous) }
        if started(previous) { return true }
        if failedAtOrBelow(tokens, record: record) { return false }
        guard profile.isUnknown else { return fit == .likelyFits }
        return Double(PickSizing.needed(weights: Int64(bounded: profile.weightBytes), context: tokens)) <= memory.freeBytes
    }

    /// The suggested size: the best fit (ContextSizes.bestFit) among `sizes` when it fits, if only just, and is enough for coding;
    /// nil when no size does both. There is no ceiling: a model that holds a million tokens is offered them when
    /// they fit.
    public static func suggest(_ sizes: [Int], profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> Int? {
        let best = ContextSizes.bestFit(sizes, profile: profile, memory: memory, record: record)
        return best.sits && best.enough ? best.tokens : nil
    }

    /// The size a model loads with when the user chose none: its best fit. Shared by the command line and the app.
    public static func recommend(_ profile: ModelMemoryProfile, memory: MemoryReading, record: ModelRecord?) -> ContextRecommendation {
        let best = ContextSizes.bestFit(profile, memory: memory, record: record), size = ModelMemory.label(best.tokens)
        if best.sits {
            let onProcessor = best.largest ? "Largest that fits in memory" : ModelCard.suggested
            let what = memory.processor ? onProcessor : "Best fit"
            let why = note(best.tokens, profile: profile, memory: memory, record: record)
            return ContextRecommendation(gpu: true, context: best.tokens, text: "\(what): \(size) · \(why)")
        }
        return ContextRecommendation(gpu: false, context: best.tokens, text: "No size fits this Mac's memory now. \(size) is the least for coding sessions.")
    }

    /// The note for one size: the record first, else an estimate made for that size, else "memory measured when started".
    public static func note(_ tokens: Int, profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> String {
        let context = record?.contexts[String(tokens)]
        var note: String
        if let said = recorded(context) { note = said }
        else if !profile.isUnknown, let memory, memory.usable {
            let fit = ModelMemory.assess(profile, memory: memory, context: tokens)
            // A size below one that fits reads as fitting too.
            let state = fit.state == .tight && fits(tokens, profile: profile, memory: memory, record: record) ? FitState.likelyFits : fit.state
            note = fit.lowGiB.flatMap { low in fit.highGiB.map { "\(ModelMemory.one(low))–\(ModelMemory.one($0)) GiB estimated · " + state.inline } } ?? measuredWhenStarted
        } else { note = measuredWhenStarted }
        if !ContextSizes.enoughForCoding(tokens, record: record) { note = tooSmall + " · " + note }
        return note
    }

    public static func rows(_ sizes: [Int], profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> [ContextRow] {
        let suggested = suggest(sizes, profile: profile, memory: memory, record: record)
        return sizes.map { tokens in
            ContextRow(tokens: tokens, note: note(tokens, profile: profile, memory: memory, record: record),
                       tooSmall: !ContextSizes.enoughForCoding(tokens, record: record), suggested: tokens == suggested)
        }
    }
}
