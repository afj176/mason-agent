import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// docs/design/model-pages.md: choosing a build, what couldn't be read, fits worked out before the download and what fits
/// with nothing else open.
final class ModelPagesTests: XCTestCase {
    let gb: Int64 = 1 << 30, mb: Int64 = 1 << 20
    var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-pages-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    func home(_ name: String) throws -> URL {
        let home = folder.appendingPathComponent(name)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        return home
    }
    func build(_ quant: String, _ gib: Double) -> HubBuild {
        HubBuild(file: "Nova-30B-\(quant).gguf", bytes: Int64(gib * ModelMemory.gib), sha256: String(repeating: "a", count: 64))
    }
    func repository(_ id: String, _ builds: [HubBuild]) -> HubRepository {
        HubRepository(id: id, revision: String(repeating: "0", count: 40), license: "", gated: false, builds: builds)
    }
    func nova(_ builds: [HubBuild]) -> DiscoverModel {
        var m = DiscoverModel("n/Nova-30B")
        m.context = 262_144
        m.build = repository("u/Nova-30B-GGUF", builds)
        return m
    }
    /// So much free for a model on a Mac with 32 GB, of which models may use 24.
    func reading(_ free: Double) -> MemoryReading {
        MemoryReading(freeBytes: free * ModelMemory.gib, totalBytes: 32 * ModelMemory.gib, label: MemoryReading.shared, ceilingBytes: 24 * ModelMemory.gib)
    }

    // MARK: the shared examples

    func rules() throws -> [String: Any] {
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<4 { root.deleteLastPathComponent() }
        let file = root.appendingPathComponent("shared/discover/rules.json")
        return try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
    }

    /// The ladders with a build that is best alone are run with the others, in DiscoverTests.
    func testTheSharedExamplesOfTheRows() throws {
        let rules = try self.rules(), cases = try XCTUnwrap(rules["rows"] as? [[String: Any]])
        XCTAssertFalse(cases.isEmpty)
        for c in cases {
            let builds = (c["builds"] as! [[Any]]).map { build($0[0] as! String, ($0[1] as! NSNumber).doubleValue) }
            let named = c["best"] as! String, also = Set(c["also"] as! [String])
            let best = try XCTUnwrap(builds.first { $0.quant == named })
            let rows = Discover.rows(builds, best: best, fits: c["fits"] as! Bool, all: c["all"] as! Bool) { also.contains($0.quant) }
            XCTAssertEqual(rows.map { [$0.build.quant, $0.label] }, c["is"] as! [[String]], c["about"] as! String)
        }
    }

    func testTheSharedExamplesOfWhatFits() throws {
        let rules = try self.rules()
        let least = try XCTUnwrap(rules["leastUsed"] as? [[String: Any]])
        for c in least {
            var known = (c["least"] as? NSNumber)?.doubleValue, before: Double?
            for value in c["values"] as! [NSNumber] {
                known = LeastUsed.next(known, before: before, now: value.doubleValue)
                before = value.doubleValue
            }
            XCTAssertEqual(known, (c["is"] as? NSNumber)?.doubleValue, c["about"] as! String)
        }
        for c in try XCTUnwrap(rules["fittingLines"] as? [[Any]]) {
            let now = (c[0] as! NSNumber).intValue, alone = (c[1] as! NSNumber).intValue, all = (c[2] as! NSNumber).intValue
            func fits(_ count: Int) -> [DiscoverFit] { (0..<all).map { DiscoverFit($0 < count ? .graphics : .tooBig) } }
            XCTAssertEqual(Discover.fittingLine(fits(now), fits(alone)), c[3] as! String)
        }
        for c in try XCTUnwrap(rules["howKnown"] as? [[String]]) {
            var profile = ModelMemoryProfile(weightBytes: 1, kvBytesPerToken: 1, workspaceBytes: 1, maxContext: 1)
            if c[0] == "engine" { profile.needs = ["f16": [4096: 1]] }
            let known = c[0] == "engine" || c[0] == "header" ? profile : nil
            XCTAssertEqual(Discover.howKnown("Unsloth", known, reading: c[0] == "reading"), c[1])
        }
        for c in try XCTUnwrap(rules["when"] as? [[Any]]) { XCTAssertEqual(ModelCard.when(c[0] as! String, alone: c[1] as! Bool), c[2] as! String) }
        XCTAssertEqual(ModelCard.when("Best fit for this Mac", alone: false), "Best fit right now", "the Mac's own words follow it too")
    }

    func testTheSharedExamplesOfTheListAndTheBuildsHere() throws {
        let rules = try self.rules(), list = try XCTUnwrap(rules["onTheList"] as? [String: Any])
        let day = (list["ids"] as! [String]).map { DiscoverModel($0) }
        for c in list["cases"] as! [[Any]] {
            XCTAssertEqual(Discover.onTheList(day, Discover.parse(c[0] as! String)).map(\.id), c[1] as! [String], "on the list for '\(c[0])'")
        }
        for c in try XCTUnwrap(rules["buildsHere"] as? [[Any]]) {
            XCTAssertEqual(ModelCard.buildsHere((c[0] as! NSNumber).intValue, (c[1] as? NSNumber)?.intValue), c[2] as! String)
        }
    }

    // MARK: a build and how it fits

    func testARowSaysHowItRunsInAWordOrTwo() {
        let a = build("Q4_K_M", 15), fits = DiscoverFit(.graphics, build: a, room: 131_072, needGiB: 18), big = DiscoverFit(.tooBig, build: a, needGiB: 90)
        XCTAssertEqual(fits.word.text, "128K context"); XCTAssertEqual(big.word.text, "Too big")
        var here = big, coming = fits, same = fits, less = fits, other = fits
        here.here = DiscoverFit.onThisComputer; coming.checking = true
        XCTAssertEqual(here.word.text, "Too big", "that it is here is said beside it"); XCTAssertEqual(coming.word.text, "Checking…")
        // Another answer is another build, another context, or that it fits.
        same.needGiB = 19; less.room = 65536; other.build = build("Q5_K_M", 18)
        XCTAssertFalse(fits.differs(same)); XCTAssertTrue(fits.differs(less)); XCTAssertTrue(fits.differs(big)); XCTAssertTrue(fits.differs(other))
        XCTAssertNil(DiscoverHere.other(coming, big), "nothing is said while it is worked out"); XCTAssertEqual(DiscoverHere.other(fits, big), big)
    }

