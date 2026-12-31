import XCTest
@testable import MasonCore

/// Sizes, best fit and the coding floor (docs/design/models-page.md): one function for each rule, and no fixed list.
final class ContextSizesTests: XCTestCase {
    let gib = ModelMemory.gib

    /// 8 GiB of weights, half a GiB of working memory and `kv` bytes of context for each token.
    func profile(max: Int, kv: Double = 16384, declared: Bool = true) -> ModelMemoryProfile {
        ModelMemoryProfile(weightBytes: 8 * gib, kvBytesPerToken: kv, workspaceBytes: gib / 2, maxContext: max, contextDeclared: declared)
    }
    func memory(free: Double, total: Double) -> MemoryReading { MemoryReading(freeBytes: free * gib, totalBytes: total * gib, label: "Unified memory") }

    // MARK: sizes

    func testSizesDoubleFrom2KToWhatTheModelDeclaresWithNoUpperLimit() {
        XCTAssertEqual(ContextSizes.ladder(upTo: 1_048_576), [2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1_048_576])
        let four = ContextSizes.ladder(upTo: 4_194_304)
        XCTAssertEqual(four, (0..<12).map { 2048 << $0 }, "every doubling is there")
        XCTAssertEqual(four.last, 4_194_304)
        // The declared size is always last, whatever it is.
        XCTAssertEqual(ContextSizes.ladder(upTo: 200_000).suffix(3), [65536, 131072, 200_000])
        XCTAssertEqual(ContextSizes.ladder(upTo: 1_000_000).suffix(2), [524288, 1_000_000])
        XCTAssertEqual(ContextSizes.ladder(upTo: 16_777_216).last, 16_777_216)
        XCTAssertEqual(ContextSizes.ladder(upTo: 1500), [1500], "a model that holds less than 2K has its own size")
        XCTAssertEqual(ContextSizes.ladder(profile(max: 1_048_576)).count, 10)
        XCTAssertEqual(ModelMemory.ladder(profile(max: 4_194_304)), four, "the command line reads the same sizes")
        // A model that declares nothing gets sizes up to 32K.
        XCTAssertEqual(ContextSizes.ladder(profile(max: 4096, declared: false)), [2048, 4096, 8192, 16384, 32768])
    }

    func testLabels() {
        XCTAssertEqual(ContextSizes.label(1_048_576), "1M")
        XCTAssertEqual(ContextSizes.label(1_000_000), "1M")
        XCTAssertEqual(ContextSizes.label(4_194_304), "4M")
        XCTAssertEqual(ContextSizes.label(2_097_152), "2M")
        XCTAssertEqual(ContextSizes.label(2_000_000), "2M")
        XCTAssertEqual(ContextSizes.label(1_500_000), "1.5M")
        XCTAssertEqual(ContextSizes.label(1_572_864), "1.5M")
        XCTAssertEqual(ContextSizes.label(200_000), "200K")
        XCTAssertEqual(ContextSizes.label(128_000), "128K")
        XCTAssertEqual(ContextSizes.label(131_072), "128K")
        XCTAssertEqual(ContextSizes.label(524_288), "512K")
        XCTAssertEqual(ContextSizes.label(262_144), "256K")
        XCTAssertEqual(ContextSizes.label(32_000), "32K")
        XCTAssertEqual(ContextSizes.label(40_960), "40K")
        XCTAssertEqual(ContextSizes.label(3_000_000), "3M")
        XCTAssertEqual(ContextSizes.label(1_310_720), "1.3M", "not whole thousands, so it counts in 1,024s to one decimal")
        XCTAssertEqual(ContextSizes.label(8_388_608), "8M")
        XCTAssertEqual(ContextSizes.label(16384), "16K")
        XCTAssertEqual(ContextSizes.label(512), "512")
        XCTAssertEqual(ContextSizes.ladder(upTo: 4_194_304).map(ContextSizes.label).suffix(4), ["512K", "1M", "2M", "4M"])
        XCTAssertEqual(ModelMemory.label(1_048_576), "1M", "every screen labels sizes the same way")
        XCTAssertEqual(ModelsWords.k(1_048_576), "1M")
        XCTAssertEqual(ModelsWords.k(131_072), "128k")
    }

