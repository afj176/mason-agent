import Foundation

// The Models page (docs/design/models-page.md): its words, and the decisions that do not need a window: the folders
// models are in, how a download would fit this computer, ranked picks, connections and downloads. The card itself is
// in ModelCard.swift. The app and the mason command line both read these, so they say the same thing.

// MARK: words

/// Words that appear on the page and in the command line exactly as the boards draw them.
public enum ModelsWords {
    public static let title = "Models"
    public static let picksFootnote = "Mason favors declared tool calls, room for 16k context and models that worked well here. Below 16k, try short questions or small edits. Models without declared tools use Mason’s action format and may miss steps."
    public static let noModel = "No model is loaded"
    /// What /roles answers, for anyone who types it by habit.
    public static let oneModel = "Mason uses one model. Pick it with /model."
    public static let tooLargeForThisPC = "Above estimated capacity"
    public static let chooseMyOwn = "Choose my own…"
    public static let addServer = "Add a server…"
    public static let openLog = "Open log"
    public static let managedByMason = "managed by Mason"
    public static let notRunning = "○ Not running"
    public static let use = "Use", showModels = "Show models"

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
    public static func k(_ tokens: Int) -> String { ContextSizes.label(tokens).replacingOccurrences(of: "K", with: "k") }

    /// "0.4" seconds, "12" from ten on.
    public static func seconds(_ value: Double) -> String { value < 10 ? String(format: "%.1f", value) : String(Int(bounded: value.rounded())) }

    /// "131 tok/s", or "8.4 tok/s" under ten.
    public static func speed(_ tokensPerSecond: Double) -> String {
        tokensPerSecond >= 9.95 ? "\(Int(bounded: tokensPerSecond.rounded())) tok/s" : String(format: "%.1f tok/s", tokensPerSecond)
    }

    static func number(_ bytes: Int64) -> String { String(format: "%.1f", Double(bytes) / 1_073_741_824) }

    /// "<a> of <b> GB · <speed> · <time> left" for a download in progress. The panel leaves the speed to Files.
    public static func downloadLine(done: Int64, total: Int64, bytesPerSecond: Double?, speed: Bool = true) -> String {
        var line = "\(number(done)) of \(gb(total))"
        if let rate = bytesPerSecond, rate > 0 {
            if speed { line += " · \(Int(bounded: (rate / 1_048_576).rounded())) MB/s" }
            let left = Double(max(0, total - done)) / rate
            line += " · " + (left >= 60 ? "\(Int(bounded: (left / 60).rounded())) min left" : "\(Int(bounded: left.rounded())) s left")
        }
        return line
    }

    /// "Checked 2 minutes ago", with what the look found: "Checked just now · 1 new".
    public static func checked(secondsAgo: Int, added: Int, removed: Int) -> String {
        func ago(_ count: Int, _ unit: String) -> String { "\(count) \(unit)\(count == 1 ? "" : "s") ago" }
        var said = ["Checked " + (secondsAgo < 45 ? "just now" : secondsAgo < 3600 ? ago(max(1, (secondsAgo + 30) / 60), "minute") : ago(secondsAgo / 3600, "hour"))]
        if added > 0 { said.append("\(added) new") }
        if removed > 0 { said.append("\(removed) gone") }
        return said.joined(separator: " · ")
    }

}

// MARK: places

