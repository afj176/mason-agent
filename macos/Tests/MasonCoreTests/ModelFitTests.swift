import XCTest
@testable import MasonCore

/// docs/design/model-fit.md on a Mac: how much memory a model may use, how much it needs, where it is placed, and what
/// its file says.
final class ModelFitTests: XCTestCase {
    var folder: URL!
    var home: URL { folder.appendingPathComponent("home") }
    let gb: Int64 = 1_073_741_824

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-fit-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    /// Runs `body` as if on this Mac.
    func on(_ mac: MacMemory, _ body: () throws -> Void) rethrows {
        let before = MacMemory.read
        MacMemory.read = { mac }
        defer { MacMemory.read = before }
        try body()
    }

    func profile(weights: Int64 = 8, max: Int = 131072) -> ModelMemoryProfile {
        var profile = ModelMemoryProfile(weightBytes: Double(weights * gb), kvBytesPerToken: 131072, workspaceBytes: Double(gb) / 2, maxContext: max)
        profile.blocks = 32
        return profile
    }
    func card(_ profile: ModelMemoryProfile, context: Int, memory: CardMemory, cpu: Bool = false, graphics: String = "Apple M3 Max") -> ModelCard {
        ModelCard(name: "Example", path: "/m/e.gguf", setup: CardSetup(context: context, cpu: cpu), running: nil, inUse: nil, memory: memory, profile: profile, graphics: graphics)
    }
    func words(_ card: ModelCard) -> [String] {
        let view = card.sizeView
        var said: [String] = [view.label, view.headline, view.floorNote, card.stateLine]
        if let note = card.barNote { said.append(note) }
        for line in view.lines { said.append(line.text) }
        for choice in view.chips { said.append(choice.line) }
        for choice in view.all { said.append(choice.line) }
        if let question = view.question {
            said.append(question.title)
            for option in question.options { said.append(option.title); said.append(option.detail) }
        }
        for button in card.buttons { said.append(button.title) }
        return said
    }

    // MARK: how much memory

    func testMetalSaysHowMuchALargeMacMayUse() {
        let mac = MacMemory(physical: 192 * gb, metalLimit: 144 * gb, available: 170 * gb)
        XCTAssertEqual(mac.ceiling, 144 * gb, "not 60% of 192 GB")
        XCTAssertEqual(mac.free, 144 * gb); XCTAssertEqual(mac.systemFree, 170 * gb)
        XCTAssertEqual(MacMemory(physical: 192 * gb, metalLimit: 144 * gb, available: 100 * gb).free, 100 * gb)
        XCTAssertEqual(MacMemory(physical: 100 * gb).ceiling, 60 * gb, "without Metal it is 60%, as before")
        XCTAssertEqual(MemoryFit.availableBytes(free: 1, inactive: 2, purgeable: 4, page: 1000), 7000)
        on(mac) {
            XCTAssertEqual(MemoryFit.budgetBytes, 144 * gb); XCTAssertEqual(MemoryFit.ceilingBytes, 144 * gb)
            let now = MemoryReading.now()
            XCTAssertEqual(now.label, "Shared memory"); XCTAssertEqual(now.freeGiB, 144); XCTAssertEqual(now.ceilingGiB, 144); XCTAssertEqual(now.totalGiB, 192)
            // 100 GB of weights: fits here with the reserve, and would not in 60% of the memory.
            let large = card(profile(weights: 100, max: 65536), context: 65536, memory: .now(loaded: []))
            XCTAssertEqual(large.sizeView.label, "Best fit for this Mac")
            XCTAssertEqual(large.sizeView.lines.suffix(2).map(\.text), ["All on your Apple M3 Max, full speed", "108.5 of 144.0 GB shared memory"])
            XCTAssertEqual(large.barNote, "Your Apple M3 Max shares this Mac's memory.")
        }
    }