    // MARK: a typed size

    func testATypedSizeTakesKAndMAndIsRefusedAboveWhatTheModelHolds() {
        XCTAssertEqual(ContextSizes.parse("48k"), 49152)
        XCTAssertEqual(ContextSizes.parse("200000"), 200_000)
        XCTAssertEqual(ContextSizes.parse("200,000"), 200_000)
        XCTAssertEqual(ContextSizes.parse("1m"), 1_048_576)
        XCTAssertEqual(ContextSizes.parse(" 2M "), 2_097_152)
        XCTAssertEqual(ContextSizes.parse("1.5m"), 1_572_864)
        XCTAssertEqual(ContextSizes.parse("8192K"), 8_388_608, "no ceiling on what can be typed")
        for wrong in ["", "k", "m", "0", "-4k", "lots", "1g", "nank"] { XCTAssertNil(ContextSizes.parse(wrong), wrong) }

        let million = profile(max: 1_048_576)
        XCTAssertEqual(ContextSizes.custom("1m", name: "Example", profile: million), .size(1_048_576))
        XCTAssertEqual(ContextSizes.custom("48k", name: "Example", profile: million), .size(49152))
        XCTAssertEqual(ContextSizes.custom("200000", name: "Example", profile: million), .size(200_000))
        XCTAssertEqual(ContextSizes.custom("2m", name: "Example", profile: million), .tooBig("Example holds up to 1M."))
        XCTAssertEqual(ContextSizes.custom("1200000", name: "Example", profile: million).problem, "Example holds up to 1M.")
        XCTAssertEqual(ContextSizes.custom("1000000", name: "Example", profile: million), .size(1_048_576), "a typed size whose label matches the declared size means it")
        XCTAssertEqual(ContextSizes.custom("256k", name: "Qwen", profile: profile(max: 131072)), .tooBig("Qwen holds up to 128K."))
        // Typed the way the model's own maximum is labelled, it is that maximum.
        XCTAssertEqual(ContextSizes.custom("1m", name: "Example", profile: profile(max: 1_000_000)), .size(1_000_000))
        XCTAssertEqual(ContextSizes.custom("128k", name: "Example", profile: profile(max: 128_000)), .size(128_000))
        XCTAssertEqual(ContextSizes.custom("lots", name: "Example", profile: million), .unreadable(ContextSizes.howToType))
        XCTAssertEqual(ContextSizes.custom("1k", name: "Example", profile: million), .unreadable("The smallest size is 2K."))
        // A model that declares nothing still takes more than its 32K of sizes.
        XCTAssertEqual(ContextSizes.custom("64k", name: "Example", profile: profile(max: 4096, declared: false)), .size(65536))
    }

    // MARK: the coding floor

    func testTheCodingFloorIsMeasuredFromMasonsInstructionsAndTools() {
        XCTAssertEqual(ContextSizes.codingFloor(instructionTokens: 3000), 16384, "12,000 rounds up to the next size")
        XCTAssertEqual(ContextSizes.codingFloor(instructionTokens: 4096), 16384)
        XCTAssertEqual(ContextSizes.codingFloor(instructionTokens: 4097), 32768)
        XCTAssertEqual(ContextSizes.codingFloor(instructionTokens: 10_000), 65536)
        XCTAssertEqual(ContextSizes.codingFloor(instructionTokens: 300_000), 2_097_152, "it grows with the instructions, without a ceiling")
        XCTAssertEqual(ContextSizes.codingFloor(instructionTokens: 100), ContextSizes.smallest)

        // The real measurement: the system message and the tool definitions a code session is sent.
        let text = Agent.codeSessionInstructions()
        XCTAssertTrue(text.contains("You are Mason Agent"))
        for tool in ["read_file", "edit_file", "run_command", "enable_tools"] { XCTAssertTrue(text.contains("\"\(tool)\""), tool) }
        XCTAssertEqual(ContextSizes.instructionTokens, text.count / 4)
        let floor = ContextSizes.codingFloor()
        XCTAssertGreaterThanOrEqual(floor, ContextSizes.instructionTokens * 4)
        XCTAssertTrue(floor == ContextSizes.smallest || floor / 2 < ContextSizes.instructionTokens * 4, "the next size up, not more")
        XCTAssertEqual(ContextStart.floor, floor, "a start that runs out of memory steps down to it")
    }

