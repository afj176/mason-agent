import Foundation

// The Models page (docs/design/models-page.md): its words, and the decisions behind each tab that do not need a
// window: which job a model file has, how a download would fit this computer, ranked picks, the coding test's
// record, and the abilities table. The app and the mason command line both read these, so they say the same thing.

// MARK: words

/// Words that appear on the page and in the command line exactly as the boards draw them.
public enum ModelsWords {
    public static let title = "Models"
    public static let tabs = ["In use", "Picks for this Mac", "Library", "Discover", "Engines"]
    public static let abilitiesFootnote = "Declared comes from the model file and server. Proven comes from Mason's record of your own runs on this PC."
    public static let picksFootnote = "Mason favors declared tool calls, room for 16k context and models that worked well here. Below 16k, try short questions or small edits. Models without declared tools use Mason’s action format and may miss steps."
    public static let noModel = "No model is loaded"
    public static let bestForThisPC = "Best for this PC"
    public static let reloadWithChanges = "Reload with changes", testSpeed = "Test speed", unload = "Unload"
    public static let whatItCanDo = "WHAT IT CAN DO"
    public static let pickAHelper = "Pick a helper"
    public static let lookAgain = "Look again", addFolder = "Add a folder or drive…"
    public static let usedWhereTheyAre = "used where they are, never copied", onlyOnesMasonCanDelete = "the only ones Mason can delete"
    public static let notTested = "not tested", notForCoding = "not for coding", runAgain = "Run again"
    public static let testTitle = "How your models do on Mason's coding test"
    public static let testNote = "The same small task each time: add a feature to a sample project and make its tests pass. Runs on this PC; nothing leaves it."
    public static let openOnHub = "Open on Hugging Face ↗"
    public static let bestFit = "BEST FIT"
    public static let onThisPC = "✓ On this PC"
    public static let tooLargeForThisPC = "Above estimated capacity"
    public static let chooseMyOwn = "Choose my own…"
    public static let addServer = "Add a server…"
    public static let openLog = "Open log"
    public static let managedByMason = "managed by Mason"
    public static let notRunning = "○ Not running"
    public static let useForCode = "Use for code", showModels = "Show models"
    public static let seeCodeSearchModels = "See code-search models"
    public static var thinkingChoices: [String] { ModelThinking.allCases.map { $0.words } }

    /// "Downloading <name> · <n>%", the header chip while a download runs.
    public static func downloadingChip(_ name: String, fraction: Double) -> String { "Downloading \(name) · \(Int((fraction * 100).rounded()))%" }

    /// "Paused <name> · <n>%", the header chip while a download waits to resume and none runs.
    public static func pausedChip(_ name: String, fraction: Double) -> String { "Paused \(name) · \(Int((fraction * 100).rounded()))%" }
    public static let pause = "Pause", resume = "Resume", cancel = "Cancel"

    /// "19.8 GB", "908 MB": sizes as the boards write them (binary units).
    public static func gb(_ bytes: Int64) -> String {
        let value = Double(bytes)
        if value >= 1_073_741_824 { return String(format: "%.1f GB", value / 1_073_741_824) }
        return "\(max(1, Int((value / 1_048_576).rounded()))) MB"
    }

    /// "16,384 tokens".
    public static func tokens(_ count: Int) -> String { ModelMemory.grouped(count) + " tokens" }

    /// "16k", "128k", "1M" for a context size.
    public static func k(_ tokens: Int) -> String {
        if tokens >= 1_000_000 { return "\(tokens / 1_000_000)M" }
        return "\(tokens / 1024)k"
    }

    /// "0.4" seconds, "3m 10s".
    public static func seconds(_ value: Double) -> String { value < 10 ? String(format: "%.1f", value) : String(Int(value.rounded())) }
    public static func duration(_ seconds: Int) -> String {
        seconds >= 60 ? "\(seconds / 60)m \(seconds % 60)s" : "\(seconds)s"
    }

    /// "131 tok/s".
    public static func speed(_ tokensPerSecond: Double) -> String {
        tokensPerSecond >= 10 ? "\(Int(tokensPerSecond.rounded())) tok/s" : String(format: "%.1f tok/s", tokensPerSecond)
    }

    /// "WRITES CODE · READY · ANSWERED IN 0.4 S"; the answer time only when Mason measured one.
    public static func stateLine(answered: Double?) -> String {
        "WRITES CODE · READY" + (answered.map { " · ANSWERED IN \(seconds($0)) S" } ?? "")
    }

    /// "Last run 131 tok/s · first token 0.48 s", from what was measured; nil when nothing was.
    public static func lastRun(tokensPerSecond: Double?, firstToken: Double?) -> String? {
        var parts: [String] = []
        if let tokensPerSecond, tokensPerSecond > 0 { parts.append(speed(tokensPerSecond)) }
        if let firstToken { parts.append("first token " + String(format: "%.2f", firstToken) + " s") }
        return parts.isEmpty ? nil : "Last run " + parts.joined(separator: " · ")
    }

    /// The graphics-memory line: "21.1 of 23.9 GB graphics memory · weights · context · other apps".
    public static func memoryLine(usedBytes: Int64, totalBytes: Int64) -> String {
        "\(number(usedBytes)) of \(gb(totalBytes)) graphics memory · weights · context · other apps"
    }
    /// "2.1 GB to spare", or "Spills 1.3 GB to memory" (amber) when the model needs more than the graphics memory.
    public static func spare(usedBytes: Int64, totalBytes: Int64) -> (text: String, spills: Bool) {
        usedBytes <= totalBytes ? ("\(gb(totalBytes - usedBytes)) to spare", false) : ("Spills \(gb(usedBytes - totalBytes)) to memory", true)
    }
    static func number(_ bytes: Int64) -> String { String(format: "%.1f", Double(bytes) / 1_073_741_824) }