    func testAMillionTokensIsAnOrdinaryBestFit() {
        on(MacMemory(physical: 192 * gb, metalLimit: 144 * gb, available: 170 * gb)) {
            var million = ModelMemoryProfile(weightBytes: Double(20 * gb), kvBytesPerToken: Double(24 * gb) / 1_048_576, workspaceBytes: Double(2 * gb), maxContext: 1_048_576)
            million.blocks = 40
            XCTAssertEqual(ContextSizes.bestFit(million, memory: .now(), record: nil).tokens, 1_048_576)
            let view = card(million, context: 1_048_576, memory: .now(loaded: [])).sizeView
            XCTAssertEqual(view.label, "Best fit for this Mac"); XCTAssertEqual(view.headline, "1M context"); XCTAssertNil(view.question)
            XCTAssertEqual(view.lines[1].text, "All on your Apple M3 Max, full speed")
        }
        XCTAssertEqual(ModelServer.loadLimit(4 * gb), 360); XCTAssertEqual(ModelServer.loadLimit(150 * gb), 2100, "a large model gets longer to load")
    }

    func testASmallerSizeIsTakenWhenOnlyTheCodingFloorIsTooBig() {
        let floor = ContextSizes.codingFloor()
        // Weights and a conversation that needs 1 GB for every 2K: 4K just fits in 11 GB, the floor doesn't, packed or not.
        var tight = ModelMemoryProfile(weightBytes: Double(8 * gb), kvBytesPerToken: Double(gb) / 2048, workspaceBytes: 0, maxContext: 131072)
        tight.blocks = 32
        on(MacMemory(physical: 16 * gb, metalLimit: 11 * gb, available: 14 * gb)) {
            let best = ContextSizes.bestFit(tight, memory: .now(), record: nil)
            XCTAssertLessThan(best.tokens, floor); XCTAssertFalse(best.enough)
            XCTAssertNotEqual(ModelMemory.assess(tight, memory: .now(), context: best.tokens).state, .tooLarge)
            XCTAssertNotEqual(card(tight, context: best.tokens, memory: .now(loaded: [])).sizeView.label, "Too big for this Mac")
        }
    }

    func testAnIntelMacRunsOnTheProcessorAndNeverMentionsGraphics() {
        let mac = MacMemory(physical: 64 * gb, metalLimit: nil, available: 40 * gb, processor: true)
        XCTAssertEqual(mac.ceiling, 64 * gb)
        on(mac) {
            let memory = CardMemory.now(loaded: [])
            XCTAssertEqual(memory.reading(stopping: []).label, "System memory")
            let best = card(profile(), context: 131072, memory: memory)
            XCTAssertEqual(best.sizeView.label, "Largest that fits in memory", "the largest that fits, not the coding floor")
            XCTAssertEqual(best.sizeView.lines.suffix(2), [CardLine(.good, "Runs on the processor"), CardLine(.good, "24.5 of 64.0 GB system memory")])
            XCTAssertEqual(best.sizeView.chips.last?.line, "Largest that fits")
            XCTAssertEqual(best.barNote, "Other apps are using 24.0 GB of system memory.")
            let over = card(profile(weights: 50), context: 131072, memory: memory)
            XCTAssertEqual(over.sizeView.label, "Too big for this Mac"); XCTAssertNil(over.sizeView.question)
            var all: [String] = words(best)
            all += words(over)
            for text in all {
                let word: String = text.lowercased()
                for wrong in ["graphics", "gpu", "best fit", "apple m3"] { XCTAssertFalse(word.contains(wrong), word) }
            }
            // What an earlier version remembered about the processor or layers is not a choice here.
            let model = LocalModel(name: "e", path: "/m/e.gguf", bytes: gb, source: "x")
            var preferences = Preferences()
            preferences.remember(model.path, context: 8192, cpu: true, byHand: true)
            XCTAssertEqual(CardSetup.chosen(for: model, profile: profile(), memory: memory.reading(stopping: []), preferences: preferences, home: home), CardSetup(context: 8192))
            XCTAssertTrue(ContextAdvice.recommend(profile(), memory: .now(), record: nil).text.hasPrefix("Largest that fits in memory: 128K"))
        }
    }