    func testTheRecordMovesTheCodingFloor() {
        var record = ModelRecord(name: "m")
        var finished = ModelRecord.Context(); finished.runs = 3
        var mostlyOut = ModelRecord.Context(); mostlyOut.runs = 4; mostlyOut.ranOutOfRoom = 3
        var half = ModelRecord.Context(); half.runs = 2; half.ranOutOfRoom = 1
        record.contexts = ["8192": finished, "16384": mostlyOut, "32768": half]
        XCTAssertFalse(ContextSizes.enoughForCoding(8192, record: nil, floor: 16384))
        XCTAssertTrue(ContextSizes.enoughForCoding(16384, record: nil, floor: 16384))
        XCTAssertTrue(ContextSizes.enoughForCoding(8192, record: record, floor: 16384), "coding runs finished there without running out of room")
        XCTAssertFalse(ContextSizes.enoughForCoding(16384, record: record, floor: 16384), "they mostly ran out of room")
        XCTAssertTrue(ContextSizes.enoughForCoding(32768, record: record, floor: 16384))
        XCTAssertFalse(ContextSizes.enoughForCoding(4096, record: record, floor: 16384))

        let sizes = ContextSizes.ladder(upTo: 131072)
        XCTAssertEqual(ContextSizes.codingFloor(sizes, record: nil, floor: 16384), 16384)
        XCTAssertEqual(ContextSizes.codingFloor(sizes, record: record, floor: 16384), 8192)
        record.contexts["8192"] = nil
        XCTAssertEqual(ContextSizes.codingFloor(sizes, record: record, floor: 16384), 32768, "16K mostly ran out, so the floor is the next size")
        XCTAssertEqual(ContextSizes.codingFloor([2048, 4096], record: nil, floor: 16384), 16384, "a model that holds less still needs the measured floor")
    }

    // MARK: best fit

    func testBestFitIsTheLargestSizeEnoughForCodingThatFits() {
        let sizes = ContextSizes.ladder(upTo: 1_048_576)
        func best(fits: Int, floor: Int = 16384, _ list: [Int]? = nil) -> ContextSizes.Best {
            ContextSizes.bestFit(list ?? sizes, floor: floor, fits: { $0 <= fits }, enough: { $0 >= floor })
        }
        XCTAssertEqual(best(fits: 65536), ContextSizes.Best(tokens: 65536, fits: true, enough: true))
        XCTAssertEqual(best(fits: 1_048_576).tokens, 1_048_576, "no ceiling of its own")
        XCTAssertEqual(best(fits: 8192), ContextSizes.Best(tokens: 8192, fits: true, enough: false), "with none enough for coding, the largest that fits")
        XCTAssertEqual(best(fits: 0), ContextSizes.Best(tokens: 16384, fits: false, enough: true), "with none of those either, the coding floor")
        XCTAssertEqual(best(fits: 0, [2048, 4096, 8192]), ContextSizes.Best(tokens: 8192, fits: false, enough: false), "or the most the model holds")
    }