    func testBuildsThatCouldNotBeReadAreNotBuildsThatDoNotExist() {
        var none = DiscoverModel("n/Nova-30B")
        XCTAssertEqual(Discover.fit(none, memory: reading(24)).place, .noBuild)
        none.unread = true; none.missed = true
        let fit = Discover.fit(none, memory: reading(24)), block = DiscoverFitBlock(none, fit: fit, best: fit, card: nil)
        XCTAssertEqual(fit.place, .unread); XCTAssertEqual(fit.text, "Couldn’t read its builds")
        XCTAssertEqual(block.headline, DiscoverWords.notKnown); XCTAssertEqual(block.note, DiscoverWords.notKnownNote)

        // A file that is here is judged and listed also while nothing on Hugging Face could be read, and each once.
        let a = build("Q4_K_M", 15), file = LocalModel(name: "Nova-30B-Q4_K_M", path: "/m/Nova-30B-Q4_K_M.gguf", bytes: a.bytes, source: "")
        XCTAssertEqual(Discover.withFiles(none, [file]).build?.builds.map(\.file), ["Nova-30B-Q4_K_M.gguf"])
        XCTAssertEqual(DiscoverHere(memory: reading(24), files: [file]).hit(none).fit.here, "On this computer")
        XCTAssertEqual(Discover.withFiles(nova([a, build("Q8_0", 28)]), [file]).build?.builds.count, 2)
        XCTAssertNil(Discover.withFiles(DiscoverModel("n/Nova-30B"), []).build)

        // An older file of a build that has been replaced since, here in parts: it stands for the newer one, in its place.
        func gib(_ size: Double) -> Int64 { Int64(size * ModelMemory.gib) }
        let name = "Nova-30B-UD-IQ1_S-00001-of-00002"
        let older = LocalModel(name: name, path: "/m/UD-IQ1_S/\(name).gguf", bytes: gib(20), source: "")
        let newer = HubBuild(file: "UD-IQ1_S/\(name).gguf", bytes: gib(21), sha256: "a", parts: [HubBuild(file: "UD-IQ1_S/\(name).gguf", bytes: gib(10), sha256: "a"),
                                                                                                 HubBuild(file: "UD-IQ1_S/Nova-30B-UD-IQ1_S-00002-of-00002.gguf", bytes: gib(11), sha256: "b")])
        let stands = Discover.runnable(Discover.withFiles(nova([build("Q8_0", 28), newer, build("Q2_K", 20.5)]), [older]).build)
        XCTAssertEqual(stands.map(Discover.buildName), ["IQ1_S", "Q2_K", "Q8_0"]); XCTAssertEqual(stands.first?.bytes, older.bytes)
        let alike = nova([HubBuild(file: "a/model.gguf", bytes: gib(15), sha256: "a"), HubBuild(file: "b/model.gguf", bytes: gib(28), sha256: "b")])
        XCTAssertEqual(Discover.withFiles(alike, [LocalModel(name: "model", path: "/m/model.gguf", bytes: gib(20), source: "")]).build?.builds.count, 3, "of several builds with one file name none is replaced")
    }

    func testAListWithSomethingMissingIsReadAgainSooner() {
        let now = Date(), hour = 3600.0
        var day = DiscoverDay(at: now, models: [])
        XCTAssertFalse(day.old(now.addingTimeInterval(23 * hour))); XCTAssertTrue(day.old(now.addingTimeInterval(25 * hour)))
        day.loose = true
        XCTAssertTrue(day.old(now.addingTimeInterval(2 * hour))); XCTAssertFalse(day.old(now.addingTimeInterval(50 * 60)))
        day = DiscoverDay(at: now, models: [], facts: 0)
        XCTAssertTrue(day.old(now), "one from an earlier Mason at once")
    }

    func testAListFromAnEarlierMasonCanStillBeShown() throws {
        let old = #"{"at":"2026-12-22T12:00:00Z","models":[],"makers":{},"codingKey":"","codingName":""}"#
        try old.write(to: folder.appendingPathComponent(DiscoverReader.cacheFile), atomically: true, encoding: .utf8)
        let day = try XCTUnwrap(DiscoverReader(home: folder, web: { _, _ in throw MasonError("") }, engine: { nil }).saved())
        XCTAssertEqual(day.facts, 0); XCTAssertFalse(day.loose); XCTAssertTrue(day.old(day.at))
    }

    func testTheRowsHaveAColumnForNothingElseOpen() {
        let m = nova([build("Q4_K_M", 14.6), build("Q8_0", 26)])
        var here = DiscoverHere(memory: reading(12))
        func rows(all: Bool = false) -> DiscoverBuilds {
            DiscoverBuilds(m, chosen: m.build!.builds[0], all: all, open: here.open != nil) { build, alone in
                build.map { here.hit(m, build: $0, alone: alone).fit } ?? here.hit(m, best: true, alone: alone).fit
            }
        }
        XCTAssertNil(here.other(m, best: true)); XCTAssertFalse(rows().two)
        here.open = reading(24)
        let now = here.hit(m, best: true).fit, open = here.hit(m, best: true, alone: true).fit
        XCTAssertEqual(now.place, .tooBig); XCTAssertEqual(open.place, .graphics)
        XCTAssertEqual(here.other(m, best: true), open); XCTAssertEqual(here.other(m, best: true, alone: true), now)
        let list = rows()
        XCTAssertTrue(list.two); XCTAssertEqual(list.rows.map(\.name), ["Q4_K_M", "Q8_0"]); XCTAssertEqual(list.rows.map(\.chosen), [true, false])
        XCTAssertEqual(list.rows[0].fit.word.text, "Too big"); XCTAssertEqual(list.rows[0].open?.word.text, open.word.text)
        XCTAssertTrue(list.rows[0].spoken.contains("With nothing else open: " + open.word.text), list.rows[0].spoken)
        // What fits says which room it is about, and what the other one would give.
        let shown = DiscoverFitBlock(m, fit: open, best: open, card: nil, other: now, alone: true)
        XCTAssertEqual(shown.label, "Best fit with nothing else open"); XCTAssertEqual(shown.other, "Too big")
        XCTAssertEqual(DiscoverFitBlock(m, fit: now, best: now, card: nil, other: open).other, open.word.text)
        // The builds that are read first are those either room would show.
        XCTAssertEqual(here.toRead(m).map(\.quant), ["Q4_K_M"]); XCTAssertEqual(here.toRead(m, every: true).count, 2)
    }