    /// "<a> of <b> GB · <speed> · <time> left" for a download in progress.
    public static func downloadLine(done: Int64, total: Int64, bytesPerSecond: Double?) -> String {
        var line = "\(number(done)) of \(gb(total))"
        if let rate = bytesPerSecond, rate > 0 {
            line += " · \(Int((rate / 1_048_576).rounded())) MB/s"
            let left = Double(max(0, total - done)) / rate
            line += " · " + (left >= 60 ? "\(Int((left / 60).rounded())) min left" : "\(Int(left.rounded())) s left")
        }
        return line
    }

    /// "<n> models on this PC".
    public static func libraryCount(_ count: Int) -> String { "\(count) model\(count == 1 ? "" : "s") on this PC" }

    /// "checked 1 min ago, nothing new".
    public static func checked(secondsAgo: Int, added: Int, removed: Int) -> String {
        let when: String
        switch secondsAgo {
        case ..<45: when = "just now"
        case ..<3600: when = "\(max(1, (secondsAgo + 30) / 60)) min ago"
        default: when = "\(secondsAgo / 3600) h ago"
        }
        var change: [String] = []
        if added > 0 { change.append("\(added) new") }
        if removed > 0 { change.append("\(removed) gone") }
        return "checked \(when), " + (change.isEmpty ? "nothing new" : change.joined(separator: " · "))
    }

    public static func discoverNote(budget: Int64) -> String { "All GGUF sizes · About \(gb(budget)) available for a model" }

    /// "↓ 11.2M", "↓ 870K".
    public static func downloads(_ count: Int) -> String {
        if count >= 1_000_000 { var text = String(format: "%.1f", Double(count) / 1e6); if text.hasSuffix(".0") { text.removeLast(2) }; return "↓ \(text)M" }
        if count >= 1000 { return "↓ \(count / 1000)K" }
        return "↓ \(count)"
    }

    /// "3 days ago", "26 Aug", "26 Aug 2024" from an ISO date.
    public static func date(_ iso: String, now: Date = Date()) -> String? {
        let parser = ISO8601DateFormatter()
        parser.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        guard let date = parser.date(from: iso) ?? ISO8601DateFormatter().date(from: iso) else { return nil }
        let days = Int(now.timeIntervalSince(date) / 86_400)
        if days < 1 { return "today" }
        if days == 1 { return "yesterday" }
        if days < 7 { return "\(days) days ago" }
        let format = DateFormatter()
        format.locale = Locale(identifier: "en_GB")
        let calendar = Calendar(identifier: .gregorian)
        format.dateFormat = calendar.component(.year, from: date) == calendar.component(.year, from: now) ? "d MMM" : "d MMM yyyy"
        return format.string(from: date)
    }
}

// MARK: jobs in the library

/// The job a model file has on the Library tab.
public enum LibraryJob: String, CaseIterable, Equatable {
    public var workspaceLabel: String {
        switch self {
        case .code: return "Code"
        case .codeAndPages: return "Code + vision"
        case .search: return "Code search"
        case .pages: return "Vision"
        case .notForMason: return "Unknown"
        }
    }
    case code = "Writes code", pages = "Looks at pages", codeAndPages = "Code and pages", search = "Searches code", notForMason = "Not for Mason"

    /// True when the model counts under a filter.
    public func counts(under filter: LibraryFilter) -> Bool {
        switch filter {
        case .all: return true
        case .code: return self == .code || self == .codeAndPages
        case .pages: return self == .pages || self == .codeAndPages
        case .search: return self == .search
        case .notForMason: return self == .notForMason
        }
    }
    public var writesCode: Bool { self == .code || self == .codeAndPages }
}

/// The segmented filter above the Library table.
public enum LibraryFilter: String, CaseIterable, Equatable {
    case all = "All", code = "Writes code", pages = "Looks at pages", search = "Searches code", notForMason = "Not for Mason"

    /// The filter a CLI word names: code, pages, search, other; nil for anything else.
    public init?(word: String) {
        switch word.lowercased() {
        case "", "all": self = .all
        case "code", "writes", "coding": self = .code
        case "pages", "looks", "vision": self = .pages
        case "search", "searches", "embeddings": self = .search
        case "other", "not", "none": self = .notForMason
        default: return nil
        }
    }
}

public enum LibraryJobs {
    /// What a file is for. Embedding and reranking files search code; a card that declares another specialty (OCR,
    /// speech) is not for Mason; a model that reads pictures writes code too when it declares tool calls; anything
    /// else that chats writes code. Companion files (projectors) are not rows; they belong to their model.
    public static func job(_ model: LocalModel, declared: DeclaredAbilities?) -> LibraryJob? {
        switch model.role {
        case .projector: return nil
        case .draft: return .notForMason
        case .embeddings, .reranker: return .search
        case .coding, .vision:
            if ModelAbilities.specialty(declared) != nil { return .notForMason }
            if ModelAbilities.readsImages(server: nil, file: declared) { return declared?.toolCalls == true ? .codeAndPages : .pages }
            return .code
        }
    }

    /// The counts beside each filter.
    public static func counts(_ jobs: [LibraryJob]) -> [LibraryFilter: Int] {
        Dictionary(uniqueKeysWithValues: LibraryFilter.allCases.map { filter in (filter, jobs.filter { $0.counts(under: filter) }.count) })
    }

    /// "11 of 14 finished" (red when under half), or "not used yet".
    public static func runs(_ record: ModelRecord?) -> (text: String, poor: Bool) {
        guard let coding = record?.jobs.coding, coding.runs > 0 else { return ("not used yet", false) }
        return ("\(coding.completed) of \(coding.runs) finished", coding.completed * 2 < coding.runs)
    }

    /// The Fits column: "● Likely fits", "◐ Tight fit" or "● Over budget".
    public static func fits(_ state: FitState?) -> String? {
        switch state {
        case .likelyFits?: return "● Likely fits"
        case .tight?: return "◐ Tight fit"
        case .tooLarge?: return "● Over budget"
        default: return nil
        }
    }