    func testOneThatIsEnoughForCodingAndJustFitsComesBeforeASmallerOneWithRoomToSpare() {
        func best(_ sizes: [Int], fits: Int, tight: Set<Int>) -> ContextSizes.Best {
            ContextSizes.bestFit(sizes, floor: 16384, fits: { $0 <= fits }, enough: { $0 >= 16384 }, tight: tight.contains)
        }
        let sizes = ContextSizes.ladder(upTo: 131072)
        XCTAssertEqual(best(sizes, fits: 8192, tight: [16384]), ContextSizes.Best(tokens: 16384, fits: false, enough: true, tight: true))
        XCTAssertEqual(best(sizes, fits: 8192, tight: [16384, 32768]), ContextSizes.Best(tokens: 16384, fits: false, enough: true, largest: false, tight: true), "the smaller of the two")
        XCTAssertEqual(best(sizes, fits: 16384, tight: [32768]), ContextSizes.Best(tokens: 16384, fits: true, enough: true), "before nothing else")
        XCTAssertEqual(best([2048, 4096], fits: 2048, tight: [4096]), ContextSizes.Best(tokens: 2048, fits: true, enough: false))

        // The coding floor just fits and half of it fits with room to spare.
        let floor = ContextSizes.codingFloor(), name = ModelMemory.label(floor), model = profile(max: 4 * floor, kv: 4 * gib / Double(floor))
        var free = 24.0
        while ModelMemory.assess(model, memory: memory(free: free, total: 24), context: floor).state == .likelyFits { free -= 0.05 }
        let snug = memory(free: free, total: 24)
        XCTAssertEqual(ContextSizes.ladder(model).suffix(4).map { ModelMemory.assess(model, memory: snug, context: $0).state }, [.likelyFits, .tight, .tooLarge, .tooLarge])
        XCTAssertEqual(ContextSizes.bestFit(model, memory: snug, record: nil), ContextSizes.Best(tokens: floor, fits: false, enough: true, tight: true))
        XCTAssertEqual(ContextSizes.bestFit(model, memory: memory(free: free - 1, total: 24), record: nil).tokens, floor, "with less room too, as before")
        XCTAssertEqual(ContextAdvice.suggest(ContextSizes.ladder(model), profile: model, memory: snug, record: nil), floor)
        let advice = ContextAdvice.recommend(model, memory: snug, record: nil)
        XCTAssertEqual(advice.context, floor); XCTAssertTrue(advice.gpu)
        XCTAssertTrue(advice.text.hasPrefix("Best fit: \(name) · ") && advice.text.hasSuffix("just fits"), advice.text)
        // Every list says the same.
        XCTAssertEqual(ContextFit.of(model, memory: snug).text, "Just fits at \(name)")
        XCTAssertEqual(ModelMemory.summary(model, memory: snug, role: .coding).note, "just fits at \(name)")
        let found = Discover.placed(HubBuild(file: "m-Q4_K_M.gguf", bytes: Int64(8 * gib), sha256: ""), bytes: Int64(8 * gib), model, memory: snug)
        XCTAssertEqual(found.room, floor); XCTAssertTrue(found.tight)
        // And the card, right now or with nothing else open.
        let gb = 1_073_741_824.0
        func held(_ others: Double) -> CardMemory { CardMemory(ceiling: Int64(24 * gb), physical: Int64(32 * gb), others: Int64(others * gb), loaded: []) }
        var card = ModelCard(name: "m", path: "/m/m.gguf", setup: CardSetup(context: floor), running: nil, inUse: nil, memory: held(24 - free), profile: model, record: nil)
        XCTAssertEqual(card.sizeView.label, "Best fit for this Mac"); XCTAssertTrue(card.sizeView.isBest); XCTAssertNil(card.sizeView.question)
        card.memory = held(20); card.open = held(24 - free)
        XCTAssertEqual(card.sizeView.alone, "\(name) context", "it fits then, if only just")
        // Once it failed to start there it is the largest that fits again.
        var record = ModelRecord(name: "m"), failed = ModelRecord.Context()
        failed.startFailures = 1; failed.lastStartError = "Not enough GPU memory"; record.contexts[String(floor)] = failed
        XCTAssertEqual(ContextSizes.bestFit(model, memory: snug, record: record).tokens, floor / 2)
    }