    func testWhatIsStillWorkedOutSaysNothing() {
        let m = nova([build("Q4_K_M", 14.6)])
        var here = DiscoverHere(memory: reading(24))
        here.checking = { _ in true }
        let fit = here.hit(m).fit, block = DiscoverFitBlock(m, fit: fit, best: fit, card: nil)
        XCTAssertEqual(fit.text, "Checking the fit…"); XCTAssertTrue(block.checking); XCTAssertEqual(block.headline, "")
        // While the first list arrives, only what has no header yet.
        here.checking = nil; here.arriving = true
        XCTAssertTrue(here.hit(m).fit.checking)
        here.known = { _, build in ModelMemoryProfile(weightBytes: Double(build.bytes), kvBytesPerToken: 2000, workspaceBytes: ModelMemory.gib, maxContext: 262_144) }
        XCTAssertFalse(here.hit(m).fit.checking)
    }

    // MARK: the card

    func card(_ change: (inout ModelCard) -> Void = { _ in }) -> ModelCard {
        let profile = ModelMemoryProfile(weightBytes: Double(6 * gb), kvBytesPerToken: 2000, workspaceBytes: Double(gb), maxContext: 262_144)
        var card = ModelCard(name: "Nova", path: "/m/Nova-Q6_K.gguf", setup: CardSetup(context: 65536), running: nil, inUse: (name: "Nova", path: "/m/Nova-Q4_K_M.gguf"),
                             memory: CardMemory(ceiling: 24 * gb, physical: 32 * gb, others: 0, loaded: []), profile: profile)
        change(&card)
        return card
    }

    func testAnotherBuildOfTheModelInUseHasASwitchAndAWayBack() {
        let beside = card { $0.build = "Q6_K"; $0.sibling = "Q4_K_M" }
        XCTAssertEqual(beside.stateLine, "Q4_K_M is in use")
        XCTAssertEqual(beside.buttons.map(\.title), ["Switch to Q6_K", "Keep Q4_K_M"]); XCTAssertEqual(beside.buttons.map(\.action), [.switchTo, .keep]); XCTAssertEqual(beside.buttons.map(\.primary), [true, false])
        XCTAssertEqual(beside.siblingNote, "Q4_K_M keeps running until you switch. Mason unloads it first, then loads Q6_K.")
        // One that isn't here yet has its Get in the place of the switch.
        let away = card { $0.build = "Q6_K"; $0.sibling = "Q4_K_M"; $0.repository = "u/Nova-GGUF" }
        XCTAssertEqual(away.buttons.map(\.title), ["Keep Q4_K_M"]); XCTAssertEqual(away.siblingNote, "Q4_K_M keeps running until you switch.")
        // Another model stays another model, and the one in use has no note.
        XCTAssertEqual(card().buttons.map(\.title), ["Load alongside", "Switch to this model"]); XCTAssertNil(card().siblingNote)
        let used = card { $0.build = "Q6_K"; $0.running = $0.setup; $0.inUse = (name: "Nova", path: "/m/Nova-Q6_K.gguf") }
        XCTAssertEqual(used.stateLine, "Ready"); XCTAssertNil(used.siblingNote)
        let loaded = card { $0.build = "Q6_K"; $0.sibling = "Q4_K_M"; $0.running = $0.setup }
        XCTAssertEqual(loaded.stateLine, "Loaded · Q4_K_M is in use")
        // Too big: the way back stays, and the switch doesn't invite.
        XCTAssertEqual(card { $0.build = "Q6_K"; $0.sibling = "Q4_K_M"; $0.profile.weightBytes = Double(90 * 1_073_741_824) }.buttons.map(\.primary), [false, false])
    }

    func testTheCardSaysWhatFitsWithNothingElseOpen() {
        // 6 GB and 1 to work in: other apps hold 14 of the 24.
        func held(_ apps: Int64) -> CardMemory { CardMemory(ceiling: 24 * gb, physical: 32 * gb, others: apps * gb, loaded: []) }
        let kv = 131_072.0
        let plain = card { $0.profile.kvBytesPerToken = kv; $0.memory = held(14) }, tight = card { $0.profile.kvBytesPerToken = kv; $0.memory = held(14); $0.open = held(0) }
        XCTAssertEqual(plain.sizeView.alone, ""); XCTAssertFalse(plain.sizeView.aloneDiffers)
        let view = tight.sizeView
        XCTAssertTrue(view.aloneDiffers); XCTAssertTrue(view.alone.hasSuffix(" context"), view.alone)
        XCTAssertEqual(view.alone, ModelMemory.label(card { $0.profile.kvBytesPerToken = kv; $0.memory = held(0) }.best.tokens) + " context", "the very size the card would call the best")
        XCTAssertTrue(view.all.contains { $0.line == ModelCard.fitsAlone }, view.all.map(\.line).joined(separator: ", "))
        // The same answer needs no words.
        let small = card { $0.profile.maxContext = 4096; $0.setup.context = 4096; $0.memory = held(4); $0.open = held(0) }.sizeView
        XCTAssertEqual(small.alone, ""); XCTAssertFalse(small.aloneDiffers); XCTAssertEqual(small.label, "Best fit for this Mac")
    }

    // MARK: what other apps hold