    /// The row's action for a file that is not running: Load, Use for pages, Update and load, or Why?.
    public static func action(job: LibraryJob, pick: ModelPickState, loaded: Bool, inUse: Bool) -> String {
        if loaded { return "Loaded" }
        if inUse { return "In use" }
        if job == .notForMason { return "Why?" }
        if case .needsRuntime = pick { return RuntimeGate.updateAndLoad }
        if job == .pages { return "Use for pages" }
        if job == .search { return "Use for search" }
        return "Load"
    }

    /// Why a file is not for Mason, in a plain sentence.
    public static func why(_ declared: DeclaredAbilities?, role: LocalModel.Role? = nil) -> String {
        if role == .draft { return LocalModel.draftExplanation }
        let specialty = ModelAbilities.specialty(declared) ?? "another task"
        return "Its card says it is for \(specialty.lowercased()), and it doesn't declare tool calls, so it can't do Mason's jobs."
    }
}

// MARK: places

/// Folders the user added to the library and files they removed from it, kept in model-places.json.
public struct LibraryPlaces: Codable, Equatable {
    public var folders: [String] = []
    public var hidden: [String] = []
    public init() {}
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        folders = c.value(.folders, []); hidden = c.value(.hidden, [])
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("model-places.json") }
    public static func load(home: URL = DataHome.url) -> LibraryPlaces {
        (try? Data(contentsOf: file(home))).flatMap { try? JSONDecoder().decode(LibraryPlaces.self, from: $0) } ?? LibraryPlaces()
    }
    public func save(home: URL = DataHome.url) {
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? encoder.encode(self) { try? data.write(to: LibraryPlaces.file(home), options: .atomic) }
    }

    /// Add a folder or drive…: its files are listed where they are.
    public static func add(_ folder: String, home: URL = DataHome.url) {
        var places = load(home: home)
        guard !places.folders.contains(folder) else { return }
        places.folders.append(folder); places.save(home: home)
    }
    /// Remove from library: the file stays on disk; Mason stops listing it.
    public static func hide(_ path: String, home: URL = DataHome.url) {
        var places = load(home: home)
        guard !places.hidden.contains(path) else { return }
        places.hidden.append(path); places.save(home: home)
    }
}

/// One place models were found, as a chip on the Library tab.
public struct LibraryPlace: Equatable {
    public var name: String
    public var count: Int
    public var bytes: Int64
    public var path: String
    public var masonDownloads: Bool
    /// "4 models · 44.3 GB · ~/.cache/huggingface/hub · used where they are, never copied".
    public var line: String {
        "\(count) model\(count == 1 ? "" : "s") · \(ModelsWords.gb(bytes))" + (masonDownloads ? "" : " · " + path)
            + " · " + (masonDownloads ? ModelsWords.onlyOnesMasonCanDelete : ModelsWords.usedWhereTheyAre)
    }

    /// The places the models came from, in the order the scan reads them.
    public static func group(_ models: [LocalModel], folders: [(name: String, url: URL)] = ModelLibrary.commonFolders()) -> [LibraryPlace] {
        var places: [LibraryPlace] = []
        let home = NSHomeDirectory()
        for model in models where model.role != .projector {
            let root = folders.first { model.path.hasPrefix($0.url.path + "/") }
            let path = root.map { $0.url.path.hasPrefix(home) ? "~" + $0.url.path.dropFirst(home.count) : $0.url.path } ?? URL(fileURLWithPath: model.path).deletingLastPathComponent().path
            if let index = places.firstIndex(where: { $0.name == model.source && $0.path == path }) {
                places[index].count += 1; places[index].bytes += model.bytes
            } else {
                places.append(LibraryPlace(name: model.source, count: 1, bytes: model.bytes, path: path, masonDownloads: model.source == "Mason downloads"))
            }
        }
        return places
    }
}

// MARK: fit for a download

/// How a file would sit on this computer before it is downloaded.
public enum DownloadFit: Equatable {
    /// All on the graphics card with room for this many tokens.
    case fits(room: Int)
    /// On the graphics card only with a small context.
    case justFits(near: Int)
    /// Part on the graphics card, part in memory.
    case spills
    case tooLarge

    public var green: Bool { if case .fits = self { return true }; return false }
}

public enum PickSizing {
    static let gib = 1_073_741_824.0
    public static let ladder = [4096, 8192, 16384, 32768, 65536, 131072, 262144]

    /// About how much memory a file needs at a context size: the weights, a working allowance, and a cache that grows
    /// with the context. It is an estimate before the file's header can be read, so every sentence built on it says
    /// "about" or names a fit, never an exact figure.
    public static func needed(weights: Int64, context: Int) -> Int64 {
        let w = Double(weights)
        let perSixteenK = max(1.0 * gib, w * 0.1)
        return Int64(w * 1.05 + 0.5 * gib + perSixteenK * Double(context) / 16384)
    }

    /// The fit of a file of `weights` bytes against `graphics` bytes models can use and `memory` bytes of the computer.
    public static func fit(weights: Int64, graphics: Int64, memory: Int64, maxContext: Int? = nil) -> DownloadFit {
        let limit = maxContext ?? ladder.last!
        if let room = ladder.last(where: { $0 <= limit && needed(weights: weights, context: $0) <= graphics }) {
            return room >= 32768 ? .fits(room: room) : .justFits(near: room)
        }
        if limit < ladder[0], needed(weights: weights, context: limit) <= graphics { return .justFits(near: limit) }
        if needed(weights: weights, context: min(16384, limit)) <= memory { return .spills }
        return .tooLarge
    }

