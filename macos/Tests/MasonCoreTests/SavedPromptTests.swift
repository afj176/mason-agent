import XCTest
@testable import MasonCore

/// llama-server's saved prompts have a limit that follows the Mac's memory and what the model leaves of it. They are
/// optional: no model is called too big for them, only the suggested size makes room (docs/design/review-fixes.md §21).
final class SavedPromptTests: XCTestCase {
    var folder: URL!
    let gb: Int64 = 1_073_741_824
    private let mac = MacMemory.read, measure = ModelServer.measureBytes

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-prompts-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        unsetenv(SavedPrompts.variable)
    }
    override func tearDownWithError() throws {
        unsetenv(SavedPrompts.variable)
        MacMemory.read = mac; ModelServer.measureBytes = measure
        try? FileManager.default.removeItem(at: folder)
    }

    /// A program that says `help` under a hundred kilobytes of other options, and counts how often it was asked.
    func engine(_ name: String, _ help: String) throws -> String {
        let file = folder.appendingPathComponent(name + "/llama-server")
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data("""
        #!/bin/sh
        echo asked >> "$0.asked"
        i=0; while [ $i -lt 1000 ]; do echo "--an-option-with-a-name N   what it does, in about a hundred characters, as the real help has them"; i=$((i+1)); done
        echo "\(help)"
        """.utf8).write(to: file)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: file.path)
        return file.path
    }
    func times(_ engine: String) -> Int { (try? String(contentsOfFile: engine + ".asked", encoding: .utf8))?.split(separator: "\n").count ?? 0 }

    func testAnEighthOfTheMemoryInStepsOf256MB() {
        let sizes: [(Int64, Int64)] = [(1, 256), (4, 512), (8, 1024), (16, 2048), (18, 2304), (24, 3072), (36, 4608), (48, 6144), (64, 8192), (192, 8192), (512, 8192)]
        for (memory, limit) in sizes { XCTAssertEqual(SavedPrompts.limit(memory * gb), limit, "\(memory) GB") }
        XCTAssertEqual(SavedPrompts.limit(0), 256)
    }

    func testAStartGetsWhatTheModelLeaves() async throws {
        try await ended()
        let cases: [(Double, Int64)] = [(40, 8192), (8, 8192), (7.9, 7936), (4, 4096), (0.8, 768), (0.3, 256), (0.1, 256), (0, 256), (-3000, 256)]
        for (free, amount) in cases {
            let left = Int64(free * Double(gb))
            XCTAssertEqual(SavedPrompts.amount(64 * gb, left: left), amount, "\(free) GB left")
        }
        XCTAssertEqual(SavedPrompts.amount(64 * gb, left: nil), 8192)
        XCTAssertEqual(SavedPrompts.amount(16 * gb, left: 40 * gb), 2048, "never more than the limit")
        XCTAssertEqual(SavedPrompts.amount(64 * gb, left: Int64.min), 256)
        MacMemory.read = { [gb] in MacMemory(physical: 64 * gb, metalLimit: 48 * gb, available: 50 * gb) }
        XCTAssertEqual(SavedPrompts.arguments(beside: 46 * gb), ["--cache-ram", "4096"]); XCTAssertEqual(SavedPrompts.arguments(beside: nil), ["--cache-ram", "8192"])
        MacMemory.read = { [gb] in MacMemory(physical: 64 * gb, metalLimit: 48 * gb) }
        XCTAssertEqual(SavedPrompts.arguments(beside: 60 * gb), ["--cache-ram", "4096"], "what is free can't be read: all of it counts")
    }

    func testABuildIsAskedOnceWhetherItHasTheOption() async throws {
        let current = try engine("current", "-cram, --cache-ram N   set the maximum cache size in MiB"), old = try engine("old", "-c, --ctx-size N   size of the prompt context")
        XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: old), 8 * gb, "one that wasn't asked yet counts as having it")
        var said = await SavedPrompts.limited(EngineOptions.ask(current))
        XCTAssertTrue(said)
        said = await SavedPrompts.limited(EngineOptions.ask(current))
        XCTAssertTrue(said); XCTAssertEqual(times(current), 1)
        said = await SavedPrompts.limited(EngineOptions.ask(old))
        XCTAssertFalse(said)
        XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: old), 0, "it keeps no prompts")
        XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: current), 8 * gb)
        said = await SavedPrompts.limited(EngineOptions.ask(folder.appendingPathComponent("none/llama-server").path))
        XCTAssertFalse(said)
    }

    func testAnAmountOfTheUsersOwnIsLeftAlone() async throws {
        let current = try engine("current", "--cache-ram N")
        setenv(SavedPrompts.variable, "512", 1)
        var said = await SavedPrompts.limited(EngineOptions.ask(current))
        XCTAssertFalse(said); XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: current), gb / 2)
        setenv(SavedPrompts.variable, "0", 1)
        XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: current), 0)
        setenv(SavedPrompts.variable, "-1", 1)
        said = await SavedPrompts.limited(EngineOptions.ask(current))
        XCTAssertFalse(said); XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: current), 8 * gb, "no limit at all: Mason's amount is the room")
        setenv(SavedPrompts.variable, String(Int64.max), 1)
        XCTAssertEqual(SavedPrompts.room(64 * gb, runtime: current), 64 * gb, "more than there is")
    }

    // MARK: the fit

    let floor = ContextSizes.codingFloor()
    /// A model whose sizes go up to `top`, in GB: its weights, what the largest size takes for the conversation, and
    /// working memory.
    func model(_ weights: Double, _ context: Double, _ work: Double, top: Int) -> ModelMemoryProfile {
        let gb = Double(self.gb)
        var profile = ModelMemoryProfile(weightBytes: weights * gb, kvBytesPerToken: context * gb / Double(top), workspaceBytes: work * gb, maxContext: top)
        profile.blocks = 40; profile.weightsKnown = true
        return profile
    }
    /// 14 GB, and 16 more for a conversation of its largest size.
    var nova: ModelMemoryProfile { model(14, 16, 1, top: 8 * floor) }
    /// A Mac in GB. The prompts may take `prompts` of it.
    func memory(_ physical: Int64, metal: Int64?, free: Double, prompts: Double, loaded: [LoadedUse] = []) -> CardMemory {
        var limit: Int64?
        if let metal { limit = metal * gb }
        let mac = MacMemory(physical: physical * gb, metalLimit: limit, available: Int64(free * Double(gb)), processor: metal == nil)
        return CardMemory.now(loaded: loaded, mac: mac, prompts: Int64(prompts * Double(gb)))
    }
    func card(_ profile: ModelMemoryProfile, _ memory: CardMemory, context: Int, cpu: Bool = false) -> ModelCard {
        ModelCard(name: "Nova", path: "/m/n.gguf", setup: CardSetup(context: context, cpu: cpu), running: nil, inUse: nil, memory: memory, profile: profile, graphics: "Apple M4")
    }
    /// Everything Mason says about how a model fits, but which size it suggests.
    func said(_ profile: ModelMemoryProfile, _ memory: CardMemory, cpu: Bool = false) -> [String] {
        let place = cpu ? memory.system : memory, reading = place.reading(stopping: [])
        var said = ["\(ContextFit.of(profile, memory: reading))", "\(memory.free(stopping: []))", reading.deviceLabel]
        said.append(ModelMemory.summary(profile, memory: reading, role: .coding).note)
        for size in ContextSizes.ladder(profile) {
            let card = self.card(profile, memory, context: size, cpu: cpu), view = card.sizeView
            said.append("\(size) \(card.viewVerdict) \(view.tooBig) \(view.headline)")
            said.append(view.question?.title ?? "no question")
            said.append(card.barNote ?? "no note")
            for line in view.lines { said.append(line.text) }
            for button in card.buttons { said.append(button.title) }
            said.append(ModelCard.fitChoice(size, profile: profile, memory: reading, cache: CachePlan(), packs: true) ?? "no choice")
        }
        return said
    }
    /// The size Mason suggests, and what the card, its chip, the terminal and a first start make of it.
    func suggests(_ profile: ModelMemoryProfile, _ memory: CardMemory, _ tokens: Int, _ label: String, _ chip: String, file: StaticString = #filePath, line: UInt = #line) {
        let reading = memory.reading(stopping: [])
        XCTAssertEqual(ContextSizes.bestFit(profile, memory: reading, record: nil).tokens, tokens, file: file, line: line)
        XCTAssertEqual(CardSetup.placed(profile, memory: reading).context, tokens, file: file, line: line)
        let sizes = ContextSizes.ladder(profile)
        XCTAssertEqual(ContextAdvice.suggest(sizes, profile: profile, memory: reading, record: nil), tokens, file: file, line: line)
        let view = card(profile, memory, context: tokens).sizeView
        XCTAssertEqual(view.label, label, file: file, line: line)
        XCTAssertTrue(view.isBest, file: file, line: line)
        let own = view.all.first { $0.tokens == tokens }
        XCTAssertEqual(own?.line, chip, file: file, line: line)
        let advice = ContextAdvice.recommend(profile, memory: reading, record: nil)
        XCTAssertEqual(advice.context, tokens, file: file, line: line)
        // The terminal says it like the card, but without the computer.
        let start = label == "Best fit for this Mac" ? "Best fit: " : "\(label): "
        XCTAssertTrue(advice.text.hasPrefix(start), advice.text, file: file, line: line)
    }

    func testNoModelIsTooBigForThem() {
        // A Mac whose memory is almost full: as much is free as they may take.
        let small = model(0.6, 0.4, 0.3, top: 8 * floor), full = memory(64, metal: 48, free: 8, prompts: 8)
        XCTAssertEqual(said(small, full), said(small, memory(64, metal: 48, free: 8, prompts: 0)))
        XCTAssertEqual(full.free(stopping: []), 8 * gb); XCTAssertEqual(full.reading(stopping: []).promptBytes, Double(8 * gb))
        suggests(small, full, 8 * floor, "Best fit for this Mac", "Best fit")
        let shown = card(small, full, context: 8 * floor)
        XCTAssertFalse(shown.tooBig); XCTAssertEqual(shown.buttons.first?.title, "Load model")
        // 46 GB needed, 52 free.
        let large = model(40, 4, 2, top: 2 * floor), half = memory(64, metal: 56, free: 52, prompts: 8)
        XCTAssertEqual(said(large, half), said(large, memory(64, metal: 56, free: 52, prompts: 0)))
        suggests(large, half, 2 * floor, "Best fit for this Mac", "Best fit")
        // On the processor, and one put there by hand.
        let intel = memory(64, metal: nil, free: 52, prompts: 8)
        XCTAssertEqual(said(large, intel), said(large, memory(64, metal: nil, free: 52, prompts: 0)))
        suggests(large, intel, 2 * floor, "Largest that fits in memory", "Largest that fits")
        let less = memory(64, metal: 24, free: 50, prompts: 8), none = memory(64, metal: 24, free: 50, prompts: 0)
        XCTAssertEqual(said(large, less, cpu: true), said(large, none, cpu: true))
    }

    func testTheSuggestedSizeLeavesThemRoomWhenItCan() {
        let mac = memory(64, metal: 48, free: 40, prompts: 8), bare = memory(64, metal: 48, free: 40, prompts: 0)
        suggests(nova, bare, 8 * floor, "Best fit for this Mac", "Best fit")
        suggests(nova, mac, 4 * floor, "Best fit for this Mac", "Best fit")
        XCTAssertEqual(said(nova, mac), said(nova, bare), "the larger one still fits, in every list")
        let most = ModelMemory.label(8 * floor)
        XCTAssertEqual(ContextFit.of(nova, memory: mac.reading(stopping: [])).text, "Up to \(most)")
        let largest = card(nova, mac, context: 4 * floor).sizeView.all.last!
        XCTAssertEqual(largest.line, "Most this model holds"); XCTAssertEqual(largest.tone, .plain)
        // A size too small for coding isn't suggested for their sake: then it is the largest that fits.
        suggests(nova, memory(64, metal: 48, free: 23.5, prompts: 2.5), floor, "Best fit for this Mac", "Best fit")
        suggests(nova, memory(64, metal: 48, free: 23.5, prompts: 0), floor, "Best fit for this Mac", "Best fit")
        let roomy = memory(64, metal: 48, free: 21, prompts: 0).reading(stopping: [])
        XCTAssertTrue(ContextAdvice.fits(floor / 2, profile: nova, memory: roomy, record: nil), "which is what would leave them room")
        XCTAssertFalse(ContextAdvice.fits(floor, profile: nova, memory: roomy, record: nil))
    }

    func testOnTheProcessorTheWordsDontCallItTheLargest() {
        let intel = memory(64, metal: nil, free: 40, prompts: 8), bare = memory(64, metal: nil, free: 40, prompts: 0)
        suggests(nova, bare, 8 * floor, "Largest that fits in memory", "Largest that fits")
        suggests(nova, intel, 4 * floor, "Suggested for this Mac", "Suggested")
        XCTAssertEqual(said(nova, intel), said(nova, bare))
    }

    func testDiscoverSaysTheSame() {
        var found = DiscoverModel("maker/Nova")
        found.context = 8 * floor
        let build = HubBuild(file: "Nova-Q4_K_M.gguf", bytes: 14 * gb, sha256: "")
        found.build = HubRepository(id: "maker/Nova-GGUF", revision: "main", license: "", gated: false, builds: [build])
        let model = found, needs = nova
        func fit(_ free: Double, _ prompts: Double, read: Bool = true) -> DiscoverFit {
            let reading = memory(64, metal: 48, free: free, prompts: prompts).reading(stopping: [])
            return Discover.fit(model, memory: reading, known: { _, _ in read ? needs : nil })
        }
        XCTAssertEqual(fit(40, 0).room, 8 * floor)
        XCTAssertEqual(fit(40, 8).room, 4 * floor)
        let tight = fit(23.5, 2.5)
        XCTAssertEqual(tight.place, .graphics); XCTAssertEqual(tight.room, floor); XCTAssertFalse(tight.tight)
        // A build whose header Mason hasn't read is judged by all that is free.
        XCTAssertEqual(fit(40, 8, read: false), fit(40, 0, read: false))
    }

    func testNothingChangesWhereMetalLeavesThemRoom() {
        let mac = memory(64, metal: 48, free: 57, prompts: 8), bare = memory(64, metal: 48, free: 57, prompts: 0)
        let room = Double(8 * gb)
        XCTAssertEqual(mac.reading(stopping: []), bare.reading(stopping: []))
        XCTAssertEqual(mac.free(stopping: []), 48 * gb); XCTAssertEqual(mac.system.reading(stopping: []).promptBytes, room)
        // The model in use gives its memory back first.
        let gemma = LoadedUse(path: "/m/g.gguf", name: "Gemma", bytes: 20 * gb)
        let loaded = memory(64, metal: 48, free: 26, prompts: 8, loaded: [gemma])
        XCTAssertEqual(loaded.free(stopping: [gemma.path]), 46 * gb); XCTAssertEqual(loaded.free(stopping: []), 26 * gb)
        XCTAssertEqual(loaded.reading(stopping: [gemma.path]).promptBytes, room); XCTAssertEqual(loaded.reading(stopping: []).promptBytes, room)
    }

    func testATransformersModelKeepsNoPrompts() {
        let mac = memory(64, metal: 48, free: 40, prompts: 8)
        var python = nova; python.transformers = true
        let best = ContextSizes.bestFit(python, memory: mac.reading(stopping: []), record: nil)
        XCTAssertEqual(best, ContextSizes.Best(tokens: 8 * floor, fits: true, enough: true))
        XCTAssertEqual(ModelMemory.readSafetensors(folder).transformers, true)
        XCTAssertNil(ModelMemory.readGguf(folder.appendingPathComponent("none.gguf")).transformers)
    }

    // MARK: a start

    func testWhatAModelTakesOfTheMemory() throws {
        let silent = LocalModel(name: "Nova", path: folder.appendingPathComponent("none.gguf").path, bytes: 9, source: "Test")
        func needed(_ model: LocalModel, _ tokens: Int, cpu: Bool = false, _ kv: String = "f16") -> Int64? {
            ModelServer.needed(ModelServer.planned(model, runtime: "", tokens: tokens, processor: cpu, cache: CachePlan(kv: kv), reader: false), tokens: tokens)
        }
        XCTAssertNil(needed(silent, 4096), "a share that Mason can't work out isn't guessed")
        // A header that says nothing about the conversation: the rough estimate from the size.
        let rough = try XCTUnwrap(StandInEngine.model(in: folder.appendingPathComponent("rough")))
        let bytes = Int64(ModelMemory.read(rough).weightBytes)
        XCTAssertEqual(needed(rough, 16384), PickSizing.needed(weights: bytes, context: 16384))
        // One that gives an estimate: a packed conversation takes less, the processor needs all of it too.
        let most = 1_048_576
        let fields: [(String, GgufHeader.Value)] = [("llama.context_length", .u32(1_048_576)), ("llama.block_count", .u32(64)), ("llama.embedding_length", .u32(8192)), ("llama.attention.head_count", .u32(64))]
        let hungry = try XCTUnwrap(StandInEngine.model(in: folder.appendingPathComponent("hungry"), fields))
        let all = try XCTUnwrap(needed(hungry, most)), packed = try XCTUnwrap(needed(hungry, most, "q8_0")), processor = try XCTUnwrap(needed(hungry, most, cpu: true))
        XCTAssertGreaterThan(all, 1024 * gb); XCTAssertLessThan(packed, all); XCTAssertGreaterThan(processor, 1024 * gb)
    }

    /// Waits for the servers that were told to stop: what they hold counts as free until they have ended.
    func ended() async throws {
        for _ in 0..<1000 where ModelServer.leavingBytes > 0 { try await Task.sleep(nanoseconds: 10_000_000) }
        XCTAssertEqual(ModelServer.leavingBytes, 0, "one that has ended holds nothing")
    }

    func testAModelStartsWithWhatItLeaves() async throws {
        let server = folder.appendingPathComponent("engine/llama-server"), seen = folder.appendingPathComponent("args")
        try StandInEngine.write(to: server, seen: seen)
        let model = try XCTUnwrap(StandInEngine.model(in: folder.appendingPathComponent("nova")))
        func start() async throws -> ModelServer { try await ModelServer.start(model, runtime: server.path, context: 4096, progress: { _ in }) }
        func arguments(after wait: Bool = true) async throws -> [String] {
            if wait { try await ended() }
            let started = try await start()
            defer { started.stop() }
            return try String(contentsOf: seen, encoding: .utf8).components(separatedBy: "\n")
        }
        // It takes a little over 0.75 GB.
        for (free, amount) in [(50.0, "8192"), (5.1, "4352"), (1.6, "768"), (0.5, "256")] {
            MacMemory.read = { [gb] in MacMemory(physical: 64 * gb, metalLimit: 48 * gb, available: Int64(free * Double(gb))) }
            let said = try await arguments()
            XCTAssertEqual(said.suffix(2), ["--cache-ram", amount], said.joined(separator: " "))
        }
        // The model it replaces still runs when the memory is read. What it holds is free in a moment, and counts once.
        MacMemory.read = { [gb] in MacMemory(physical: 64 * gb, metalLimit: 48 * gb, available: gb + gb / 10) }
        ModelServer.measureBytes = { [gb] _ in UInt64(3 * gb) }
        let old = try await start(), watcher = old.process.processIdentifier
        try await ended()
        kill(watcher, SIGSTOP)
        defer { kill(watcher, SIGCONT) }
        old.stop(); old.stop()
        XCTAssertEqual(ModelServer.leavingBytes, 3 * gb)
        let said = try await arguments(after: false)
        XCTAssertEqual(said.suffix(2), ["--cache-ram", "3328"], said.joined(separator: " "))
        kill(watcher, SIGCONT)
        try await ended()

        setenv(SavedPrompts.variable, "0", 1)
        let own = try await arguments()
        XCTAssertFalse(own.contains("--cache-ram"))
        try await ended()
    }
}
