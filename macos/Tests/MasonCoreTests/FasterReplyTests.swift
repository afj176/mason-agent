import XCTest
@testable import MasonCore

/// Replies come sooner when something guesses ahead (docs/design/faster-replies.md). shared/tests/faster-replies.json holds
/// the cases every platform runs. A Mac never splits a model by itself, so those about a part of one aren't for it.
final class FasterReplyTests: XCTestCase {
    /// `[name, numbers, type, offset]`.
    private struct Tensor: Decodable {
        var name: String, numbers: Int, type: UInt32
        init(from decoder: Decoder) throws {
            var list = try decoder.unkeyedContainer()
            name = try list.decode(String.self); numbers = try list.decode(Int.self); type = try list.decode(UInt32.self)
        }
    }
    private enum Word: Decodable {
        case text(String), number(UInt32)
        init(from decoder: Decoder) throws {
            let one = try decoder.singleValueContainer()
            if let text = try? one.decode(String.self) { self = .text(text) } else { self = .number(try one.decode(UInt32.self)) }
        }
        var value: GgufHeader.Value {
            switch self { case .text(let text): return .text(text); case .number(let number): return .u32(number) }
        }
    }
    private struct Shared: Decodable {
        struct Engine: Decodable { var name: String, help: String, cacheRam: Bool, guessAhead: Bool, predicts: Bool }
        struct Guess: Decodable { var conversation: Bool, layers: Bool, arguments: [String] }
        struct File: Decodable {
            struct Ahead: Decodable { var layers: Int, weightBytes: Double, kvBytesPerToken: Double, workingBytes: Double, workingBytesOnProcessor: Double }
            var name: String, values: [String: Word], tensors: [Tensor], card: Double, prediction: Ahead?
        }
        struct Model: Decodable {
            struct Figure: Decodable { var model: Double, context: Double, compute: Double, host: Double }
            struct Ahead: Decodable { var layers: Int, kvBytesPerToken: Double, hidden: Double }
            var blocks: Int, figure: Figure, rest: Double, layers: [Double], prediction: Ahead?
        }
        struct Place: Decodable {
            struct Placed: Decodable { var gpu: Bool, layers: Int, predicts: Bool }
            var name: String, model: String, free: Double, total: Double, systemFree: Double, systemTotal: Double, shared: Bool?, placed: Placed
        }
        var tokens: Int, engines: [Engine], guesses: [Guess], files: [File], models: [String: Model], places: [Place]
    }
    private func shared() throws -> Shared {
        var root = URL(fileURLWithPath: #filePath)
        while root.path != "/", !FileManager.default.fileExists(atPath: root.appendingPathComponent("shared/tests/faster-replies.json").path) { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Shared.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/faster-replies.json")))
    }

    var folder: URL!
    let mib = 1_048_576.0, gb: Int64 = 1_073_741_824
    private let mac = MacMemory.read, measure = ModelServer.measureBytes
    private var home: String?

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-faster-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        home = ProcessInfo.processInfo.environment["MASON_DATA_HOME"]
        setenv("MASON_DATA_HOME", folder.appendingPathComponent("home").path, 1)
        unsetenv(EngineOptions.guessVariable)
    }
    override func tearDownWithError() throws {
        unsetenv(EngineOptions.guessVariable)
        if let home { setenv("MASON_DATA_HOME", home, 1) } else { unsetenv("MASON_DATA_HOME") }
        MacMemory.read = mac; ModelServer.measureBytes = measure
        try? FileManager.default.removeItem(at: folder)
    }

    // MARK: the engine

    func testABuildSaysWhatItCanBeTold() throws {
        for one in try shared().engines {
            XCTAssertEqual(EngineOptions.parse(one.help), EngineOptions(cacheRam: one.cacheRam, guessAhead: one.guessAhead, predicts: one.predicts), one.name)
        }
        for one in try shared().guesses { XCTAssertEqual(EngineOptions.guessing(conversation: one.conversation, layers: one.layers), one.arguments) }
    }

    func testABuildIsAskedOnce() async throws {
        let engine = folder.appendingPathComponent("llama-server")
        try Data("#!/bin/sh\necho asked >> \"$0.asked\"\necho '--spec-type none,draft-mtp,ngram-mod   kinds'\n".utf8).write(to: engine)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: engine.path)
        let has = EngineOptions(cacheRam: false), none = EngineOptions(cacheRam: false, guessAhead: false, predicts: false)
        XCTAssertEqual(EngineOptions.of(engine.path), EngineOptions(), "one that wasn't asked yet counts as a current one"); XCTAssertEqual(EngineOptions.of(nil), EngineOptions())
        for _ in 0..<2 {
            let said = await EngineOptions.ask(engine.path)
            XCTAssertEqual(said, has)
        }
        XCTAssertEqual(EngineOptions.of(engine.path), has); XCTAssertEqual(try String(contentsOfFile: engine.path + ".asked", encoding: .utf8), "asked\n")
        setenv(EngineOptions.guessVariable, "none", 1)
        XCTAssertEqual(EngineOptions.of(engine.path), none, "someone who chose the kinds for the engine gets those")
        unsetenv(EngineOptions.guessVariable)
        for missing in ["", folder.appendingPathComponent("none").path] {
            let said = await EngineOptions.ask(missing)
            XCTAssertEqual(said, none)
        }
    }