    func testBestFitGoesPast128KWhenMemoryAllows() {
        // 16 KiB of context a token: 1M is 16 GiB on top of 8.5.
        let million = profile(max: 1_048_576)
        XCTAssertEqual(ContextSizes.bestFit(million, memory: memory(free: 64, total: 96), record: nil), ContextSizes.Best(tokens: 1_048_576, fits: true, enough: true))
        XCTAssertEqual(ContextSizes.bestFit(million, memory: memory(free: 24, total: 32), record: nil).tokens, 524_288)
        XCTAssertEqual(ContextSizes.bestFit(profile(max: 4_194_304), memory: memory(free: 200, total: 256), record: nil).tokens, 4_194_304)
        XCTAssertEqual(ContextSizes.bestFit(profile(max: 200_000), memory: memory(free: 64, total: 96), record: nil).tokens, 200_000, "the declared size, whatever it is")
        // What the model loads with when nothing is chosen, in the app and in the command line.
        let advice = ContextAdvice.recommend(million, memory: memory(free: 64, total: 96), record: nil)
        XCTAssertEqual(advice.context, 1_048_576); XCTAssertTrue(advice.gpu)
        XCTAssertTrue(advice.text.hasPrefix("Best fit: 1M · "), advice.text)
        XCTAssertEqual(ModelMemory.recommend(million, memory: memory(free: 64, total: 96)).context, 1_048_576)
        // Nothing fits: the coding floor, and the words say so.
        let none = ContextAdvice.recommend(million, memory: memory(free: 4, total: 8), record: nil)
        XCTAssertEqual(none.context, ContextSizes.codingFloor()); XCTAssertFalse(none.gpu)
        XCTAssertEqual(none.text, "No size fits this Mac's memory now. \(ModelMemory.label(ContextSizes.codingFloor())) is the least for coding sessions.")
        // The lists say the same: the context that fits is not cut at 128K.
        XCTAssertEqual(ContextFit.of(million, memory: memory(free: 64, total: 96)).text, "Up to 1M")
        XCTAssertEqual(FitRows.rows(million, memory: memory(free: 64, total: 96)).map(\.size), ["128k", "256k", "512k", "1M"])
    }

    func testAModelWithNoEstimateIsJudgedFromItsWeightsNotOfferedAMillionUnseen() {
        let unknown = ModelMemory.unknown(ModelMemory.unsupportedArchitecture, weights: 9 * gib, maxContext: 1_048_576, declared: true, architecture: "new")
        let best = ContextSizes.bestFit(unknown, memory: memory(free: 24, total: 32), record: nil)
        XCTAssertEqual(best, ContextSizes.Best(tokens: 131072, fits: true, enough: true))
        XCTAssertEqual(ContextSizes.bestFit(unknown, memory: memory(free: 400, total: 512), record: nil).tokens, 1_048_576)
    }