    func testWhereTheEngineIsToldToPutTheModel() {
        func after(_ flag: String, _ list: [String]) -> String? { list.firstIndex(of: flag).map { list[$0 + 1] } }
        let metal = ModelServer.engineArguments("/m.gguf", port: 1, alias: "m", tokens: 8192, processor: false, cache: CachePlan(kv: "q8_0"))
        XCTAssertEqual(after("-ngl", metal), "999"); XCTAssertNil(after("--device", metal)); XCTAssertEqual(after("-ctk", metal), "q8_0")
        let processor = ModelServer.engineArguments("/m.gguf", port: 1, alias: "m", tokens: 8192, processor: true, projector: URL(fileURLWithPath: "/p.gguf"))
        XCTAssertEqual(after("-ngl", processor), "0"); XCTAssertEqual(after("--device", processor), "none"); XCTAssertEqual(after("--mmproj", processor), "/p.gguf")
        let start = ModelServer.engineArguments("/m.gguf", port: 1, alias: "m", tokens: 8192, processor: false)
        let tool = ModelNeeds.arguments("/m.gguf", name: "f16", tokens: 8192)
        for flag in ["-m", "-c", "--parallel", "-ngl", "-b", "-ub"] { XCTAssertEqual(after(flag, tool), after(flag, start), "the tool gets what the start uses: \(flag)") }
        XCTAssertEqual(tool.suffix(2), ["--fit-print", "on"])
        // Only the question leaves the processor's own arrangement out, so that every weight is counted.
        XCTAssertTrue(ModelNeeds.arguments("/m.gguf", name: ModelNeeds.processorName, tokens: 8192).contains("--no-repack"))
        XCTAssertFalse(tool.contains("--no-repack") || processor.contains("--no-repack"))
    }

    func testAProcessorChosenByHandIsKeptAndOneMasonMadeIsPlacedAgain() {
        let model = LocalModel(name: "e", path: "/m/e.gguf", bytes: gb, source: "x")
        let reading = MemoryReading(freeBytes: Double(24 * gb), totalBytes: Double(32 * gb), label: MemoryReading.shared)
        var preferences = Preferences()
        preferences.remember(model.path, context: 16384, cpu: true)
        XCTAssertFalse(CardSetup.chosen(for: model, profile: profile(), memory: reading, preferences: preferences, home: home).cpu)
        preferences.remember(model.path, context: 16384, cpu: true, byHand: true)
        XCTAssertTrue(CardSetup.chosen(for: model, profile: profile(), memory: reading, preferences: preferences, home: home).cpu)
        // By hand it is measured against all the memory, not Metal's limit, and it is not the best fit.
        let memory = CardMemory.now(loaded: [], mac: MacMemory(physical: 32 * gb, metalLimit: 8 * gb, available: 30 * gb))
        let hand = card(profile(), context: 16384, memory: memory, cpu: true)
        XCTAssertFalse(hand.tooBig)
        XCTAssertEqual(hand.sizeView.label, "Your choice")
        XCTAssertEqual(hand.sizeView.lines.suffix(2).map(\.text), ["Runs on the processor, slowest", "10.5 of 32.0 GB system memory"])
    }

    func testASizeThatOnlyFitsPackedIsPackedWhenMasonPicks() {
        // One size enough for coding, with free memory between what it takes packed and at full accuracy.
        let model = LocalModel(name: "e", path: "/m/e.gguf", bytes: gb, source: "x"), floor = ContextSizes.codingFloor()
        let context: Double = Double(floor) * 131072 / ModelMemory.gib
        let whole: Double = 8.5 + context, packed: Double = 8.5 + context * 0.75
        func chosen(_ free: Double, processor: Bool = false) -> CardSetup {
            let reading = MemoryReading(freeBytes: free * ModelMemory.gib, totalBytes: 64 * ModelMemory.gib, label: "", processor: processor)
            return CardSetup.chosen(for: model, profile: profile(max: floor), memory: reading, preferences: Preferences(), home: home)
        }
        XCTAssertEqual(chosen(packed), CardSetup(context: floor, cache: CachePlan(kv: "q8_0")))
        XCTAssertEqual(chosen(packed, processor: true), CardSetup(context: floor / 2), "the processor keeps full accuracy, at the largest size that fits")
        XCTAssertEqual(chosen(whole), CardSetup(context: floor), "one that just fits is not packed")
        XCTAssertEqual(chosen(40), CardSetup(context: floor))
    }