    /// The fit sentence a pick card shows.
    public static func sentence(_ fit: DownloadFit) -> String {
        switch fit {
        case .fits(let room): return "Estimated room for \(ModelsWords.k(room)) tokens"
        case .justFits(let near): return "Just fits · keep the context near \(ModelsWords.k(near))"
        case .spills: return "Above suggested budget"
        case .tooLarge: return ModelsWords.tooLargeForThisPC
        }
    }

    /// The fit cell on Discover's files table: "● Likely fits · 32k context · about 40 tok/s".
    public static func fileCell(_ fit: DownloadFit, aboutTokensPerSecond: Double?) -> String {
        let speed = aboutTokensPerSecond.map { " · about \(Int($0.rounded())) tok/s" } ?? ""
        switch fit {
        case .fits(let room): return "● Likely fits · \(ModelsWords.k(min(room, 32768))) context" + speed
        case .justFits(let near): return "◐ Just fits · keep context near \(ModelsWords.k(near))" + speed
        case .spills: return "◐ Above suggested budget" + speed
        case .tooLarge: return "● " + ModelsWords.tooLargeForThisPC
        }
    }

    /// Prefer 16k, then try shorter contexts before giving up. Respect the model's own limit.
    public static func bestFit(_ builds: [HubBuild], graphics: Int64, maxContext: Int? = nil, extraBytes: Int64 = 0) -> HubBuild? {
        for context in ladder.reversed() where context <= min(maxContext ?? 16384, 16384) {
            if let build = ModelPicks.sized(builds, graphics: graphics, context: context, extraBytes: extraBytes) { return build }
        }
        return nil
    }

    /// "about 40 tok/s" only from a measured rate here for a file of a similar size (within a quarter), scaled by size.
    public static func aboutSpeed(bytes: Int64, measured: [(bytes: Int64, tokensPerSecond: Double)]) -> Double? {
        let similar = measured.filter { $0.bytes > 0 && $0.tokensPerSecond > 0 && abs(Double($0.bytes - bytes)) <= Double($0.bytes) * 0.25 }
        guard let nearest = similar.min(by: { abs($0.bytes - bytes) < abs($1.bytes - bytes) }) else { return nil }
        return nearest.tokensPerSecond * Double(nearest.bytes) / Double(bytes)
    }
}

// MARK: picks

/// A GGUF repository read live from Hugging Face for the picks, kept in the 24 h cache (model-picks.json).
public struct PickCandidate: Codable, Equatable {
    public struct Build: Codable, Equatable { public var file: String; public var bytes: Int64; public var sha256: String }
    public var id: String
    public var downloads: Int
    public var lastModified: String?
    public var revision: String
    public var license: String
    public var gated: Bool
    public var builds: [Build]
    public var declared: DeclaredAbilities?

    public init(_ repository: HubRepository, downloads: Int, lastModified: String?) {
        id = repository.id; self.downloads = downloads; self.lastModified = lastModified; revision = repository.revision
        license = repository.license; gated = repository.gated; declared = repository.declared
        builds = repository.builds.filter { $0.parts.isEmpty }.map { Build(file: $0.file, bytes: $0.bytes, sha256: $0.sha256) }
    }

    /// Recheck cached listings too, including entries saved before companion filtering.
    public var hubBuilds: [HubBuild] {
        builds.map { HubBuild(file: $0.file, bytes: $0.bytes, sha256: $0.sha256) }
            .filter { $0.plausibleWeights(parameters: declared?.parameters) }
    }
    /// The repository as Hub.download takes it, pinned to the commit that was read.
    public var repository: HubRepository {
        HubRepository(id: id, revision: revision, license: license, gated: gated, builds: hubBuilds, task: declared?.cardTask ?? "", tags: declared?.cardTags ?? [], declared: declared)
    }
}

/// One standalone model in the ranked list.
public struct ModelPick: Equatable {
    public var repository: String
    public var name: String
    public var build: HubBuild
    public var projector: HubBuild?
    public var fit: DownloadFit
    public var toolCalls: Bool
    public var thinking: Bool
    public var downloads: Int = 0

    public var bytes: Int64 { build.bytes + (projector?.bytes ?? 0) }
    public var context: Int {
        switch fit {
        case .justFits(let near): return near
        case .fits(let room): return min(room, 32768)
        default: return 0
        }
    }
    public var estimatedBytes: Int64 { PickSizing.needed(weights: bytes, context: context) }
    public var publisher: String { String(repository.split(separator: "/").first ?? "") }
    /// "unsloth · Q4_K_M · 9.1 GB".
    public var detail: String { [publisher, build.quant.isEmpty ? nil : build.quant, ModelsWords.gb(bytes)].compactMap { $0 }.joined(separator: " · ") }
    public var declares: String { (toolCalls ? "Declares tool calls" : "Tool calls not declared") + (thinking ? " · thinking" : "") }
    public var pictureReader: String { projector == nil ? "No picture reader" : "Picture reader included" }
}

public enum ModelPicks {
    public static func emptyMessage(_ candidates: [PickCandidate]) -> String {
        candidates.isEmpty ? "Couldn’t load model details from Hugging Face. Check your connection and try again."
            : "None of the models checked fit the current budget, even at 4k context. Close other apps and check again."
    }

    /// Publishers whose GGUF conversions are widely used. Picks are read live from their repositories on Hugging
    /// Face; there is no hand-kept list of models.
    public static let publishers = ["ggml-org", "unsloth", "bartowski", "Qwen", "lmstudio-community"]
    /// Bound the number of file inspections independently of the listing size.
    public static let considered = 30
    public static let cacheHours = 24.0

    /// Best quality first; the largest of these that fits with a 16k context is the one sized for this computer.
    static let quality = ["Q8_0", "Q6_K", "Q5_K_M", "Q5_K_S", "Q4_K_M", "Q4_K_S", "IQ4_XS", "IQ4_NL", "Q3_K_L", "Q3_K_M", "IQ3_M"]