/// Folders the user added to the library and files they removed from it, kept in model-places.json.
public struct LibraryPlaces: Codable, Equatable {
    public var folders: [String] = []
    public var includeCommon = true
    public var destination: String?
    public var previousDownloads: [String] = []
    public init() {}
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        folders = c.value(.folders, [])
        includeCommon = c.value(.includeCommon, true)
        destination = try c.decodeIfPresent(String.self, forKey: .destination)
        previousDownloads = c.value(.previousDownloads, [])
    }

    /// Where new downloads go.
    public var downloadFolder: URL {
        if let destination, destination.hasPrefix("/") { return URL(fileURLWithPath: destination) }
        return DataHome.url.appendingPathComponent("Models")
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

    public static func change(_ action: String, _ value: String, home: URL = DataHome.url) throws {
        let file = file(home)
        var places = try FileManager.default.fileExists(atPath: file.path) ? JSONDecoder().decode(Self.self, from: Data(contentsOf: file)) : Self()
        let folder = URL(fileURLWithPath: value).standardizedFileURL
        let path = folder.path
        switch action {
        case "common" where ["on","off"].contains(value):
            places.includeCommon = value == "on"
        case "remove" where !value.isEmpty:
            places.folders.removeAll { $0 == path }
        case "add", "downloads":
            var directory: ObjCBool = false
            guard !value.isEmpty, FileManager.default.fileExists(atPath: path, isDirectory: &directory), directory.boolValue else { throw MasonError("Choose an existing folder.") }
            if action == "add" {
                if !places.folders.contains(path) { places.folders.append(path) }
            } else {
                let old = places.destination ?? home.appendingPathComponent("Models").path
                guard old != path else { return }
                guard PartialDownloads.list(folder: URL(fileURLWithPath: old)).isEmpty else { throw MasonError("Finish or cancel pending downloads first.") }
                if !places.previousDownloads.contains(path), try !FileManager.default.contentsOfDirectory(atPath: path).isEmpty {
                    throw MasonError("Choose an empty folder for Mason downloads.")
                }
                places.previousDownloads.removeAll { $0 == path }
                places.previousDownloads.append(old)
                places.destination = path
            }
        default: throw MasonError("Use /models folders [add PATH | remove PATH | downloads PATH | common on|off].")
        }
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try JSONEncoder().encode(places).write(to: file, options: .atomic)
    }

}

/// One row in the left column of Files.
public struct LibraryFolder: Equatable, Identifiable {
    public enum Kind: Equatable { case all, mason, earlier, usual, added }
    public var kind: Kind
    public var name: String
    /// nil for All models.
    public var path: String?
    public var count = 0
    public var bytes: Int64 = 0
    public var id: String { path ?? "" }
    public static let masons = "Mason's folder"

    /// "7 models · 96.2 GB".
    public var line: String { count == 0 ? "No models yet" : "\(count) model\(count == 1 ? "" : "s") · \(ModelsWords.gb(bytes))" }
    public func holds(_ file: String) -> Bool { path.map { file.hasPrefix($0.hasSuffix("/") ? $0 : $0 + "/") } ?? true }

    /// All models, Mason's folder, an earlier download folder that still holds models, the usual places where
    /// something was found, then every folder the user added, found anything or not.
    public static func list(_ models: [LocalModel], places: LibraryPlaces = .load(), folders: [(name: String, url: URL)] = ModelLibrary.commonFolders()) -> [LibraryFolder] {
        let models = models.filter { $0.role != .projector }
        var rows = [LibraryFolder(kind: .all, name: "All models")]
        for (index, folder) in folders.enumerated() where !rows.contains(where: { $0.path == folder.url.path }) {
            let kind: Kind = index == 0 ? .mason : places.folders.contains(folder.url.path) ? .added : places.previousDownloads.contains(folder.url.path) ? .earlier : .usual
            rows.append(LibraryFolder(kind: kind, name: kind == .mason ? masons : folder.name, path: folder.url.path))
        }
        for index in rows.indices {
            let held = models.filter { rows[index].holds($0.path) }
            rows[index].count = held.count; rows[index].bytes = held.reduce(0) { $0 + $1.bytes }
        }
        return rows.filter { $0.count > 0 || [.all, .mason, .added].contains($0.kind) }
    }

    /// "2 vision files load with their models, 1.8 GB together.", under the table. They are not models of their own.
    public static func visionFiles(_ models: [LocalModel], in folder: LibraryFolder?) -> String? {
        let files = models.filter { $0.role == .projector && (folder?.holds($0.path) ?? true) }
        guard !files.isEmpty else { return nil }
        let size = ModelsWords.gb(files.reduce(0) { $0 + $1.bytes })
        return files.count == 1 ? "1 vision file loads with its model, \(size)." : "\(files.count) vision files load with their models, \(size) together."
    }