    func testTheLeastOtherAppsHeldIsLearned() throws {
        let home = try self.home("least"), file = home.appendingPathComponent(LeastUsed.fileName)
        func mac(_ used: Int64) -> MacMemory { MacMemory(physical: 64 * gb, metalLimit: 48 * gb, available: (64 - used) * gb) }
        LeastUsed.learn(mac(12), home: home)
        XCTAssertNil(LeastUsed.read(home: home), "one reading alone is not learned"); XCTAssertFalse(FileManager.default.fileExists(atPath: file.path))
        LeastUsed.learn(mac(13), home: home)
        XCTAssertEqual(LeastUsed.read(home: home), 13 * gb); XCTAssertTrue(FileManager.default.fileExists(atPath: file.path))
        for _ in 0..<2 { LeastUsed.learn(mac(34), home: home) }
        LeastUsed.learn(MacMemory(physical: 64 * gb), home: home)
        XCTAssertEqual(LeastUsed.read(home: home), 13 * gb, "more in use changes nothing, and neither does no reading")
        // The other Mason (the terminal) wrote a lower one, in the shape every platform uses.
        try #"{"Devices":{"another chip":1},"System":5}"#.write(to: file, atomically: true, encoding: .utf8)
        XCTAssertEqual(LeastUsed.read(home: home), 5 * gb)
        try "{ broken".write(to: file, atomically: true, encoding: .utf8)
        XCTAssertNil(LeastUsed.read(home: home), "a broken file is nothing learned")
    }

    func testTheMemoryWithNothingElseOpen() throws {
        // Other apps hold 20 GB of all the memory, a loaded model 10.
        let loaded = LoadedUse(path: "/m/a.gguf", name: "A", bytes: 10 * gb)
        let now = CardMemory(ceiling: 48 * gb, physical: 64 * gb, others: 4 * gb, loaded: [loaded], systemOthers: 20 * gb)
        let open = now.open(least: 12 * gb)
        XCTAssertEqual(open.systemOthers, 12 * gb); XCTAssertEqual(open.others, 0)
        XCTAssertEqual(now.free(stopping: []), 34 * gb); XCTAssertEqual(open.free(stopping: []), 38 * gb, "no more than macOS lets models use")
        XCTAssertEqual(open.system.free(stopping: [loaded.path]), 52 * gb)
        XCTAssertEqual(now.open(least: 30 * gb), now, "never more than they hold now")
        // Too little to give back is nothing to speak of.
        XCTAssertEqual(LeastUsed.open(now, stopping: [], least: 12 * gb), open); XCTAssertNil(LeastUsed.open(now, stopping: [], least: 20 * gb - 300 * mb)); XCTAssertNil(LeastUsed.open(now, stopping: [], least: nil))
        let intel = CardMemory(ceiling: 64 * gb, physical: 64 * gb, others: 20 * gb, loaded: [], processor: true)
        XCTAssertNil(LeastUsed.open(intel, stopping: [], least: 19 * gb)); XCTAssertNotNil(LeastUsed.open(intel, stopping: [], least: 10 * gb))

        XCTAssertEqual(now.appsLine, "Other apps are using 20.0 GB of this computer’s memory."); XCTAssertEqual(DiscoverWords.appsNow(now), "Other apps are using 20.0 GB of this computer’s memory right now.")
        XCTAssertEqual(now.appsShare, "other apps use 20.0 of 64.0 GB"); XCTAssertEqual(now.kind, "Shared memory")
        XCTAssertEqual(now.freeLine("M4 Max", stopping: []), "M4 Max, 34.0 of 64 GB free"); XCTAssertEqual(now.freeOnly(stopping: [], kind: true), "34.0 GB shared memory free")
    }

    func testAReadingThatHardlyMovedShowsTheSame() {
        func memory(_ apps: Int64, _ loaded: [LoadedUse] = []) -> CardMemory { CardMemory(ceiling: 48 * gb, physical: 64 * gb, others: 0, loaded: loaded, systemOthers: apps) }
        let shown = memory(20 * gb), model = LoadedUse(path: "/m/a.gguf", name: "A", bytes: 10 * gb)
        XCTAssertEqual(CardMemory.steady(shown, memory(20 * gb + 200 * mb)), shown); XCTAssertEqual(CardMemory.steady(shown, memory(20 * gb + 600 * mb)), memory(20 * gb + 600 * mb))
        XCTAssertEqual(CardMemory.steady(nil, shown), shown); XCTAssertEqual(CardMemory.steady(shown, memory(20 * gb, [model])), memory(20 * gb, [model]), "a model that was loaded shows at once")
    }

    // MARK: a slow line, and answers that never come

    /// A stand-in for Hugging Face with three models, where some questions get no answer.
    final class PartlyHub: @unchecked Sendable {
        private let lock = NSLock()
        private var log: [String] = [], quiet: (String) -> Bool = { _ in false }, dropped = Set<String>()
        var asked: [String] { lock.withLock { log } }
        func silent(_ which: @escaping (String) -> Bool) { lock.withLock { quiet = which } }
        /// Every question fails the first time it is asked.
        func dropEachOnce() { silent { url in self.dropped.insert(url).inserted } }