    func testFitNeverGoesBackwards() {
        // 128 KiB a token: 32K is 12.5 GiB at least and 14.3 with allowances. With 14 GiB free its estimate alone says
        // it just fits, and 64K (16.5 GiB) is too big by its estimate.
        let model = profile(max: 131072, kv: 131072), tight = memory(free: 14, total: 32)
        XCTAssertFalse(ContextAdvice.fitsAlone(32768, profile: model, memory: tight, record: nil))
        XCTAssertFalse(ContextAdvice.fits(32768, profile: model, memory: tight, record: nil))
        // A start at 32K is on record: it fits, and so does every smaller size.
        var record = ModelRecord(name: "m")
        var started = ModelRecord.Context(); started.starts = 1
        record.contexts["32768"] = started
        var failed = ModelRecord.Context(); failed.startFailures = 1
        record.contexts["4096"] = failed
        let sizes = ContextSizes.ladder(model)
        XCTAssertEqual(sizes.map { ContextAdvice.fits($0, profile: model, memory: tight, record: record) }, [true, true, true, true, true, false, false])
        XCTAssertFalse(ContextAdvice.fitsAlone(4096, profile: model, memory: tight, record: record), "by itself the smaller size would not read as fitting")
        // A custom size on record counts for the sizes below it too.
        var custom = ModelRecord(name: "m"); custom.contexts["40000"] = started
        XCTAssertTrue(ContextAdvice.fits(32768, profile: model, memory: tight, record: custom))
        // For any record and memory, once a size fits every smaller one does.
        for free in [9.0, 11, 14, 18, 30] {
            let flags = sizes.map { ContextAdvice.fits($0, profile: model, memory: memory(free: free, total: 32), record: record) }
            XCTAssertEqual(flags, flags.sorted { $0 && !$1 }, "free \(free)")
        }
        // The card says the same in its chips and in All sizes, and the command line in its notes.
        let gb: Int64 = 1_073_741_824
        let card = ModelCard(name: "m", path: "/m/m.gguf", setup: CardSetup(context: 16384), running: nil, inUse: nil,
                             memory: CardMemory(ceiling: 14 * gb, physical: 32 * gb, others: 0, loaded: []), profile: model, record: record)
        let lines = card.sizeView.all.map(\.line)
        XCTAssertEqual(card.best.tokens, 32768)
        XCTAssertFalse(lines.prefix(5).contains("Just fits"), "\(lines)")
        XCTAssertFalse(lines.prefix(5).contains { $0.hasSuffix("too big") }, "\(lines)")
        XCTAssertEqual(lines[4], "Best fit")
        XCTAssertTrue(ContextAdvice.note(16384, profile: model, memory: tight, record: record).hasSuffix("likely fits"))
        var bare = card; bare.record = nil
        XCTAssertEqual(bare.sizeView.all.first { $0.tokens == 32768 }?.line, "Just fits", "without the record its estimate alone says so")
    }

    func testJustFitsLoadsWithNoQuestionAndIsNotBestFitWhereASmallerOneIsEnough() {
        // As above: with 14 GiB free 32K just fits by its estimate, and 16K (10.5–12.3 GiB) fits.
        let model = profile(max: 131072, kv: 131072), tight = memory(free: 14, total: 32)
        XCTAssertEqual(ModelMemory.assess(model, memory: tight, context: 32768).state, .tight)
        XCTAssertEqual(ContextSizes.bestFit(model, memory: tight, record: nil).tokens, 16384, "a size that just fits isn't the best fit where a smaller one is enough for coding")
        XCTAssertEqual(ContextAdvice.recommend(model, memory: tight, record: nil).context, 16384)
        let gb: Int64 = 1_073_741_824
        var card = ModelCard(name: "m", path: "/m/m.gguf", setup: CardSetup(context: 32768), running: nil, inUse: nil,
                             memory: CardMemory(ceiling: 14 * gb, physical: 32 * gb, others: 0, loaded: []), profile: model, record: nil)
        XCTAssertNil(card.sizeView.question, "it loads with no question")
        XCTAssertEqual(card.choosing(32768), CardSetup(context: 32768), "all on the graphics, not packed")
        XCTAssertEqual(card.sizeView.all.first { $0.tokens == 32768 }?.line, "Just fits")
        card.setup = CardSetup(context: 65536)
        XCTAssertNotNil(card.sizeView.question, "a size that is too big asks")
        // The command line words a size through the same judge: below a recorded start it does not read "Just fits".
        XCTAssertEqual(ContextAdvice.assess(32768, profile: model, memory: tight, record: nil).state, .tight)
        var record = ModelRecord(name: "m")
        var started = ModelRecord.Context(); started.starts = 1
        record.contexts["40000"] = started
        XCTAssertEqual(ModelMemory.assess(model, memory: tight, context: 40000).state, .tight)
        XCTAssertEqual(ContextAdvice.assess(40000, profile: model, memory: tight, record: record).state, .likelyFits)
        XCTAssertEqual(ContextAdvice.assess(32768, profile: model, memory: tight, record: record).state, .likelyFits)
        XCTAssertEqual(ContextAdvice.assess(65536, profile: model, memory: tight, record: record).state, .tooLarge)
    }