    /// A build below Q3_K_M / IQ3_M (IQ1, IQ2, Q2, IQ3_XXS/XS/S, Q3_K_S): never a pick.
    public static func tooLow(_ file: String) -> Bool {
        URL(fileURLWithPath: file).lastPathComponent.uppercased()
            .range(of: #"(TQ1_|TQ2_|IQ1_|IQ2_|Q2_K|Q2_0|IQ3_XXS|IQ3_XS|IQ3_S\b|Q3_K_S\b)"#, options: .regularExpression) != nil
    }

    /// Publishers also put separate prediction heads in an MTP directory. A full model
    /// with integrated prediction layers can still have MTP elsewhere in its name.
    public static func isPredictionHead(_ file: String) -> Bool {
        let parts = file.lowercased().split(separator: "/")
        let base = parts.last ?? ""
        return base.hasPrefix("mtp-") || parts.dropLast().contains("mtp") || base.hasPrefix("draft") || base.hasPrefix("eagle") || base.contains("-draft")
    }

    /// The build of a repository for this computer: the largest single-file build (by the quality order, else MXFP4
    /// or F16 releases) that fits at the chosen context; nil when none does. Never below Q3_K_M / IQ3_M,
    /// so a model that only fits at IQ1/IQ2/Q2 is left out.
    public static func sized(_ builds: [HubBuild], graphics: Int64, context: Int = 16384, extraBytes: Int64 = 0) -> HubBuild? {
        let models = builds.filter { $0.bytes > 0 && !$0.isProjector && !isPredictionHead($0.file) && !tooLow($0.file) }
        let fitting = models.filter { PickSizing.needed(weights: $0.bytes + extraBytes, context: context) <= graphics }
        for quant in quality { if let build = fitting.filter({ $0.quant == quant }).max(by: { $0.bytes < $1.bytes }) { return build } }
        return fitting.max { $0.bytes < $1.bytes }
    }

    /// The projector of a repository: F16, else BF16, else F32, else the smallest (run-fixes.md §4).
    public static func projector(_ builds: [HubBuild]) -> HubBuild? {
        let projectors = builds.filter(\.isProjector)
        if let name = Projector.preferred(projectors.map { ($0.file as NSString).lastPathComponent }.sorted()),
           let named = projectors.first(where: { ($0.file as NSString).lastPathComponent == name }),
           ["f16", "bf16", "f32"].contains(where: { name.lowercased().replacingOccurrences(of: ".gguf", with: "").hasSuffix($0) }) { return named }
        return projectors.min { $0.bytes < $1.bytes }
    }

    /// "Qwen3-Coder-30B-A3B-Instruct" from "unsloth/Qwen3-Coder-30B-A3B-Instruct-GGUF".
    public static func name(_ repository: String) -> String {
        var name = String(repository.split(separator: "/").last ?? "")
        for suffix in ["-GGUF", "-gguf", "_GGUF"] where name.hasSuffix(suffix) { name.removeLast(suffix.count) }
        return name
    }

    // A chat template can explicitly lack native tools. Missing chat metadata alone
    // isn't enough evidence to recommend a base model or a specialist as an assistant.
    static func chatModel(_ id: String, declared: DeclaredAbilities?) -> Bool {
        guard let declared, LocalModel.nonChatRole(name(id)) == nil, !name(id).lowercased().contains("ocr"), ModelAbilities.specialty(declared) == nil,
              ["", "text-generation", "image-text-to-text", "any-to-any"].contains(declared.cardTask ?? ""),
              (declared.contextTrain ?? 16384) >= 4096 else { return false }
        return declared.toolCalls != nil || declared.cardTags?.contains("conversational") == true
    }

    /// Reserve file checks for popular models below 1B and 3B. Stable releases
    /// need no recent edit. Fill unused slots from the overall popularity ranking.
    public static func shortlist(_ listed: [HubModel]) -> [HubModel] {
        var seen = Set<String>()
        let ranked = listed.sorted { $0.downloads != $1.downloads ? $0.downloads > $1.downloads : $0.id < $1.id }
        let eligible = ranked.filter {
            $0.isGGUF && !$0.gated && $0.verdict.hasPrefix("Coding agent") && chatModel($0.id, declared: $0.declared)
                && seen.insert(name($0.id).lowercased().replacingOccurrences(of: #"^([^_]+)_(?=\1)"#, with: "", options: .regularExpression)).inserted
        }
        let tiny = eligible.filter { (1...1_000_000_000).contains($0.declared?.parameters ?? 0) }.prefix(8)
        let small = eligible.filter { (1_000_000_001...3_000_000_000).contains($0.declared?.parameters ?? 0) }.prefix(8)
        var picks = Array(tiny)
        picks.append(contentsOf: small)
        let reserved = Set(picks.map(\.id))
        for model in eligible {
            if picks.count >= considered { break }
            if !reserved.contains(model.id) { picks.append(model) }
        }
        return picks
    }

    /// What the user's own runs say per family: every coding run of local files of that family, added up.
    public static func familyRecords(_ models: [LocalModel], records: [String: ModelRecord]) -> [String: ModelRecord.Coding] {
        var families: [String: ModelRecord.Coding] = [:]
        for model in models {
            guard let coding = records[ModelRecords.key(file: model.path)]?.jobs.coding, coding.runs > 0 else { continue }
            let key = family(model.name)
            guard !key.isEmpty else { continue }
            var total = families[key] ?? ModelRecord.Coding()
            total.runs += coding.runs; total.completed += coding.completed
            families[key] = total
        }
        return families
    }

    /// Fit every candidate before ranking. A smaller context or Mason's action
    /// format can still be useful when a full coding setup won't fit.
    public static func choose(_ candidates: [PickCandidate], graphics: Int64, memory: Int64, families: [String: ModelRecord.Coding] = [:]) -> [ModelPick] {
        var fitting: [ModelPick] = []
        for candidate in candidates where !candidate.gated && chatModel(candidate.id, declared: candidate.declared) {
            let repository = candidate.repository
            let projector = repository.projectorForDownload
            let limit = candidate.declared?.contextTrain
            guard let build = PickSizing.bestFit(repository.builds, graphics: graphics, maxContext: limit, extraBytes: projector?.bytes ?? 0) else { continue }
            let fit = PickSizing.fit(weights: build.bytes + (projector?.bytes ?? 0), graphics: graphics, memory: memory, maxContext: limit)
            fitting.append(ModelPick(repository: candidate.id, name: name(candidate.id), build: build, projector: projector,
                                     fit: fit, toolCalls: candidate.declared?.toolCalls == true, thinking: candidate.declared?.reasoning == true, downloads: candidate.downloads))
        }
        func rank(_ pick: ModelPick) -> (Int, Int, Int, Int) {
            let proven = families[family(pick.name)].map { $0.runs > 0 && $0.completed * 2 >= $0.runs } ?? false
            return (pick.toolCalls ? 1 : 0, min(16384, pick.context), proven ? 1 : 0, pick.downloads)
        }
        return fitting.sorted { rank($0) != rank($1) ? rank($0) > rank($1) : $0.repository < $1.repository }
    }

    // MARK: reading Hugging Face, cached a day

    struct Cache: Codable { var version: Int; var at: Date; var candidates: [PickCandidate] }
    static func cacheFile(_ home: URL) -> URL { home.appendingPathComponent("model-picks.json") }

    /// The candidates read within the last 24 hours, or nil.
    public static func cached(home: URL = DataHome.url, now: Date = Date()) -> [PickCandidate]? {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: cacheFile(home)), let cache = try? decoder.decode(Cache.self, from: data),
              cache.version == 2, now >= cache.at, now.timeIntervalSince(cache.at) < cacheHours * 3600 else { return nil }
        return cache.candidates
    }

    public static func store(_ candidates: [PickCandidate], home: URL = DataHome.url, at: Date = Date()) {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? encoder.encode(Cache(version: 2, at: at, candidates: candidates)) { try? data.write(to: cacheFile(home), options: .atomic) }
    }

    /// Only the shortlist needs detailed file metadata. No weights are fetched.
    public static func read(home: URL = DataHome.url, force: Bool = false, progress: @escaping (String) -> Void = { _ in }) async -> [PickCandidate] {
        if !force, let cached = cached(home: home) { return cached }
        progress("Finding popular GGUF models on Hugging Face…")
        let listed = await withTaskGroup(of: [HubModel].self) { group in
            for publisher in publishers {
                group.addTask { (try? await Hub.byAuthor(publisher)) ?? [] }
            }
            var models: [HubModel] = []
            for await entries in group { models += entries }
            return models
        }
        let shortlist = shortlist(listed)
        var read: [(Int, PickCandidate)] = []
        for start in stride(from: 0, to: shortlist.count, by: 4) {
            if Task.isCancelled { return [] }
            let batch = Array(shortlist.enumerated())[start..<min(shortlist.count, start + 4)]
            progress("Checking model files · \(start) of \(shortlist.count)")
            await withTaskGroup(of: (Int, PickCandidate?).self) { group in
                for (index, model) in batch {
                    group.addTask { (index, (try? await Hub.inspect(model.id)).map { PickCandidate($0, downloads: model.downloads, lastModified: model.lastModified) }) }
                }
                for await (index, candidate) in group { if let candidate { read.append((index, candidate)) } }
            }
        }
        let candidates = read.sorted { $0.0 < $1.0 }.map(\.1)
        if !candidates.isEmpty { store(candidates, home: home) }
        return candidates
    }

    /// A model's family for "Same family you use now": the name up to its size ("qwen3-coder" from Qwen3-Coder-30B-A3B).
    public static func family(_ name: String) -> String {
        let lower = name.lowercased().replacingOccurrences(of: "_", with: "-")
        var parts: [String] = []
        for part in lower.split(separator: "-") {
            if part.range(of: #"^\d+(\.\d+)?[bm]$"#, options: .regularExpression) != nil { break }
            parts.append(String(part))
        }
        return parts.joined(separator: "-")
    }

    /// "✓ Same family you use now: 11 of 14 runs finished" when the model in use is of the pick's family and has runs.
    public static func familyLine(pick: ModelPick, inUse: String?, record: ModelRecord?) -> String? {
        guard let inUse, family(inUse) == family(pick.name), !family(inUse).isEmpty, let coding = record?.jobs.coding, coding.runs > 0 else { return nil }
        return "✓ Same family you use now: \(coding.completed) of \(coding.runs) runs finished"
    }
}

// MARK: what it can do

/// One row of the WHAT IT CAN DO table: the ability, what is declared, and what Mason has seen.
public struct AbilityRow: Equatable {
    public var ability: String
    public var declared: String
    public var proven: String
    /// True for the Looks at pages row of a model without a picture reader: it offers Pick a helper.
    public var offersHelper = false
}

public enum AbilityTable {
    public static func rows(declared: DeclaredAbilities?, readsImages: Bool, record: ModelRecord?) -> [AbilityRow] {
        let coding = record?.jobs.coding ?? ModelRecord.Coding()
        let toolsUsed = record?.tools.values.reduce(0) { $0 + $1.ok } ?? 0
        let failed = record?.tools.values.contains { $0.failed > 0 } ?? false
        let peak = record?.contexts.values.map(\.peakPromptTokens).max() ?? 0
        let looks = record?.jobs.visual ?? ModelRecord.Visual()
        func said(_ value: Bool?) -> String { value == true ? "declared" : value == false ? "not declared" : "—" }
        var rows = [
            AbilityRow(ability: "Calls tools", declared: said(declared?.toolCalls), proven: toolsUsed > 0 ? "proven · \(coding.runs) runs" : failed ? "no successes" : "not yet used"),
            AbilityRow(ability: "Finishes coding requests", declared: "—", proven: coding.runs > 0 ? "\(coding.completed) of \(coding.runs)" : "not yet used"),
            AbilityRow(ability: "Long context", declared: declared?.contextTrain.map { ModelsWords.k($0) + " declared" } ?? "—", proven: peak > 0 ? "proven to \(max(1, peak / 1000))k" : "not yet used"),
            AbilityRow(ability: "Thinking", declared: said(declared?.reasoning), proven: coding.runs > 0 ? "—" : "not yet used"),
        ]
        if readsImages {
            rows.append(AbilityRow(ability: "Looks at pages", declared: "declared", proven: looks.looks > 0 ? "\(looks.yes) of \(looks.looks)" : "not yet used"))
        } else {
            rows.append(AbilityRow(ability: "Looks at pages", declared: "no picture reader", proven: ModelsWords.pickAHelper, offersHelper: true))
        }
        return rows
    }

    /// The plain sentence at the top of the Library detail panel, from the record.
    public static func sentence(_ record: ModelRecord?) -> String {
        guard let record, record.jobs.coding.runs > 0 else { return "Not used yet. This fills in as you use the model." }
        let coding = record.jobs.coding
        var text = "Finished \(coding.completed) of your \(coding.runs) coding run\(coding.runs == 1 ? "" : "s")."
        let wrong = record.tools.values.reduce(0) { $0 + $1.failed }
        if wrong > 0 { text += " \(wrong) tool call\(wrong == 1 ? "" : "s") failed along the way." }
        return text
    }

    /// The detail panel's capability lines: "✓ Tool calls · declared · 6 right, 4 wrong in your runs".
    public static func lines(declared: DeclaredAbilities?, readsImages: Bool, record: ModelRecord?) -> [String] {
        let ok = record?.tools.values.reduce(0) { $0 + $1.ok } ?? 0, failed = record?.tools.values.reduce(0) { $0 + $1.failed } ?? 0
        let tools = declared?.toolCalls == true
            ? "✓ Tool calls · declared · " + (ok + failed > 0 ? "\(ok) right, \(failed) wrong in your runs" : "not used yet")
            : "○ Tool calls · not declared"
        let looks = record?.jobs.visual.looks ?? 0
        let pictures = readsImages ? "✓ Reads pictures · declared · " + (looks > 0 ? "\(record!.jobs.visual.yes) of \(looks) looks agreed" : "not used yet") : "○ Reads pictures · no picture reader"
        let thinking = declared?.reasoning == true ? "✓ Thinking · declared" : "○ Thinking · not declared"
        return [tools, pictures, thinking]
    }
}

// MARK: fit rows in the detail panel

public enum FitRows {
    /// Compare the suggested unified memory budget at common context sizes up to the declared limit.
    public static func rows(_ profile: ModelMemoryProfile, memory: MemoryReading) -> [(size: String, text: String, state: FitState)] {
        let top = min(131072, profile.capacity)
        return Array(Set([8192, 16384, 32768, 65536, top].filter { $0 <= top })).sorted().map { tokens in
            let fit = ModelMemory.assess(profile, memory: memory, context: tokens)
            let text: String
            switch fit.state {
            case .likelyFits: text = "fits"
            case .tight: text = "tight fit"
            case .tooLarge: text = "above budget"
            case .unverified, .waiting: text = "not known"
            }
            return (ModelsWords.k(tokens), text, fit.state)
        }
    }
}

// MARK: connections

/// A server on Engines › Connections.
public struct ConnectionRow: Equatable {
    public var name: String
    public var address: String
    public var models: [String]
    /// Seconds the server took to list its models; nil when it did not answer.
    public var answered: Double?

    /// "127.0.0.1:8099 · Qwen3 Coder 30B", "127.0.0.1:11434 · 3 models".
    public var line: String { address + (remote ? " · remote" : "") + (models.isEmpty ? "" : " · " + (models.count == 1 ? models[0] : "\(models.count) models")) }
    /// On another computer of the local network (harness-parity §15).
    public var remote: Bool { !ModelEndpoint.isLoopback(address.split(separator: ":").dropLast().joined(separator: ":")) }
    public var state: String { answered.map { "● Answered in \(ModelsWords.seconds($0)) s" } ?? ModelsWords.notRunning }
    public var action: String? { answered == nil ? nil : models.count > 1 ? ModelsWords.showModels : ModelsWords.useForCode }

    /// A server the user may add: on this computer, or on the local network (marked remote).
    public static func addable(_ text: String) -> URL? {
        if let url = loopback(text) { return url }
        guard let url = URL(string: text.trimmingCharacters(in: .whitespaces)), ["http", "https"].contains(url.scheme ?? ""), let host = url.host,
              ModelEndpoint.isLocalNetwork(host), url.user == nil, url.query == nil else { return nil }
        return url
    }

    /// Only this computer can be reached: a server is added only at a loopback address.
    public static func loopback(_ text: String) -> URL? {
        guard let url = URL(string: text.trimmingCharacters(in: .whitespaces)), ["http", "https"].contains(url.scheme ?? ""), let host = url.host?.lowercased(),
              ["127.0.0.1", "localhost", "::1", "[::1]"].contains(host) else { return nil }
        return url
    }

    /// The common servers and the ones the user added, each asked for its models now.
    public static func read(added: [String] = Connections.load()) async -> [ConnectionRow] {
        var targets = LocalServers.ports.filter { $0.name != "Mason" }.map { (name: $0.name, url: "http://127.0.0.1:\($0.port)") }
        targets += added.compactMap { text in addable(text).map { (name: loopback(text) == nil ? "Remote" : "Added", url: $0.absoluteString) } }
        return await withTaskGroup(of: (Int, ConnectionRow).self) { group in
            for (index, target) in targets.enumerated() {
                group.addTask {
                    let started = Date()
                    let listed = await OpenAIClient.models(at: target.url)
                    let address = URL(string: target.url).map { ($0.host ?? "") + ($0.port.map { ":\($0)" } ?? "") } ?? target.url
                    return (index, ConnectionRow(name: target.name, address: address, models: listed ?? [], answered: listed == nil ? nil : Date().timeIntervalSince(started)))
                }
            }
            var rows: [(Int, ConnectionRow)] = []
            for await row in group { rows.append(row) }
            return rows.sorted { $0.0 < $1.0 }.map(\.1)
        }
    }
}

/// Servers the user added on Engines or with mason --endpoint, kept in model-connections.json: on this computer, or
/// on the local network (harness-parity §15).
public enum Connections {
    static func file(_ home: URL) -> URL { home.appendingPathComponent("model-connections.json") }

    /// An address the user typed for a model server (mason --endpoint, mason exec --endpoint): one on the local
    /// network is added explicitly by that, then the address is checked as usual.
    public static func explicitlyAdded(_ text: String, home: URL = DataHome.url) throws -> URL {
        if let host = URLComponents(string: text.trimmingCharacters(in: .whitespaces))?.host, !ModelEndpoint.isLoopback(host), ModelEndpoint.isLocalNetwork(host) {
            try add(text, home: home)
        }
        return try ModelEndpoint.validated(text, added: load(home: home))
    }
    public static func load(home: URL = DataHome.url) -> [String] {
        (try? Data(contentsOf: file(home))).flatMap { try? JSONDecoder().decode([String].self, from: $0) } ?? []
    }
    public static func add(_ text: String, home: URL = DataHome.url) throws {
        guard let url = ConnectionRow.addable(text) else { throw MasonError("Use a server on this computer or the local network, such as http://127.0.0.1:8080 or http://192.168.1.4:8080.") }
        var all = load(home: home)
        guard !all.contains(url.absoluteString) else { return }
        all.append(url.absoluteString)
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? JSONEncoder().encode(all) { try? data.write(to: file(home), options: .atomic) }
    }
}

// MARK: a measured reply

/// Test speed: one short reply, timed. The first token and the rate come from the server's own stream.
public struct SpeedReading: Equatable {
    public var answered: Double
    public var firstToken: Double?
    public var tokensPerSecond: Double?
}

public enum ModelSpeed {
    public static let prompt = "Write three sentences about rivers."

    public static func measure(_ model: ChatModel) async throws -> SpeedReading {
        if let client = model as? OpenAIClient { client.extraBody["max_tokens"] = 96 }
        let started = Date()
        var first: Date?
        let reply = try await ModelPurpose.$current.withValue("measure") { try await model.complete(messages: [ChatMessage(role: "user", content: prompt)], tools: []) { _ in if first == nil { first = Date() } } }
        let ended = Date()
        let firstToken = first.map { $0.timeIntervalSince(started) }
        var rate: Double?
        if let written = reply.completionTokens, written > 0 {
            let writing = ended.timeIntervalSince(first ?? started)
            if writing > 0.05 { rate = Double(written) / writing }
        }
        return SpeedReading(answered: ended.timeIntervalSince(started), firstToken: firstToken, tokensPerSecond: rate)
    }
}

/// Where a model download stands, for the Models header's Downloads button, its list and Discover's file table.
public enum DownloadJobState: Equatable, Sendable {
    case running(fraction: Double)
    case queued
    case paused
    /// It stopped on an error (the network, a file that did not match): Retry or Cancel.
    case attention
    /// Finished within the last minute: Ready · Use.
    case finished
}

/// The words of the Downloads button and list (docs/design/models-page.md), the same on every platform.
public enum DownloadsWords {
    public static let title = "Downloads"
    public static let retry = "Retry", use = "Use", ready = "Ready"

    /// The header button: the running download's chip ("Downloading <name> · <n>%", "· +<k> more" with others
    /// running or waiting), else "Downloads · 1 needs attention" (or "<n> need attention"), "Downloads · <n> paused" or "Ready · <name>";
    /// nil when there is no download, and the button is hidden.
    public static func button(running: (name: String, fraction: Double)?, more: Int = 0, paused: Int, attention: Int, ready: String?) -> String? {
        if let running { return ModelsWords.downloadingChip(running.name, fraction: running.fraction) + (more > 0 ? " · +\(more) more" : "") }
        if attention > 0 { return "Downloads · \(attention) \(attention == 1 ? "needs" : "need") attention" }
        if paused > 0 { return "Downloads · \(paused) paused" }
        if let ready { return "Ready · \(ready)" }
        return nil
    }

    /// Discover's "On this PC" cell for a file in the downloads: "Downloading · 42%", "Queued", "Paused", "Needs attention".
    public static func cell(_ state: DownloadJobState) -> String {
        switch state {
        case .running(let fraction): return "Downloading · \(Int((fraction * 100).rounded()))%"
        case .queued: return "Queued"
        case .paused: return "Paused"
        case .attention: return "Needs attention"
        case .finished: return ready
        }
    }

    /// A row's line in the Downloads list: "<a> of <b> GB · <speed> · <time> left" while it runs, else its state.
    public static func line(_ state: DownloadJobState, received: Int64, total: Int64, bytesPerSecond: Double? = nil) -> String {
        switch state {
        case .running: return ModelsWords.downloadLine(done: received, total: total, bytesPerSecond: bytesPerSecond)
        case .queued: return "Queued · starts when the one before it finishes"
        case .paused: return PartialDownloads.pausedLine(received: received, total: total)
        case .attention: return "Needs attention · stopped at " + ModelsWords.number(received) + " of " + ModelsWords.gb(total)
        case .finished: return "Ready · " + ModelsWords.gb(total)
        }
    }
}