    // MARK: exact needs

    func testTheEnginesFiguresAreRead() {
        let host: Double = 595 * 1_048_576, graphics: Double = 18742 * 1_048_576
        let text = "llama_params_fit: note\nMTL0 16332 835 1575\nHost 469 0 126\nMTL0 1 2\n"
        XCTAssertEqual(ModelNeeds.parse(text, processor: false), graphics + host, "the Host part comes out of the same memory")
        XCTAssertEqual(ModelNeeds.parse(text, processor: true), host)
        XCTAssertNil(ModelNeeds.parse("error: unknown argument\n", processor: false))
        XCTAssertNil(ModelNeeds.parse("Host 469 0 126\n", processor: false), "nothing said about the graphics")
    }

    func testAFigureTakesThePlaceOfTheEstimateAndLiesOnALineBetweenTwo() {
        var known = profile()
        known.needs = ["f16": [16384: Double(10 * gb), 65536: Double(16 * gb)], "cpu": [16384: Double(9 * gb)]]
        let exact = ModelMemory.assess(known, memory: nil, context: 16384)
        XCTAssertEqual(exact.lowGiB, 10); XCTAssertEqual(exact.highGiB, 10, "low and high are both the figure")
        XCTAssertEqual(ModelMemory.assess(known, memory: nil, context: 32768).lowGiB, 12)
        XCTAssertNil(known.exactBytes(131072), "nothing is guessed past the measured sizes")
        XCTAssertEqual(ModelMemory.assess(known, memory: nil, context: 131072).lowGiB, ModelMemory.assess(profile(), memory: nil, context: 131072).lowGiB)
        XCTAssertEqual(known.onProcessor.exactBytes(16384), Double(9 * gb))
        XCTAssertNil(CachePlan(kv: "q8_0").configured(known).exactBytes(16384), "each format has its own figures")
        XCTAssertNil(CachePlan(layers: 12).configured(known).exactBytes(16384))
        known.projectorBytes = Double(gb)
        XCTAssertEqual(ModelMemory.assess(known, memory: nil, context: 16384).lowGiB, 11, "with the file that reads images")
    }

