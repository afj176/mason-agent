import Foundation

// The lists on the Models page and in the title bar (docs/design/models-page.md): every model file with what the lists
// say about it, and what Hugging Face offers. Rows are built off the main thread, because they read files.

/// One model file as the dropdown, the title bar and Files and folders show it.
public struct ModelRow: Equatable, Identifiable {
    public var path: String
    public var name: String
    public var quant: String
    public var bytes: Int64
    public var fit: ContextFit
    public var readsImages: Bool
    /// The Reads images and Coding test columns.
    public var images: String
    public var test: String
    /// Why Mason can't run the file; nil for one it can.
    public var why: String?
    public var id: String { path }
    public var runnable: Bool { why == nil }
    public var size: String { ModelsWords.gb(bytes) }

    /// Every file, the ones Mason can run first. The context that fits is counted as if picking the model stopped the
    /// one in use.
    public static func list(_ models: [LocalModel], declared: [String: DeclaredAbilities], profiles: [String: ModelMemoryProfile],
                            memory: CardMemory, inUse: String?, home: URL = DataHome.url) -> [ModelRow] {
        let records = ModelRecords.load(home: home).models
        let rows = models.map { model -> ModelRow in
            let why = model.cannotRun, said = declared[model.path]
            let reading = memory.reading(stopping: [model.path, inUse].compactMap { $0 })
            return ModelRow(path: model.path, name: model.displayName, quant: model.quantization, bytes: model.bytes,
                            fit: why == nil ? ContextFit.of(profiles[model.path] ?? ModelMemory.read(model), memory: reading) : .none,
                            readsImages: why == nil && ModelAbilities.readsImages(server: nil, file: said),
                            images: AbilityMarks.images(model, declared: said),
                            test: CodingTestWords.cell(model, record: records[ModelRecords.key(file: model.path)]), why: why)
        }
        return rows.filter(\.runnable) + rows.filter { !$0.runnable }
    }

    /// The rows every word typed appears in, by name, quantisation or folder.
    public static func matching(_ rows: [ModelRow], _ text: String, imagesOnly: Bool = false) -> [ModelRow] {
        let words = text.lowercased().split(separator: " ")
        return rows.filter { row in
            let said = "\(row.name) \(row.quant) \(row.path)".lowercased()
            return (!imagesOnly || row.readsImages) && words.allSatisfy { said.contains($0) }
        }
    }
}

/// One repository under "On Hugging Face", with the build that suits this Mac.
public struct HubRow: Equatable, Identifiable {
    public static let heading = "On Hugging Face"
    public static let footnote = "One model runs at a time. Picking one doesn't load it yet."

    public var repository: HubRepository
    public var build: HubBuild?
    public var fit: ContextFit
    public var why: String
    public var id: String { repository.id }
    public var name: String { ModelPicks.name(repository.id) }
    /// "Up to 16K · Calls tools, thinks".
    public var line: String { build == nil ? why : fit.text + " · " + why }
    /// What a build downloads: its weights and, when the model reads images, the file that lets it.
    public func bytes(_ build: HubBuild) -> Int64 { build.bytes + (repository.projectorForDownload?.bytes ?? 0) }
    /// "Get · 9.1 GB"; nil when there is nothing to download here.
    public var get: String? { repository.gated ? nil : build.map { "Get · \(ModelsWords.gb(bytes($0)))" } }
    public var builds: [HubBuild] { HubRow.builds(repository) }
    /// The files that hold a model's weights, without the small companions some repositories add.
    static func builds(_ repository: HubRepository) -> [HubBuild] {
        repository.builds.filter { !$0.isProjector && $0.plausibleWeights(parameters: repository.declared?.parameters) }
    }