    // MARK: the file

    private func write(_ name: String, _ values: [String: Word], _ tensors: [Tensor]) throws -> URL {
        let file = folder.appendingPathComponent(name)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        let listed = tensors.map { GgufTensor($0.name, type: $0.type, shape: [UInt64($0.numbers)], bytes: $0.numbers * 4) }
        try GgufHeader(entries: values.map { ($0.key, $0.value.value) }, tensors: listed).file().write(to: file)
        return file
    }

    func testTheFileSaysWhetherAModelPredicts() throws {
        for (index, one) in try shared().files.enumerated() {
            let file = try write("file-\(index).gguf", one.values, one.tensors), profile = ModelMemory.readGguf(file), on = profile.predicting(processor: false), there = profile.predicting(processor: true)
            XCTAssertEqual(profile.weightBytes - profile.hostBytes, one.card, one.name)
            XCTAssertEqual(profile.predictionBytes(4096, context: true), 0, one.name); XCTAssertFalse(profile.predicts)
            guard let ahead = one.prediction else {
                XCTAssertNil(profile.prediction, one.name); XCTAssertEqual(on, profile, one.name)
                continue
            }
            XCTAssertEqual(profile.prediction?.layers, ahead.layers); XCTAssertTrue(on.predicts)
            XCTAssertEqual(on.predictionBytes(4096, context: false), ahead.weightBytes + ahead.workingBytes, one.name)
            XCTAssertEqual(on.predictionBytes(4096, context: true), ahead.weightBytes + ahead.workingBytes + 4096 * ahead.kvBytesPerToken, one.name)
            XCTAssertEqual(there.predictionBytes(4096, context: true), ahead.weightBytes + ahead.workingBytesOnProcessor + 4096 * ahead.kvBytesPerToken, one.name)
            let packed = CachePlan(kv: "q8_0").configured(profile).predicting(processor: false)
            XCTAssertEqual(packed.predictionBytes(4096, context: true), ahead.weightBytes + ahead.workingBytes + 4096 * ahead.kvBytesPerToken * 34 / 64, accuracy: 0.001)
            // Another build of the same model, and a reading that is kept.
            let twice = HubFile.scale(profile, bytes: Int64(profile.weightBytes), to: HubBuild(file: "other.gguf", bytes: Int64(profile.weightBytes) * 2, sha256: ""))
            XCTAssertEqual((twice.prediction?.weightBytes ?? 0) / ahead.weightBytes, twice.layerBytes[0] / profile.layerBytes[0], accuracy: 1e-9)
            XCTAssertEqual(try JSONDecoder().decode(ModelMemoryProfile.self, from: JSONEncoder().encode(profile)), profile)
        }
    }

    // MARK: the memory