    /// A pretend engine folder: llama-server, and a llama-fit-params that runs `script`.
    func engine(_ script: String) throws -> String {
        let bin = folder.appendingPathComponent("engine-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: bin, withIntermediateDirectories: true)
        for (name, text) in [("llama-server", "exit 0"), ("llama-fit-params", script)] {
            let file = bin.appendingPathComponent(name)
            try ("#!/bin/sh\n" + text + "\n").write(to: file, atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: file.path)
        }
        return bin.appendingPathComponent("llama-server").path
    }
    func modelFile() throws -> LocalModel {
        let file = folder.appendingPathComponent("m.gguf")
        try Data("GGUF".utf8).write(to: file)
        return LocalModel(name: "m", path: file.path, bytes: 4, source: "x")
    }

    func testFiguresAreMeasuredKeptAndForgottenWithTheirFile() async throws {
        let model = try modelFile(), runtime = try engine("echo \"MTL0 1000 $4 24\"; echo 'Host 1 0 1'")
        // An Intel Mac's engine runs on the processor, so there the usual format takes the processor's figures.
        let processor = MacMemory.read().processor
        let bytes = await ModelNeeds.measure(model, runtime: runtime, name: processor ? ModelNeeds.processorName : "f16", tokens: 2048, home: home)
        let figure: Double = (processor ? 2 : 3074) * 1_048_576
        XCTAssertEqual(bytes, figure, "1000 + 2048 + 24, and 2 of the Host line; the processor needs the Host line only")
        let expected: [String: [Int: Double]] = processor ? ["f16": [2048: figure], ModelNeeds.processorName: [2048: figure]] : ["f16": [2048: figure]]
        XCTAssertEqual(ModelNeeds.known(model, runtime: runtime, home: home), expected)
        XCTAssertTrue(FileManager.default.fileExists(atPath: home.appendingPathComponent("model-needs.json").path))
        XCTAssertEqual(ModelMemory.read(model, runtime: runtime, home: home).needs["f16"]?[2048], bytes, "every reader of a model gets them")
        // Another engine, or a changed file, has none.
        let other = try engine("exit 0")
        XCTAssertEqual(ModelNeeds.known(model, runtime: other, home: home), [:])
        try Data("GGUF changed".utf8).write(to: URL(fileURLWithPath: model.path))
        XCTAssertEqual(ModelNeeds.known(model, runtime: runtime, home: home), [:])
    }

    func testAModelThatIsOnlyInAListIsAskedAboutAtThreeSizes() async throws {
        let model = try modelFile(), runtime = try engine("echo \"$4\" >> '\(folder.path)/asked'; echo \"MTL0 1000 $4 24\"; echo \"Host $4 0 1\"")
        var profile = ModelMemoryProfile(weightBytes: Double(gb), kvBytesPerToken: 1, workspaceBytes: Double(gb), maxContext: 262_144)
        let least = try XCTUnwrap(ContextSizes.ladder(profile).first)
        XCTAssertEqual(ModelNeeds.fewSizes(profile), [least, 131_072, 262_144])
        let first = await ModelNeeds.measureFew(model, profile: profile, runtime: runtime, home: home)
        XCTAssertEqual(first?["f16"]?.keys.sorted(), [least, 131_072, 262_144])
        let again = await ModelNeeds.measureFew(model, profile: profile, runtime: runtime, home: home)
        XCTAssertNil(again, "what is known isn't asked again")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("asked"), encoding: .utf8).split(separator: "\n").count, 3)
        profile.maxContext = 32_768
        XCTAssertEqual(ModelNeeds.fewSizes(profile), [least, 32_768])
    }

    func testAToolThatFailsHangsOrIsMissingLeavesTheEstimate() async throws {
        let model = try modelFile()
        let broken = try engine("echo 'MTL0 1 1 1'; exit 1"), slow = try engine("exec sleep 30")
        XCTAssertFalse(ModelNeeds.failed(model, runtime: broken, name: "f16"))
        let first = await ModelNeeds.measure(model, runtime: broken, name: "f16", tokens: 2048, home: home)
        XCTAssertNil(first); XCTAssertTrue(ModelNeeds.failed(model, runtime: broken, name: "f16"), "not asked again this session")
        let began = Date()
        let second = await ModelNeeds.measure(model, runtime: slow, name: "f16", tokens: 2048, home: home, timeout: 0.3)
        XCTAssertNil(second); XCTAssertLessThan(Date().timeIntervalSince(began), 10)
        let bare = folder.appendingPathComponent("bare/llama-server").path
        XCTAssertNil(ModelNeeds.tool(beside: bare))
        let third = await ModelNeeds.measure(model, runtime: bare, name: "f16", tokens: 2048, home: home)
        XCTAssertNil(third)
        XCTAssertFalse(FileManager.default.fileExists(atPath: home.appendingPathComponent("model-needs.json").path), "a failure is not saved")
    }

    func testTheSizesOnShowAreAskedForFirst() {
        var shown = card(profile(), context: 32768, memory: CardMemory(ceiling: 24 * gb, physical: 32 * gb, others: 0, loaded: []))
        var asked: [Int] = []
        while let next = shown.nextNeed() {
            XCTAssertEqual(next.name, "f16")
            asked.append(next.tokens)
            let gigabytes: Double = 8.5 + Double(next.tokens) / 8192
            shown.profile.needs[next.name, default: [:]][next.tokens] = gigabytes * ModelMemory.gib
            if asked.count > 20 { return XCTFail("it never ends") }
        }
        XCTAssertEqual(asked.first, 32768)
        XCTAssertEqual(Set(asked), Set(shown.sizes)); XCTAssertEqual(asked.count, shown.sizes.count)
        XCTAssertNil(card(profile(), context: 32768, memory: shown.memory).nextNeed(failed: ["f16"]))
        var intel = shown; intel.profile.needs = [:]; intel.memory.processor = true
        XCTAssertEqual(intel.nextNeed()?.name, "cpu")
    }

    // MARK: reading the file

    func header(_ entries: [(String, GgufHeader.Value)]) -> [(String, GgufHeader.Value)] {
        [("general.architecture", .text("llama")), ("llama.block_count", .u32(32)), ("llama.context_length", .u32(1_048_576)), ("llama.embedding_length", .u32(4096)),
         ("llama.attention.head_count", .u32(32)), ("llama.attention.head_count_kv", .u32(8))] + entries
    }
    func write(_ name: String, _ data: Data) throws -> LocalModel {
        let file = folder.appendingPathComponent(name)
        try data.write(to: file)
        return LocalModel(name: file.deletingPathExtension().lastPathComponent, path: file.path, bytes: Int64(data.count), source: "x")
    }

    func testAHeaderPastSixteenMegabytesIsReadToItsTemplate() throws {
        // As NemoChonk-Nano's: the tokens and merges come first, and there are more than 16 MiB of them.
        let tokens = (0..<260_000).map { "token-with-some-length-\($0)" }, merges = (0..<530_000).map { "merge \($0) and" }
        let data = GgufHeader(entries: header([("tokenizer.ggml.tokens", .texts(tokens)), ("tokenizer.ggml.token_type", .ints(Array(repeating: 1, count: 260_000))),
                                               ("tokenizer.ggml.merges", .texts(merges)), ("tokenizer.chat_template", .text("{{ message.tool_calls }}<think>"))])).file()
        XCTAssertGreaterThan(data.count, 17 * 1024 * 1024)
        let model = try write("nemo.gguf", data)
        let read = ModelMemory.ggufProfile(at: model.path)
        XCTAssertFalse(read.isUnknown); XCTAssertEqual(read.maxContext, 1_048_576)
        let declared = ModelAbilities.fromFile(model, home: home)
        XCTAssertEqual(declared.toolCalls, true); XCTAssertEqual(declared.reasoning, true); XCTAssertNil(declared.unreadable)
        XCTAssertEqual(GgufArchitecture.architecture(at: model.path), "llama")
    }

    func testABadValueLateInTheHeaderKeepsWhatWasRead() throws {
        let whole = GgufHeader(entries: header([("tokenizer.chat_template", .text("{{ message.tool_calls }}")), ("late.value", .text(String(repeating: "x", count: 500)))]), tensors: []).bytes()
        let model = try write("late.gguf", whole.prefix(whole.count - 300))
        XCTAssertEqual(model.cannotRun, "This file is incomplete. Download it again.")
        let read = ModelMemory.ggufProfile(at: model.path)
        XCTAssertEqual(read.maxContext, 1_048_576); XCTAssertEqual(read.blocks, 32); XCTAssertFalse(read.isUnknown)
        XCTAssertEqual(ModelAbilities.fromFile(model, home: home).toolCalls, true)
        // Cut before the architecture nothing is known, which is not the same as saying nothing.
        let bad = try write("bad.gguf", whole.prefix(30))
        let declared = ModelAbilities.fromFile(bad, home: home)
        XCTAssertEqual(AbilityMarks.of(declared).map(\.text), ["Couldn't read what it can do"])
        XCTAssertEqual(AbilityMarks.images(bad, declared: declared), "Couldn't read")
        // After it has run, the engine's answer takes its place.
        let server = try XCTUnwrap(ModelAbilities.parseLlamaCpp(props: Data(#"{"modalities":{"vision":false},"chat_template_caps":{"supports_tool_calls":true}}"#.utf8), models: nil))
        ModelAbilities.remember(server, key: ModelRecords.key(file: bad.path), home: home)
        XCTAssertEqual(AbilityMarks.of(ModelAbilities.fromFile(bad, home: home)).map(\.text), ["Calls tools", "Can't read images"])
    }

    func testANamedTemplateCounts() throws {
        let model = try write("named.gguf", GgufHeader(entries: header([("tokenizer.chat_template", .text("{{ messages }}")),
                                                                       ("tokenizer.chat_template.tool_use", .text("{% for call in message.tool_calls %}{{ call }}{% endfor %}"))])).file())
        XCTAssertEqual(ModelAbilities.fromFile(model, home: home).toolCalls, true)
    }

    func testAFolderDeclaresItsTemplates() throws {
        func folderWith(_ name: String, _ text: String) throws -> String? {
            let place = folder.appendingPathComponent(UUID().uuidString)
            try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
            try text.write(to: place.appendingPathComponent(name), atomically: true, encoding: .utf8)
            return ModelMemory.folderTemplates(place)
        }
        XCTAssertEqual(try folderWith("chat_template.jinja", "{{ tools }}"), "{{ tools }}")
        XCTAssertEqual(try folderWith("chat_template.json", #"{"chat_template": "a"}"#), "a")
        XCTAssertEqual(try folderWith("tokenizer_config.json", #"{"chat_template": [{"name": "default", "template": "a"}, {"name": "tool_use", "template": "b"}]}"#), "a\nb")
        XCTAssertNil(try folderWith("tokenizer_config.json", "{}"))
    }

    func testTheCompanionFileSaysWhatItReads() throws {
        func reads(_ entries: [(String, GgufHeader.Value)]) throws -> (vision: Bool, audio: Bool) {
            let file = try write("mmproj-\(UUID().uuidString).gguf", GgufHeader(entries: [("general.architecture", .text("clip"))] + entries).file())
            return ModelMemory.companion(URL(fileURLWithPath: file.path))
        }
        XCTAssertTrue(try reads([("clip.has_audio_encoder", .bool(true))]) == (false, true), "audio only: no images")
        XCTAssertTrue(try reads([("clip.has_vision_encoder", .bool(true)), ("clip.has_audio_encoder", .bool(true))]) == (true, true))
        XCTAssertTrue(try reads([("clip.has_vision_encoder", .bool(true))]) == (true, false))
        XCTAssertTrue(try reads([]) == (true, false), "one that says neither reads images, as before")
    }

    // MARK: thinking

    func testMoreWaysToSayAModelThinks() {
        for text in ["{{ message.reasoning_content }}", "[THINK]{{ x }}[/THINK]"] { XCTAssertEqual(ModelAbilities.template(text).reasoning, true, text) }
    }

    func testAnEmptyListOfLevelsIsNotAnAnswer() throws {
        // Gemma 4's template thinks, and llama.cpp sends no levels for it.
        var file = DeclaredAbilities(source: "file"); file.reasoning = true; file.toolCalls = true
        let server = try XCTUnwrap(ModelAbilities.parseLlamaCpp(props: Data(#"{"chat_template_caps":{"supports_tool_calls":true,"reasoning_effort_levels":[]}}"#.utf8), models: nil))
        XCTAssertNotEqual(server.thinks, false)
        XCTAssertTrue(ModelAbilities.groups(server: server, file: file).first?.chips.contains("Reasoning") == true)
        let said = try XCTUnwrap(ModelAbilities.parseLlamaCpp(props: Data(#"{"chat_template":"{% if enable_thinking %}","chat_template_caps":{"reasoning_effort_levels":[]}}"#.utf8), models: nil))
        XCTAssertEqual(said.thinks, true)
        // An answer an earlier version saved, with thinking switched off by the empty list.
        var saved = DeclaredAbilities(source: "llama.cpp"); saved.reasoningLevels = []; saved.reasoning = true
        XCTAssertEqual(saved.thinks, true)
        var off = file; off.reasoningLevels = ["none"]
        XCTAssertEqual(off.thinks, false)
    }
}