        func read(_ url: URL, _ most: Int) async throws -> HubAnswer {
            let text = (url.absoluteString.removingPercentEncoding ?? "").replacingOccurrences(of: "https://huggingface.co", with: "")
            let mute: Bool = lock.withLock { log.append(text); return quiet(text) }
            if mute { throw MasonError("the line dropped") }
            guard let body = PartlyHub.answer(text) else { return HubAnswer(status: 404, type: "", data: Data()) }
            return HubAnswer(status: 200, type: "application/json", data: Data(body.utf8))
        }
        private static func answer(_ url: String) -> String? {
            let names = ["Ada", "Bo", "Cy"]
            func made(_ name: String) -> String { #""baseModels":{"relation":"quantized","models":[{"id":"n/\#(name)"}]}"# }
            func listed(_ name: String) -> String {
                let trending = 30 - (names.firstIndex(of: name) ?? 0)
                return #"{"id":"u/\#(name)-GGUF","pipeline_tag":"text-generation","tags":["gguf"],"trendingScore":\#(trending),\#(made(name))}"#
            }
            if url.hasPrefix("/api/models?") {
                if let name = names.first(where: { url.contains("base_model:quantized:n/" + $0 + "&") }) {
                    return #"[{"id":"u/\#(name)-GGUF","tags":["gguf"],"gguf":{"total":3000000000,"context_length":262144,"architecture":"nova"}}]"#
                }
                if url.hasSuffix("search=ada") || url.hasSuffix("search=n/ad") { return "[" + listed("Ada") + "]" }
                return url.contains("search=") ? "[]" : "[" + names.map(listed).joined(separator: ",") + "]"
            }
            if url == "/api/organizations/n/overview" { return #"{"fullname":"Nova Labs"}"# }
            // Another maker's builds of Ada, which most people don't get.
            if url.hasPrefix("/api/models/w/Ada-Mix-GGUF?blobs") {
                let sha = String(repeating: "c", count: 40), hash = String(repeating: "d", count: 64)
                let file = #"{"rfilename":"Ada-Mix-Q6_K.gguf","size":3000000000,"lfs":{"sha256":"\#(hash)","size":3000000000}}"#
                return #"{"id":"w/Ada-Mix-GGUF","sha":"\#(sha)","tags":["gguf"],"siblings":[\#(file)]}"#
            }
            if url.hasPrefix("/api/models/w/Ada-Mix-GGUF?") { return #"{"id":"w/Ada-Mix-GGUF","tags":["gguf"],\#(made("Ada"))}"# }
            for name in names {
                if url.hasPrefix("/api/models/n/" + name + "?") {
                    return #"{"id":"n/\#(name)","pipeline_tag":"text-generation","tags":[],"createdAt":"2026-12-10T00:00:00.000Z"}"#
                }
                if url.hasPrefix("/api/models/u/" + name + "-GGUF?blobs") {
                    let sha = String(repeating: "b", count: 40), hash = String(repeating: "a", count: 64)
                    let file = #"{"rfilename":"\#(name)-Q4_K_M.gguf","size":2000000000,"lfs":{"sha256":"\#(hash)","size":2000000000}}"#
                    return #"{"id":"u/\#(name)-GGUF","sha":"\#(sha)","tags":["gguf"],"siblings":[\#(file)]}"#
                }
                if url.hasPrefix("/api/models/u/" + name + "-GGUF?") { return #"{"id":"u/\#(name)-GGUF","tags":["gguf"],\#(made(name))}"# }
            }
            return nil
        }
    }
    func reader(_ hub: PartlyHub, _ home: URL) -> DiscoverReader {
        let reader = DiscoverReader(home: home, web: hub.read, engine: { nil })
        reader.again = 0
        return reader
    }
    /// What several tasks tell a test.
    final class Told<Value>: @unchecked Sendable {
        private let lock = NSLock()
        private var kept: [Value] = []
        func add(_ value: Value) { lock.withLock { kept.append(value) } }
        var all: [Value] { lock.withLock { kept } }
    }

    func testAModelWhoseBuildsGotNoAnswerSaysSoAndIsMended() async throws {
        let hub = PartlyHub(), home = try self.home("unread"), first = reader(hub, home), steps = Told<[Int]>()
        hub.silent { $0.contains("/Bo-GGUF?blobs") }
        let day = try await first.day(arrived: { models, all in steps.add([models.count, all]) })
        XCTAssertEqual(day.models.map(\.id), ["n/Ada", "n/Bo", "n/Cy"])
        let bo = try XCTUnwrap(day.models.first { $0.id == "n/Bo" })
        XCTAssertTrue(bo.unread && bo.missed); XCTAssertNil(bo.build); XCTAssertFalse(day.loose)
        for m in day.models where m.id != "n/Bo" { XCTAssertFalse(m.missed || m.unread, m.id); XCTAssertEqual(m.build?.builds.count, 1, m.id) }
        XCTAssertEqual(hub.asked.filter { $0.contains("/Bo-GGUF?blobs") }.count, 2, "what got no answer is asked for once more")
        // They arrive one by one, and the page knows how many come.
        XCTAssertEqual(steps.all.first, [0, 3]); XCTAssertEqual(steps.all.map { $0[0] }.sorted(), [0, 1, 2, 3]); XCTAssertTrue(steps.all.allSatisfy { $0[1] == 3 })

        // Only that one is read again, and stays as it was while there is still no answer.
        var before = hub.asked.count
        let still = try await first.mend(day)
        XCTAssertEqual(still.models.first { $0.id == "n/Bo" }?.unread, true)
        XCTAssertGreaterThan(hub.asked.count, before); XCTAssertTrue(hub.asked.dropFirst(before).allSatisfy { $0.contains("Bo") }, "\(hub.asked.dropFirst(before))")
        hub.silent { _ in false }
        let mended = try await first.mend(still)
        XCTAssertTrue(mended.models.allSatisfy { !$0.missed && $0.build != nil }); XCTAssertEqual(mended.models.map(\.id), day.models.map(\.id), "whole, in its place")
        let kept = try XCTUnwrap(reader(hub, home).saved())
        XCTAssertTrue(kept.models.allSatisfy { !$0.missed && $0.build != nil }, "and kept")
        before = hub.asked.count
        let same = try await first.mend(mended)
        XCTAssertEqual(same, mended); XCTAssertEqual(hub.asked.count, before, "with nothing missing nothing is asked")
    }

    func testABuildMadeWithAnImportanceMatrixIsABuild() {
        let hash = String(repeating: "a", count: 64)
        let names = ["Ada-Q4_K_M.gguf", "Ada-imatrix-Q5_K_M.gguf", "Ada-imatrix-BF16.gguf", "Ada-imatrix.gguf", "Ada-f16.imatrix.gguf", "imatrix_unsloth.gguf", "imatrix-Q4_K_M.gguf"]
        let builds = Hub.builds(siblings: names.map { ["rfilename": $0, "lfs": ["sha256": hash, "size": 5_000_000] as [String: Any]] })
        XCTAssertEqual(Set(builds.map(\.file)), Set(names.prefix(3)))
    }

    func testYourChoiceIsOnlySaidOfAChosenBuild() {
        XCTAssertEqual(DiscoverFitBlock.label(DiscoverFit(.graphics), own: true), "Best fit for this Mac"); XCTAssertEqual(DiscoverFitBlock.label(DiscoverFit(.graphics), own: false), "Your choice")
        XCTAssertEqual(DiscoverFitBlock.label(DiscoverFit(.tooBig), own: true), "Too big for this Mac"); XCTAssertEqual(DiscoverFitBlock.label(DiscoverFit(.needsAccess), own: true), "")
    }

    func testALineThatDropsOnceChangesNothing() async throws {
        let hub = PartlyHub()
        hub.dropEachOnce()
        let day = try await reader(hub, try home("once")).day()
        XCTAssertEqual(day.models.count, 3); XCTAssertTrue(day.models.allSatisfy { !$0.missed && $0.build != nil }); XCTAssertFalse(day.loose)
    }

    func testAModelHuggingFaceSaidNothingOfIsReadAgain() async throws {
        let hub = PartlyHub()
        hub.silent { $0.hasPrefix("/api/models/n/Cy?") }
        let day = try await reader(hub, try home("loose")).day()
        XCTAssertTrue(day.loose || day.models.first { $0.id.contains("Cy") }?.missed == true)
    }

    func testNoneIsOnlySaidOfAnAnswer() async throws {
        let hub = PartlyHub(), one = reader(hub, try home("search")), ask = Discover.parse("quasar")
        hub.silent { $0.contains("search=") }
        do { _ = try await one.search(ask, day: nil); XCTFail("a search without an answer isn't a search without results") } catch {}
        hub.silent { _ in false }
        let none = try await one.search(ask, day: nil)
        XCTAssertTrue(none.isEmpty)
        hub.silent { _ in true }
        do { _ = try await one.model("n/Ada"); XCTFail("nor is a model that couldn't be read one that isn't there") } catch {}
        do { _ = try await one.madeFrom("n/Ada", kind: "quantized"); XCTFail("silent") } catch {}
        hub.silent { _ in false }
        let missing = try await one.model("x/Nothing"), ada = try await one.model("n/Ada")
        XCTAssertNil(missing); XCTAssertNotNil(ada?.build)
        // Another maker's repository of builds that was asked for: its own list, or that it couldn't be read. Never another repository's.
        hub.silent { $0.contains("/Ada-Mix-GGUF?blobs") }
        let unread = try await reader(hub, try home("asked")).model("w/Ada-Mix-GGUF")
        XCTAssertEqual(unread?.id, "n/Ada"); XCTAssertNil(unread?.build); XCTAssertEqual(unread?.unread, true); XCTAssertEqual(unread?.missed, true)
        hub.silent { _ in false }
        let mix = try await reader(hub, try home("asked-again")).model("w/Ada-Mix-GGUF")
        XCTAssertEqual(mix?.build?.id, "w/Ada-Mix-GGUF"); XCTAssertEqual(mix?.unread, false)
        // An OWNER/NAME typed by hand may be the start of one: it is looked for like any other words, and "none" is only said of that answer.
        let begun = reader(hub, try home("begun"))
        let start = try await begun.search(Discover.parse("n/ad"), day: nil), nobody = try await begun.search(Discover.parse("n/quasar"), day: nil), whole = try await begun.search(Discover.parse("n/Ada"), day: nil)
        XCTAssertEqual(start.map(\.id), ["n/Ada"]); XCTAssertTrue(nobody.isEmpty); XCTAssertEqual(whole.map(\.id), ["n/Ada"])
        // A search with something missing isn't kept for an hour.
        let place = try home("partly"), partly = PartlyHub()
        partly.silent { $0.contains("/Ada-GGUF?blobs") }
        let part = try await reader(partly, place).search(Discover.parse("ada"), day: nil)
        XCTAssertEqual(part.map(\.unread), [true]); XCTAssertFalse(FileManager.default.fileExists(atPath: place.appendingPathComponent(DiscoverReader.searchFile).path))
    }

    // MARK: what a model needs, before it is downloaded

    /// Two builds of one model: the second keeps its middle block in 32 bits, and its name is longer.
    let row = 256 * 4096 / 32 * 34, wide = 256 * 4096 * 4
    func file(_ name: String, sharp: Bool, first: String = "token_embd.weight") -> Data {
        var tensors = [GgufTensor(first, type: 8, shape: [256, 4096], bytes: row)]
        for layer in 0..<3 {
            let large = sharp && layer == 1
            tensors.append(GgufTensor("blk.\(layer).ffn_up.weight", type: large ? 0 : 8, shape: [256, 4096], bytes: large ? wide : row))
        }
        tensors.append(GgufTensor("output.weight", type: 8, shape: [256, 4096], bytes: row))
        tensors.append(GgufTensor("output_norm.weight", type: 0, shape: [256], bytes: 1024))
        var entries: [(String, GgufHeader.Value)] = [("general.architecture", .text("llama")), ("general.name", .text(name))]
        entries += [("llama.context_length", .u32(262_144)), ("llama.block_count", .u32(3))]
        entries += [("llama.embedding_length", .u32(256)), ("llama.attention.head_count", .u32(4))]
        return GgufHeader(entries: entries, tensors: tensors).file()
    }
    func parsed(_ data: Data) throws -> GgufFile { try GgufFile.read(HeaderReader(PartBytes([UInt8](data), length: Int64(data.count)))) }

    func testTheListOfAnotherBuildIsFoundByItsFirstName() throws {
        let small = file("Nova", sharp: false), sharp = file("Nova, a build with a longer name", sharp: true), odd = file("Nova", sharp: true, first: "first.weight")
        let first = try parsed(small), place = try XCTUnwrap(first.place)
        XCTAssertEqual(place.first, "token_embd.weight"); XCTAssertGreaterThan(place.end, place.start); XCTAssertLessThan(place.end, 4096)
        let bytes = [UInt8](sharp), length = Int64(sharp.count)
        let found = try XCTUnwrap(GgufFile.tensors(in: bytes, at: 0, like: place, length: length))
        XCTAssertEqual(found, try parsed(sharp).tensors, "the same as its whole header says")
        XCTAssertEqual(found.layers, [Double(row), Double(wide), Double(row)]); XCTAssertEqual(found.host, Double(row))
        // Also in a part of the file.
        let cut = Int(place.start) - 20
        XCTAssertEqual(GgufFile.tensors(in: Array(bytes[cut..<(Int(place.end) + 200)]), at: Int64(cut), like: place, length: length), found)
        // Not one that doesn't end with the file, has other names or is cut off.
        XCTAssertNil(GgufFile.tensors(in: bytes, at: 0, like: place, length: length + 4096))
        XCTAssertNil(GgufFile.tensors(in: [UInt8](odd), at: 0, like: place, length: Int64(odd.count)))
        XCTAssertNil(GgufFile.tensors(in: Array(bytes[..<(Int(place.end) - 100)]), at: 0, like: place, length: length)); XCTAssertNil(GgufFile.tensors(in: [], at: 0, like: place, length: length))
    }

    func testAStandInIsAsLongAsTheFileAndTakesNoRoom() async throws {
        let home = try self.home("stand-in")
        try XCTSkipUnless(FitCheck.leavesOut(home), "this disk writes the empty part of a file out")
        let small = file("Nova", sharp: false), server = try RangeFileServer(content: small)
        defer { server.stop() }
        let build = HubBuild(file: "Nova-Q4_K_M.gguf", bytes: Int64(small.count), sha256: "")
        let listed = HubRepository(id: "u/Nova-GGUF", revision: UUID().uuidString, license: "", gated: false, builds: [build])
        let copies = try XCTUnwrap(FitCheck.open(home))
        let read = try await HubFile.reading(build, in: listed, copies: copies, site: server.site, allowLoopbackHTTP: true)
        let end = Int(try XCTUnwrap(read.place).end), place = URL(fileURLWithPath: copies.model).deletingLastPathComponent()
        let stand = try Data(contentsOf: URL(fileURLWithPath: copies.model))
        XCTAssertTrue(read.copied); XCTAssertEqual(stand.count, small.count); XCTAssertEqual(stand.prefix(end), small.prefix(end)); XCTAssertTrue(stand.dropFirst(end).allSatisfy { $0 == 0 })
        XCTAssertEqual(read.own?.weight, Double(5 * row + 1024))
        XCTAssertTrue(copies.add("Big.gguf", header: Data(count: 64), length: 80 * gb))
        let big = place.appendingPathComponent("Big.gguf")
        XCTAssertEqual((try FileManager.default.attributesOfItem(atPath: big.path)[.size] as? NSNumber)?.int64Value, 80 * gb); XCTAssertLessThan(try XCTUnwrap(FitCheck.taken(big)), mb)
        copies.close()
        XCTAssertFalse(FileManager.default.fileExists(atPath: place.path), "it is deleted after the question")

        // What a stopped Mason left goes, what another one uses stays.
        let other = try self.home("other"), all = other.appendingPathComponent(FitCheck.folderName), old = all.appendingPathComponent("old"), new = all.appendingPathComponent("new")
        for one in [old, new] { try FileManager.default.createDirectory(at: one, withIntermediateDirectories: true) }
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-7200)], ofItemAtPath: old.path)
        FitCheck.open(other)?.close()
        XCTAssertFalse(FileManager.default.fileExists(atPath: old.path)); XCTAssertTrue(FileManager.default.fileExists(atPath: new.path))
    }