    private func profile(_ one: Shared.Model, _ tokens: Int) -> ModelMemoryProfile {
        var layers = one.layers.map { $0 * mib }, weight = 0.0
        if let ahead = one.prediction { for layer in (one.blocks - ahead.layers)..<one.blocks { weight += layers[layer]; layers[layer] = 0 } }
        var profile = ModelMemoryProfile(weightBytes: one.rest * mib + layers.reduce(0, +), kvBytesPerToken: 0, workspaceBytes: 0, maxContext: tokens)
        profile.blocks = one.blocks; profile.layerBytes = layers; profile.weightsKnown = true
        if let ahead = one.prediction { profile.prediction = Prediction(layers: ahead.layers, weightBytes: weight, kvBytesPerToken: ahead.kvBytesPerToken, hidden: ahead.hidden) }
        let figure = [tokens: (one.figure.model + one.figure.context + one.figure.compute + one.figure.host) * mib]
        profile.needs = ["f16": figure, ModelNeeds.processorName: figure]
        return profile
    }

    func testTheModelComesFirst() throws {
        let cases = try shared()
        var seen = 0
        for one in cases.places where one.shared == true || !one.placed.gpu {
            let model = try XCTUnwrap(cases.models[one.model]), plain = profile(model, cases.tokens), processor = !one.placed.gpu
            let memory = MemoryReading(freeBytes: (processor ? one.systemFree : one.free) * mib, totalBytes: (processor ? one.systemTotal : one.total) * mib, label: "", processor: processor)
            let own = processor ? plain.onProcessor : plain, used = own.predicting(in: memory, context: cases.tokens)
            // What only fits in part elsewhere doesn't fit here.
            XCTAssertEqual(used.predicts, one.placed.predicts && one.placed.layers < 0, one.name)
            var old = memory; old.predicts = false
            XCTAssertFalse(own.predicting(in: old, context: cases.tokens).predicts, "an engine that can't use them")
            seen += 1
        }
        XCTAssertGreaterThanOrEqual(seen, 5)
    }

    func testOnlyTheMemoryLineCountsThem() throws {
        let cases = try shared(), with = profile(try XCTUnwrap(cases.models["experts"]), cases.tokens)
        var without = with; without.prediction = nil
        func card(_ profile: ModelMemoryProfile, _ free: Int64, predicts: Bool = true, kv: String = "f16") -> ModelCard {
            let memory = CardMemory(ceiling: 48 * gb, physical: 64 * gb, others: (48 - free) * gb, loaded: [], predicts: predicts)
            return ModelCard(name: "Nova", path: "/m/n.gguf", setup: CardSetup(context: cases.tokens, cache: CachePlan(kv: kv)), running: nil, inUse: nil, memory: memory, profile: profile, graphics: "Apple M4")
        }
        var more = 0
        for free in Int64(18)...40 {
            let here = card(with, free), bare = card(without, free)
            var view = here.sizeView, other = bare.sizeView
            XCTAssertEqual(card(with, free, predicts: false).sizeView, other, "\(free) GB free")
            if here.taken != bare.taken {
                more += 1
                let added = with.predicting(processor: false).predictionBytes(cases.tokens, context: true)
                XCTAssertEqual(Double((here.taken ?? 0) - (bare.taken ?? 0)), added, accuracy: 2)
                XCTAssertNotEqual(view.lines[2].text, other.lines[2].text); XCTAssertEqual(view.lines[2].tone, .good)
                view.lines[2] = other.lines[2]
            }
            other.question = bare.sizeView.question
            XCTAssertEqual(view, other, "\(free) GB free"); XCTAssertEqual(here.best, bare.best)
        }
        XCTAssertGreaterThan(more, 10); XCTAssertEqual(card(with, 21).taken, card(without, 21).taken, "no room beside the reserve")
    }

    // MARK: a start

