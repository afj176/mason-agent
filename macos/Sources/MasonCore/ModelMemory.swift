import Foundation

// How much memory a model needs at a given context length, read from its metadata only (never its tensor data),
// and whether that fits the memory free now. The app's Ladder panel and the command line's /models flow both use
// it, so the numbers and words are the same in both. The maths follows Mason for Windows (ModelMemory.cs).

/// What a model needs: its weights, the KV cache per token of context and the runtime's working memory.
public struct ModelMemoryProfile: Equatable, Codable {
    /// The file consumes hidden states from layers of a separate target model.
    public var requiresTargetModel = false
    /// The header names an architecture but none of a language model's sizes, as image-model files do.
    public var notChat = false
    public var blocks = 0
    public var windowBytes = 0.0
    public var projectorBytes = 0.0
    public var experts = false
    public var scoped = false
    public var observations: [FitObservation] = []
    /// The weights in this Mac's memory, the copy of a shared output table (`tiedBytes`) included.
    public var weightBytes: Double
    /// The weights were added up from the file's list of tensors, not taken from its size.
    public var weightsKnown = false
    /// The part of the weights that is a second copy of the token table, which only the graphics need.
    public var tiedBytes = 0.0
    /// The tables llama.cpp keeps on the processor. On a Mac they are in the same memory, so the weights include them.
    public var hostBytes = 0.0
    /// What each layer weighs; empty when that isn't known.
    public var layerBytes: [Double] = []
    /// How many numbers the model has and the bits for each in its layers, from the file's list of tensors; 0 when it doesn't say.
    public var numbers = 0.0, layerBits = 0.0
    /// docs/design/repeating-replies.md §2: a model this small, with this few bits, no longer follows instructions. A large one
    /// with as few still does.
    public static let smallNumbers = 10e9, fewBits = 3.0
    public var squeezedTooFar: Bool { numbers > 0 && numbers < Self.smallNumbers && layerBits > 0 && layerBits < Self.fewBits }
    /// The settings the author recommends (general.sampling), by the name a request has for them.
    public var sampling: [String: Double] = [:]
    public var kvBytesPerToken: Double
    public var workspaceBytes: Double
    public var workspacePerToken: Double
    /// The model's declared context capacity, or 4096 when it declares none.
    public var maxContext: Int
    public var contextDeclared: Bool
    /// Why there is no estimate of context memory. The weights may still be known.
    public var unknownReason: String?
    public var architecture: String
    /// How the estimate was made, for the explanation.
    public var basis: String
    /// The parameter count the file declares, such as "7.6B"; empty when it says nothing.
    public var sizeLabel: String
    /// The exact parameter count in general.parameter_count, when the file has it.
    public var parameterCount: Double? = nil
    /// The chat templates the file has, one after the other: tokenizer.chat_template and the named ones, such as
    /// tokenizer.chat_template.tool_use, which the engine uses for tools.
    public var chatTemplate: String? = nil
    /// The GGUF general.file_type (llama.cpp's quantisation of the file), when the file has it.
    public var fileType: Int? = nil
    /// What a companion file's header says it reads; nil when it says nothing.
    public var companionVision: Bool? = nil
    public var companionAudio: Bool? = nil
    /// Exact needs in bytes from the engine's own tool (ModelNeeds), by cache format ("cpu" for the processor) and size.
    public var needs: [String: [Int: Double]] = [:]
    /// Which of `needs` counts for the settings this profile stands for (CachePlan.configured).
    public var needName = "f16"
    /// The file's own prediction layers, which `layerBytes` and the weights leave out; nil when it has none.
    public var prediction: Prediction? = nil
    /// The micro-batch they work with; 0 while they aren't used. (Not optional, so profiles kept before there was one are
    /// read again.)
    var predictionBatch = 0
    /// A Transformers folder, whose server keeps no prompts; nil for a model llama.cpp runs.
    public var transformers: Bool? = nil

    /// The same model on the processor, for which the engine has its own figures.
    public var onProcessor: ModelMemoryProfile { var other = withoutCopy; other.needName = ModelNeeds.processorName; return other }
    /// The processor uses the token table itself for the output, so there is no copy of it.
    var withoutCopy: ModelMemoryProfile { var other = self; other.weightBytes -= tiedBytes; other.tiedBytes = 0; return other }

    /// The weights on the graphics with `-ngl layers`: the output and the last layers but one. nil when the layers' own
    /// sizes aren't known.
    func chipBytes(layers: Int) -> Double? {
        guard layers > 0, layers <= blocks, layerBytes.count == blocks else { return nil }
        let output = weightBytes - hostBytes - layerBytes.reduce(0, +)
        return output + layerBytes.suffix(layers - 1).reduce(0, +)
    }

    /// What the engine says a size takes, with the companion file beside it: a measured size, or one on the straight
    /// line between the two measured ones around it. nil outside them.
    public func exactBytes(_ tokens: Int) -> Double? {
        guard let figures = needs[needName] else { return nil }
        if let known = figures[tokens] { return known + projectorBytes }
        guard let below = figures.keys.filter({ $0 < tokens }).max(), let above = figures.keys.filter({ $0 > tokens }).min(),
              let low = figures[below], let high = figures[above] else { return nil }
        return low + (high - low) * Double(tokens - below) / Double(above - below) + projectorBytes
    }

    public init(weightBytes: Double, kvBytesPerToken: Double, workspaceBytes: Double, workspacePerToken: Double = 0, maxContext: Int, contextDeclared: Bool = true,
                unknownReason: String? = nil, architecture: String = "", basis: String = "", sizeLabel: String = "") {
        self.weightBytes = weightBytes; self.kvBytesPerToken = kvBytesPerToken; self.workspaceBytes = workspaceBytes; self.workspacePerToken = workspacePerToken
        self.maxContext = maxContext; self.contextDeclared = contextDeclared; self.unknownReason = unknownReason; self.architecture = architecture
        self.basis = basis; self.sizeLabel = sizeLabel
    }

    public var isUnknown: Bool { unknownReason != nil }
    /// The file that reads images counts by its size.
    mutating func add(projector bytes: Double) { projectorBytes = bytes; workspaceBytes += bytes }
    /// The same model without the file that reads images.
    var withoutProjector: ModelMemoryProfile { var other = self; other.workspaceBytes -= projectorBytes; other.projectorBytes = 0; return other }
    /// The context the ladder goes up to: the declared capacity, or 32K when the model declares none.
    public var capacity: Int { contextDeclared ? maxContext : ContextSizes.undeclaredTop }
}