    /// The files of one model by name, whole or a part of them.
    final class Files: @unchecked Sendable {
        private let lock = NSLock()
        private var files: [String: Data] = [:], log: [(file: String, bytes: Int)] = [], stuck = Set<String>()
        func put(_ name: String, _ data: Data) -> HubBuild {
            lock.withLock { files[name] = data }
            let letter = String("abcdef".dropFirst(lock.withLock { files.count } - 1).prefix(1))
            return HubBuild(file: name, bytes: Int64(data.count), sha256: String(repeating: letter, count: 64))
        }
        /// What is asked for from now on.
        func forget() { lock.withLock { log = [] } }
        func neverAnswer(_ name: String) { lock.withLock { _ = stuck.insert(name) } }
        var served: [(file: String, bytes: Int)] { lock.withLock { log } }

        private func ask(_ name: String) async throws -> Data {
            let found: (data: Data?, stuck: Bool) = lock.withLock { (files[name], stuck.contains(name)) }
            if found.stuck { try await Task.sleep(nanoseconds: 60_000_000_000) }
            guard let data = found.data else { throw MasonError("no file") }
            return data
        }
        func header(_ build: HubBuild, _ repository: HubRepository, _ copies: FitCheck?) async throws -> HubFile.Reading {
            let data = try await ask(build.file)
            lock.withLock { log.append((build.file, data.count)) }
            let header = try GgufFile.read(HeaderReader(PartBytes([UInt8](data), length: Int64(data.count))))
            let file = HubFile(header: header, tensors: header.tensors, build: build, projector: nil)
            var copied = false
            if let copies, let end = header.place?.end { copied = copies.add(build.file, header: Data(data.prefix(Int(end))), length: Int64(data.count)) }
            return HubFile.Reading(file: file, place: header.place, own: BuildWeights(header.tensors, of: file.profile), copied: copied)
        }
        func tensors(_ build: HubBuild, _ repository: HubRepository, _ place: GgufPlace) async throws -> GgufTensors? {
            let data = try await ask(build.file)
            return try await HubFile.tensors(build, in: repository, like: place) { _, range in
                let part = data.subdata(in: Int(range.lowerBound)..<Int(range.upperBound))
                self.lock.withLock { self.log.append((build.file, part.count)) }
                return HubAnswer(status: 206, type: "", data: part)
            }
        }
        func reader(_ home: URL, engine: String? = nil) -> DiscoverReader {
            DiscoverReader(home: home, web: { _, _ in throw MasonError("nothing is asked of the web") }, header: header, tensors: tensors, engine: { engine })
        }
    }
    /// A model with three builds; the last has other names than the first two.
    func three(_ files: Files) -> (model: DiscoverModel, q4: HubBuild, q8: HubBuild, q6: HubBuild) {
        let q4 = files.put("Nova-Q4_K_M.gguf", file("Nova", sharp: false)), q8 = files.put("Nova-Q8_0.gguf", file("Nova, a build with a longer name", sharp: true))
        let q6 = files.put("Nova-Q6_K.gguf", file("Nova", sharp: true, first: "first.weight"))
        var model = DiscoverModel("n/Nova")
        model.architecture = "llama"; model.parameters = 5_000_000; model.context = 262_144
        model.build = repository("u/Nova-GGUF", [q4, q8, q6])
        return (model, q4, q8, q6)
    }