    func testWithNoMemoryReadingNothingIsSaidToFitAndBestFitIsTheCodingFloor() {
        let floor = ContextSizes.codingFloor()
        let unknown = ModelMemory.unknown(ModelMemory.unsupportedArchitecture, weights: 9 * gib, maxContext: 1_048_576, declared: true, architecture: "new")
        var record = ModelRecord(name: "m")
        var started = ModelRecord.Context(); started.starts = 1
        record.contexts["65536"] = started
        let unusable = MemoryReading(freeBytes: 0, totalBytes: 0, label: "")
        for reading in [nil, unusable] as [MemoryReading?] {
            for kept in [nil, record] as [ModelRecord?] {
                XCTAssertFalse(ContextSizes.ladder(unknown).contains { ContextAdvice.fits($0, profile: unknown, memory: reading, record: kept) })
                XCTAssertEqual(ContextSizes.bestFit(unknown, memory: reading, record: kept), ContextSizes.Best(tokens: floor, fits: false, enough: true))
            }
            // A model Mason can estimate says the same, with a record of a start or without.
            let known = profile(max: 131072)
            for kept in [nil, record] as [ModelRecord?] {
                XCTAssertFalse(ContextSizes.ladder(known).contains { ContextAdvice.fits($0, profile: known, memory: reading, record: kept) })
                XCTAssertEqual(ContextSizes.bestFit(known, memory: reading, record: kept), ContextSizes.Best(tokens: floor, fits: false, enough: true))
            }
        }
        // With a reading, the record counts again: the size that started fits.
        XCTAssertTrue(ContextAdvice.fits(65536, profile: unknown, memory: memory(free: 10, total: 16), record: record))
    }

    func testListsAgreeOnTheLargestSizeThatFitsWithReserve() {
        // 14 GiB free: 16K fits with reserve, 32K just fits, 64K is too big.
        let model = profile(max: 131072, kv: 131072)
        XCTAssertEqual(ContextFit.of(model, memory: memory(free: 14, total: 32)).text, "Up to 16K")
        XCTAssertEqual(ModelMemory.summary(model, memory: memory(free: 14, total: 32), role: .coding).note, "up to 16K")
        // 9.2 GiB free: nothing fits with reserve; 2K (8.75 GiB) and 4K (9 GiB) just fit.
        let little = memory(free: 9.2, total: 32)
        XCTAssertEqual(ModelMemory.assess(model, memory: little, context: 2048).state, .tight)
        XCTAssertEqual(ContextFit.of(model, memory: little).text, "Just fits at 4K")
        XCTAssertEqual(ModelMemory.summary(model, memory: little, role: .coding).note, "just fits at 4K")
    }

    func testASizeNoPackingFitsReadsTooBigForThisMacInChipsAndAllSizes() {
        let gb: Int64 = 1_073_741_824
        let card = ModelCard(name: "m", path: "/m/m.gguf", setup: CardSetup(context: 1_048_576), running: nil, inUse: nil,
                             memory: CardMemory(ceiling: 14 * gb, physical: 32 * gb, others: 0, loaded: []), profile: profile(max: 1_048_576, kv: 131072), record: nil)
        let view = card.sizeView
        let big = view.all.filter { $0.line == ModelCard.tooBigChip }, amount = view.all.filter { $0.line.hasSuffix("GB too big") }
        XCTAssertFalse(big.isEmpty); XCTAssertFalse(amount.isEmpty, "\(view.all.map(\.line))")
        XCTAssertTrue(big.allSatisfy { card.pack(for: $0.tokens) == nil }, "nothing makes it fit")
        XCTAssertTrue(amount.allSatisfy { card.pack(for: $0.tokens) != nil }, "packing makes it fit: the amount, as the question says it")
        XCTAssertTrue(view.chips.contains { $0.line == ModelCard.tooBigChip || $0.line == "Most this model holds" })
        XCTAssertNil(view.question, "1M is too big however it is packed: no question")
        XCTAssertEqual(view.lines.map(\.text).filter { $0.hasPrefix("Too big") }, [], "the size in view says what it needs instead")
        XCTAssertEqual(view.label, "Too big for this Mac"); XCTAssertEqual(view.headline, "Needs 136.5 GB")
    }

    // MARK: the chips