    /// A build that can't guess the way it is asked to starts without it, and the model isn't blamed.
    func testAStartThatFailsGoesAgainWithoutGuessing() async throws {
        MacMemory.read = { [gb] in MacMemory(physical: 64 * gb, metalLimit: 48 * gb, available: 40 * gb) }
        ModelServer.measureBytes = { [gb] _ in UInt64(2 * gb) }
        let engine = folder.appendingPathComponent("engine/llama-server"), seen = folder.appendingPathComponent("args"), tries = seen.path + ".tries"
        try StandInEngine.write(to: engine, seen: seen, help: "--spec-type none,draft-mtp,ngram-mod   -cram, --cache-ram N")
        func model(_ name: String, predicts: Bool = true) throws -> LocalModel {
            var entries: [(String, GgufHeader.Value)] = [("general.architecture", .text("llama")), ("llama.block_count", .u32(3)), ("llama.context_length", .u32(65536)), ("llama.embedding_length", .u32(64))]
            entries += [("llama.attention.head_count", .u32(4)), ("llama.nextn_predict_layers", .u32(1)), ("tokenizer.chat_template", .text("{{ messages }}"))]
            var tensors = [GgufTensor("token_embd.weight", 600_000), GgufTensor("output.weight", 600_000)]
            for layer in 0..<3 { tensors.append(GgufTensor("blk.\(layer).attn_q.weight", 4096)) }
            tensors.append(GgufTensor(predicts ? "blk.2.nextn.eh_proj.weight" : "blk.2.other.weight", 4096))
            let home = folder.appendingPathComponent("models/" + name)
            try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
            try GgufHeader(entries: entries, tensors: tensors).file().write(to: home.appendingPathComponent(name + ".gguf"))
            return try XCTUnwrap(ModelLibrary.scan([(name: "Test", url: home)]).first)
        }
        /// What each try was told, in turn, and what came of it.
        func start(_ model: LocalModel, cpu: Bool = false) async throws -> String {
            try? FileManager.default.removeItem(atPath: tries)
            var end = ""
            do {
                let server = try await ModelServer.start(model, runtime: engine.path, context: 4096, cpuOnly: cpu, progress: { _ in })
                if server.predicts { end = ", predicts" }
                server.stop()
            } catch { end = ", failed" }
            let told = try String(contentsOfFile: tries, encoding: .utf8).split(separator: "\n").map { line -> String in
                let words = line.split(separator: " ")
                return words.firstIndex(of: "--spec-type").map { String(words[$0 + 1]) } ?? "none"
            }
            return told.joined(separator: " then ") + end
        }
        func starts(_ model: LocalModel) -> [Int] {
            let at = ModelRecords.record(ModelRecords.key(file: model.path))?.contexts["4096"]
            return [at?.starts ?? 0, at?.startFailures ?? 0]
        }
        func check(_ model: LocalModel, _ wanted: String, cpu: Bool = false, line: UInt = #line) async throws {
            let got = try await start(model, cpu: cpu)
            XCTAssertEqual(got, wanted, model.name, line: line)
        }
        let nova = try model("Nova")
        try await check(nova, "ngram-mod,draft-mtp, predicts"); try await check(nova, "ngram-mod,draft-mtp, predicts", cpu: true)
        XCTAssertEqual(FitObservation.read(FitObservation.file(nova, runtime: engine.path, cpu: false, cache: CachePlan())).map(\.gib), [0], "what it took with them isn't what a size needs")
        try await check(model("Plain", predicts: false), "ngram-mod")
        let refuses = try model("refuses-layers")
        try await check(refuses, "ngram-mod,draft-mtp then ngram-mod"); XCTAssertEqual(starts(refuses), [1, 0])
        try await check(refuses, "ngram-mod"); XCTAssertEqual(RuntimeCheck.unpredicted(runtime: engine.path), [refuses.path])
        let memory = try model("memory-layers")
        try await check(memory, "ngram-mod,draft-mtp then ngram-mod"); try await check(memory, "ngram-mod,draft-mtp then ngram-mod")
        try await check(model("refuses-guess"), "ngram-mod,draft-mtp then ngram-mod then none")
        let broken = try model("refuses-start")
        try await check(broken, "ngram-mod,draft-mtp then ngram-mod then none, failed"); XCTAssertEqual(starts(broken), [0, 1])
        XCTAssertEqual(RuntimeCheck.unpredicted(runtime: engine.path), [refuses.path], "only where the start without them worked")
        setenv(EngineOptions.guessVariable, "ngram-simple", 1)
        try await check(nova, "none")
        unsetenv(EngineOptions.guessVariable)
        // No room beside the reserve: the model comes first.
        MacMemory.read = { [gb] in MacMemory(physical: 64 * gb, metalLimit: 48 * gb, available: 3 * gb) }
        for _ in 0..<1000 where ModelServer.leavingBytes > 0 { try await Task.sleep(nanoseconds: 10_000_000) }
        try await check(nova, "ngram-mod")
    }
}