    func testABuildWeighsWhatItsOwnListSays() async throws {
        let files = Files(), home = try self.home("headers"), (model, q4, q8, q6) = three(files), reader = files.reader(home), told = Told<Int>()
        XCTAssertNil(reader.known(model, q8)); XCTAssertFalse(reader.checking(model))
        var tuned = model, another = model
        tuned.id = "n/Nova-Tuned"; another.id = "n/Other-Tune"
        await reader.learn([model, tuned], most: 9, builds: { _ in [q8] }, changed: { told.add(1) })
        let light = Double(5 * row + 1024), heavy = Double(4 * row + wide + 1024)
        XCTAssertEqual(try XCTUnwrap(reader.known(model, q4)).weightBytes, light, accuracy: 0.5); XCTAssertEqual(try XCTUnwrap(reader.known(model, q8)).weightBytes, heavy, accuracy: 0.5)
        XCTAssertEqual(try XCTUnwrap(reader.known(another, q8)).weightBytes, heavy, accuracy: 0.5, "for every model of its shape")
        // From one header and one small part.
        XCTAssertEqual(files.served.filter { $0.file == q4.file }.count, 1); XCTAssertLessThan(files.served.filter { $0.file == q8.file }.reduce(0) { $0 + $1.bytes }, 65536)
        XCTAssertFalse(told.all.isEmpty); XCTAssertFalse(reader.checking(model))

        // The next start still knows it.
        files.forget()
        let next = files.reader(home)
        await next.learn([model], most: 9, builds: { _ in [q8] })
        XCTAssertTrue(files.served.isEmpty); XCTAssertEqual(try XCTUnwrap(next.known(model, q8)).weightBytes, heavy, accuracy: 0.5)
        // A build without the same names follows its size, and isn't read again.
        await reader.learn([model], most: 9, builds: { _ in [q6] })
        let host = Double(row), share = (Double(q6.bytes) - host) / (Double(q4.bytes) - host)
        XCTAssertEqual(try XCTUnwrap(reader.known(model, q6)).weightBytes, host + (light - host) * share, accuracy: 1)
        files.forget()
        await reader.learn([model], most: 9, builds: { _ in [q6] })
        XCTAssertTrue(files.served.isEmpty)
        // On a slow line no further header is begun, and the rest waits for the next time.
        let late = files.reader(try self.home("late"))
        await late.learn([model], most: 9, builds: { _ in [q8] }, longest: 0)
        XCTAssertTrue(files.served.isEmpty); XCTAssertNil(late.known(model, q4)); XCTAssertFalse(late.checking(model))
    }