/// Memory free for a model now. On Apple silicon the processor and the graphics share it; on an Intel Mac the engine
/// runs on the processor and this is the system's memory.
public struct MemoryReading: Equatable {
    public static let shared = "Shared memory", system = "System memory"
    public var freeBytes: Double
    /// All the memory of this Mac, which the reserve is a share of.
    public var totalBytes: Double
    /// What models may use with nothing else open.
    public var ceilingBytes: Double
    public var label: String
    /// The model runs on the processor, so no line speaks of graphics.
    public var processor: Bool
    /// How much of it would go to the prompts llama-server keeps (SavedPrompts), when they get all they may take.
    public var promptBytes: Double
    /// The engine can use a model's own prediction layers.
    public var predicts: Bool
    public init(freeBytes: Double, totalBytes: Double, label: String, ceilingBytes: Double? = nil, processor: Bool = false, promptBytes: Double = 0, predicts: Bool = true) {
        self.freeBytes = freeBytes; self.totalBytes = totalBytes; self.label = label
        self.ceilingBytes = ceilingBytes ?? totalBytes; self.processor = processor; self.promptBytes = promptBytes; self.predicts = predicts
    }

    /// The same memory with that room left; nil when they need none of it. The server of a Transformers folder keeps none.
    func leavingPrompts(_ profile: ModelMemoryProfile) -> MemoryReading? {
        guard promptBytes > 0, profile.transformers != true else { return nil }
        var other = self
        other.freeBytes = max(0, freeBytes - promptBytes); other.promptBytes = 0
        return other
    }
    public var freeGiB: Double { freeBytes / ModelMemory.gib }
    public var totalGiB: Double { totalBytes / ModelMemory.gib }
    public var ceilingGiB: Double { ceilingBytes / ModelMemory.gib }
    public var usable: Bool { freeBytes >= 0 && totalBytes > 0 && freeBytes <= totalBytes }
    /// The device line in the command line, such as "Shared memory · 19.2 GiB free".
    public var deviceLabel: String { "\(label) · \(ModelMemory.one(freeGiB)) GiB free" }

    /// This Mac's reading with nothing of Mason's loaded. With models loaded it comes from CardMemory.
    public static func now() -> MemoryReading { CardMemory.now(loaded: []).reading(stopping: []) }
}

public enum FitState: String, Equatable {
    case likelyFits = "Likely fits"
    case tight = "Just fits"
    case tooLarge = "Too big for this Mac's memory"
    case unverified = "Fit unverified"
    case waiting = "Waiting for a memory reading"

    /// The words inside a sentence: "likely fits", "too big for this Mac's memory".
    public var inline: String { rawValue.prefix(1).lowercased() + rawValue.dropFirst() }
}

/// One context length judged against the memory free now.
public struct FitAssessment: Equatable {
    public var state: FitState
    /// The context the estimate is for, after the model's capacity is applied.
    public var tokens: Int
    /// nil when context memory is not estimated for this model.
    public var lowGiB: Double?
    public var highGiB: Double?
    public var weightsGiB: Double
    /// nil without a usable memory reading.
    public var freeGiB: Double?
    public var spareGiB: Double?
    /// True when "too large" was judged from the weights alone, because context memory is not estimated.
    public var lowerBound: Bool
}

public struct ContextRecommendation: Equatable {
    public var gpu: Bool
    public var context: Int
    public var text: String
}

/// How the fit column of the command line's model list reads for one model.
public struct FitSummary: Equatable {
    /// Symbols in order, each with the fit it shows (nil for a neutral mark).
    public var marks: [(symbol: String, state: FitState?)]
    public var note: String
    public init(marks: [(symbol: String, state: FitState?)], note: String) { self.marks = marks; self.note = note }
    public static func == (a: FitSummary, b: FitSummary) -> Bool {
        a.note == b.note && a.marks.map(\.symbol) == b.marks.map(\.symbol) && a.marks.map(\.state) == b.marks.map(\.state)
    }
    public var symbols: String { marks.map(\.symbol).joined() }
}

extension Int64 {
    /// A number of bytes worked out from what a file or a server said, which may be nonsense: kept between nothing and an
    /// exabyte, so that it can be converted and added to others.
    init(bounded value: Double) { self = value > 0 ? Int64(Swift.min(value, 1_152_921_504_606_846_976)) : 0 }
}

public enum ModelMemory {
    public static let gib = 1_073_741_824.0
    /// A GGUF header holds every token and merge of the model, so it can pass 16 MiB (NemoChonk-Nano's is 19.2 MB).
    static let headerLimit: Int64 = 256 * 1024 * 1024
    static let arrayLimit: UInt64 = 16_777_216
    static let templateLimit = 1024 * 1024
    /// All the safetensors headers of one folder together.
    static let safetensorsLimit: Int64 = 16 * 1024 * 1024
    public static let unreadable = "Model metadata could not be read safely. Check files and compatibility; no fit claim is made."
    public static let unsupportedArchitecture = "This GGUF architecture needs a runtime-specific memory estimate."
    static let architectures: Set<String> = ["qwen35", "llama", "qwen2", "qwen3", "gemma", "gemma2", "gemma3", "phi2", "phi3", "mistral", "gptneox", "gpt2", "qwen2moe", "qwen3moe"]

    // MARK: words and numbers

    /// One decimal, as the panel and the command line show GiB.
    public static func one(_ value: Double) -> String { String(format: "%.1f", value) }
    /// A whole number with thousands separators, such as 32,768.
    public static func grouped(_ value: Int) -> String {
        let digits = String(abs(value))
        var out = ""
        for (index, character) in digits.enumerated() {
            if index > 0, (digits.count - index) % 3 == 0 { out.append(",") }
            out.append(character)
        }
        return (value < 0 ? "-" : "") + out
    }
    /// A context length as every screen labels it (ContextSizes.label): "2K", "128K", "200K", "1M", "1.5M".
    public static func label(_ tokens: Int) -> String { ContextSizes.label(tokens) }

