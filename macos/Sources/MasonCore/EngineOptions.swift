import Foundation

/// What a llama-server build can be told at a start, from its own help: Mason never passes an option the build doesn't
/// list (docs/design/faster-replies.md §4). The help is read once for each build. Every current build has them all, so one
/// that wasn't asked yet counts as one of them.
public struct EngineOptions: Equatable, Sendable {
    /// How much memory saved prompts may take (SavedPrompts).
    public var cacheRam: Bool
    /// Guessing from the conversation.
    public var guessAhead: Bool
    /// Guessing with the model's own prediction layers.
    public var predicts: Bool
    public init(cacheRam: Bool = true, guessAhead: Bool = true, predicts: Bool = true) {
        self.cacheRam = cacheRam; self.guessAhead = guessAhead; self.predicts = predicts
    }

    static let cacheOption = "--cache-ram"
    /// What llama-server reads when the option isn't given: a choice of the user's own, so Mason makes none.
    static let guessVariable = "LLAMA_ARG_SPEC_TYPE"
    private static let guesses = "--spec-type", conversation = "ngram-mod", layers = "draft-mtp"
    private static let none = EngineOptions(cacheRam: false, guessAhead: false, predicts: false)
    private static let lock = NSLock()
    private static var known: [String: EngineOptions] = [:]

    static func parse(_ help: String) -> EngineOptions {
        // "--spec-type none,draft-mtp,ngram-mod", or "--spec-type [none|ngram-mod]" in older builds.
        var kinds: [Substring] = []
        if let named = help.range(of: guesses + #"\s+\[?[\w,|-]+"#, options: .regularExpression) {
            kinds = help[named].dropFirst(guesses.count).split { $0.isWhitespace || "[,|".contains($0) }
        }
        return EngineOptions(cacheRam: help.contains(cacheOption), guessAhead: kinds.contains { $0 == conversation }, predicts: kinds.contains { $0 == layers })
    }

    /// One build, by path, size and time, so an answer never outlives it.
    private static func key(_ server: String) -> String? {
        guard !server.isEmpty else { return nil }
        return (try? FileManager.default.attributesOfItem(atPath: URL(fileURLWithPath: server).resolvingSymlinksInPath().path)).map { ModelLibrary.fileKey(server, $0) }
    }
    private static func answer(_ key: String) -> EngineOptions? { lock.lock(); defer { lock.unlock() }; return known[key] }
    private static func remember(_ key: String, _ options: EngineOptions) { lock.lock(); known[key] = options; lock.unlock() }

    /// Without the ways of guessing when the user chose one for llama-server themselves.
    private var allowed: EngineOptions {
        guard let set = getenv(EngineOptions.guessVariable), set.pointee != 0 else { return self }
        return EngineOptions(cacheRam: cacheRam, guessAhead: false, predicts: false)
    }

    /// What this build lists. A build that doesn't answer has none, and is asked again the next time.
    static func ask(_ server: String) async -> EngineOptions {
        guard let key = key(server) else { return none }
        if let known = answer(key) { return known.allowed }
        guard let help = await ModelNeeds.run(server, ["--help"], timeout: 15) else { return none }
        let options = parse(help)
        remember(key, options)
        return options.allowed
    }
    /// What is known about a build without asking it.
    static func of(_ server: String?) -> EngineOptions { (server.flatMap(key).flatMap(answer) ?? EngineOptions()).allowed }

    /// The arguments for the ways of guessing that are on; none when there are none, which is what the engine does unasked.
    static func guessing(conversation: Bool, layers: Bool) -> [String] {
        let kinds = (conversation ? [Self.conversation] : []) + (layers ? [Self.layers] : [])
        return kinds.isEmpty ? [] : [guesses, kinds.joined(separator: ",")]
    }
}

/// The layers a model has to guess its own next tokens (docs/design/faster-replies.md §2): how many, and what they weigh,
/// what they add to each token of context, and the model's embedding length, which their working memory follows.
public struct Prediction: Equatable, Codable {
    var layers: Int
    var weightBytes: Double
    var kvBytesPerToken: Double
    var hidden: Double
}

extension ModelMemoryProfile {
    /// Its own prediction layers are loaded and guess ahead.
    var predicts: Bool { predictionBatch > 0 && prediction != nil }

    /// The same model with its own prediction layers guessing ahead. Earlier starts were measured without them.
    func predicting(processor: Bool) -> ModelMemoryProfile {
        guard prediction != nil else { return self }
        var other = self
        other.predictionBatch = ModelServer.microBatch(cpuOnly: processor); other.observations = []
        return other
    }
    /// The same when there is room for them beside the model and the reserve. The model comes first: it does without them
    /// before it gives anything else up.
    public func predicting(in memory: MemoryReading, context: Int) -> ModelMemoryProfile {
        guard memory.predicts, prediction != nil else { return self }
        let other = predicting(processor: memory.processor)
        return ModelMemory.assess(other, memory: memory, context: context).state == .likelyFits ? other : self
    }

    /// What they add when they are used: their weights, working memory and, beside a figure of the engine's, their context,
    /// which the estimate from the header already counts.
    func predictionBytes(_ tokens: Int, context: Bool) -> Double {
        guard predictionBatch > 0, let prediction else { return 0 }
        return prediction.weightBytes + Double(predictionBatch) * prediction.hidden * 128 + (context ? prediction.kvBytesPerToken * Double(tokens) : 0)
    }
}