    /// "3 models · 53.8 GB" for all of them, or that Mason is looking or found none.
    public static func headline(_ rows: [LibraryFolder], looked: Bool) -> String {
        if let all = rows.first, all.count > 0 { return all.line }
        return looked ? "No models yet" : "Looking for models…"
    }

    /// "7 models · 96.2 GB in 2 folders", above the files in the terminal.
    public static func summary(_ rows: [LibraryFolder]) -> String {
        guard let all = rows.first, all.count > 0 else { return "No models yet" }
        let holding = rows.dropFirst().filter { $0.count > 0 }.count
        return all.line + " in \(holding) folder\(holding == 1 ? "" : "s")"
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
    /// The sizes a file that is not here yet is judged at: up to what it declares, or up to 32K when it says nothing.
    public static func ladder(_ maxContext: Int?) -> [Int] { ContextSizes.ladder(upTo: maxContext ?? ContextSizes.undeclaredTop) }

    /// About how much memory a file needs at a context size: the weights, a working allowance, and a cache that grows
    /// with the context. It is an estimate before the file's header can be read, so every sentence built on it says
    /// "about" or names a fit, never an exact figure.
    public static func needed(weights: Int64, context: Int) -> Int64 {
        let w = Double(weights)
        // The cache is counted as a tenth of the weights, and at least 1 GiB, for every 16,384 tokens.
        let perSixteenK = max(1.0 * gib, w * 0.1)
        return Int64(bounded: w * 1.05 + 0.5 * gib + perSixteenK * Double(context) / 16384)
    }

    /// The fit of a file of `weights` bytes against `graphics` bytes models can use and `memory` bytes of the computer.
    public static func fit(weights: Int64, graphics: Int64, memory: Int64, maxContext: Int? = nil) -> DownloadFit {
        let sizes = ladder(maxContext), floor = ContextSizes.codingFloor()
        if let room = sizes.last(where: { needed(weights: weights, context: $0) <= graphics }) {
            return room >= floor ? .fits(room: room) : .justFits(near: room)
        }
        if needed(weights: weights, context: min(floor, sizes.last ?? floor)) <= memory { return .spills }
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

    /// The fit cell of a file that is not here yet: "● Likely fits · 32k context".
    public static func fileCell(_ fit: DownloadFit) -> String {
        switch fit {
        case .fits(let room): return "● Likely fits · \(ModelsWords.k(room)) context"
        case .justFits(let near): return "◐ Just fits · keep context near \(ModelsWords.k(near))"
        case .spills: return "◐ Above suggested budget"
        case .tooLarge: return "● " + ModelsWords.tooLargeForThisPC
        }
    }

    /// Prefer the coding floor, then try shorter contexts before giving up. Respect the model's own limit.
    public static func bestFit(_ builds: [HubBuild], graphics: Int64, maxContext: Int? = nil, extraBytes: Int64 = 0) -> HubBuild? {
        let floor = ContextSizes.codingFloor()
        for context in ContextSizes.ladder(upTo: min(maxContext ?? floor, floor)).reversed() {
            if let build = ModelPicks.sized(builds, graphics: graphics, context: context, extraBytes: extraBytes) { return build }
        }
        return nil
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
        case .fits(let room): return room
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
            : "None of the models checked fit the current budget, even with a small context. Close other apps and check again."
    }

    /// Publishers whose GGUF conversions are widely used. Picks are read live from their repositories on Hugging
    /// Face; there is no hand-kept list of models.
    public static let publishers = ["ggml-org", "unsloth", "bartowski", "Qwen", "lmstudio-community"]
    /// Bound the number of file inspections independently of the listing size.
    public static let considered = 30
    public static let cacheHours = 24.0

    /// Best quality first; the largest of these that fits at the coding floor is the one sized for this computer.
    static let quality = ["Q8_0", "Q6_K", "Q5_K_M", "Q5_K_S", "Q4_K_M", "Q4_K_S", "IQ4_XS", "IQ4_NL", "Q3_K_L", "Q3_K_M", "IQ3_M"]

    /// A build below Q3_K_M / IQ3_M (IQ1, IQ2, Q2, IQ3_XXS/XS/S, Q3_K_S): never a pick.
    public static func tooLow(_ file: String) -> Bool {
        URL(fileURLWithPath: file).lastPathComponent.uppercased()
            .range(of: #"(TQ1_|TQ2_|IQ1_|IQ2_|Q2_K|Q2_0|IQ3_XXS|IQ3_XS|IQ3_S\b|Q3_K_S\b)"#, options: .regularExpression) != nil
    }

    private static let helperWord = #"(^|[-_.])(dspark|draft|eagle3?|dflash)($|[-_.])"#
    /// Publishers also put separate prediction heads in an MTP directory. A full model
    /// with integrated prediction layers can still have MTP elsewhere in its name.
    public static func isPredictionHead(_ file: String) -> Bool {
        let parts = file.lowercased().split(separator: "/")
        let base = parts.last ?? ""
        if base.range(of: helperWord, options: .regularExpression) != nil { return true }
        return base.hasPrefix("mtp-") || parts.dropLast().contains("mtp") || base.hasPrefix("draft") || base.hasPrefix("eagle") || base.contains("-draft")
    }

    /// The build of a repository for this computer: the largest single-file build (by the quality order, else MXFP4
    /// or F16 releases) that fits at the chosen context; nil when none does. Never below Q3_K_M / IQ3_M,
    /// so a model that only fits at IQ1/IQ2/Q2 is left out.
    public static func sized(_ builds: [HubBuild], graphics: Int64, context: Int = ContextSizes.codingFloor(), extraBytes: Int64 = 0) -> HubBuild? {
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

    // A chat template can lack native tools; `reasoning` is only set when there is one. Missing chat metadata alone
    // isn't enough evidence to recommend a base model or a specialist as an assistant.
    static func chatModel(_ id: String, declared: DeclaredAbilities?) -> Bool {
        guard let declared, LocalModel.nonChatRole(name(id)) == nil, !name(id).lowercased().contains("ocr"), ModelAbilities.specialty(declared) == nil,
              ["", "text-generation", "image-text-to-text", "any-to-any"].contains(declared.cardTask ?? ""),
              declared.contextTrain.map({ $0 >= ContextSizes.smallest * 2 }) ?? true else { return false }
        return declared.toolCalls != nil || declared.reasoning != nil || declared.cardTags?.contains("conversational") == true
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
            return (pick.toolCalls ? 1 : 0, min(ContextSizes.codingFloor(), pick.context), proven ? 1 : 0, pick.downloads)
        }
        return fitting.sorted { rank($0) != rank($1) ? rank($0) > rank($1) : $0.repository < $1.repository }
    }

    // MARK: reading Hugging Face, cached a day

    /// The version changes with how a template is read, so an entry saved with the older answer is read again.
    struct Cache: Codable { var version: Int; var at: Date; var candidates: [PickCandidate] }
    static func cacheFile(_ home: URL) -> URL { home.appendingPathComponent("model-picks.json") }

    /// The candidates read within the last 24 hours, or nil.
    public static func cached(home: URL = DataHome.url, now: Date = Date()) -> [PickCandidate]? {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: cacheFile(home)), let cache = try? decoder.decode(Cache.self, from: data),
              cache.version == 3, now >= cache.at, now.timeIntervalSince(cache.at) < cacheHours * 3600 else { return nil }
        return cache.candidates
    }

    public static func store(_ candidates: [PickCandidate], home: URL = DataHome.url, at: Date = Date()) {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.sortedKeys]
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? encoder.encode(Cache(version: 3, at: at, candidates: candidates)) { try? data.write(to: cacheFile(home), options: .atomic) }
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

public enum AbilityTable {
    /// The plain sentence at the top of a model's details, from the record.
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
    /// Compare the suggested unified memory budget at the sizes the card's chips show: the best fit, its neighbours
    /// and the most the model holds.
    public static func rows(_ profile: ModelMemoryProfile, memory: MemoryReading, record: ModelRecord? = nil) -> [(size: String, text: String, state: FitState)] {
        let best = ContextSizes.bestFit(profile, memory: memory, record: record).tokens
        return ContextSizes.chips(ContextSizes.ladder(profile), best: best).map { tokens in
            let fit = ModelMemory.assess(profile, memory: memory, context: tokens)
            let text: String
            switch fit.state {
            case .likelyFits: text = "fits"
            case .tight: text = "just fits"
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
    public var action: String? { answered == nil ? nil : models.count > 1 ? ModelsWords.showModels : ModelsWords.use }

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

    /// It answered, or the user added it: the ones worth a row on the Engine page.
    public var shown: Bool { answered != nil || added }
    public var added: Bool { ConnectionRow.addedNames.contains(name) }
    static let addedNames = ["Added", "Remote"]
    /// The servers on this Mac that answered, by name: "LM Studio, Ollama"; empty when there are none.
    public static func names(_ rows: [ConnectionRow]) -> String {
        var names: [String] = []
        for row in rows where row.answered != nil && !row.remote {
            let name = row.added ? row.address : row.name
            if !names.contains(name) { names.append(name) }
        }
        return names.joined(separator: ", ")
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

/// Test speed: one short reply. The rate is the one the server itself timed; nil when it did not say.
public struct SpeedReading: Equatable {
    public var answered: Double
    public var tokensPerSecond: Double?
    public init(answered: Double, tokensPerSecond: Double? = nil) {
        self.answered = answered; self.tokensPerSecond = tokensPerSecond
    }
}

public enum ModelSpeed {
    /// The same request on every platform, so a speed means the same thing wherever it was measured.
    public static let prompt = "Write three short sentences about building a web page."
    public static let maxTokens = 160

    /// Said when the reply came but its server gave no speed, as on Windows and Linux.
    public static let unsaid = "It answered, but didn’t say how fast."
    /// Said when the reply never came.
    public static let failed = "The speed test didn’t finish."

    /// What follows the state of the model in use on its card: " · testing speed" while Test speed runs, else the
    /// speed kept on its record (" · 131 tok/s"), so it is still there after a restart. Empty when never measured.
    public static func mark(testing: Bool, record: ModelRecord?) -> String {
        if testing { return " · testing speed" }
        guard let speed = record?.speed?.tokensPerSecond, speed > 0 else { return "" }
        return " · " + ModelsWords.speed(speed)
    }

    public static func measure(_ model: ChatModel) async throws -> SpeedReading {
        if let client = model as? OpenAIClient { client.extraBody["max_tokens"] = maxTokens }
        let started = Date()
        let reply = try await ModelPurpose.$current.withValue("measure") { try await model.complete(messages: [ChatMessage(role: "user", content: prompt)], tools: []) { _ in } }
        // Only the server's own timing counts, as on Windows and Linux: it leaves out the wait before the first word.
        return SpeedReading(answered: Date().timeIntervalSince(started), tokensPerSecond: reply.tokensPerSecond)
    }
}

/// Where a model download stands, on Files and in the dropdown's Hugging Face rows.
public enum DownloadJobState: Equatable, Sendable {
    case running(fraction: Double)
    case queued
    case paused
    /// It stopped on an error (the network, a file that did not match): Retry or Cancel.
    case attention
    /// Finished within the last minute: Ready · Use.
    case finished
}

/// The words of the downloads (docs/design/models-page.md), the same on every platform.
public enum DownloadsWords {
    public static let title = "Downloads"
    public static let retry = "Retry", use = "Use", ready = "Ready", stopped = "Stopped"

    /// One file in the downloads: "Downloading · 42%", "Queued", "Paused", "Needs attention".
    public static func cell(_ state: DownloadJobState) -> String {
        switch state {
        case .running(let fraction): return "Downloading · \(Int(bounded: (fraction * 100).rounded()))%"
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