    /// A context size as typed (ContextSizes.parse): 16384, 16k or 1m. nil for anything else.
    public static func parseContext(_ text: String) -> Int? { ContextSizes.parse(text) }

    /// The quantisation named in a file name, such as Q4_K_M, IQ4_XS or BF16; empty when there is none.
    public static func quantization(_ name: String) -> String {
        guard let range = name.range(of: #"(?<![A-Za-z0-9])(I?Q[1-8](_[A-Za-z0-9]+)*|BF16|F16|F32)(?![A-Za-z0-9])"#, options: [.regularExpression, .caseInsensitive]) else { return "" }
        return name[range].uppercased()
    }

    // MARK: the ladder

    /// Every size of a model (ContextSizes.ladder): doubling from 2K, with what the model declares last.
    static func allSteps(_ profile: ModelMemoryProfile) -> [Int] { ContextSizes.ladder(profile) }
    public static func ladder(_ profile: ModelMemoryProfile) -> [Int] { ContextSizes.ladder(profile) }

    // MARK: estimate

    /// Judges one context length against the memory free now.
    public static func assess(_ profile: ModelMemoryProfile, memory: MemoryReading?, context: Int) -> FitAssessment {
        // A model that declares no context is estimated at the size asked for; a custom size may pass 32K.
        let tokens = max(1, profile.contextDeclared ? min(context, profile.maxContext) : context)
        let weights = profile.weightBytes / gib
        var low: Double?, high: Double?
        if !profile.isUnknown {
            let cache = profile.kvBytesPerToken * Double(tokens)
            let work = profile.workspaceBytes + profile.workspacePerToken * Double(tokens)
            let guessing = profile.predictionBytes(tokens, context: false)
            low = (profile.weightBytes + cache + work + guessing) / gib
            // Weights added up from the file's list are known; its size alone is a guess at them.
            let weightsHigh = profile.weightBytes * (profile.weightsKnown ? 1.02 : 1.12)
            high = (weightsHigh + cache * 1.15 + work * 1.5 + guessing) / gib
        }
        // The engine's own figure takes the place of the header's estimate and its allowances. It can't be asked about the
        // prediction layers.
        if let exact = profile.exactBytes(tokens) { low = (exact + profile.predictionBytes(tokens, context: true)) / gib; high = low }
        if let lower = low, let upper = high, let range = FitObservation.range(profile.observations, tokens, lower, upper) {
            low = range.0
            high = range.1
        }
        guard let memory, memory.usable else {
            return FitAssessment(state: .waiting, tokens: tokens, lowGiB: low, highGiB: high, weightsGiB: weights, freeGiB: nil, spareGiB: nil, lowerBound: false)
        }
        let free = memory.freeGiB, spare = max(0.5, memory.totalGiB * 0.05)
        guard let low, let high else {
            let over = weights > free
            return FitAssessment(state: over ? .tooLarge : .unverified, tokens: tokens, lowGiB: nil, highGiB: nil, weightsGiB: weights, freeGiB: free, spareGiB: spare, lowerBound: over)
        }
        let state: FitState = high + spare <= free ? .likelyFits : low <= free ? .tight : .tooLarge
        return FitAssessment(state: state, tokens: tokens, lowGiB: low, highGiB: high, weightsGiB: weights, freeGiB: free, spareGiB: spare, lowerBound: false)
    }

    /// The compute buffer for prompt micro-batches (ModelServer.batchArguments): about 512 KiB a token of the
    /// micro-batch, so 0.5 GiB at the GPU's 1,024.
    public static func batchBytes(microBatch: Int = 1024) -> Double { Double(microBatch) * 512 * 1024 }

    /// The context and device to start with, from the estimate alone: the largest size that likely fits, else the CPU
    /// when even the smallest size is tight, else the smallest size, whose fit is checked when it starts.
    public static func recommend(_ profile: ModelMemoryProfile, memory: MemoryReading?) -> ContextRecommendation {
        let sizes = allSteps(profile)
        for step in sizes.reversed() where assess(profile, memory: memory, context: step).state == .likelyFits {
            return ContextRecommendation(gpu: true, context: step, text: "Suggested: \(label(step)) on GPU · largest likely fit")
        }
        let start = sizes[0]
        let small = assess(profile, memory: memory, context: start)
        if small.state == .tight || small.state == .tooLarge {
            let weightsAlone = small.lowerBound || (small.spareGiB.map { small.weightsGiB + $0 } ?? 0) > (small.freeGiB ?? .infinity)
            return ContextRecommendation(gpu: false, context: start, text: "Suggested: CPU · " + (weightsAlone ? "weights exceed free memory" : "GPU headroom is limited"))
        }
        return ContextRecommendation(gpu: true, context: start, text: "Suggested starting point: GPU · \(label(start)) · fit unverified")
    }

    /// The memory text under one ladder step: the low estimate, the weights as a lower bound, or a dash without a reading.
    public static func stepMemory(_ fit: FitAssessment) -> String {
        if fit.state == .waiting { return "— GiB" }
        if let low = fit.lowGiB { return "\(one(low)) GiB" }
        return fit.weightsGiB > 0 ? "\(one(fit.weightsGiB))+ GiB" : "— GiB"
    }

    /// What assistive technology reads for one ladder step.
    public static func accessibleName(_ fit: FitAssessment, step: Int) -> String {
        let range: String
        if let low = fit.lowGiB, let high = fit.highGiB { range = "\(one(low))–\(one(high)) GiB" }
        else if fit.weightsGiB > 0 { range = "\(one(fit.weightsGiB))+ GiB" }
        else { range = "memory not estimated" }
        return "\(grouped(step)) context tokens, \(range), \(fit.state.rawValue)"
    }

    /// The fit card's title and detail line for the chosen step.
    public static func card(_ fit: FitAssessment, step: Int, architecture: String, cpu: Bool, running: Bool) -> (title: String, detail: String) {
        if running { return ("Running · memory is already in use", "The free memory reading already includes this model. Stop it before estimating a new load.") }
        if cpu { return ("CPU · system RAM", "Runs from system RAM. Available RAM is not checked here, and CPU turns are much slower.") }
        let name = label(step), arch = architecture.isEmpty ? "this architecture" : architecture
        let range = fit.lowGiB.flatMap { low in fit.highGiB.map { "\(one(low))–\(one($0)) GiB" } } ?? ""
        switch fit.state {
        case .likelyFits: return (fit.state.rawValue, "\(range) at \(name) · \(one(fit.spareGiB ?? 0)) GiB kept spare. An estimate, not a guarantee.")
        case .tight: return (fit.state.rawValue, "\(range) at \(name) · other apps could push it over. Try a smaller context or close other apps.")
        case .tooLarge where fit.lowerBound:
            return (fit.state.rawValue, "The weights alone are \(one(fit.weightsGiB)) GiB and \(one(fit.freeGiB ?? 0)) GiB is free. Context memory for \(arch) is not estimated yet.")
        case .tooLarge: return (fit.state.rawValue, "\(range) at \(name) · more than the \(one(fit.freeGiB ?? 0)) GiB free.")
        case .unverified: return (fit.state.rawValue, "The weights are \(one(fit.weightsGiB)) GiB. Context memory for \(arch) is not estimated, so fit is checked when it starts.")
        case .waiting: return (fit.state.rawValue, range.isEmpty ? "Mason needs a reading of free memory to estimate the fit." : "\(range) at \(name) · Mason needs a reading of free memory to check the fit.")
        }
    }

    /// How the estimate works, for the "?" button.
    public static func explanation(_ profile: ModelMemoryProfile, processor: Bool = false) -> String {
        let capacity = profile.contextDeclared ? "Model capacity: \(grouped(profile.maxContext)) tokens. " : "Model capacity unavailable. "
        var basis = profile.unknownReason ?? (profile.basis.isEmpty ? "Metadata unavailable" : profile.basis)
        while basis.hasSuffix(".") { basis.removeLast() }
        return capacity + basis + ". Based on metadata from the last scan and "
            + (processor ? "the memory free on this Mac now. " : "what macOS lets a model use of this Mac's shared memory. ")
            + (profile.needs.isEmpty ? "" : "Sizes llama.cpp worked out itself use its figures. ")
            + "Estimates include runtime headroom, not model quality or speed. Other apps can change free memory before Start. One request at a time. "
            + "Context includes prompt, reasoning and output. Restart the model to apply a different loaded window."
    }

    /// The dots the command line list has room for.
    static let summaryMarks = 5

    /// The command line list's fit column: a dot for each of the model's largest sizes, or a single mark, and a short note.
    public static func summary(_ profile: ModelMemoryProfile, memory: MemoryReading?, role: LocalModel.Role) -> FitSummary {
        switch role {
        case .projector: return FitSummary(marks: [("─", nil)], note: "vision companion")
        case .draft: return FitSummary(marks: [("─", nil)], note: "needs a main model")
        case .embeddings, .reranker, .other: return FitSummary(marks: [("─", nil)], note: "Mason can't run it")
        case .coding, .vision: break
        }
        let sizes = allSteps(profile)
        let first = assess(profile, memory: memory, context: sizes[0])
        if first.state == .waiting { return FitSummary(marks: [("?", nil)], note: "waiting for a memory reading") }
        if first.lowGiB == nil {
            return first.lowerBound ? FitSummary(marks: [("✕", .tooLarge)], note: "weights alone exceed free memory") : FitSummary(marks: [("?", .unverified)], note: "fit unverified")
        }
        let fits = sizes.map { (step: $0, fit: assess(profile, memory: memory, context: $0)) }
        if !fits.contains(where: { $0.fit.state == .likelyFits || $0.fit.state == .tight }) {
            return FitSummary(marks: [("✕", .tooLarge)], note: "needs \(one(first.lowGiB ?? 0))+ GiB" + (memory?.processor == true ? "" : " · try CPU"))
        }
        let marks = fits.suffix(summaryMarks).map { item -> (symbol: String, state: FitState?) in
            switch item.fit.state {
            case .likelyFits: return ("●", .likelyFits)
            case .tight: return ("◐", .tight)
            default: return ("○", .tooLarge)
            }
        }
        // The same size the Files table gives (ContextFit.largest).
        guard let most = ContextFit.largest(profile, memory: memory) else { return FitSummary(marks: marks, note: "") }
        return FitSummary(marks: marks, note: (most.justFits ? "just fits at " : "up to ") + label(most.tokens))
    }

    // MARK: reading metadata

    /// The memory profile of a model file or folder. Problems become an unknown estimate, never an error.
    /// The figures the engine gave for it earlier (ModelNeeds) come with it, so every screen uses the same ones.
    public static func read(_ model: LocalModel, runtime: String? = nil, home: URL = DataHome.url) -> ModelMemoryProfile {
        if model.transformers { return readSafetensors(URL(fileURLWithPath: model.path)) }
        var profile = ggufProfile(at: model.path)
        if profile.tiedBytes > 0, MacMemory.read().processor { profile = profile.withoutCopy }
        if model.role == .vision, let projector = model.projector {
            profile.add(projector: Double(size(projector)))
        }
        profile.needs = ModelNeeds.known(model, runtime: runtime, home: home)
        return profile
    }

    /// What a companion file lets its model read, from its header. One that has only an audio encoder reads audio, not
    /// images; one that says neither reads images.
    static func companion(_ file: URL) -> (vision: Bool, audio: Bool) {
        let header = ggufProfile(at: file.path), audio = header.companionAudio == true
        return (header.companionVision == true || !audio, audio)
    }

    /// Worked out once for each version of the file, every part of it.
    static func ggufProfile(at path: String) -> ModelMemoryProfile {
        let url = URL(fileURLWithPath: path), key = ModelLibrary.partsKey(url)
        profileLock.lock()
        if let known = profiles[key] { profileLock.unlock(); return known }
        profileLock.unlock()
        let profile = readGguf(url)
        if GgufFile.settled(path) { profileLock.lock(); profiles[key] = profile; profileLock.unlock() }
        return profile
    }
    /// The headers' figures of these models, for the list Mason keeps; `recall` puts them back.
    static func remembered(_ models: [LocalModel]) -> [String: ModelMemoryProfile] {
        let keys = Set(models.filter { !$0.transformers }.map { ModelLibrary.partsKey(URL(fileURLWithPath: $0.path)) })
        profileLock.lock(); defer { profileLock.unlock() }
        return profiles.filter { keys.contains($0.key) }
    }
    static func recall(_ kept: [String: ModelMemoryProfile]) {
        profileLock.lock(); profiles.merge(kept) { known, _ in known }; profileLock.unlock()
    }
    private static let profileLock = NSLock()
    private static var profiles: [String: ModelMemoryProfile] = [:]

    static func unknown(_ why: String, weights: Double = 0, maxContext: Int = 4096, declared: Bool = false, architecture: String = "", sizeLabel: String = "") -> ModelMemoryProfile {
        ModelMemoryProfile(weightBytes: weights, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: maxContext, contextDeclared: declared, unknownReason: why, architecture: architecture, sizeLabel: sizeLabel)
    }

    typealias Value = GgufFile.Value
    struct Invalid: Error {}

    /// The parts a split GGUF has by its name (name-00001-of-00003.gguf), or 1.
    static func partCount(_ file: URL) -> Int { split(file)?.total ?? 1 }
    private static func split(_ file: URL) -> (stem: String, total: Int)? {
        let name = file.lastPathComponent
        guard let range = name.range(of: #"-\d{5}-of-\d{5}\.gguf$"#, options: [.regularExpression, .caseInsensitive]),
              let total = Int(name[range].dropFirst(10).prefix(5)), total >= 1, total <= 999 else { return nil }
        return (String(name[..<range.lowerBound]), total)
    }
    /// The parts of a split GGUF that exist, or just the file.
    public static func parts(of file: URL) -> [URL] {
        guard let split = split(file) else { return [file] }
        let folder = file.deletingLastPathComponent()
        let found = (1...split.total).map { folder.appendingPathComponent(split.stem + String(format: "-%05d-of-%05d.gguf", $0, split.total)) }
            .filter { FileManager.default.fileExists(atPath: $0.path) }
        return found.isEmpty ? [file] : found
    }

    public static func size(_ file: URL) -> Int64 {
        ((try? FileManager.default.attributesOfItem(atPath: file.resolvingSymlinksInPath().path))?[.size] as? NSNumber)?.int64Value ?? 0
    }

    public static func readGguf(_ file: URL) -> ModelMemoryProfile {
        guard let header = GgufFile.at(file.path) else { return unknown(unreadable) }
        let bytes = parts(of: file).reduce(Int64(0)) { $0 + size($1) }
        return profile(header, tensors: GgufFile.tensors(file.path), bytes: Double(bytes))
    }

    /// The estimate for a model from its header, its tensors and its size, whether it is on this Mac or not.
    static func profile(_ header: GgufFile, tensors: GgufTensors?, bytes: Double) -> ModelMemoryProfile {
        let architecture = header.architecture
        // Only a file whose architecture can't be read is unreadable.
        if header.stopped, architecture.isEmpty { return unknown(unreadable) }
        var declared = false, capacity = 4096
        if let tokens = header.number(architecture + ".context_length"), tokens >= 64 {
            declared = true
            capacity = Int(min(tokens, Double(Int32.max)))
        }
        var profile = estimate(header.values, architecture: architecture, weights: bytes, capacity: capacity, declared: declared, sizeLabel: header.text("general.size_label"))
        if var tensors, !tensors.layers.isEmpty {
            // The last layers can be for guessing ahead. llama.cpp loads those only when it is told to use them, so they are
            // counted apart, and -ngl counts them either way.
            // They are the last ones the header counts: a file may have been saved without them.
            if let count = header.number(architecture + ".block_count"), count >= 1, count <= 1000 {
                while tensors.layers.count < Int(count) { tensors.layers.append(0) }
                if let unused = header.number(architecture + ".nextn_predict_layers"), unused >= 1, unused < count {
                    let own = (Int(count) - Int(unused))..<Int(count), weight = tensors.layers[own].reduce(0, +)
                    for layer in own { tensors.layers[layer] = 0 }
                    // A file may leave them out altogether, whatever its header says.
                    if tensors.predicts, weight > 0, !profile.isUnknown { profile.prediction = prediction(header, own, weight) }
                }
            }
            profile.weightsKnown = true
            profile.hostBytes = tensors.host
            profile.tiedBytes = tensors.tied
            profile.layerBytes = tensors.layers
            profile.weightBytes = tensors.host + tensors.tied + tensors.rest + tensors.layers.reduce(0, +)
        }
        // The facts beside the estimate are the same whichever way it was made.
        if let tensors { profile.numbers = tensors.numbers; profile.layerBits = tensors.layerBits }
        if let kind = header.number("general.file_type"), kind >= 0, kind < 1000 { profile.fileType = Int(kind) }
        if let parameters = header.number("general.parameter_count"), parameters > 0 { profile.parameterCount = parameters }
        if case .flag(let reads)? = header.values["clip.has_vision_encoder"] { profile.companionVision = reads }
        if case .flag(let reads)? = header.values["clip.has_audio_encoder"] { profile.companionAudio = reads }
        profile.chatTemplate = header.templates.isEmpty ? nil : header.templates.joined(separator: "\n")
        profile.sampling = header.sampling
        let bare = !declared && header.templates.isEmpty && header.values[architecture + ".block_count"] == nil
        profile.notChat = profile.isUnknown && !profile.requiresTargetModel && !header.stopped && !architecture.isEmpty && bare
        return profile
    }

    /// The prediction layers `own`, which weigh `weight`, as the header describes them.
    private static func prediction(_ header: GgufFile, _ own: Range<Int>, _ weight: Double) -> Prediction {
        func number(_ key: String) -> Double? { header.number(header.architecture + "." + key).flatMap { $0 > 0 ? $0 : nil } }
        let heads = number("attention.head_count") ?? 0, hidden = number("embedding_length") ?? 0
        let key = number("attention.key_length") ?? (heads > 0 ? hidden / heads : 0), value = number("attention.value_length") ?? key
        var each = (number("attention.head_count_kv") ?? heads) * Double(own.count)
        if case .numbers(let all)? = header.values[header.architecture + ".attention.head_count_kv"] { each = own.reduce(0) { $0 + ($1 < all.count ? all[$1] : 0) } }
        return Prediction(layers: own.count, weightBytes: weight, kvBytesPerToken: each * (key + value) * 2, hidden: hidden)
    }

    /// The estimate from what a GGUF header declares, by the architecture's own formula or the general one.
    private static func estimate(_ values: [String: Value], architecture: String, weights: Double, capacity: Int, declared: Bool, sizeLabel: String) -> ModelMemoryProfile {
        func unavailable(_ why: String) -> ModelMemoryProfile {
            unknown(why, weights: weights, maxContext: capacity, declared: declared, architecture: architecture, sizeLabel: sizeLabel)
        }
        // Integrated prediction layers can be part of a full model. A list of target layers instead
        // identifies a separate drafter, even if the publisher gave it a chat template.
        if !architecture.isEmpty, case .numbers(let layers)? = values[architecture + ".target_layers"], !layers.isEmpty {
            var profile = unavailable(LocalModel.draftExplanation)
            profile.requiresTargetModel = true
            return profile
        }
        func number(_ key: String, _ fallback: Double = 0) -> Double {
            guard case .number(let n)? = values[architecture + "." + key], n.isFinite, n > 0 else { return fallback }
            return n
        }
        let blockCount = number("block_count")
        func layout(_ original: ModelMemoryProfile) -> ModelMemoryProfile {
            var profile = original
            if blockCount <= 1000, blockCount == blockCount.rounded() { profile.blocks = Int(blockCount) }
            profile.experts = number("expert_count") > 1
            return profile
        }
        func array(_ key: String) -> [Double]? {
            if case .numbers(let values)? = values[architecture + "." + key] { return values }
            return nil
        }
        let loop = architecture == "inkling2_loop" || values[architecture + ".loop.count"] != nil
        let pattern = array("attention.sliding_window_pattern")
        let kvMap = array("attention.head_count_kv")
        let recurrent = array("attention.recurrent_layers")
        if let recurrent, recurrent.count != Int(min(blockCount, 1000)) || recurrent.contains(where: { $0 != 0 && $0 != 1 }) {
            return unavailable("Custom recurrent-layer maps need a dedicated estimate.")
        }
        let shared = number("attention.shared_kv_layers")
        if loop || pattern != nil || kvMap != nil || recurrent != nil || shared > 0 {
            guard blockCount > 0, blockCount <= 1000, blockCount == blockCount.rounded(), shared < blockCount, shared.rounded() == shared else { return unavailable(unsupportedArchitecture) }
            let n = Int(blockCount)
            let begin = loop ? number("loop.start", values[architecture + ".loop.start"] == nil ? -1 : 0) : 0
            let end = loop ? number("loop.end") : blockCount
            let repeats = loop ? number("loop.count") : 1
            let window = number("attention.sliding_window")
            let heads = number("attention.head_count")
            let key = number("attention.key_length", heads > 0 ? number("embedding_length") / heads : 0)
            let value = number("attention.value_length", key)
            let localKey = number("attention.key_length_swa", key), localValue = number("attention.value_length_swa", value)
            let counts = kvMap ?? Array(repeating: number("attention.head_count_kv", heads), count: n)
            let mask = pattern ?? Array(repeating: 0.0, count: n)
            let flags = recurrent ?? Array(repeating: 0.0, count: n)
            func whole(_ value: Double) -> Bool { value.rounded() == value }
            func size(_ value: Double) -> Bool { value > 0 && value <= 8192 && whole(value) }
            guard mask.count == n, counts.count == n, flags.count == n,
                  !loop || pattern != nil, begin >= 0, end > begin, end <= blockCount, repeats >= 1, repeats <= 64,
                  pattern == nil || (window >= 1 && window <= 1048576),
                  [begin, end, repeats, window].allSatisfy(whole), [key, value, localKey, localValue].allSatisfy(size)
            else { return unavailable(unsupportedArchitecture) }
            var globalBytes = 0.0, windowBytes = 0.0, fixedLayers = 0.0
            for (i, headsHere) in counts.enumerated() {
                guard headsHere >= 0, headsHere <= 1024, headsHere.rounded() == headsHere,
                      mask[i] == 0 || mask[i] == 1, flags[i] == 0 || flags[i] == 1 else { return unavailable(unsupportedArchitecture) }
                if flags[i] == 1 || headsHere == 0 { fixedLayers += 1; continue }
                if Double(i) >= blockCount - shared { continue }
                let scale = 2 * headsHere * (Double(i) >= begin && Double(i) < end ? repeats : 1)
                if mask[i] == 1 { windowBytes += scale * (localKey + localValue) }
                else { globalBytes += scale * (key + value) }
            }
            let state = number("ssm.state_size"), inner = number("ssm.inner_size")
            let groups = number("ssm.group_count", 1), kernel = number("ssm.conv_kernel", 4)
            guard fixedLayers == 0 || (state > 0 && state <= 4096 && inner > 0 && inner <= 1000000 && kernel <= 64 && groups <= 1024)
                else { return unavailable(unsupportedArchitecture) }
            let stateBytes = fixedLayers * (state * inner + (kernel - 1) * (inner + 2 * groups * state)) * 8
            let fixed = windowBytes * (window + 1024)
            var profile = ModelMemoryProfile(weightBytes: weights, kvBytesPerToken: globalBytes,
                workspaceBytes: gib * 0.75 + batchBytes() + fixed + stateBytes,
                maxContext: capacity, contextDeclared: declared, architecture: architecture,
                basis: "Per-layer KV caches and fixed state, one slot", sizeLabel: sizeLabel)
            profile.windowBytes = fixed
            return layout(profile)
        }
        // An architecture without a formula of its own is estimated from the header fields it has (run-fixes.md §3).
        guard architectures.contains(architecture) else {
            guard !architecture.isEmpty, let generic = headerEstimate(architecture, values: values, weights: weights, capacity: capacity, declared: declared, sizeLabel: sizeLabel) else {
                return unavailable(unsupportedArchitecture)
            }
            return layout(generic)
        }
        let layers = number("block_count"), heads = number("attention.head_count"), kvHeads = number("attention.head_count_kv", heads), hidden = number("embedding_length")
        let keyLength = number("attention.key_length", heads > 0 ? hidden / heads : 0), valueLength = number("attention.value_length", keyLength)
        guard layers > 0, layers <= 1000, kvHeads > 0, kvHeads <= 1024, keyLength > 0, keyLength <= 8192, valueLength > 0, valueLength <= 8192 else {
            return unavailable("GGUF attention metadata is insufficient for a fit estimate.")
        }
        if architecture == "qwen35" {
            // One request. Two FP32 copies of the recurrent state are allowed for.
            if values["qwen35.attention.recurrent_layers"] != nil { return unavailable("Custom recurrent-layer maps need a dedicated estimate.") }
            let mtp = number("nextn_predict_layers"), trunk = layers - mtp, interval = number("full_attention_interval")
            let state = number("ssm.state_size"), inner = number("ssm.inner_size"), groups = number("ssm.group_count"), kernel = number("ssm.conv_kernel"), rank = number("ssm.time_step_rank")
            let geometry = [layers, mtp, trunk, interval, state, inner, groups, kernel, rank]
            guard !geometry.contains(where: { $0 != $0.rounded(.down) }), mtp <= 8, trunk > 0, interval >= 1, interval <= trunk, state > 0, state <= 4096, inner > 0, inner <= 1_000_000,
                  groups > 0, groups <= 1024, kernel >= 1, kernel <= 64, rank > 0, rank <= 1024, inner == state * rank else {
                return unavailable("Qwen hybrid metadata is missing or outside the supported estimate.")
            }
            let attention = (trunk / interval).rounded(.down), recurrent = trunk - attention
            let stateBytes = recurrent * (state * inner + (kernel - 1) * (inner + 2 * groups * state)) * 4 * 2
            let hybrid = ModelMemoryProfile(weightBytes: weights, kvBytesPerToken: (attention + mtp) * kvHeads * (keyLength + valueLength) * 2, workspaceBytes: gib * 0.75 + batchBytes() + stateBytes,
                                      maxContext: capacity, contextDeclared: declared, architecture: architecture,
                                      basis: "Qwen hybrid: \(Int(attention)) full-attention + \(Int(recurrent)) recurrent layers; \(Int(mtp)) optional prediction blocks budgeted conservatively. FP16 KV + two FP32 recurrent-state allowances; one slot, no speculative decoding",
                                      sizeLabel: sizeLabel)
            return layout(hybrid)
        }
        let profile = ModelMemoryProfile(weightBytes: weights, kvBytesPerToken: layers * kvHeads * (keyLength + valueLength) * 2, workspaceBytes: gib * 0.75 + batchBytes(),
                                         maxContext: capacity, contextDeclared: declared, architecture: architecture,
                                         basis: "Weights from the GGUF file, FP16 KV cache and prompt batches of 2,048 tokens (1,024 at a time on the GPU)", sizeLabel: sizeLabel)
        return layout(profile)
    }

    /// The context memory of any architecture from the header fields that exist (run-fixes.md §3): `block_count`,
    /// `attention.head_count_kv`, `attention.key_length` / `value_length` (or `embedding_length` / `head_count`). Attention
    /// layers keep FP16 keys and values for every token; recurrent or state-space layers keep a fixed state and no
    /// per-token cache. nil when the fields are missing: then there is no estimate and the measured rule decides
    /// (ContextAdvice.fits).
    static func headerEstimate(_ architecture: String, values: [String: Value], weights: Double, capacity: Int, declared: Bool, sizeLabel: String) -> ModelMemoryProfile? {
        func number(_ key: String) -> Double? {
            guard case .number(let n)? = values[architecture + "." + key], n.isFinite, n > 0 else { return nil }
            return n
        }
        guard let layers = number("block_count"), layers <= 1000, layers == layers.rounded(.down) else { return nil }
        let recurrentFields = values.keys.contains { $0.hasPrefix(architecture + ".ssm.") }
        let heads = number("attention.head_count"), hidden = number("embedding_length")
        let extra = min(8, (number("nextn_predict_layers") ?? 0).rounded(.down)), trunk = max(1, layers - extra)
        var attention = trunk, recurrent = 0.0
        var kvPerLayer = 0.0
        if let kvHeads = number("attention.head_count_kv") ?? heads {
            let perHead = heads.flatMap { h in hidden.map { $0 / h } }
            guard kvHeads <= 1024, let keyLength = number("attention.key_length") ?? perHead, keyLength <= 8192 else { return nil }
            let valueLength = number("attention.value_length") ?? keyLength
            guard valueLength <= 8192 else { return nil }
            kvPerLayer = kvHeads * (keyLength + valueLength) * 2
            // A hybrid keeps one attention layer in every full_attention_interval; the others are recurrent.
            if let interval = number("full_attention_interval"), interval >= 1, interval <= trunk {
                attention = (trunk / interval).rounded(.down); recurrent = trunk - attention
            }
        } else if recurrentFields {
            // A state-space model with no attention heads keeps no per-token cache at all.
            attention = 0; recurrent = trunk
        } else {
            return nil
        }
        // The fixed state of the recurrent layers, two FP32 copies, when the header says its size.
        var stateBytes = 0.0
        if recurrent > 0, let size = number("ssm.state_size"), let inner = number("ssm.inner_size"), size <= 4096, inner <= 1_000_000 {
            let kernel = number("ssm.conv_kernel") ?? 1
            stateBytes = recurrent * (size * inner + max(0, kernel - 1) * inner) * 4 * 2
        }
        let cached = attention + (attention > 0 ? extra : 0)
        var basis = "Estimated from the GGUF header: \(Int(cached)) attention layer\(cached == 1 ? "" : "s") keep FP16 keys and values for each token"
        if recurrent > 0 { basis += "; \(Int(recurrent)) recurrent layer\(recurrent == 1 ? "" : "s") keep no per-token cache" }
        basis += "; prompt batches of 2,048 tokens"
        return ModelMemoryProfile(weightBytes: weights, kvBytesPerToken: cached * kvPerLayer, workspaceBytes: gib * 0.75 + batchBytes() + stateBytes,
                                  maxContext: capacity, contextDeclared: declared, architecture: architecture, basis: basis, sizeLabel: sizeLabel)
    }

    /// A Transformers folder: safetensors headers for the weights and config.json for the attention geometry.
    public static func readSafetensors(_ folder: URL) -> ModelMemoryProfile {
        var profile = (try? parseSafetensors(folder)) ?? unknown(unreadable)
        profile.chatTemplate = folderTemplates(folder)
        profile.transformers = true
        return profile
    }

    /// The chat templates of a Transformers folder: chat_template.jinja, chat_template.json, and tokenizer_config.json,
    /// where chat_template is a text or a list of named ones. One after the other; nil when there are none.
    static func folderTemplates(_ folder: URL) -> String? {
        func small(_ name: String, _ limit: Int64) -> URL? {
            let file = folder.appendingPathComponent(name), bytes = size(file)
            return bytes > 0 && bytes <= limit ? file : nil
        }
        var found: [String] = []
        func add(_ value: Any?) {
            if let text = value as? String, !text.isEmpty, text.utf8.count <= templateLimit { found.append(text) }
            for named in value as? [[String: Any]] ?? [] { add(named["template"] as? String) }
        }
        if let file = small("chat_template.jinja", Int64(templateLimit)) { add(try? String(contentsOf: file.resolvingSymlinksInPath(), encoding: .utf8)) }
        // The tokenizer's own file also lists its added tokens, so it can be larger than a template.
        for (name, limit) in [("chat_template.json", templateLimit * 2), ("tokenizer_config.json", templateLimit * 32)] {
            if let file = small(name, Int64(limit)), let object = try? json(file, max: limit) { add(object["chat_template"]) }
        }
        return found.isEmpty ? nil : found.joined(separator: "\n")
    }

    static func json(_ file: URL, max: Int) throws -> [String: Any] {
        let data = try Data(contentsOf: file.resolvingSymlinksInPath())
        guard data.count <= max, let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw Invalid() }
        return object
    }

    static func parseSafetensors(_ folder: URL) throws -> ModelMemoryProfile {
        let config = try json(folder.appendingPathComponent("config.json"), max: 1024 * 1024)
        func number(_ key: String, _ fallback: Double = 0) -> Double {
            guard let n = config[key] as? NSNumber else { return fallback }
            let value = n.doubleValue
            return value.isFinite && value >= 0 ? value : fallback
        }
        let family = config["model_type"] as? String ?? ""
        if ["t5", "bart", "qwen3_moe", "mixtral"].contains(family) { return unknown("Encoder-decoder and expert-model peaks need a runtime-specific estimate.", architecture: family) }
        var files: [String]
        let index = folder.appendingPathComponent("model.safetensors.index.json")
        if FileManager.default.fileExists(atPath: index.path) {
            guard let map = try json(index, max: 4 * 1024 * 1024)["weight_map"] as? [String: Any] else { throw Invalid() }
            var seen = Set<String>(); files = []
            for name in map.values.compactMap({ $0 as? String }).sorted() where seen.insert(name).inserted { files.append(name); if files.count >= 257 { break } }
        } else { files = ["model.safetensors"] }
        guard !files.isEmpty, files.count <= 256 else { throw Invalid() }
        var weights = 0.0, budget = safetensorsLimit
        let floats: Set<String> = ["F16", "BF16", "F32", "F64"], whole: Set<String> = ["I64", "I32", "I16", "I8", "U8", "U16", "U32", "U64", "BOOL"]
        for file in files {
            guard file == (file as NSString).lastPathComponent, !file.isEmpty, file.lowercased().hasSuffix(".safetensors") else { throw Invalid() }
            let reader = try HeaderReader(folder.appendingPathComponent(file).resolvingSymlinksInPath())
            let size = Int64(clamping: try reader.u64())
            guard size > 0, size <= budget, size <= max(0, reader.length - 8) else { throw Invalid() }
            budget -= size
            guard let header = try JSONSerialization.jsonObject(with: try reader.data(Int(size))) as? [String: Any] else { throw Invalid() }
            for (name, item) in header where name != "__metadata__" {
                guard let tensor = item as? [String: Any], let shape = tensor["shape"] as? [Any], shape.count <= 8,
                      let dtype = tensor["dtype"] as? String, let offsets = tensor["data_offsets"] as? [Any], offsets.count >= 2,
                      let begin = (offsets[0] as? NSNumber)?.int64Value, let end = (offsets[1] as? NSNumber)?.int64Value else { throw Invalid() }
                var elements = 1.0
                for dimension in shape {
                    guard let n = dimension as? NSNumber, n.doubleValue == n.doubleValue.rounded(), n.int64Value >= 0, n.int64Value <= 1_000_000_000 else { throw Invalid() }
                    elements *= Double(n.int64Value)
                }
                guard begin >= 0, end >= begin, end <= reader.length - 8 - size, elements.isFinite else { throw Invalid() }
                if floats.contains(dtype) { weights += elements * 2 }
                else if whole.contains(dtype) { weights += Double(end - begin) }
                else { throw Invalid() }
            }
        }
        guard weights > 0, weights <= 1e15 else { throw Invalid() }
        let layers = number("num_hidden_layers", number("n_layer")), heads = number("num_attention_heads", number("n_head")), hidden = number("hidden_size", number("n_embd"))
        let kvHeads = number("num_key_value_heads", heads), headDim = number("head_dim", heads > 0 ? hidden / heads : 0)
        let capacity = Int(min(max(number("max_position_embeddings", number("n_positions", 4096)), 64), Double(Int32.max)))
        let geometry = [layers, heads, kvHeads, headDim, hidden]
        guard layers > 0, layers <= 1000, heads > 0, heads <= 1024, kvHeads > 0, kvHeads <= heads, headDim > 0, headDim <= 8192, hidden > 0, hidden <= 1_000_000,
              number("vocab_size") <= 1_000_000, number("intermediate_size") <= 10_000_000, !geometry.contains(where: { $0 != $0.rounded(.down) }) else {
            return unknown("Attention geometry is missing or outside the supported estimate.", weights: weights, maxContext: capacity, declared: true, architecture: family)
        }
        let quantization = (config["quantization_config"] as? [String: Any])?["quant_method"] as? String ?? ""
        let quantized = ["gptq", "awq"].contains(quantization.lowercased())
        var workspace = gib * 0.75
        if quantized { workspace += max(hidden * number("intermediate_size", hidden * 4) * 4, gib * 0.25) }
        return ModelMemoryProfile(weightBytes: weights, kvBytesPerToken: 2 * layers * kvHeads * headDim * 2, workspaceBytes: workspace,
                                  workspacePerToken: hidden * 12 + number("vocab_size") * 4, maxContext: capacity, contextDeclared: true, architecture: family,
                                  basis: "Tensor headers, FP16/BF16 activations and full-context KV cache" + (quantized ? "; packed weights plus temporary dequantization" : ""))
    }
}