    public init(_ repository: HubRepository, asked: String = "", best: Bool = false, graphics: Int64, memory: Int64) {
        self.repository = repository
        let builds = HubRow.builds(repository), extra = repository.projectorForDownload?.bytes ?? 0
        let limit = repository.declared?.contextTrain
        let wanted = asked.uppercased().split(separator: " ").map(String.init)
        // The size the user typed, else the best one that fits, else the smallest worth having.
        build = builds.first { wanted.contains($0.variant) || wanted.contains($0.quant) }
            ?? PickSizing.bestFit(builds, graphics: graphics, maxContext: limit, extraBytes: extra)
            ?? builds.first { !$0.helpsAnother && !ModelPicks.tooLow($0.file) } ?? builds.first { !$0.helpsAnother } ?? builds.first
        fit = build.map { HubRow.fit($0, extra: extra, limit: limit, graphics: graphics, memory: memory) } ?? .none
        if build == nil { why = "No file here that Mason can run" }
        else if repository.gated { why = "Ask for access on its page first" }
        else if best { why = "Best fit for this Mac" }
        else {
            var can: [String] = []
            if repository.declared?.toolCalls == true { can.append("calls tools") }
            if repository.declared?.thinks == true { can.append("thinks") }
            if repository.readsImages || repository.declared?.vision == true { can.append("reads images") }
            why = can.isEmpty ? "Doesn't say what it can do" : can.joined(separator: ", ").prefix(1).uppercased() + can.joined(separator: ", ").dropFirst()
        }
    }

    /// The context a file that is not here yet would fit with, from its size alone.
    public static func fit(_ build: HubBuild, extra: Int64, limit: Int?, graphics: Int64, memory: Int64) -> ContextFit {
        switch PickSizing.fit(weights: build.bytes + extra, graphics: graphics, memory: memory, maxContext: limit) {
        case .fits(let room), .justFits(let room): return ContextFit(text: "Up to \(ModelMemory.label(room))", tone: .fits)
        case .spills: return ContextFit(text: "Spills at \(ModelMemory.label(min(ContextSizes.codingFloor(), limit ?? ContextSizes.undeclaredTop)))", tone: .spills)
        case .tooLarge: return ContextFit(text: "Too big for this Mac", tone: .spills)
        }
    }
    /// "Q4_K_M · 9.1 GB · Up to 32K", in the menu of sizes.
    public func choice(_ build: HubBuild, graphics: Int64, memory: Int64) -> String {
        let label = build.variant.isEmpty ? ((build.file as NSString).lastPathComponent as NSString).deletingPathExtension : build.variant
        let fit = HubRow.fit(build, extra: repository.projectorForDownload?.bytes ?? 0, limit: repository.declared?.contextTrain, graphics: graphics, memory: memory)
        return "\(label) · \(ModelsWords.gb(bytes(build))) · \(fit.text)"
    }

    static let shown = 8
    /// The most downloaded repositories a search finds that have files Mason can run, each with its sizes. A size in
    /// the text ("qwen3 q8_0") chooses the file and is not searched for.
    public static func search(_ text: String) async throws -> [HubRepository] {
        let found = try await Hub.search(searchText(text)).filter { $0.isGGUF && $0.verdict.hasPrefix("Coding agent") }.prefix(shown)
        return await withTaskGroup(of: (Int, HubRepository?).self) { group in
            for (index, model) in found.enumerated() { group.addTask { (index, try? await Hub.inspect(model.id)) } }
            var read: [(Int, HubRepository)] = []
            for await (index, repository) in group { if let repository { read.append((index, repository)) } }
            return read.sorted { $0.0 < $1.0 }.map(\.1)
        }
    }
    static func searchText(_ text: String) -> String {
        let words = text.split(separator: " ").map(String.init)
        let names = words.filter { HubBuild(file: $0 + ".gguf", bytes: 0, sha256: "").variant != $0.uppercased() }
        return (names.isEmpty ? words : names).joined(separator: " ")
    }
    /// The same search on Hugging Face's own page, for everything not shown here.
    public static func page(_ text: String) -> URL? {
        var parts = URLComponents(string: "https://huggingface.co/models")
        parts?.queryItems = [URLQueryItem(name: "library", value: "gguf"), URLQueryItem(name: "search", value: searchText(text))]
        return parts?.url
    }
}

/// Where the runtime stands, in one line: "llama.cpp b13019 · Metal · up to date".
public enum EngineWords {
    public static func line(installed: Bool, build: String?, update: String?, current: Bool) -> String {
        guard installed else { return "llama.cpp is not installed yet" }
        var parts = ["llama.cpp" + (build.map { " " + $0 } ?? ""), LlamaRuntime.backend]
        if let update { parts.append("\(update) is out") } else if current { parts.append("up to date") }
        return parts.joined(separator: " · ")
    }
}