    func testWhatWasReadIsKeptWhenWaitingEnds() async throws {
        let files = Files(), home = try self.home("cancelled"), (model, q4, _, q6) = three(files), reader = files.reader(home)
        var slow = model
        slow.id = "n/Slow"; slow.parameters = 6_000_000; slow.build = repository("u/Slow-GGUF", [q6])
        files.neverAnswer(q6.file)
        let wanted = [model, slow]
        let learning = Task { await reader.learn(wanted, most: 9) }
        for _ in 0..<500 where reader.known(model, q4) == nil { try await Task.sleep(nanoseconds: 10_000_000) }
        XCTAssertTrue(reader.checking(slow), "what is being read says so")
        learning.cancel()
        await learning.value
        XCTAssertNotNil(files.reader(home).known(model, q4)); XCTAssertFalse(reader.checking(slow)); XCTAssertNil(reader.known(slow, q6))
    }

    /// A pretend engine folder: llama-server, and a llama-fit-params that runs `script`.
    func engine(_ name: String, _ script: String) throws -> String {
        let bin = try home("engine-" + name)
        for (name, text) in [("llama-server", "exit 0"), ("llama-fit-params", script)] {
            let file = bin.appendingPathComponent(name)
            try ("#!/bin/sh\n" + text + "\n").write(to: file, atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: file.path)
        }
        return bin.appendingPathComponent("llama-server").path
    }

    func testTheEngineSaysWhatAModelNeedsBeforeItIsDownloaded() async throws {
        let home = try self.home("exact")
        try XCTSkipUnless(FitCheck.leavesOut(home), "this disk writes the empty part of a file out")
        let files = Files(), (model, q4, q8, _) = three(files)
        // It answers only about a file that is there.
        let server = try engine("works", #"[ -s "$2" ] || exit 1; echo "MTL0 5 $4 50"; echo 'Host 7 0 1'"#), reader = files.reader(home, engine: server)
        await reader.learn([model], most: 9, builds: { _ in [q8] })
        let processor = MacMemory.read().processor, name = processor ? ModelNeeds.processorName : CachePlan().kv
        let first = try XCTUnwrap(reader.known(model, q4)), other = try XCTUnwrap(reader.known(model, q8))
        let figure = Double(processor ? 8 : 5 + 131_072 + 50 + 8) * Double(mb)
        XCTAssertEqual(try XCTUnwrap(first.needs[name]?[131_072]), figure, accuracy: 1)
        XCTAssertEqual(try XCTUnwrap(other.needs[name]?[131_072]), figure + Double(wide - row), accuracy: 1, "moved by what the other build weighs more")
        XCTAssertEqual(Discover.howKnown("u", first, reading: false), "From u. Worked out by your engine, nothing downloaded.")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: home.appendingPathComponent(FitCheck.folderName).path), [], "the stand-ins are gone")
        // It is asked once, also after a restart; without an engine the header's own estimate stays.
        files.forget()
        let next = files.reader(home, engine: server)
        await next.learn([model], most: 9, builds: { _ in [q8] })
        XCTAssertTrue(files.served.isEmpty); XCTAssertEqual(next.known(model, q4)?.needs[name]?[131_072], first.needs[name]?[131_072])

        // An engine that can't say it leaves the header's estimate, and isn't asked again.
        let plain = files.reader(try self.home("plain"), engine: try engine("fails", "exit 1"))
        await plain.learn([model], most: 9)
        XCTAssertEqual(plain.known(model, q4)?.needs.isEmpty, true)
        files.forget()
        await plain.learn([model], most: 9)
        XCTAssertTrue(files.served.isEmpty)
    }

    func testAFigureOfAnotherBuildIsMovedByItsWeights() {
        XCTAssertEqual(ModelNeeds.moved(["f16": [4096: 100, 8192: 200]], by: 50), ["f16": [4096: 150, 8192: 250]])
        XCTAssertEqual(ModelNeeds.moved(["f16": [4096: 100]], by: -500), ["f16": [4096: 0]])
        XCTAssertNotEqual(ModelNeeds.hubKey("llama|5|1", bytes: 1, processor: false), ModelNeeds.hubKey("llama|5|1", bytes: 1, processor: true))
    }
}
