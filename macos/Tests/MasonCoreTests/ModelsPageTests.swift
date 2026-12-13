import XCTest
@testable import MasonCore

/// The Models page (docs/design/models-page.md): picks sizing, fit sentences, library jobs, best fit, and the coding
/// test's record and scoring.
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
        let small = PickSizing.fit(weights: 9 * gb, graphics: graphics, memory: memory)
        XCTAssertEqual(PickSizing.sentence(small), "Estimated room for 128k tokens")
        XCTAssertTrue(small.green)
        let near = PickSizing.fit(weights: 19 * gb, graphics: graphics, memory: memory)
        XCTAssertEqual(PickSizing.sentence(near), "Just fits · keep the context near 16k")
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
        XCTAssertEqual(PickSizing.fileCell(.fits(room: 65536), aboutTokensPerSecond: nil), "● Likely fits · 32k context")
        XCTAssertEqual(PickSizing.fileCell(.spills, aboutTokensPerSecond: 40.2), "◐ Above suggested budget · about 40 tok/s")
    }

    func testAboutSpeedOnlyFromASimilarMeasuredSize() {
        XCTAssertNil(PickSizing.aboutSpeed(bytes: 20 * gb, measured: []))
        XCTAssertNil(PickSizing.aboutSpeed(bytes: 20 * gb, measured: [(bytes: 5 * gb, tokensPerSecond: 100)]))
        XCTAssertEqual(PickSizing.aboutSpeed(bytes: 20 * gb, measured: [(bytes: 20 * gb, tokensPerSecond: 50)]) ?? 0, 50, accuracy: 0.01)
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
        XCTAssertNil(repo.suggested(budget: 8 * gb))
        XCTAssertEqual(repo.suggested(budget: 24 * gb), main)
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

    func testLibraryJobsAndFilterCounts() {
        func model(_ name: String) -> LocalModel { LocalModel(name: name, path: "/nowhere/\(name).gguf", bytes: 1_000_000_000, source: "Models folder") }
        var tools = DeclaredAbilities(source: "file"); tools.toolCalls = true
        var visionTools = tools; visionTools.vision = true
        var visionOnly = DeclaredAbilities(source: "file"); visionOnly.vision = true
        var ocr = DeclaredAbilities(source: "file"); ocr.vision = true; ocr.cardTags = ["ocr"]
        let jobs = [
            LibraryJobs.job(model("Qwen4-35B-A3B-UD-IQ1_S"), declared: tools),
            LibraryJobs.job(model("Inkling-2-Mini-IQ4_NL"), declared: visionTools),
            LibraryJobs.job(model("Qwen4-Next-80B-A3B-Q2_K"), declared: tools),
            LibraryJobs.job(model("LFM3-Omni-2B-BF16"), declared: visionOnly),
            LibraryJobs.job(model("bge-small-en-v1.5-q8_0"), declared: nil),
            LibraryJobs.job(model("OCRia-1-Q8_0"), declared: ocr),
            LibraryJobs.job(model("mmproj-F16"), declared: nil),
        ]
        XCTAssertEqual(jobs, [.code, .codeAndPages, .code, .pages, .search, .notForMason, nil])
        let counts = LibraryJobs.counts(jobs.compactMap { $0 })
        XCTAssertEqual(counts[.all], 6)
        XCTAssertEqual(counts[.code], 3)
        XCTAssertEqual(counts[.pages], 2)
        XCTAssertEqual(counts[.search], 1)
        XCTAssertEqual(counts[.notForMason], 1)
        XCTAssertEqual(LibraryFilter(word: "pages"), .pages)
        XCTAssertEqual(LibraryFilter(word: ""), .all)
        XCTAssertNil(LibraryFilter(word: "nonsense"))
    }

    func testLibraryCellsAndActions() {
        XCTAssertEqual(LibraryJobs.runs(nil).text, "not used yet")
        var record = ModelRecord(name: "m")
        record.jobs.coding.runs = 3; record.jobs.coding.completed = 1
        XCTAssertEqual(LibraryJobs.runs(record).text, "1 of 3 finished")
        XCTAssertTrue(LibraryJobs.runs(record).poor)
        record.jobs.coding.completed = 2
        XCTAssertFalse(LibraryJobs.runs(record).poor)
        XCTAssertEqual(LibraryJobs.fits(.likelyFits), "● Likely fits")
        XCTAssertEqual(LibraryJobs.fits(.tight), "◐ Tight fit")
        XCTAssertEqual(LibraryJobs.fits(.tooLarge), "● Over budget")
        XCTAssertEqual(LibraryJobs.action(job: .code, pick: .selectable, loaded: true, inUse: false), "Loaded")
        XCTAssertEqual(LibraryJobs.action(job: .code, pick: .needsRuntime("x"), loaded: false, inUse: false), "Update and load")
        XCTAssertEqual(LibraryJobs.action(job: .pages, pick: .selectable, loaded: false, inUse: false), "Use for pages")
        XCTAssertEqual(LibraryJobs.action(job: .notForMason, pick: .selectable, loaded: false, inUse: false), "Why?")
        XCTAssertEqual(LibraryJobs.action(job: .code, pick: .selectable, loaded: false, inUse: false), "Load")
    }

    func testPlacesAndCheckedWords() {
        let models = [
            LocalModel(name: "a", path: "/hf/hub/a.gguf", bytes: 2 * gb, source: "Hugging Face cache"),
            LocalModel(name: "b", path: "/hf/hub/b.gguf", bytes: 3 * gb, source: "Hugging Face cache"),
            LocalModel(name: "c", path: "/mason/Models/c.gguf", bytes: 512 * 1_048_576, source: "Mason downloads"),
            LocalModel(name: "mmproj-c", path: "/mason/Models/mmproj-c.gguf", bytes: 100 * 1_048_576, source: "Mason downloads"),
        ]
        let places = LibraryPlace.group(models, folders: [("Mason downloads", URL(fileURLWithPath: "/mason/Models")), ("Hugging Face cache", URL(fileURLWithPath: "/hf/hub"))])
        XCTAssertEqual(places.count, 2)
        XCTAssertEqual(places[0].line, "2 models · 5.0 GB · /hf/hub · used where they are, never copied")
        XCTAssertEqual(places[1].line, "1 model · 512 MB · the only ones Mason can delete")
        XCTAssertEqual(ModelsWords.checked(secondsAgo: 70, added: 0, removed: 0), "checked 1 min ago, nothing new")
        XCTAssertEqual(ModelsWords.checked(secondsAgo: 5, added: 2, removed: 1), "checked just now, 2 new · 1 gone")
        XCTAssertEqual(ModelsWords.libraryCount(6), "6 models on this PC")
    }

    func testAddedFoldersAndHiddenFilesAreKept() {
        LibraryPlaces.add("/Volumes/Models", home: home)
        LibraryPlaces.add("/Volumes/Models", home: home)
        LibraryPlaces.hide("/Volumes/Models/old.gguf", home: home)
        let places = LibraryPlaces.load(home: home)
        XCTAssertEqual(places.folders, ["/Volumes/Models"])
        XCTAssertEqual(places.hidden, ["/Volumes/Models/old.gguf"])
    }

    // MARK: in use

    func testAbilityTableDeclaredAndProven() {
        var declared = DeclaredAbilities(source: "file")
        declared.toolCalls = true; declared.reasoning = true; declared.contextTrain = 1_048_576
        var record = ModelRecord(name: "m")
        record.jobs.coding.runs = 14; record.jobs.coding.completed = 11
        record.tools["edit"] = ModelRecord.Tool(); record.tools["edit"]?.ok = 30
        var context = ModelRecord.Context(); context.peakPromptTokens = 31_200; context.runs = 3
        record.contexts["32768"] = context
        let rows = AbilityTable.rows(declared: declared, readsImages: false, record: record)
        XCTAssertEqual(rows.map(\.ability), ["Calls tools", "Finishes coding requests", "Long context", "Thinking", "Looks at pages"])
        XCTAssertEqual(rows[0].proven, "proven · 14 runs")
        XCTAssertEqual(rows[1].proven, "11 of 14")
        XCTAssertEqual(rows[2].declared, "1M declared")
        XCTAssertEqual(rows[2].proven, "proven to 31k")
        XCTAssertEqual(rows[4].declared, "no picture reader")
        XCTAssertTrue(rows[4].offersHelper)
        let fresh = AbilityTable.rows(declared: nil, readsImages: true, record: nil)
        XCTAssertEqual(fresh[0].proven, "not yet used")
        XCTAssertEqual(fresh[4].proven, "not yet used")
        XCTAssertEqual(ModelsWords.stateLine(answered: 0.42), "WRITES CODE · READY · ANSWERED IN 0.4 S")
        XCTAssertEqual(ModelsWords.stateLine(answered: nil), "WRITES CODE · READY")
        XCTAssertEqual(ModelsWords.lastRun(tokensPerSecond: 131.2, firstToken: 0.481), "Last run 131 tok/s · first token 0.48 s")
        XCTAssertNil(ModelsWords.lastRun(tokensPerSecond: nil, firstToken: nil))
        XCTAssertEqual(ModelsWords.spare(usedBytes: 21 * gb, totalBytes: 24 * gb).text, "3.0 GB to spare")
        XCTAssertEqual(ModelsWords.spare(usedBytes: 26 * gb, totalBytes: 24 * gb).text, "Spills 2.0 GB to memory")
    }

    func testDownloadAndConnectionWords() {
        XCTAssertEqual(ModelsWords.downloadingChip("Gemma 4 12B", fraction: 0.416), "Downloading Gemma 4 12B · 42%")
        XCTAssertEqual(ModelsWords.downloadLine(done: Int64(3.1 * 1_073_741_824), total: Int64(7.4 * 1_073_741_824), bytesPerSecond: 38 * 1_048_576), "3.1 of 7.4 GB · 38 MB/s · 2 min left")
        XCTAssertEqual(ModelsWords.downloads(11_200_000), "↓ 11.2M")
        XCTAssertEqual(ModelsWords.downloads(9_000_000), "↓ 9M")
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

    // MARK: the coding test

    func testTheTestRecordIsWrittenAndReadInTheSharedShape() throws {
        var test = ModelTestRecord()
        test.runs = 2; test.finished = true; test.seconds = 190; test.toolsRight = 21; test.toolsFixed = 1; test.passing = 4; test.tokensPerSecond = 131.4; test.at = "2026-12-06T10:00:00Z"
        ModelTest.record(test, key: "Qwen4.gguf", name: "Qwen4", home: home)
        XCTAssertEqual(ModelRecords.record("qwen4.gguf", home: home)?.jobs.test, test)
        let data = try Data(contentsOf: home.appendingPathComponent("model-records.json"))
        let object = try JSONSerialization.jsonObject(with: data) as! [String: Any]
        let saved = ((((object["models"] as! [String: Any])["qwen4.gguf"] as! [String: Any])["jobs"] as! [String: Any])["test"] as! [String: Any])
        XCTAssertEqual(Set(saved.keys), ["revision", "failedScenarios", "runs", "finished", "seconds", "toolsRight", "toolsWrong", "toolsFixed", "passing", "of", "tokensPerSecond", "at"])
        XCTAssertEqual(saved["of"] as? Int, 4)
        // Another platform's file, with fields missing, still reads; a record without a test has none.
        let partial = #"{"version":1,"models":{"m.gguf":{"name":"m","jobs":{"coding":{"runs":1},"test":{"runs":1,"passing":3}}},"n.gguf":{"name":"n"}}}"#
        try partial.write(to: home.appendingPathComponent("model-records.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(ModelRecords.record("m.gguf", home: home)?.jobs.test?.passing, 3)
        XCTAssertEqual(ModelRecords.record("m.gguf", home: home)?.jobs.test?.of, 4)
        XCTAssertNil(ModelRecords.record("n.gguf", home: home)?.jobs.test)
    }

    func testScoringARecordedRun() {
        func call(_ tool: String, _ state: Activity.State) -> Activity { Activity(tool: tool, subject: "", state: state, result: "") }
        var session = Session(workspace: "/tmp/chores")
        session.activities = [
            call("read_file", .completed), call("edit_file", .failed), call("edit_file", .completed),
            call("run_command", .failed), call("check_page", .completed),
        ]
        XCTAssertEqual(ModelTest.toolCounts(session.activities).fixed, 0)
        session.caught = [Caught(kind: "recovered_call", detail: ""), Caught(kind: "loop", detail: "")]
        session.tokensPerSecond = 131.26
        var previous = ModelTestRecord(); previous.runs = 2
        session.turns = [Turn(request: "Fix chores")]
        session.state = "Stopped"
        XCTAssertFalse(ModelTest.score(session, passing: 4, seconds: 1, previous: nil).finished)
        session.state = "Completed"
        XCTAssertFalse(ModelTest.score(session, passing: 4, seconds: 1200, previous: nil).finished)
        let test = ModelTest.score(session, passing: 4, seconds: 190, previous: previous, at: Date(timeIntervalSince1970: 0))
        XCTAssertEqual(test.runs, 3)
        XCTAssertTrue(test.finished)
        XCTAssertEqual(test.toolsRight, 3)
        XCTAssertEqual(test.toolsFixed, 1)
        XCTAssertEqual(test.toolsWrong, 2)
        XCTAssertEqual(test.tokensPerSecond, 131.3, accuracy: 0.001)
        XCTAssertEqual(test.at, "1970-01-01T00:00:00Z")
        XCTAssertEqual(ModelTest.finished(test), "yes · 3m 10s")
        XCTAssertEqual(ModelTest.tools(test), "3 right · 2 wrong · 1 fixed")
        XCTAssertEqual(ModelTest.tests(test), "4 of 4 pass")
        XCTAssertEqual(ModelTest.speed(test), "131 tok/s")
        let stuck = ModelTest.score(session, passing: 1, seconds: 40, previous: nil)
        XCTAssertFalse(stuck.finished)
        XCTAssertEqual(stuck.runs, 1)
        XCTAssertEqual(ModelTest.finished(stuck), "no · 40s")
    }

    func testTheTestButtonEstimatesOnlyFromRunsHere() {
        XCTAssertEqual(ModelTest.testButton(bytes: 3 * gb, measured: []), "Test")
        XCTAssertEqual(ModelTest.testButton(bytes: 3 * gb, measured: [(bytes: 6 * gb, seconds: 240)]), "Test · ~2 min")
    }

    func testBrowserScoresOnlyWorkingRepairs() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        let repair = try String(contentsOf: root.appendingPathComponent("shared/model-test-controls/repair.js"), encoding: .utf8)
        let folder = try ModelTest.prepare(in: home)
        let workspace = try Workspace(path: folder.path)
        let scenarios = try ModelTestScenarios.parse(workspace, ModelTestFixture.scenarios)
        let script = folder.appendingPathComponent("app.js")
        let source = try String(contentsOf: script, encoding: .utf8)
        let working = source + "\n" + repair
        let cases: [(String, [String])] = [
            (source, ["count", "clear", "add", "empty"]),
            (working, []),
            (working.replacingOccurrences(of: "if (chores[i].done)", with: "if (i > 0)"), ["clear", "empty"])
        ]
        for (code, failures) in cases {
            try code.write(to: script, atomically: true, encoding: .utf8)
            let results = try await ModelTestScenarios.run(workspace, scenarios)
            XCTAssertEqual(results.filter { !$0.passed }.map { $0.scenario.id }, failures, "\(results.map(\.detail))")
        }
    }

    func testTheFixtureMatchesTheSharedFolder() throws {
        let shared = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("shared/model-test")
        guard FileManager.default.fileExists(atPath: shared.path) else { throw XCTSkip("shared/model-test is not beside this checkout") }
        for file in ModelTest.files {
            XCTAssertEqual(file.text, try String(contentsOf: shared.appendingPathComponent(file.name), encoding: .utf8), file.name)
        }
        let folder = try ModelTest.prepare(in: home)
        XCTAssertEqual(Set(try FileManager.default.contentsOfDirectory(atPath: folder.path)), ["index.html", "app.js", "style.css"], "the scenarios stay out of the project the model works in")
        let scenarios = try ModelTestScenarios.parse(try Workspace(path: folder.path), ModelTestFixture.scenarios)
        XCTAssertEqual(scenarios.map(\.id), ["count", "clear", "add", "empty"])
        XCTAssertTrue(ModelTest.request.hasPrefix("In this chores page"))
    }
}