    func testTheFourChips() {
        let usual = ContextSizes.ladder(upTo: 131072), million = ContextSizes.ladder(upTo: 1_048_576)
        XCTAssertEqual(ContextSizes.chips(usual, best: 65536), [16384, 32768, 65536, 131072], "the size above is also the most it holds, so the next below fills in")
        XCTAssertEqual(ContextSizes.chips(million, best: 65536), [32768, 65536, 131072, 1_048_576], "the best fit, below it, above it, the most it holds")
        XCTAssertEqual(ContextSizes.chips(million, best: 1_048_576), [131072, 262144, 524288, 1_048_576], "duplicates drop out and the nearest sizes fill in")
        XCTAssertEqual(ContextSizes.chips(million, best: 2048), [2048, 4096, 8192, 1_048_576])
        XCTAssertEqual(ContextSizes.chips(million, best: 524288), [131072, 262144, 524288, 1_048_576])
        XCTAssertEqual(ContextSizes.chips([2048, 4096], best: 4096), [2048, 4096], "a model with few sizes has fewer chips")
        XCTAssertEqual(ContextSizes.chips([1500], best: 1500), [1500])
        for best in million { XCTAssertEqual(Set(ContextSizes.chips(million, best: best)).count, 4) }
        // A size chosen from All sizes or Custom size takes the place of the neighbour nearest to it.
        XCTAssertEqual(ContextSizes.chips(million, best: 65536, chosen: 49152), [49152, 65536, 131072, 1_048_576])
        XCTAssertEqual(ContextSizes.chips(million, best: 65536, chosen: 524288), [32768, 65536, 524288, 1_048_576])
        XCTAssertEqual(ContextSizes.chips(million, best: 65536, chosen: 4096), [4096, 65536, 131072, 1_048_576])
        XCTAssertEqual(ContextSizes.chips(million, best: 65536, chosen: 131072), [32768, 65536, 131072, 1_048_576], "one already on a chip changes nothing")
        XCTAssertEqual(ContextSizes.chips(million, best: 65536, chosen: 1_048_576), [32768, 65536, 131072, 1_048_576])
        XCTAssertEqual(ContextSizes.chips([2048, 4096], best: 4096, chosen: 3000), [2048, 3000, 4096], "with room to spare it is added")
    }

    func testTheCardOfAModelThatHoldsAMillion() {
        let gb: Int64 = 1_073_741_824
        let card = ModelCard(name: "Example-1M", path: "/m/e.gguf", setup: CardSetup(context: 65536), running: nil, inUse: nil,
                             memory: CardMemory(ceiling: 24 * gb, physical: 32 * gb, others: 0, loaded: []), profile: profile(max: 1_048_576, kv: 131072))
        // 128 KiB a token: 64K is 8 GiB of context, 16.5 in all, which fits in 24; 128K does not.
        let view = card.sizeView
        XCTAssertEqual(view.label, "Best fit for this Mac")
        XCTAssertEqual(view.chips.map(\.label), ["32K", "64K", "128K", "1M"])
        XCTAssertEqual(view.chips.map(\.line), ["Fits", "Best fit", "512 MB too big", "Too big for this Mac"])
        XCTAssertEqual(view.chips.last?.tone, .bad)
        XCTAssertEqual(view.allTitle, "All 10 context sizes"); XCTAssertTrue(view.hasMore)
        XCTAssertEqual(view.all.last?.memory, "136.5 GB")
        XCTAssertEqual(card.custom("2m").problem, "Example-1M holds up to 1M.")
        var whole = card
        whole.setup = card.choosing(1_048_576)
        XCTAssertEqual(whole.sizeView.headline, "Needs 136.5 GB")
        XCTAssertEqual(whole.sizeView.label, "Too big for this Mac")
        XCTAssertEqual(whole.buttons.first?.title, "Load anyway")
        XCTAssertNil(whole.sizeView.question, "packing does not make a million fit here")
        XCTAssertEqual(whole.sizeView.lines[1].text, "It is likely to fail or stop responding if you load it")
    }
}
