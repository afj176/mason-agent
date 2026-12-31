import Foundation

// Exact memory needs (docs/design/model-fit.md, section 3). llama-fit-params, beside llama-server in the engine's
// folder, works out what a model takes at a size in under a second and loads no weights. One runs at a time, in the
// background; the figures are kept in model-needs.json. Without the tool the estimate from the file's header stays.

public enum ModelNeeds {
    /// The name the processor's figures are kept under; the others are kept by cache format.
    public static let processorName = "cpu"

    struct Kept: Codable, Equatable {
        /// The model file, so a figure is found without looking for the engine first.
        var model: String
        var at: TimeInterval
        /// Bytes by cache format, then by size.
        var needs: [String: [String: Double]]
    }

    // MARK: the tool

    /// llama-fit-params beside a llama-server, or beside the file a link to it points at (Homebrew); nil when an older
    /// engine doesn't have it.
    public static func tool(beside server: String) -> String? {
        let program = URL(fileURLWithPath: server)
        return [program, program.resolvingSymlinksInPath()].map { $0.deletingLastPathComponent().appendingPathComponent("llama-fit-params").path }
            .first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    /// The memory arguments ModelServer.engineArguments starts the model with, and the ones that print the figures. On the
    /// processor the engine rearranges some weights, and its printed lines leave those out: asked not to, it counts them all,
    /// and they weigh the same.
    static func arguments(_ path: String, name: String, tokens: Int) -> [String] {
        let processor = name == processorName
        return ["-m", path, "-c", String(tokens), "--parallel", "1"] + ModelServer.placement(processor: processor, layers: -1)
            + (processor ? ["--no-repack"] : CachePlan(kv: name).arguments)
            + ["-b", "2048", "-ub", String(ModelServer.microBatch(cpuOnly: processor)), "--fit-print", "on"]
    }

    /// What the printed lines come to, in bytes: each is a device, then its model, context and compute MiB. The graphics
    /// need every line, since the Host part comes out of the same memory; the processor the Host line. nil when no line says what was asked for.
    static func parse(_ text: String, processor: Bool) -> Double? {
        var total = 0.0, model = 0.0
        for line in text.split(whereSeparator: \.isNewline) {
            let words = line.split(whereSeparator: \.isWhitespace)
            guard words.count == 4, words[0].first?.isLetter == true, case let host = words[0].lowercased() == "host", host || !processor else { continue }
            let parts = words.dropFirst().compactMap { Int64($0) }
            guard parts.count == 3, parts.allSatisfy({ $0 >= 0 }) else { continue }
            if host == processor { model += Double(parts[0]) }
            total += parts.reduce(0.0) { $0 + Double($1) }
        }
        return model > 0 ? total * 1_048_576 : nil
    }

    // MARK: what is known

    private static let lock = NSLock()
    private static var loaded: (file: String, all: [String: Kept])?
    /// Files, engines and formats whose measurement failed. They are not tried again until Mason restarts.
    private static var failures: Set<String> = []

    static func file(_ home: URL) -> URL { home.appendingPathComponent("model-needs.json") }

    /// The saved figures, read again when the file changed: the app and the command line both write it.
    private static func load(_ home: URL) -> [String: Kept] {
        let file = file(home)
        guard let attributes = try? FileManager.default.attributesOfItem(atPath: file.path) else { return [:] }
        let stamp = ModelLibrary.fileKey(file.path, attributes)
        if let loaded, loaded.file == stamp { return loaded.all }
        let all = (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode([String: Kept].self, from: $0) } ?? [:]
        loaded = (stamp, all)
        return all
    }

    /// One model file with one engine, by path, size and time, so a figure never outlives either.
    static func key(_ model: LocalModel, runtime: String) -> String? {
        var parts = ["v3", "2048", "1024"]
        for path in ModelMemory.parts(of: URL(fileURLWithPath: model.path)).map(\.path) + [runtime] {
            guard let attributes = try? FileManager.default.attributesOfItem(atPath: URL(fileURLWithPath: path).resolvingSymlinksInPath().path) else { return nil }
            parts.append(ModelLibrary.fileKey(path, attributes))
        }
        return hash(parts)
    }
    private static func hash(_ parts: [String]) -> String {
        var hash = Sha256()
        hash.update(Data(parts.joined(separator: "\0").utf8))
        return hash.hex()
    }

    /// The key of a model that isn't here (docs/design/model-pages.md, section 4): its shape and the size of the build that was
    /// asked about. Not the engine's version: the next one says the same but for a few megabytes, and asking again costs a
    /// header.
    static func hubKey(_ shape: String, bytes: Int64, processor: Bool) -> String {
        hash(["hub", "2", shape, String(bytes), processor ? processorName : "", "2048", "1024"])
    }

    /// The figures known for a model with the engine in use, by cache format and size. On an Intel Mac the engine only
    /// runs on the processor, so its figures are the ones the usual settings use.
    public static func known(_ model: LocalModel, runtime: String? = nil, home: URL = DataHome.url) -> [String: [Int: Double]] {
        guard !model.transformers else { return [:] }
        lock.lock()
        let all = load(home)
        lock.unlock()
        // Most models have no figures, and then the engine need not be looked for.
        guard all.values.contains(where: { $0.model == model.path }), let engine = runtime ?? LlamaRuntime.find(),
              let key = key(model, runtime: engine), let kept = all[key] else { return [:] }
        return figures(kept)
    }
    /// The figures kept under a key; nil when there are none.
    static func of(_ key: String, home: URL) -> [String: [Int: Double]]? {
        lock.lock()
        let kept = load(home)[key]
        lock.unlock()
        return kept.map(figures).flatMap { $0.isEmpty ? nil : $0 }
    }
    private static func figures(_ kept: Kept) -> [String: [Int: Double]] {
        var needs: [String: [Int: Double]] = [:]
        for (name, sizes) in kept.needs {
            for (size, bytes) in sizes { if let tokens = Int(size), bytes > 0 { needs[name, default: [:]][tokens] = bytes } }
        }
        if MacMemory.read().processor { needs[CachePlan().kv] = needs[processorName] }
        return needs
    }

    /// The figures of another build of the same model: only its weights differ, here by so many bytes.
    static func moved(_ needs: [String: [Int: Double]], by bytes: Double) -> [String: [Int: Double]] {
        needs.mapValues { sizes in sizes.mapValues { max(0, $0 + bytes) } }
    }
    /// Figures that have become old are measured again.
    static func forget(_ key: String, home: URL) {
        lock.lock(); defer { lock.unlock() }
        failures = failures.filter { !$0.hasPrefix(key) }
        var all = load(home)
        if all.removeValue(forKey: key) != nil { write(all, home) }
    }

    /// True when measuring this failed since Mason started, so it isn't asked for again.
    public static func failed(_ model: LocalModel, runtime: String, name: String) -> Bool {
        guard tool(beside: runtime) != nil, let key = key(model, runtime: runtime) else { return true }
        lock.lock(); defer { lock.unlock() }
        return failures.contains(key + name)
    }

    private static func save(_ bytes: Double, key: String, model: String, name: String, tokens: Int, home: URL) {
        lock.lock(); defer { lock.unlock() }
        var all = load(home)
        var kept = all[key] ?? Kept(model: model, at: 0, needs: [:])
        kept.at = Date().timeIntervalSince1970
        kept.needs[name, default: [:]][String(tokens)] = bytes
        all[key] = kept
        // The newest 600 stay, so figures for old engines and deleted files go by themselves.
        if all.count > 600 { all = Dictionary(uniqueKeysWithValues: all.sorted { $0.value.at > $1.value.at }.prefix(600).map { ($0.key, $0.value) }) }
        write(all, home)
    }
    private static func write(_ all: [String: Kept], _ home: URL) {
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        guard let data = try? JSONEncoder().encode(all), (try? data.write(to: file(home), options: .atomic)) != nil else { return }
        loaded = nil
    }

    // MARK: measuring

    /// The sizes that say enough about a model, since the others lie on the line between them: the smallest, 128K and the most
    /// it holds.
    static func fewSizes(_ profile: ModelMemoryProfile) -> [Int] {
        let ladder = ContextSizes.ladder(profile), low = ladder.first ?? ContextSizes.smallest, high = ladder.last ?? low
        return Set([low, 131_072, high]).filter { $0 >= low && $0 <= high }.sorted()
    }
    /// Those sizes for a model that is here, where they aren't known yet, so a list says what the card would say. The figures
    /// that are known after it; nil when there was nothing to ask.
    public static func measureFew(_ model: LocalModel, profile: ModelMemoryProfile, runtime: String, home: URL = DataHome.url) async -> [String: [Int: Double]]? {
        guard !model.transformers, tool(beside: runtime) != nil else { return nil }
        let usual = CachePlan().kv, name = MacMemory.read().processor ? processorName : usual, known = known(model, runtime: runtime, home: home)
        var asked = false
        for size in fewSizes(profile) where known[usual]?[size] == nil {
            if Task.isCancelled || failed(model, runtime: runtime, name: name) { break }
            asked = await measure(model, runtime: runtime, name: name, tokens: size, home: home) != nil || asked
        }
        return asked ? self.known(model, runtime: runtime, home: home) : nil
    }

    /// Lets one measurement run at a time, in the order they were asked for.
    private actor Turn {
        private var busy = false
        private var waiting: [CheckedContinuation<Void, Never>] = []
        func enter() async {
            if busy { await withCheckedContinuation { waiting.append($0) } } else { busy = true }
        }
        func leave() { if waiting.isEmpty { busy = false } else { waiting.removeFirst().resume() } }
    }
    private static let turn = Turn()

    /// Measures one size and saves it. nil when it could not be: then this format isn't tried again this session, except
    /// when the task was cancelled. Runs off the main actor.
    @discardableResult
    public static func measure(_ model: LocalModel, runtime: String, name: String, tokens: Int, home: URL = DataHome.url, timeout: TimeInterval = 20) async -> Double? {
        guard !model.transformers, let key = key(model, runtime: runtime) else { return nil }
        return await measure(key, path: model.path, model: model.path, runtime: runtime, name: name, tokens: tokens, home: home, timeout: timeout)
    }
    /// The same for the file at `path` under a key of the caller's own; `model` is what the figures are kept for.
    @discardableResult
    static func measure(_ key: String, path: String, model: String, runtime: String, name: String, tokens: Int, home: URL, timeout: TimeInterval = 20) async -> Double? {
        guard let tool = tool(beside: runtime) else { return nil }
        await turn.enter()
        var bytes: Double?
        if !Task.isCancelled {
            bytes = await run(tool, arguments(path, name: name, tokens: tokens), timeout: timeout).flatMap { parse($0, processor: name == processorName) }
            if let bytes { save(bytes, key: key, model: model, name: name, tokens: tokens, home: home) }
            else if !Task.isCancelled { remember(failure: key + name) }
        }
        await turn.leave()
        return bytes
    }
    private static func remember(failure: String) { lock.lock(); failures.insert(failure); lock.unlock() }

    /// The program's output, or nil when it failed, took too long or the task was cancelled. The output goes to a file,
    /// so a talkative engine never fills a pipe nobody reads.
    static func run(_ tool: String, _ arguments: [String], timeout: TimeInterval) async -> String? {
        let output = FileManager.default.temporaryDirectory.appendingPathComponent("mason-needs-" + UUID().uuidString + ".txt")
        guard FileManager.default.createFile(atPath: output.path, contents: nil), let handle = try? FileHandle(forWritingTo: output) else { return nil }
        defer { try? handle.close(); try? FileManager.default.removeItem(at: output) }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: tool)
        process.arguments = arguments
        OwnPrograms.ready(process, from: await LoginPath.shared.readyEnvironment())
        process.qualityOfService = .utility
        process.standardOutput = handle; process.standardError = handle; process.standardInput = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return nil }
        let deadline = Date().addingTimeInterval(timeout)
        while process.isRunning {
            if Task.isCancelled || Date() > deadline { kill(process.processIdentifier, SIGKILL); return nil }
            try? await Task.sleep(nanoseconds: 30_000_000)
        }
        guard process.terminationReason == .exit, process.terminationStatus == 0, let data = try? Data(contentsOf: output) else { return nil }
        return String(decoding: data, as: UTF8.self)
    }
}
