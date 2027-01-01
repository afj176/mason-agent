import XCTest
@testable import MasonCore

/// The Models page (docs/design/models-page.md): picks sizing, fit sentences, library jobs, best fit, and the speed
/// kept on a model's record.
final class ModelsPageTests: XCTestCase {
    var home: URL!
    let gb: Int64 = 1_073_741_824

    override func setUpWithError() throws {
        home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-models-page-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: home) }

    func build(_ file: String, _ gib: Double) -> HubBuild { HubBuild(file: file, bytes: Int64(gib * 1_073_741_824), sha256: String(repeating: "a", count: 64)) }

    func repository(_ id: String, _ builds: [HubBuild], tools: Bool = true, thinking: Bool = false) -> HubRepository {
        var declared = DeclaredAbilities(source: "Hugging Face")
        declared.toolCalls = tools; declared.reasoning = thinking
        return HubRepository(id: id, revision: String(repeating: "b", count: 40), license: "", gated: false, builds: builds, declared: declared)
    }

    // MARK: sizing and fit

    func testFitSentencesFollowTheRoomLeft() {
        let graphics = 24 * gb, memory = 64 * gb
        let small = PickSizing.fit(weights: 9 * gb, graphics: graphics, memory: memory, maxContext: 1_048_576)
        XCTAssertEqual(PickSizing.sentence(small), "Estimated room for 128k tokens")
        XCTAssertEqual(PickSizing.fit(weights: 9 * gb, graphics: 10 * graphics, memory: memory, maxContext: 1_048_576), .fits(room: 1_048_576), "a model that holds a million is offered it")
        XCTAssertEqual(PickSizing.sentence(.fits(room: 1_048_576)), "Estimated room for 1M tokens")
        // A file that says nothing about its context is judged up to 32K.
        XCTAssertEqual(PickSizing.fit(weights: 9 * gb, graphics: graphics, memory: memory), .fits(room: 32768))
        XCTAssertTrue(small.green)
        // Room only below the coding floor.
        let floor = ContextSizes.codingFloor()
        let near = PickSizing.fit(weights: 23 * gb, graphics: 26 * gb, memory: memory, maxContext: floor / 2)
        XCTAssertEqual(PickSizing.sentence(near), "Just fits · keep the context near \(ModelsWords.k(floor / 2))")
        XCTAssertFalse(near.green)
        XCTAssertEqual(PickSizing.fit(weights: 29 * gb, graphics: graphics, memory: memory), .spills)
        XCTAssertEqual(PickSizing.sentence(PickSizing.fit(weights: 70 * gb, graphics: graphics, memory: memory)), "Above estimated capacity")
        // A declared context caps the room.
        XCTAssertEqual(PickSizing.fit(weights: 2 * gb, graphics: graphics, memory: memory, maxContext: 32768), .fits(room: 32768))
    }

    func testTheNeedGrowsWithContext() {
        XCTAssertLessThan(PickSizing.needed(weights: 10 * gb, context: 8192), PickSizing.needed(weights: 10 * gb, context: 32768))
        XCTAssertGreaterThan(PickSizing.needed(weights: 10 * gb, context: 16384), 10 * gb)
    }

    func testBestFitIsTheLargestFileAllOnTheGraphicsCardAt16k() {
        let builds = [build("m-IQ1_S.gguf", 9), build("m-Q3_K_XL.gguf", 15.3), build("m-Q4_K_XL.gguf", 21.6), build("m-Q6_K.gguf", 28.9), build("mmproj-F16.gguf", 0.8)]
        XCTAssertEqual(PickSizing.bestFit(builds, graphics: 24 * gb)?.file, "m-Q3_K_XL.gguf")
        XCTAssertNil(PickSizing.bestFit(builds, graphics: 4 * gb))
        XCTAssertEqual(PickSizing.fileCell(.fits(room: 65536)), "● Likely fits · 64k context")
        XCTAssertEqual(PickSizing.fileCell(.spills), "◐ Above suggested budget")
    }

    // MARK: picks

    func testTheLargestQuantThatFitsWith16kIsChosen() {
        let builds = [build("x-Q8_0.gguf", 30), build("x-Q6_K.gguf", 22), build("x-Q4_K_M.gguf", 16), build("x-Q3_K_M.gguf", 12), build("mmproj-x.gguf", 1)]
        XCTAssertEqual(ModelPicks.sized(builds, graphics: 24 * gb)?.quant, "Q4_K_M")
        XCTAssertEqual(ModelPicks.sized(builds, graphics: 40 * gb)?.quant, "Q8_0")
        XCTAssertNil(ModelPicks.sized(builds, graphics: 6 * gb))
    }

    func testNeverBelowQ3KMAndNeverAPredictionHead() {
        let low = [build("x-Q2_K.gguf", 5), build("x-UD-IQ2_XXS.gguf", 4), build("x-UD-IQ1_S.gguf", 3), build("x-IQ3_XS.gguf", 6), build("x-Q3_K_S.gguf", 6.5), build("mtp-x-Q8_0.gguf", 1), build("x-Q4_K_M.gguf", 20)]
        XCTAssertNil(ModelPicks.sized(low, graphics: 12 * gb), "fits only at IQ1/IQ2/Q2/IQ3_XS/Q3_K_S: left out")
        XCTAssertEqual(ModelPicks.sized(low + [build("x-IQ3_M.gguf", 7)], graphics: 12 * gb)?.file, "x-IQ3_M.gguf")
        XCTAssertEqual(ModelPicks.sized(low + [build("x-UD-Q3_K_XL.gguf", 7.5)], graphics: 12 * gb)?.file, "x-UD-Q3_K_XL.gguf")
        XCTAssertTrue(ModelPicks.tooLow("x-Q2_K_L.gguf"))
        XCTAssertFalse(ModelPicks.tooLow("x-Q3_K_M.gguf"))
        XCTAssertFalse(ModelPicks.tooLow("x-IQ3_M.gguf"))
        XCTAssertFalse(ModelPicks.tooLow("x-MXFP4.gguf"))
        XCTAssertTrue(ModelPicks.isPredictionHead("mtp-Qwen4-Q8_0.gguf"))
    }

    func candidate(_ id: String, _ builds: [HubBuild], downloads: Int = 100, tools: Bool = true, thinking: Bool = false) -> PickCandidate {
        PickCandidate(repository(id, builds, tools: tools, thinking: thinking), downloads: downloads, lastModified: "2026-10-01T00:00:00.000Z")
    }

    func listed(_ id: String, downloads: Int, modified: String?, tools: Bool = true, gguf: Bool = true, gated: Bool = false) -> HubModel {
        var declared = DeclaredAbilities(source: "Hugging Face")
        declared.toolCalls = tools
        return HubModel(id: id, downloads: downloads, likes: 0, tags: gguf ? ["gguf"] : [], task: "text-generation", gated: gated, declared: declared, lastModified: modified)
    }

    func testRankedPicksIncludeActionFormatAfterToolSupport() {
        let candidates = [
            candidate("unsloth/Small-4B-GGUF", [build("s-Q8_0.gguf", 4.5)]),
            candidate("unsloth/Mid-14B-GGUF", [build("m-Q6_K.gguf", 12), build("m-Q8_0.gguf", 15.5)], downloads: 900, thinking: true),
            candidate("bartowski/Other-12B-GGUF", [build("o-Q8_0.gguf", 13)], downloads: 300),
            candidate("unsloth/Big-27B-GGUF", [build("b-Q5_K_M.gguf", 19.4), build("b-Q8_0.gguf", 29)], thinking: true),
            candidate("someone/NoTools-GGUF", [build("n-Q4_K_M.gguf", 8)], downloads: 5000, tools: false),
            candidate("someone/TooBig-70B-GGUF", [build("t-Q4_K_M.gguf", 40)], downloads: 9000),
        ]
        let picks = ModelPicks.choose(candidates, graphics: 24 * gb, memory: 64 * gb)
        XCTAssertEqual(picks.map(\.name), ["Mid-14B", "Other-12B", "Big-27B", "Small-4B", "NoTools"])
        XCTAssertEqual(picks[0].detail, "unsloth · Q8_0 · 15.5 GB")
        XCTAssertEqual(picks[0].declares, "Declares tool calls · thinking")
        XCTAssertEqual(picks.last?.declares, "Tool calls not declared")
    }

    func testEightGBMacShortContextsAndRealFileSizes() throws {
        let budget = Int64(2.8 * Double(gb))
        let files = [build("gemma-Q4_K_M.gguf", 0.75), build("gemma-Q8_0.gguf", 0.996), build("gemma-F16.gguf", 1.9)]
        let gemma = candidate("ggml-org/gemma-3-1b-it-GGUF", files, tools: false)
        var tiny = candidate("a/SmolLM2-135M-Instruct-GGUF", [build("tiny-Q8_0.gguf", 0.135)], tools: false)
        tiny.declared?.contextTrain = 8192
        let four = candidate("a/short-GGUF", [build("short-Q4_K_M.gguf", 1.9)])
        let picks = ModelPicks.choose([tiny, gemma, four], graphics: budget, memory: 8 * gb)
        XCTAssertEqual(picks.map(\.context), [4096, 16384, 8192])
        XCTAssertEqual(picks[1].build, files[1])
        XCTAssertEqual(PickSizing.bestFit(files, graphics: budget), picks[1].build)
        XCTAssertTrue(picks.allSatisfy { $0.estimatedBytes <= budget })
        XCTAssertTrue(ModelPicks.choose([tiny], graphics: gb / 2, memory: 8 * gb).isEmpty)
        tiny.declared?.contextTrain = 2048
        XCTAssertTrue(ModelPicks.choose([tiny], graphics: budget, memory: 8 * gb).isEmpty)
        var vision = candidate("a/vision-GGUF", files + [build("mmproj-F16.gguf", 1.5)])
        vision.declared?.cardTask = "image-text-to-text"
        XCTAssertTrue(ModelPicks.choose([vision], graphics: budget, memory: 8 * gb).isEmpty)
    }

    func testOnePickWhenOnlyOneFits() {
        let picks = ModelPicks.choose([candidate("unsloth/Only-GGUF", [build("o-Q4_K_M.gguf", 5)])], graphics: 24 * gb, memory: 64 * gb)
        XCTAssertEqual(picks.map(\.name), ["Only"])
        XCTAssertTrue(ModelPicks.choose([], graphics: 24 * gb, memory: 64 * gb).isEmpty)
        let two = ModelPicks.choose([candidate("a/A-4B-GGUF", [build("a-Q8_0.gguf", 4)]), candidate("b/B-9B-GGUF", [build("b-Q8_0.gguf", 9)])], graphics: 24 * gb, memory: 64 * gb)
        XCTAssertEqual(two.map(\.repository), ["a/A-4B-GGUF", "b/B-9B-GGUF"])
    }

    func testPicksAndSetupRejectTinyCompanionsEvenFromOldCache() throws {
        let main = build("Model-MTP-Q4_K_M.gguf", 15)
        let projector = build("mmproj-F16.gguf", 0.5)
        let files = [build("MTP/extra-Q4_K_M.gguf", 0.23), build("arbitrary-Q8_0.gguf", 0.48),
                     build("extra/another-BF16.gguf", 3.6), main, projector]
        var repo = repository("example/Model-GGUF", files)
        repo.declared?.parameters = 27_000_000_000
        XCTAssertEqual(HubRow(repo, graphics: 8 * gb, memory: 64 * gb).build, main, "a companion file is never offered as the model")
        ModelPicks.store([PickCandidate(repo, downloads: 10, lastModified: nil)], home: home)
        let cached = try XCTUnwrap(ModelPicks.cached(home: home))
        XCTAssertEqual(cached.first?.repository.builds, [main, projector])
        XCTAssertTrue(ModelPicks.choose(cached, graphics: 4 * gb, memory: 8 * gb).isEmpty)
        XCTAssertEqual(ModelPicks.choose(cached, graphics: 24 * gb, memory: 32 * gb).first?.build, main)
        XCTAssertTrue(ModelPicks.isPredictionHead("subdir/mtp/extra.gguf"))
        XCTAssertFalse(ModelPicks.isPredictionHead(main.file))
        XCTAssertTrue(build("small-Q8_0.gguf", 0.48).plausibleWeights(parameters: 480_000_000))
        XCTAssertTrue(main.plausibleWeights(parameters: nil))
    }

    func testTheUsersOwnFamilyRecordMovesAPickUp() {
        let candidates = [
            candidate("unsloth/Small-4B-GGUF", [build("s-Q8_0.gguf", 4.5)]),
            candidate("unsloth/Popular-14B-GGUF", [build("p-Q8_0.gguf", 15)], downloads: 900),
            candidate("unsloth/Qwen9-8B-GGUF", [build("q-Q8_0.gguf", 9)], downloads: 50),
            candidate("unsloth/Big-27B-GGUF", [build("b-Q5_K_M.gguf", 19.4)]),
        ]
        XCTAssertEqual(ModelPicks.choose(candidates, graphics: 24 * gb, memory: 64 * gb)[0].repository, "unsloth/Popular-14B-GGUF")
        // Qwen9 models here finished 3 of 4 runs: that family comes first.
        let path = "/models/Qwen9-8B-Q4_K_M.gguf"
        var record = ModelRecord(name: "Qwen9-8B")
        record.jobs.coding.runs = 4; record.jobs.coding.completed = 3
        let families = ModelPicks.familyRecords([LocalModel(name: "Qwen9-8B-Q4_K_M", path: path, bytes: 5 * gb, source: "test")], records: [ModelRecords.key(file: path): record])
        XCTAssertEqual(families["qwen9"]?.runs, 4)
        XCTAssertEqual(ModelPicks.choose(candidates, graphics: 24 * gb, memory: 64 * gb, families: families)[0].repository, "unsloth/Qwen9-8B-GGUF")
        // A family that finished fewer than half its runs does not.
        var poor = families; poor["qwen9"]?.completed = 1
        XCTAssertEqual(ModelPicks.choose(candidates, graphics: 24 * gb, memory: 64 * gb, families: poor)[0].repository, "unsloth/Popular-14B-GGUF")
    }

    func testShortlistMakesRoomForOldAndSmallChatModels() {
        var all = (0..<40).map { listed("p/Model\($0)-GGUF", downloads: 1000 - $0, modified: nil) }
        var tiny = listed("p/Tiny-GGUF", downloads: 20, modified: "2024-11-01T00:00:00Z", tools: false)
        tiny.declared?.parameters = 135_000_000
        var small = listed("p/Small-GGUF", downloads: 30, modified: nil)
        small.declared?.parameters = 2_000_000_000
        all += [tiny, tiny, small, listed("p/Gated", downloads: 99_999, modified: nil, gated: true),
                listed("p/NotGGUF", downloads: 99_998, modified: nil, gguf: false),
                listed("p/Embedding", downloads: 99_997, modified: nil), listed("p/GLM-OCR", downloads: 99_996, modified: nil)]
        let shortlist = ModelPicks.shortlist(all)
        let expected = [tiny.id, small.id] + all.prefix(28).map(\.id)
        XCTAssertEqual(shortlist.map(\.id), expected)
    }

    func testPicksAreCachedForADay() {
        let read = [candidate("unsloth/Only-GGUF", [build("o-Q4_K_M.gguf", 5)], downloads: 7)]
        let at = Date()
        XCTAssertNil(ModelPicks.cached(home: home, now: at))
        ModelPicks.store(read, home: home, at: at)
        XCTAssertEqual(ModelPicks.cached(home: home, now: at.addingTimeInterval(23 * 3600)), read)
        XCTAssertNil(ModelPicks.cached(home: home, now: at.addingTimeInterval(25 * 3600)))
        XCTAssertEqual(ModelPicks.cached(home: home, now: at)?.first?.repository.builds.first?.file, "o-Q4_K_M.gguf")
    }

    func testFamilyAndTheSameFamilyLine() {
        XCTAssertEqual(ModelPicks.family("Qwen3-Coder-30B-A3B-Instruct-UD-Q4_K_XL"), "qwen3-coder")
        XCTAssertEqual(ModelPicks.family("Qwen4-35B-A3B"), "qwen4")
        var record = ModelRecord(name: "q")
        record.jobs.coding.runs = 14; record.jobs.coding.completed = 11
        let pick = ModelPick(repository: "unsloth/Qwen4-35B-A3B-GGUF", name: "Qwen4-35B-A3B", build: build("Qwen4-35B-A3B-UD-Q3_K_XL.gguf", 15.3), projector: nil,
                             fit: .fits(room: 32768), toolCalls: true, thinking: true)
        XCTAssertEqual(ModelPicks.familyLine(pick: pick, inUse: "Qwen4-35B-A3B-UD-IQ1_S", record: record), "✓ Same family you use now: 11 of 14 runs finished")
        XCTAssertNil(ModelPicks.familyLine(pick: pick, inUse: "gemma-4-12b", record: record))
        XCTAssertNil(ModelPicks.familyLine(pick: pick, inUse: "Qwen4-35B-A3B", record: nil))
    }

    // MARK: library

    func testPlacesAndCheckedWords() {
        let models = [
            LocalModel(name: "a", path: "/hf/hub/a.gguf", bytes: 2 * gb, source: "Hugging Face cache"),
            LocalModel(name: "b", path: "/hf/hub/b.gguf", bytes: 3 * gb, source: "Hugging Face cache"),
            LocalModel(name: "c", path: "/mason/Models/c.gguf", bytes: 512 * 1_048_576, source: "Mason downloads"),
            LocalModel(name: "mmproj-c", path: "/mason/Models/mmproj-c.gguf", bytes: 100 * 1_048_576, source: "Mason downloads"),
        ]
        var places = LibraryPlaces()
        places.folders = ["/mnt/extra"]
        let folders = [("Mason downloads", "/mason/Models"), ("Hugging Face cache", "/hf/hub"), ("Ollama", "/ollama"), ("extra", "/mnt/extra")].map { (name: $0.0, url: URL(fileURLWithPath: $0.1)) }
        let rows = LibraryFolder.list(models, places: places, folders: folders)
        XCTAssertEqual(rows.map(\.name), ["All models", "Mason's folder", "Hugging Face cache", "extra"], "a usual place with nothing in it has no row; an added folder keeps its own")
        XCTAssertEqual(rows.map(\.line), ["3 models · 5.5 GB", "1 model · 512 MB", "2 models · 5.0 GB", "No models yet"], "a vision file is not a model of its own")
        XCTAssertEqual(LibraryFolder.visionFiles(models, in: rows[0]), "1 vision file loads with its model, 100 MB.")
        XCTAssertNil(LibraryFolder.visionFiles(models, in: rows[2]))
        XCTAssertEqual(LibraryFolder.summary(rows), "3 models · 5.5 GB in 2 folders")
        var seeing = models; for at in 0...1 { seeing[at].reader = "/hf/hub/mmproj.gguf"; seeing[at].readerBytes = gb }
        XCTAssertEqual(LibraryFolder.list(seeing, places: places, folders: folders).map(\.line)[2], "2 models · 6.0 GB", "a reader that two builds share is on the disk once")
        XCTAssertEqual(LibraryFolder.summary(LibraryFolder.list([], places: places, folders: folders)), "No models yet")
        XCTAssertTrue(models.allSatisfy { rows[0].holds($0.path) })
        XCTAssertEqual(ModelsWords.checked(secondsAgo: 70, added: 0, removed: 0), "Checked 1 minute ago")
        XCTAssertEqual(ModelsWords.checked(secondsAgo: 5, added: 2, removed: 1), "Checked just now · 2 new · 1 gone")
    }

    func testFoldersAreAddedOnceAndOldHiddenFilesAreIgnored() throws {
        let folder = home.appendingPathComponent("extra")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try LibraryPlaces.change("add", folder.path, home: home)
        try LibraryPlaces.change("add", folder.path, home: home)
        XCTAssertEqual(LibraryPlaces.load(home: home).folders, [folder.path])
        try LibraryPlaces.change("common", "off", home: home)
        XCTAssertFalse(LibraryPlaces.load(home: home).includeCommon)
        try LibraryPlaces.change("remove", folder.path, home: home)
        XCTAssertTrue(LibraryPlaces.load(home: home).folders.isEmpty)
        XCTAssertTrue(FileManager.default.fileExists(atPath: folder.path), "the folder itself is left alone")
        // A list of removed files saved by an earlier version hides nothing any more.
        try #"{"folders": ["/x"], "hidden": ["/x/old.gguf"]}"#.write(to: home.appendingPathComponent("model-places.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(LibraryPlaces.load(home: home).folders, ["/x"])
    }

    func testDownloadAndConnectionWords() {
        XCTAssertEqual(ModelsWords.downloadLine(done: Int64(3.1 * 1_073_741_824), total: Int64(7.4 * 1_073_741_824), bytesPerSecond: 38 * 1_048_576), "3.1 of 7.4 GB · 38 MB/s · 2 min left")
        XCTAssertNotNil(ConnectionRow.loopback("http://127.0.0.1:8099"))
        XCTAssertNil(ConnectionRow.loopback("http://192.168.1.4:8080"))
        let row = ConnectionRow(name: "Ollama", address: "127.0.0.1:11434", models: ["a", "b", "c"], answered: 0.21)
        XCTAssertEqual(row.line, "127.0.0.1:11434 · 3 models")
        XCTAssertEqual(row.state, "● Answered in 0.2 s")
        XCTAssertEqual(row.action, "Show models")
        XCTAssertEqual(ConnectionRow(name: "LM Studio", address: "127.0.0.1:1234", models: [], answered: nil).state, "○ Not running")
        XCTAssertThrowsError(try Connections.add("http://example.com:8080", home: home))
        XCTAssertNoThrow(try Connections.add("http://127.0.0.1:8099", home: home))
        XCTAssertEqual(Connections.load(home: home), ["http://127.0.0.1:8099"])
    }

    // MARK: the speed here

    func testTheSpeedIsKeptOnTheRecordToOneDecimal() throws {
        ModelRecords.recordSpeed(key: "Qwen4.gguf", name: "Qwen4", tokensPerSecond: 131.26, home: home)
        // A reply that didn't say how fast keeps the last speed.
        ModelRecords.recordSpeed(key: "Qwen4.gguf", name: "Qwen4", tokensPerSecond: 0, home: home)
        ModelRecords.recordSpeed(key: "Qwen4.gguf", name: "Qwen4", tokensPerSecond: nil, home: home)
        ModelRecords.recordSpeed(key: "Qwen4.gguf", name: "Qwen4", tokensPerSecond: 0.04, home: home)
        let read = try XCTUnwrap(ModelRecords.record("qwen4.gguf", home: home))
        XCTAssertEqual(read.speed?.tokensPerSecond, 131.3)
        XCTAssertFalse(read.isEmpty, "a measured speed is something to show")
        // The shared shape: models[key].speed = {"tokensPerSecond", "at"}.
        let data = try Data(contentsOf: home.appendingPathComponent("model-records.json"))
        let object = try XCTUnwrap(JSONSerialization.jsonObject(with: data) as? [String: Any])
        let models = try XCTUnwrap(object["models"] as? [String: Any])
        let saved = try XCTUnwrap(models["qwen4.gguf"] as? [String: Any])
        let speed = try XCTUnwrap(saved["speed"] as? [String: Any])
        XCTAssertEqual(Set(speed.keys), ["tokensPerSecond", "at"])
        XCTAssertEqual(speed["tokensPerSecond"] as? Double, 131.3)
        XCTAssertNotNil(ISO8601DateFormatter().date(from: speed["at"] as? String ?? ""), "the time is ISO 8601")
        // A model that was never measured has no "speed" at all, not a null one.
        ModelRecords.recordStart(key: "other.gguf", name: "Other", context: 16384, home: home)
        ModelRecords.recordSpeed(key: "none.gguf", name: "None", tokensPerSecond: 0, home: home)
        let text = try String(contentsOf: home.appendingPathComponent("model-records.json"), encoding: .utf8)
        let again = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        let all = try XCTUnwrap(again["models"] as? [String: Any])
        XCTAssertNil((all["other.gguf"] as? [String: Any])?["speed"])
        XCTAssertNil(all["none.gguf"], "nothing is written for a speed that wasn't measured")
        XCTAssertEqual(text.components(separatedBy: "\"speed\"").count, 2, "one model has a speed")
        XCTAssertNil(ModelRecords.record("other.gguf", home: home)?.speed)
    }

    func testARecordFromBeforeTheCodingTestWasRemovedStillReads() throws {
        let old = #"{"version":1,"models":{"m.gguf":{"name":"m","jobs":{"coding":{"runs":3,"completed":2},"test":{"revision":2,"runs":1,"finished":true,"passing":3,"of":4,"tokensPerSecond":40.5,"failedScenarios":["add"]}},"speed":{"tokensPerSecond":8.44,"at":"2026-12-20T10:00:00.0000000Z"}},"n.gguf":{"name":"n","jobs":{"test":{"runs":1}},"speed":null}}}"#
        try old.write(to: home.appendingPathComponent("model-records.json"), atomically: true, encoding: .utf8)
        let read = try XCTUnwrap(ModelRecords.record("m.gguf", home: home))
        XCTAssertEqual(read.jobs.coding.runs, 3); XCTAssertEqual(read.jobs.coding.completed, 2)
        XCTAssertEqual(read.speed, ModelRecord.Speed(tokensPerSecond: 8.44, at: "2026-12-20T10:00:00.0000000Z"))
        XCTAssertEqual(ModelRecords.speedCell(read), "8.4 tok/s")
        XCTAssertEqual(ModelRecords.here(read), "2 of 3 runs finished, 8.4 tok/s.")
        let never = try XCTUnwrap(ModelRecords.record("n.gguf", home: home))
        XCTAssertNil(never.speed); XCTAssertTrue(never.isEmpty, "a test result alone is nothing Mason shows any more")
        // The next write leaves the old test out and keeps the rest.
        ModelRecords.recordSpeed(key: "m.gguf", name: "m", tokensPerSecond: 12, home: home)
        let text = try String(contentsOf: home.appendingPathComponent("model-records.json"), encoding: .utf8)
        XCTAssertFalse(text.contains("\"test\"")); XCTAssertFalse(text.contains("failedScenarios"))
        XCTAssertEqual(ModelRecords.record("m.gguf", home: home)?.jobs.coding.runs, 3)
        XCTAssertEqual(ModelRecords.record("m.gguf", home: home)?.speed?.tokensPerSecond, 12)
    }

    func testTheSpeedWords() {
        XCTAssertEqual(ModelsWords.speed(131.26), "131 tok/s")
        XCTAssertEqual(ModelsWords.speed(8.44), "8.4 tok/s")
        XCTAssertEqual(ModelsWords.speed(9.94), "9.9 tok/s")
        XCTAssertEqual(ModelsWords.speed(9.96), "10 tok/s", "a whole number from 9.95 up")
        XCTAssertEqual(ModelRecords.notMeasured, "Not measured")
        XCTAssertEqual(ModelRecords.speedCell(nil), "Not measured")
        XCTAssertEqual(ModelRecords.speedCell(ModelRecord(name: "m")), "Not measured")
        var record = ModelRecord(name: "m")
        record.speed = ModelRecord.Speed(tokensPerSecond: 131.3, at: "2026-12-22T10:00:00Z")
        XCTAssertEqual(ModelRecords.speedCell(record), "131 tok/s")
        // Discover's "On your computer" line, for a model whose file is here.
        XCTAssertEqual(ModelRecords.here(nil), "Not used yet.")
        XCTAssertEqual(ModelRecords.here(ModelRecord(name: "m")), "Not used yet.")
        XCTAssertEqual(ModelRecords.here(record), "131 tok/s.")
        record.jobs.coding.runs = 14; record.jobs.coding.completed = 11
        XCTAssertEqual(ModelRecords.here(record), "11 of 14 runs finished, 131 tok/s.")
        record.speed = nil; record.jobs.coding.runs = 1; record.jobs.coding.completed = 1
        XCTAssertEqual(ModelRecords.here(record), "1 of 1 run finished.")
        // The card of the model in use, beside its state: "Ready · 131 tok/s", "Ready · testing speed", or nothing.
        XCTAssertEqual(ModelSpeed.mark(testing: false, record: record), "")
        XCTAssertEqual(ModelSpeed.mark(testing: false, record: nil), "")
        record.speed = ModelRecord.Speed(tokensPerSecond: 131.3)
        XCTAssertEqual(ModelSpeed.mark(testing: false, record: record), " · 131 tok/s")
        XCTAssertEqual(ModelSpeed.mark(testing: true, record: record), " · testing speed")
        XCTAssertEqual(ModelSpeed.unsaid, "It answered, but didn’t say how fast."); XCTAssertEqual(ModelSpeed.failed, "The speed test didn’t finish.")
        XCTAssertEqual(ModelSpeed.prompt, "Write three short sentences about building a web page."); XCTAssertEqual(ModelSpeed.maxTokens, 160)
    }

    func testARunCarriesItsSpeedIntoTheRecord() {
        var run = Session(workspace: home.path)
        run.turns = [Turn(request: "Fix it")]
        run.ending = RunEnding(code: "done")
        ModelRecords.recordRun(run, turn: 0, key: "M.gguf", name: "m", peakPromptTokens: 0, tokensPerSecond: 131.24, home: home)
        XCTAssertEqual(ModelRecords.record("m.gguf", home: home)?.speed?.tokensPerSecond, 131.2)
        // A run whose replies didn't say how fast keeps the speed, and is still counted.
        run.ending = RunEnding(code: "stopped")
        ModelRecords.recordRun(run, turn: 0, key: "M.gguf", name: "m", peakPromptTokens: 0, tokensPerSecond: nil, home: home)
        ModelRecords.recordRun(run, turn: 0, key: "M.gguf", name: "m", peakPromptTokens: 0, home: home)
        let read = ModelRecords.record("m.gguf", home: home)
        XCTAssertEqual(read?.speed?.tokensPerSecond, 131.2)
        XCTAssertEqual(read?.jobs.coding.runs, 3)
        XCTAssertEqual(ModelRecords.here(read), "1 of 3 runs finished, 131 tok/s.")
        // The Files table and the command line show it in the Speed column; a file Mason can't run shows none.
        let rows = ModelRow.list([LocalModel(name: "M", path: "/models/M.gguf", bytes: gb, source: "x"), LocalModel(name: "New", path: "/models/New.gguf", bytes: gb, source: "x"),
                                  LocalModel(name: "nomic-embed-text", path: "/models/n.gguf", bytes: gb, source: "x")],
                                 declared: [:], profiles: [:], memory: CardMemory(ceiling: 20 * gb, physical: 32 * gb, others: 0, loaded: []), inUse: nil, home: home)
        XCTAssertEqual(rows.first { $0.name == "M" }?.speed, "131 tok/s")
        XCTAssertEqual(rows.first { $0.name == "New" }?.speed, "Not measured")
        XCTAssertEqual(rows.first { $0.why != nil }?.speed, "—")
    }
}
