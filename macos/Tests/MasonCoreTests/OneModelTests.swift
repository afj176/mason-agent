import XCTest
@testable import MasonCore

/// One model for the whole app, several loaded, the card on the Models page and the "can't read images" question
/// (docs/design/models-page.md).
final class OneModelTests: XCTestCase {
    var home: URL!
    var folder: URL!
    let gb: Int64 = 1_073_741_824

    override func setUpWithError() throws {
        home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-one-" + UUID().uuidString)
        folder = home.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: home) }

    // MARK: loaded models

    final class FakeServer: OwnedServer {
        let modelPath: String, endpoint: ModelEndpoint
        var isRunning = true, stops = 0
        init(_ name: String, port: Int) { modelPath = "/m/\(name).gguf"; endpoint = ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: name) }
        func stop() { isRunning = false; stops += 1 }
    }

    func testAPickReplacesTheModelInUseUnlessItGoesAlongside() {
        let a = FakeServer("a", port: 1), b = FakeServer("b", port: 2), c = FakeServer("c", port: 3)
        var loaded = LoadedModels<FakeServer>()
        loaded.makeRoom(for: a.modelPath, inUse: nil); loaded.add(a)
        loaded.makeRoom(for: b.modelPath, inUse: a.endpoint, alongside: true); loaded.add(b)
        XCTAssertTrue(a.isRunning && b.isRunning, "alongside keeps both")
        XCTAssertTrue(loaded.at(a.endpoint) === a && loaded.file(b.modelPath) === b)
        loaded.makeRoom(for: c.modelPath, inUse: b.endpoint); loaded.add(c)
        XCTAssertFalse(b.isRunning, "the one in use stops")
        XCTAssertEqual(loaded.paths, [a.modelPath, c.modelPath], "the other loaded one stays")
        loaded.stop(c.modelPath)
        XCTAssertTrue(loaded.next === a, "another loaded model takes over")
        loaded.stopAll()
        XCTAssertTrue(loaded.servers.isEmpty && ![a, b, c].contains { $0.isRunning })
        XCTAssertNil(loaded.next)
    }

    func testAModelLoadedAlongsideLeavesTheOneInUseInUse() {
        let a = FakeServer("a", port: 1), b = FakeServer("b", port: 2)
        var loaded = LoadedModels<FakeServer>()
        XCTAssertTrue(loaded.takesOver(a.modelPath, inUse: nil, alongside: true), "the only one is used")
        loaded.add(a)
        XCTAssertFalse(loaded.takesOver(b.modelPath, inUse: a.endpoint, alongside: true))
        XCTAssertTrue(loaded.takesOver(b.modelPath, inUse: a.endpoint, alongside: false))
        XCTAssertTrue(loaded.takesOver(a.modelPath, inUse: a.endpoint, alongside: true), "a reload of the one in use")
        XCTAssertFalse(loaded.takesOver(b.modelPath, inUse: ModelEndpoint(url: "http://127.0.0.1:1234/", model: "elsewhere"), alongside: true))
    }

    func testAConnectedModelInUseLeavesTheLoadedOnesAlone() {
        let a = FakeServer("a", port: 1), b = FakeServer("b", port: 2)
        var loaded = LoadedModels<FakeServer>()
        loaded.add(a)
        loaded.makeRoom(for: b.modelPath, inUse: ModelEndpoint(url: "http://127.0.0.1:1234/", model: "elsewhere")); loaded.add(b)
        XCTAssertTrue(a.isRunning)
        XCTAssertNil(loaded.at(ModelEndpoint(url: "http://127.0.0.1:1234/", model: "elsewhere")))
    }

    func testARunningRequestKeepsItsModelUntilItEnds() {
        let a = FakeServer("a", port: 1), b = FakeServer("b", port: 2)
        var loaded = LoadedModels<FakeServer>()
        loaded.add(a)
        loaded.makeRoom(for: b.modelPath, inUse: a.endpoint, busy: true); loaded.add(b)
        XCTAssertTrue(a.isRunning, "the request still uses it")
        loaded.stop(b.modelPath)
        XCTAssertNil(loaded.next, "a model about to stop does not take over")
        loaded.settle()
        XCTAssertFalse(a.isRunning)
        // Picked again before the request ended: it stays.
        let c = FakeServer("c", port: 3), d = FakeServer("d", port: 4)
        loaded.add(c); loaded.makeRoom(for: d.modelPath, inUse: c.endpoint, busy: true); loaded.add(d)
        loaded.keep(c.modelPath); loaded.settle()
        XCTAssertTrue(c.isRunning && d.isRunning)
    }

    func testLoadingTheSameFileAgainStopsItsOldCopyAndAStoppedServerIsDropped() {
        let old = FakeServer("a", port: 1), new = FakeServer("a", port: 2)
        var loaded = LoadedModels<FakeServer>()
        loaded.add(old)
        loaded.makeRoom(for: old.modelPath, inUse: nil, alongside: true); loaded.add(new)
        XCTAssertFalse(old.isRunning)
        XCTAssertTrue(loaded.file(new.modelPath) === new)
        new.isRunning = false
        XCTAssertTrue(loaded.dropStopped().first === new)
        XCTAssertTrue(loaded.servers.isEmpty)
    }

    // MARK: settings

    func testMasonPlacesTheModelAndAHandPlacedOneSaysSo() {
        let setup = CardSetup(context: 32768)
        XCTAssertFalse(setup.byHand); XCTAssertFalse(setup.packed); XCTAssertEqual(setup.device, "GPU")
        let layers = CardSetup(context: 8192, cache: CachePlan(kv: "q4_0", layers: 12))
        XCTAssertTrue(layers.byHand); XCTAssertTrue(layers.packed); XCTAssertEqual(layers.device, "12 GPU layers")
        let processor = CardSetup(context: 8192, cpu: true, cache: CachePlan(kv: "q8_0", layers: 12))
        XCTAssertEqual(processor.cache, CachePlan(), "the processor keeps the conversation at full accuracy")
        XCTAssertEqual(processor.device, "CPU")
        func placement(_ setup: CardSetup) -> String { var shown = card(); shown.setup = setup; return shown.sizeView.lines[1].text }
        XCTAssertEqual(placement(setup), "All on the graphics, full speed")
        XCTAssertEqual(placement(layers), "12 of 32 layers on the graphics, placed by hand", "a number of layers from the command line is shown")
        XCTAssertEqual(placement(processor), "Runs on the processor, slowest")
        var named = card(); named.graphics = "Apple M3 Max"
        XCTAssertEqual(named.sizeView.lines[1], CardLine(.good, "All on your Apple M3 Max, full speed"))
        // Picking a size on the card places the model again.
        var hand = card(); hand.setup = layers
        XCTAssertEqual(hand.choosing(16384), CardSetup(context: 16384))
        XCTAssertNil(hand.sizeView.question, "a model placed by hand is not asked how to fit")
    }

    func testTheCardOpensOnTheRememberedSettings() {
        let model = LocalModel(name: "m-Q4_K_M", path: "/m/m.gguf", bytes: 4 * gb, source: "Test")
        var preferences = Preferences()
        preferences.remember(model.path, context: 32768, cpu: false, cache: CachePlan(kv: "q8_0", layers: 12))
        let memory = MemoryReading(freeBytes: 24e9, totalBytes: 32e9, label: "Unified memory")
        let chosen = CardSetup.chosen(for: model, profile: profile(), memory: memory, preferences: preferences, home: home)
        XCTAssertEqual(chosen, CardSetup(context: 32768, cache: CachePlan(kv: "q8_0", layers: 12)))
        preferences.remember(model.path, context: 999_999_999, cpu: false)
        XCTAssertNotEqual(CardSetup.chosen(for: model, profile: profile(), memory: memory, preferences: preferences, home: home).context, 999_999_999, "a size it can't hold is not used")
    }

    // MARK: the card

    /// 8 GB of weights, 0.5 GB of working memory and 128 KB of context for each token: 2 GB at 16K.
    func profile(max: Int = 131072) -> ModelMemoryProfile {
        var profile = ModelMemoryProfile(weightBytes: Double(8 * gb), kvBytesPerToken: 131072, workspaceBytes: Double(gb) / 2, maxContext: max)
        profile.blocks = 32
        return profile
    }
    func card(context: Int = 32768, running: CardSetup? = nil, inUse: (String, String?)? = nil, others: Int64 = 3, loaded: [LoadedUse] = [], loading: Bool = false, max: Int = 131072) -> ModelCard {
        ModelCard(name: "Qwen", path: "/m/q.gguf", setup: CardSetup(context: context), running: running, inUse: inUse.map { (name: $0.0, path: $0.1) }, loading: loading,
                  memory: CardMemory(ceiling: 24 * gb, physical: 40 * gb, others: others * gb, loaded: loaded), profile: profile(max: max))
    }
    var gemma: LoadedUse { LoadedUse(path: "/m/g.gguf", name: "Gemma", bytes: 6 * gb) }

    func testTheStateLineAndButtonsOfEveryState() {
        func say(_ card: ModelCard) -> [String] { [card.stateLine] + card.buttons.map { ($0.primary ? "*" : "") + $0.title } }
        XCTAssertEqual(say(card()), ["Not loaded", "*Load model"])
        XCTAssertEqual(say(card(inUse: ("LM Studio model", nil))), ["Not loaded", "*Load model"], "a connected model is not one Mason stops")
        XCTAssertEqual(say(card(inUse: ("Gemma", "/m/g.gguf"), loaded: [gemma])), ["Not loaded · Gemma is running", "Load alongside", "*Switch to this model"])
        XCTAssertEqual(say(card(loading: true)), ["Loading"])
        let running = CardSetup(context: 32768), own = LoadedUse(path: "/m/q.gguf", name: "Qwen", bytes: 12 * gb)
        XCTAssertEqual(say(card(running: running, inUse: ("Qwen", "/m/q.gguf"), loaded: [own])), ["Ready", "Test speed", "Unload"])
        XCTAssertEqual(say(card(context: 65536, running: running, inUse: ("Qwen", "/m/q.gguf"), loaded: [own])), ["Ready", "*Reload at 64K", "Test speed", "Unload"])
        XCTAssertEqual(say(card(running: running, inUse: ("Gemma", "/m/g.gguf"), loaded: [own, gemma])), ["Loaded · Gemma is in use", "Unload", "*Use this model"])
        XCTAssertEqual(say(card(context: 16384, running: running, inUse: ("Gemma", "/m/g.gguf"), loaded: [own, gemma])), ["Loaded · Gemma is in use", "Unload", "*Reload at 16K"])
        XCTAssertEqual(card().remembers, "Mason places the model for you and remembers your choice for Qwen.")
    }

    func testTheMemoryLineAndASentenceOnlyWhenThereIsSomethingToSay() {
        XCTAssertEqual(card().sizeView.lines[2], CardLine(.good, "12.5 of 24.0 GB shared memory"))
        XCTAssertEqual(card(context: 131072).sizeView.lines[2], CardLine(.caution, "24.5 GB of shared memory in all"))
        XCTAssertEqual(card().barNote, "The graphics share this Mac's memory. Other apps are using 3.0 GB of it.")
        XCTAssertEqual(card(others: 0).barNote, "The graphics share this Mac's memory.", "never zero of anything")
        XCTAssertEqual(card(inUse: ("Gemma", "/m/g.gguf"), others: 0, loaded: [gemma]).barNote, "The graphics share this Mac's memory. Both together: 18.5 GB, which fits.")
        XCTAssertEqual(card(inUse: ("Gemma", "/m/g.gguf"), others: 8, loaded: [gemma]).barNote, "The graphics share this Mac's memory. Other apps are using 8.0 GB of it. Both together: 18.5 GB, which doesn't fit.")
        let running = CardSetup(context: 32768), own = LoadedUse(path: "/m/q.gguf", name: "Qwen", bytes: 12 * gb)
        let live = card(running: running, inUse: ("Qwen", "/m/q.gguf"), loaded: [own, gemma])
        XCTAssertEqual(live.sizeView.lines[2].text, "12.0 of 24.0 GB shared memory", "what it measured while it runs")
        XCTAssertEqual(live.barNote, "The graphics share this Mac's memory. Other apps are using 3.0 GB of it. Both together: 18.0 GB, which fits.")
        var unknown = card(others: 0)
        unknown.profile = ModelMemory.unknown("no estimate", weights: Double(8 * gb), maxContext: 32768, declared: true)
        XCTAssertEqual(unknown.sizeView.lines[2], CardLine(.plain, "8.0 GB for the model. Its context is measured when it loads."))
        XCTAssertEqual(unknown.barNote, "The graphics share this Mac's memory.")
    }

    func testTheBarHoldsEveryPartAndNeverLessThanTheGraphics() {
        let plain = card()
        XCTAssertEqual(plain.bar.map(\.label), ["Other apps", "Qwen", "32K context"])
        XCTAssertEqual(plain.bar.map(\.bytes), [3 * gb, 8 * gb + gb / 2, 4 * gb])
        XCTAssertFalse(plain.bar.contains(where: \.live), "nothing is loaded yet")
        XCTAssertEqual(plain.barTotal, 24 * gb)
        XCTAssertGreaterThan(card(context: 131072).barTotal, 24 * gb)
        let own = LoadedUse(path: "/m/q.gguf", name: "Qwen", bytes: 12 * gb)
        let both = card(running: CardSetup(context: 32768), inUse: ("Qwen", "/m/q.gguf"), loaded: [own, gemma])
        XCTAssertEqual(both.bar.map(\.label), ["Other apps", "Qwen", "32K context", "Gemma"])
        XCTAssertEqual(both.bar.map(\.live), [false, true, true, true])
        XCTAssertEqual(card(inUse: ("Gemma", "/m/g.gguf"), loaded: [gemma]).bar.map(\.label), ["Other apps", "Qwen", "32K context", "Gemma"], "any other loaded model is drawn")
    }

    func testTheSizeInViewTheChipsAndEverySize() {
        let floor = ContextSizes.codingFloor()
        let view = card().sizeView
        XCTAssertEqual(view.headline, "32K context")
        XCTAssertEqual(view.label, "Your choice"); XCTAssertFalse(view.isBest)
        XCTAssertEqual(view.lines[0], floor <= 32768 ? CardLine(.good, "Enough for coding sessions") : CardLine(.caution, "Small for coding. Short chats only."))
        XCTAssertEqual(view.floorNote, "Coding sessions need \(ModelMemory.label(floor)) or more")
        XCTAssertEqual(view.chips.map(\.label), ["16K", "32K", "64K", "128K"], "the best fit, the sizes around it and the most the model holds")
        XCTAssertEqual(view.chips.map(\.selected), [false, true, false, false])
        XCTAssertEqual(view.chips[2], SizeChoice(tokens: 65536, memory: "16.5 GB", line: "Best fit", tone: .good, selected: false))
        XCTAssertEqual(view.chips[3], SizeChoice(tokens: 131072, memory: "24.5 GB", line: "Most this model holds", tone: .caution, selected: false))
        XCTAssertEqual(view.all.map(\.label), ["2K", "4K", "8K", "16K", "32K", "64K", "128K"], "every size, doubling from 2K")
        XCTAssertEqual(view.all.suffix(4).map(\.memory), ["10.5 GB", "12.5 GB", "16.5 GB", "24.5 GB"])
        XCTAssertEqual(view.all[0].line, floor > 2048 ? "Short chats only" : "Fits")
        XCTAssertEqual(view.allTitle, "All 7 sizes"); XCTAssertTrue(view.hasMore)
        XCTAssertNil(view.question, "nothing is asked about a size that fits")

        let best = card(context: 65536).sizeView
        XCTAssertEqual(best.label, "Best fit for this Mac"); XCTAssertTrue(best.isBest)
        XCTAssertEqual(best.headline, "64K context")
        XCTAssertEqual(best.lines.map(\.tone), [floor <= 65536 ? .good : .caution, .good, .good])

        // Less room: 16K is the best fit, 32K is tight and 64K says by how much it is too big.
        let less = card(others: 8).sizeView
        XCTAssertEqual(less.chips.map(\.label), ["8K", "16K", "32K", "128K"])
        XCTAssertEqual(less.chips[1].line, "Best fit")
        XCTAssertEqual(less.chips[2].line, "Just fits")
        XCTAssertEqual(less.all.first { $0.tokens == 65536 }?.line, "512 MB too big")
        XCTAssertEqual(less.all.first { $0.tokens == 65536 }?.tone, .caution)

        // A model with few sizes has no links, and a custom size takes the place of the neighbour nearest to it.
        let small = card(context: 4096, max: 8192).sizeView
        XCTAssertEqual(small.chips.map(\.label), ["2K", "4K", "8K"]); XCTAssertFalse(small.hasMore)
        let custom = card(context: 24576).sizeView
        XCTAssertEqual(custom.chips.map(\.label), ["16K", "24K", "64K", "128K"])
        XCTAssertEqual(custom.chips.map(\.selected), [false, true, false, false])
        XCTAssertEqual(custom.allTitle, "All 8 sizes")

        var ran = card()
        ran.profile.observations = [FitObservation(tokens: 16384, gib: 10, time: 1)]
        XCTAssertEqual(ran.sizeView.chips[0].line, "Ran here before")
        var recorded = card()
        var started = ModelRecord.Context(); started.starts = 1
        recorded.record = ModelRecord(name: "Qwen"); recorded.record?.contexts["16384"] = started
        XCTAssertEqual(recorded.sizeView.chips[0].line, "Ran here before")
    }

    func testACustomSizeOnTheCard() {
        XCTAssertEqual(card().custom("48k").setup, CardSetup(context: 49152))
        XCTAssertEqual(card().custom("100000").setup?.context, 100_000)
        XCTAssertEqual(card().custom("1m").problem, "Qwen holds up to 128K.")
        XCTAssertNil(card().custom("1m").setup)
        XCTAssertEqual(card().custom("lots").problem, ContextSizes.howToType)
        XCTAssertEqual(card(max: 1_048_576).custom("1m").setup?.context, 1_048_576)
    }

    func testTheFitQuestionOnAMacHasTwoAnswers() {
        // 128K needs 24.5 GB and 21 GB is free. Packed (q8_0) it needs 17 GB.
        let big = card(context: 131072)
        let question = big.sizeView.question
        XCTAssertEqual(question?.title, "128K is 3.5 GB too big for this Mac's memory. How should it fit?")
        XCTAssertEqual(question?.options.map(\.title), ["Pack the conversation tighter", "Load it at full accuracy anyway"], "memory is shared, so there is no system memory to put it in")
        XCTAssertEqual(question?.options.first?.detail, "Stays on the graphics chip at full speed. Very long sessions can lose a little accuracy.")
        XCTAssertEqual(question?.options.first?.kv, "q8_0"); XCTAssertEqual(question?.options.map(\.selected), [false, true])
        XCTAssertEqual(question?.options.last?.detail, "Uses more memory than macOS advises. It may be slow or fail.")
        XCTAssertEqual(big.sizeView.lines[1], CardLine(.caution, "Uses more memory than macOS advises"))
        XCTAssertEqual(big.sizeView.label, "Your choice"); XCTAssertFalse(big.sizeView.tooBig, "it can be made to fit")
        XCTAssertEqual(big.barNote, "The graphics can use up to 24.0 GB of this Mac's memory.")
        XCTAssertEqual(big.choosing(131072).cache.kv, "q8_0", "picking the size takes the first answer")

        var packed = big
        packed.setup = big.answering("q8_0")
        XCTAssertEqual(packed.setup, CardSetup(context: 131072, cache: CachePlan(kv: "q8_0")))
        XCTAssertEqual(packed.sizeView.question?.options.map(\.selected), [true, false], "the answer shows, and can be changed")
        XCTAssertEqual(packed.sizeView.lines[2], CardLine(.good, "17.0 of 24.0 GB shared memory"), "the headline lines follow the answer at once")
        XCTAssertEqual(packed.sizeView.lines[1].text, "All on the graphics, conversation packed tighter")
        XCTAssertEqual(packed.bar.map(\.bytes), [3 * gb, 8 * gb + gb / 2, 8 * gb + gb / 2], "and so does the bar")
        XCTAssertEqual(packed.answering("f16"), big.setup)
        XCTAssertEqual(packed.choosing(65536), CardSetup(context: 65536), "a size that fits is not packed")
        XCTAssertEqual(packed.buttons.first?.title, "Load model")

        // Still too big however it is packed: no question, and the card says so.
        let none = card(context: 131072, others: 12)
        XCTAssertNil(none.sizeView.question)
        XCTAssertTrue(none.sizeView.tooBig)
        XCTAssertEqual(none.sizeView.label, "Too big for this Mac")
        XCTAssertEqual(none.sizeView.headline, "Needs 24.5 GB")
        XCTAssertEqual(none.sizeView.lines, [CardLine(.caution, "This Mac has 12.0 GB free for a model"), CardLine(.caution, "It is likely to fail or stop responding if you load it")])
        XCTAssertEqual(none.buttons, [CardButton(action: .load, title: "Load anyway", primary: false)])
        XCTAssertEqual(none.sizeView.chips.last?.line, "Too big for this Mac"); XCTAssertEqual(none.sizeView.chips.last?.tone, .bad)
        // An engine that can't pack is not offered it.
        var folder = big; folder.packs = false
        XCTAssertNil(folder.sizeView.question)

        // The command line prints the same choice.
        let free = big.memory.reading(stopping: [big.path])
        XCTAssertEqual(ModelCard.fitChoice(131072, profile: profile(), memory: free, cache: CachePlan(), packs: true),
                       "128K is 3.5 GB too big for this Mac's memory. Add --kv q8_0 to pack the conversation tighter, which fits.")
        XCTAssertEqual(ModelCard.fitChoice(131072, profile: profile(), memory: none.memory.reading(stopping: [none.path]), cache: CachePlan(), packs: true),
                       "Too big for this Mac's memory: 128K needs 12.5 GB more.")
        XCTAssertNil(ModelCard.fitChoice(65536, profile: profile(), memory: free, cache: CachePlan(), packs: true))
    }

    func testFitWordsInLists() {
        let memory = CardMemory(ceiling: 24 * gb, physical: 40 * gb, others: 3 * gb, loaded: [gemma])
        XCTAssertEqual(ContextFit.of(profile(), memory: memory.reading(stopping: [gemma.path])).text, "Up to 64K")
        let none = ContextFit.of(profile(), memory: MemoryReading(freeBytes: Double(4 * gb), totalBytes: Double(40 * gb), label: ""))
        XCTAssertEqual(none, ContextFit(text: "Too big for this Mac", tone: .spills), "8 GB of weights in 4 GB, however it is packed")
        let now = CardMemory.now(loaded: [gemma], mac: MacMemory(physical: 40 * gb, metalLimit: 24 * gb, available: 12 * gb))
        XCTAssertEqual(now.others, 6 * gb, "what is neither available nor Mason's")
        XCTAssertEqual(now.free(stopping: [gemma.path]), 18 * gb)
        XCTAssertEqual(now.free(stopping: []), 12 * gb)
    }

    func testTheMarksAndCells() {
        var declared = DeclaredAbilities(source: "file")
        XCTAssertEqual(AbilityMarks.of(declared).map(\.text), ["Doesn't say it writes code", "Can't read images"])
        declared.toolCalls = true; declared.reasoning = true; declared.vision = true
        XCTAssertEqual(AbilityMarks.of(declared).map(\.text), ["Calls tools", "Thinks", "Reads images"])
        XCTAssertTrue(AbilityMarks.of(declared).allSatisfy(\.has))
        let chat = LocalModel(name: "a", path: "/a.gguf", bytes: gb, source: "x"), embed = LocalModel(name: "nomic-embed-text", path: "/n.gguf", bytes: gb, source: "x")
        XCTAssertEqual(CodingTestWords.cell(chat, record: nil), "Not tested")
        XCTAssertEqual(CodingTestWords.cell(embed, record: nil), "Not for code")
        XCTAssertNotNil(embed.cannotRun); XCTAssertNil(chat.cannotRun)
        XCTAssertEqual(LocalModel(name: "Qwen3-Coder-30B-Q4_K_M", path: "/q.gguf", bytes: gb, source: "x").displayName, "Qwen3-Coder-30B")
    }

    // MARK: files

    func testNoModelFileIsLeftOutAndOllamasAreFound() throws {
        let store = home.appendingPathComponent("ollama"), digest = String(repeating: "a", count: 64)
        func put(_ path: String, _ data: Data) throws {
            let file = store.appendingPathComponent(path)
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: file)
        }
        try put("blobs/sha256-" + digest, Data("GGUF".utf8) + Data(count: 2_000_000))
        try put("manifests/registry.ollama.ai/library/qwen3/8b", Data(#"{"layers": [{"mediaType": "application/vnd.ollama.image.model", "digest": "sha256:\#(digest)"}, {"mediaType": "application/vnd.ollama.image.model", "digest": "sha256:../../etc/passwd"}]}"#.utf8))
        try put("tiny.gguf", Data("GGUF".utf8) + Data(count: 100))
        let found = ModelLibrary.scan([("Ollama", store)])
        XCTAssertEqual(Set(found.map(\.name)), ["qwen3:8b", "tiny"])
        XCTAssertEqual(found.first { $0.name == "qwen3:8b" }?.startable, true)
        XCTAssertNotNil(found.first { $0.name == "tiny" }?.cannotRun, "listed, with the reason")
    }

    // MARK: pictures

    func testTheListsHoldEveryFileAndFilterByWords() throws {
        func file(_ name: String, _ bytes: Int64 = 4_000_000_000) -> LocalModel { LocalModel(name: name, path: "/m/a/\(name).gguf", bytes: bytes, source: "x") }
        let models = [file("nomic-embed-text-Q8_0"), file("Tiny-Coder-Q4_K_M"), file("Looker-Q5_K_M")]
        var looks = DeclaredAbilities(source: "file"); looks.vision = true
        let memory = CardMemory(ceiling: 20 * gb, physical: 32 * gb, others: 0, loaded: [])
        let rows = ModelRow.list(models, declared: [models[2].path: looks], profiles: [:], memory: memory, inUse: nil, home: home)
        XCTAssertEqual(rows.map(\.name), ["Tiny-Coder", "Looker", "nomic-embed-text"], "a file Mason can't run stays, last")
        XCTAssertNotNil(rows[2].why)
        XCTAssertEqual(rows[2].fit, .none)
        XCTAssertEqual(rows.map(\.images), ["Doesn't say", "Yes", "Doesn't say"])
        XCTAssertEqual(ModelRow.matching(rows, "coder q4").map(\.name), ["Tiny-Coder"])
        XCTAssertEqual(ModelRow.matching(rows, "", imagesOnly: true).map(\.name), ["Looker"])
        XCTAssertEqual(ModelRow.matching(rows, " ").count, 3)
    }

    func testAHubRowTakesTheBestFileOrTheOneAskedFor() {
        func build(_ file: String, _ size: Double) -> HubBuild { HubBuild(file: file, bytes: Int64(size * Double(gb)), sha256: String(repeating: "a", count: 64)) }
        var declared = DeclaredAbilities(source: "file"); declared.toolCalls = true; declared.reasoning = true; declared.contextTrain = 131072
        func repository(gated: Bool = false, _ builds: [HubBuild]) -> HubRepository {
            HubRepository(id: "org/Qwen9-GGUF", revision: "r", license: "", gated: gated, builds: builds, declared: declared)
        }
        let files = [build("Qwen9-Q4_K_M.gguf", 8), build("Qwen9-Q8_0.gguf", 60)]
        let row = HubRow(repository(files), graphics: 16 * gb, memory: 32 * gb)
        XCTAssertEqual(row.build?.variant, "Q4_K_M")
        XCTAssertEqual(row.get, "Get · 8.0 GB")
        XCTAssertTrue(row.line.hasPrefix("Up to ") && row.line.hasSuffix(" · Calls tools, thinks"), row.line)
        XCTAssertEqual(HubRow(repository(files), best: true, graphics: 16 * gb, memory: 32 * gb).why, "Best fit for this Mac")
        let asked = HubRow(repository(files), asked: "qwen9 q8_0", graphics: 16 * gb, memory: 32 * gb)
        XCTAssertEqual(asked.build?.variant, "Q8_0")
        XCTAssertEqual(asked.fit.text, "Too big for this Mac")
        XCTAssertNotNil(asked.get, "nothing stops a download that is too big")
        XCTAssertNil(HubRow(repository(gated: true, files), graphics: 16 * gb, memory: 32 * gb).get)
        XCTAssertEqual(HubRow(repository([]), graphics: 16 * gb, memory: 32 * gb).line, "No file here that Mason can run")
        XCTAssertEqual(HubRow.searchText("qwen9 Q8_0"), "qwen9")
        XCTAssertEqual(HubRow.searchText("Q8_0"), "Q8_0")
    }

    func testTheEngineLine() {
        XCTAssertEqual(EngineWords.line(installed: false, build: nil, update: nil, current: false), "llama.cpp is not installed yet")
        XCTAssertEqual(EngineWords.line(installed: true, build: "b1", update: nil, current: true), "llama.cpp b1 · \(LlamaRuntime.backend) · up to date")
        XCTAssertEqual(EngineWords.line(installed: true, build: "b1", update: "b2", current: false), "llama.cpp b1 · \(LlamaRuntime.backend) · b2 is out")
    }

    func testTheCardOffersALoadedModelFirstThenTheOneWithTheMostContext() {
        func candidate(_ name: String, _ context: Int, fits: Bool = true, loaded: Bool = false) -> ImageCandidate { ImageCandidate(name: name, path: "/" + name, context: context, fits: fits, loaded: loaded) }
        XCTAssertNil(ImageCandidate.best([candidate("big", 16384, fits: false)]))
        XCTAssertEqual(ImageCandidate.best([candidate("a", 16384), candidate("b", 65536)])?.name, "b")
        XCTAssertEqual(ImageCandidate.best([candidate("a", 16384, loaded: true), candidate("b", 65536)])?.name, "a")
        let card = ImageCard(model: "Qwen", need: .page, suggestion: candidate("Gemma", 65536))
        XCTAssertEqual([card.title, card.text, card.action], ["Qwen can't read images", "So it can't look at the page. Gemma can, and it fits at 64K.", "Switch model"])
        let none = ImageCard(model: "Qwen", need: .window, suggestion: nil)
        XCTAssertEqual([none.text, none.action], ["So it can't look at the window. None of your models that fit reads images.", "Open Models"])
        XCTAssertEqual(card.question.choices, ["Switch model", "Keep going without"])
    }

    func testTheRequestCarriesOnWithTheOtherModelAndIsAskedOnce() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: Workspace(path: folder.path).root.path, permission: .auto)
        let blind = ScriptedModel([ModelReply(text: "unused")]), other = ScriptedModel([ModelReply(text: "unused")])
        let agent = Agent(store: store, model: blind, approve: { _ in true }, emit: { _ in })
        agent.visionPinned = false
        var asked: [ImageNeed] = []
        agent.switchForImages = { need in asked.append(need); agent.visionPinned = true; return other }
        let sees = await agent.seesImages(.page, session: &session)
        XCTAssertTrue(sees); XCTAssertEqual(asked, [.page])
        XCTAssertTrue((agent.model as AnyObject) === other, "the rest of the request uses the model that was picked")
        agent.visionDeclared = false
        let again = await agent.seesImages(.window, session: &session)
        XCTAssertFalse(again); XCTAssertEqual(asked, [.page], "asked once per session")
        // Saved with the session, so it is not asked again after a restart.
        let saved = try JSONDecoder().decode(Session.self, from: JSONEncoder().encode(session))
        XCTAssertEqual(saved.askedAboutImages, true)
    }

    func testKeepGoingWithoutAndAnUnattendedRunChangeNothing() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: Workspace(path: folder.path).root.path, permission: .auto)
        let agent = Agent(store: store, model: ScriptedModel([]), approve: { _ in true }, emit: { _ in })
        agent.visionPinned = false
        var asked = 0
        agent.switchForImages = { _ in asked += 1; return nil }
        agent.unattended = true
        let alone = await agent.seesImages(.page, session: &session)
        XCTAssertFalse(alone); XCTAssertEqual(asked, 0); XCTAssertNil(session.askedAboutImages, "nobody was there to answer")
        agent.unattended = false
        let kept = await agent.seesImages(.page, session: &session)
        XCTAssertFalse(kept); XCTAssertEqual(asked, 1)
    }

    // MARK: old files

    func testSessionsAndSettingsFromBeforeStillOpen() throws {
        let session = Session(workspace: folder.path)
        var object = try JSONSerialization.jsonObject(with: JSONEncoder().encode(session)) as! [String: Any]
        object["reviewStatus"] = "Reviewed"; object["reasoning"] = "max"; object["visualModel"] = ["url": "http://127.0.0.1:1", "model": "v"]
        let opened = try JSONDecoder().decode(Session.self, from: JSONSerialization.data(withJSONObject: object))
        XCTAssertEqual(ThinkingLevel(saved: opened.reasoning), .high)
        XCTAssertNil(opened.askedAboutImages)
        for name in ["roles.json", "embeddings.json", "model-thinking.json"] { try "{}".write(to: home.appendingPathComponent(name), atomically: true, encoding: .utf8) }
        XCTAssertNoThrow(try SessionStore(home: home))
        XCTAssertEqual(ModelsWords.oneModel, "Mason uses one model. Pick it with /model.")
    }
}
