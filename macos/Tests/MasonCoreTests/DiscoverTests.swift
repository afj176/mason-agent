import XCTest
@testable import MasonCore

/// Discover (docs/design/discover.md): the shared examples, what fits, search, the title bar's row and the reader
/// against a stand-in for Hugging Face.
final class DiscoverTests: XCTestCase {
    static let now = ISO8601DateFormatter().date(from: "2026-12-22T12:00:00Z")!
    var now: Date { DiscoverTests.now }
    let key = "b/swe|main"

    func rules() throws -> [String: Any] {
        let file = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("shared/discover/rules.json")
        return try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
    }
    func build(_ quant: String, _ gib: Double, _ repo: String = "Nova-30B") -> HubBuild {
        HubBuild(file: "\(repo)-\(quant).gguf", bytes: Int64(gib * ModelMemory.gib), sha256: String(repeating: "a", count: 64))
    }
    func repository(_ id: String, _ builds: [HubBuild], gated: Bool = false) -> HubRepository {
        HubRepository(id: id, revision: String(repeating: "0", count: 40), license: "", gated: gated, builds: builds)
    }
    func model(_ id: String, _ trending: Double, _ score: Double?, _ gib: Double, images: Bool = false, days: Double = 5) -> DiscoverModel {
        var m = DiscoverModel(id)
        m.trending = trending; m.downloads = Int64(trending * 1000); m.created = now.addingTimeInterval(-days * 86400); m.context = 262_144
        m.images = images; m.tools = true; m.thinks = true; m.license = "apache-2.0"
        m.scores = score.map { [DiscoverScore("b/swe", "main", $0)] } ?? []
        m.build = repository(id + "-GGUF", [build("Q4_K_M", gib, Discover.repo(id)), build("Q8_0", gib * 1.8, Discover.repo(id))])
        return m
    }
    /// 24 GB free for a model on a Mac with 32 GB.
    let memory = MemoryReading(freeBytes: 24 * ModelMemory.gib, totalBytes: 32 * ModelMemory.gib, label: MemoryReading.shared, ceilingBytes: 24 * ModelMemory.gib)
    func hit(_ m: DiscoverModel, here: String = "") -> DiscoverHit { DiscoverHit(m, Discover.fit(m, memory: memory, here: here)) }

    // MARK: the shared examples

    func testNamesFollowTheSharedExamples() throws {
        let r = try rules()
        for c in r["titles"] as! [[String]] { XCTAssertEqual(Discover.title(c[0]), c[1]) }
        let same = r["sameTitles"] as! [String: [String]], names = Discover.titles(same["ids"]!)
        XCTAssertEqual(same["ids"]!.map { names[$0]! }, same["names"]!)
        for c in r["counts"] as! [[Any]] { XCTAssertEqual(Discover.count((c[0] as! NSNumber).int64Value), c[1] as! String) }
        for c in r["weights"] as! [[Any]] { XCTAssertEqual(Discover.weight((c[0] as! NSNumber).int64Value), c[1] as! String) }
        for c in r["licences"] as! [[String]] { XCTAssertEqual(Discover.licence(c[0]), c[1]) }
        let ages = r["ages"] as! [String: Any], then = DiscoverReader.date(ages["now"] as? String)!
        for c in ages["cases"] as! [[String]] { XCTAssertEqual(Discover.age(DiscoverReader.date(c[0]), now: then), c[1]) }
        for c in r["sentences"] as! [[Any]] { XCTAssertEqual(Discover.sentence(c[0] as! [String]), c[1] as! String) }
        for c in r["words"] as! [[String: String]] { XCTAssertEqual(Discover.words(c["page"]!, id: c["id"]!), c["is"]!) }
    }

    func testGroupingFollowsTheSharedExamples() async throws {
        let r = try rules(), roots = r["roots"] as! [String: Any], parents = roots["parents"] as! [String: Any]
        @Sendable func parent(_ id: String) -> Discover.Parent? { (parents[id] as? [Any]).map { Discover.Parent($0[0] as! String, $0[1] as! [String]) } }
        for c in roots["cases"] as! [[String]] {
            let root = await Discover.root(c[0], made: parent(c[0]), words: c[1].split(separator: " ").map(String.init)) { parent($0) }
            XCTAssertEqual(root, c[2], "root of \(c[0]) for '\(c[1])'")
        }
        for c in r["helpers"] as! [[Any]] { XCTAssertEqual(Discover.helper(c[0] as! String, tags: c[1] as! [String]), c[2] as! Bool, "\(c[0])") }
        for c in r["plainCopies"] as! [[Any]] { XCTAssertEqual(Discover.plainCopy(c[0] as! String, of: c[1] as! String), c[2] as! Bool, "\(c[0])") }
        for c in r["buildOf"] as! [[String: Any]] {
            XCTAssertEqual(Discover.buildOf(c["model"] as! String, (c["made"] as! [[Any]]).map { ($0[0] as! String, $0[1] as! Bool) }), c["is"] as? String)
        }
    }

    func testBuildsAndScoresFollowTheSharedExamples() throws {
        let r = try rules()
        for c in r["ladders"] as! [[String: Any]] {
            let builds = (c["builds"] as! [[Any]]).map { build($0[0] as! String, ($0[1] as! NSNumber).doubleValue) }
            let best = builds.first { $0.quant == c["best"] as! String }!, open = c["alone"] as? String
            let alone = builds.first { $0.quant == open }
            XCTAssertEqual(alone == nil, open == nil)
            XCTAssertEqual(Discover.ladder(builds, best: best, fits: c["fits"] as! Bool, alone: alone).map { [$0.label, $0.build.quant] }, c["is"] as! [[String]])
        }
        for c in r["whole"] as! [[String: Any]] {
            let builds = (c["builds"] as! [[Any]]).map { build($0[0] as! String, ($0[1] as! NSNumber).doubleValue) }
            let kept = Discover.whole(HubRepository(id: "a/b", revision: "", license: "", gated: false, builds: builds), (c["parameters"] as! NSNumber).int64Value)
            XCTAssertEqual(kept?.builds.map(Discover.buildName), c["is"] as? [String])
        }
        for c in r["scores"] as! [[String: Any]] {
            var m = DiscoverModel("a/b")
            m.scores = (c["results"] as! [[Any]]).map { DiscoverScore("b/x", "t", ($0[0] as! NSNumber).doubleValue, verified: $0[1] as! Bool, notes: $0[2] as! String) }
            XCTAssertEqual(Discover.score(m, "b/x|t")?.value, (c["is"] as! NSNumber).doubleValue)
        }
        let coding = r["codingKey"] as! [String: Any], tags = coding["tags"] as! [String: [String]]
        let models = (coding["models"] as! [[String]]).enumerated().map { index, keys -> DiscoverModel in
            var m = DiscoverModel("a/\(index)")
            m.scores = keys.map { let parts = $0.split(separator: "|").map(String.init); return DiscoverScore(parts[0], parts[1], 1) }
            return m
        }
        XCTAssertEqual(Discover.codingKey(models) { tags[$0]! }, coding["is"] as! String)
    }

    func testAsksFollowTheSharedExamples() throws {
        let r = try rules()
        for c in r["asks"] as! [[Any]] {
            let said = c[1] as! [String: Any]
            func on(_ key: String) -> Bool { said[key] as? Bool ?? false }
            var want = DiscoverAsk()
            want.name = said["name"] as? String ?? ""; want.repository = said["repository"] as? String ?? ""; want.quant = said["quant"] as? String ?? ""
            want.underGb = (said["underGb"] as? NSNumber)?.doubleValue; want.context = (said["context"] as? NSNumber)?.intValue
            want.fits = on("fits"); want.images = on("images"); want.audio = on("audio"); want.tools = on("tools"); want.thinks = on("thinks"); want.coding = on("coding"); want.new = on("new")
            XCTAssertEqual(Discover.parse(c[0] as! String), want, "ask '\(c[0])'")
        }
        for c in r["chips"] as! [[Any]] { XCTAssertEqual(Discover.chips(Discover.parse(c[0] as! String)).map(\.label), c[1] as! [String]) }
    }

    // MARK: what fits

    func testAModelSaysWhereItSits() {
        let strong = model("a/Strong-30B", 50, 74.1, 14.6), wide = model("d/Wide-95B", 70, 60, 30), huge = model("e/Huge-600B", 80, 80, 217)
        XCTAssertTrue(hit(strong).fit.enough); XCTAssertEqual(hit(strong).fit.tone, .good)
        // Nothing is split on a Mac: what doesn't fit wholly is too big, by the same words.
        XCTAssertEqual(hit(wide).fit.place, .tooBig); XCTAssertTrue(hit(wide).fit.text.hasPrefix("Too big, needs 3"), hit(wide).fit.text)
        XCTAssertTrue(hit(huge).fit.text.hasPrefix("Too big, needs 2"), hit(huge).fit.text); XCTAssertEqual(hit(huge).fit.tone, .bad)
        var none = strong; none.build = nil
        XCTAssertEqual(hit(none).fit.text, "No build to run yet"); XCTAssertEqual(hit(strong, here: DiscoverFit.onThisComputer).fit.text, "On this computer")
        var gated = strong; gated.build = repository("a/Strong-30B-GGUF", strong.build!.builds, gated: true)
        XCTAssertEqual(hit(gated).fit.text, "Needs access")
        XCTAssertEqual(Discover.fit(strong, memory: memory, loads: { _ in false }).text, "Needs a newer llama.cpp")
        XCTAssertEqual(Discover.fit(model("g/Big-30B", 1, nil, 11.5), memory: memory, underGb: 12).build?.quant, "Q4_K_M")
        XCTAssertGreaterThan(Discover.fit(strong, memory: memory, underGb: 5).bytes, Int64(5 * ModelMemory.gib))
        XCTAssertEqual(Discover.fit(strong, memory: memory, quant: "Q8_0").build?.quant, "Q8_0")
    }

    func testAReadHeaderIsJudgedByTheCardsRules() throws {
        let strong = model("a/Strong-30B", 50, 74.1, 14.6)
        func need(_ perToken: Double) -> Discover.Known {
            { _, build in ModelMemoryProfile(weightBytes: Double(build.bytes), kvBytesPerToken: perToken, workspaceBytes: ModelMemory.gib, maxContext: 262_144) }
        }
        for perToken in [2000.0, 40_000, 200_000, 900_000] {
            for m in [strong, model("d/Wide-95B", 1, nil, 30), model("t/Tight-40B", 1, nil, 21.5)] {
                let fit = Discover.fit(m, memory: memory, known: need(perToken)), build = try XCTUnwrap(fit.build), profile = need(perToken)(m, build)!
                let mac = CardMemory(ceiling: Int64(24 * ModelMemory.gib), physical: Int64(32 * ModelMemory.gib), others: 0, loaded: [])
                let card = ModelCard(name: "x", path: "", setup: CardSetup.placed(profile, memory: memory), running: nil, inUse: nil, memory: mac, profile: profile, repository: "a/b")
                XCTAssertEqual(fit.wholly, !card.tooBig, "\(m.id) at \(perToken)")
                if fit.wholly { XCTAssertEqual(ContextSizes.label(fit.room!) + " context", card.sizeView.headline) }
                else { XCTAssertEqual("Needs " + ModelsWords.gb(Int64(fit.needGiB * ModelMemory.gib)), card.sizeView.headline) }
            }
        }
        XCTAssertEqual(Discover.fit(strong, memory: memory, known: need(2000)).room, 262_144)
    }

    func testFourBitsBeatFewerAndFullPrecisionIsLast() {
        var m = model("a/Nova-30B", 1, nil, 10)
        m.build = repository("a/Nova-30B-GGUF", [build("Q2_K", 3), build("Q3_K_M", 6), build("Q4_K_M", 8), build("BF16", 9)])
        XCTAssertEqual(Discover.fit(m, memory: memory).build?.quant, "Q4_K_M")
        m.build = repository("a/Nova-30B-GGUF", [build("BF16", 9)])
        XCTAssertEqual(Discover.fit(m, memory: memory).build?.quant, "BF16")
        // The reader of images is part of what is downloaded and counted.
        var seeing = m; seeing.build = HubRepository(id: "a/Nova-30B-GGUF", revision: "", license: "", gated: false, builds: [build("Q4_K_M", 8), build("mmproj-F16", 1)], task: "image-text-to-text")
        XCTAssertEqual(Discover.runnable(seeing.build).count, 1); XCTAssertEqual(ModelsWords.gb(Discover.fit(seeing, memory: memory).bytes), "9.0 GB")
    }

    // MARK: search and the page

    func testANameFindsTheOriginalBeforeItsCopies() {
        var small = model("o/Mini-1B", 9, nil, 1); small.context = 8192
        var copy = model("q/Mini-1B-GGUF", 1, nil, 1), tuned = model("r/Mini-1B-Wild", 1, nil, 1); copy.context = nil; tuned.context = nil
        func at(_ m: DiscoverModel, _ room: Int) -> DiscoverHit { DiscoverHit(m, DiscoverFit(.graphics, room: room, needGiB: 2)) }
        let order = Discover.order([at(copy, 32768), at(tuned, 32768), at(small, 8192)], by: .bestMatch, codingKey: "", words: ["mini", "1b"])
        XCTAssertEqual(order.map(\.model.id), ["o/Mini-1B", "r/Mini-1B-Wild", "q/Mini-1B-GGUF"])
    }
    func testSearchOrdersAndSaysWhatIsMissed() {
        let strong = model("a/Strong-30B", 50, 74.1, 14.6, images: true), popular = model("b/Popular-27B", 90, 42.2, 16.4, images: true), tiny = model("c/Tiny-3B", 20, 21.2, 2.6)
        let wide = model("d/Wide-95B", 70, 60, 30), huge = model("e/Huge-600B", 80, 80, 217)
        let day = DiscoverDay(at: now, models: [strong, popular, tiny, wide, huge], makers: ["a": DiscoverMaker("Acme", picture: "")], codingKey: key, codingName: "SWE")
        var none = strong; none.id = "f/None"; none.build = nil
        let all = [popular, tiny, wide, huge, strong, none].map { hit($0) }, ask = Discover.parse("reads images, under 20 GB")
        let (matches, close) = Discover.find(all, ask, codingKey: key, now: now)
        XCTAssertEqual(matches.map(\.id), ["a/Strong-30B", "b/Popular-27B"])
        XCTAssertTrue(close.contains { $0.id == "c/Tiny-3B" && $0.miss == "Can’t read images" }); XCTAssertFalse(close.contains { $0.id == "d/Wide-95B" })
        XCTAssertEqual(Discover.find(all, ask, order: .trending, codingKey: key, now: now).matches[0].id, "b/Popular-27B")
        XCTAssertEqual(Discover.find(all, DiscoverAsk(), order: .smallest, codingKey: key, now: now).matches[0].id, "c/Tiny-3B")
        XCTAssertEqual(Discover.find(all, Discover.parse("huge under 10 gb with audio"), codingKey: key, now: now).close[0].id, "e/Huge-600B")
        let left = Discover.chips(ask).first { $0.label == "Under 20 GB" }!.without
        XCTAssertNil(left.underGb); XCTAssertTrue(left.images && left.fits)
        XCTAssertEqual(Discover.makerName(day, "A"), "Acme"); XCTAssertEqual(Discover.makers(day), ["b", "e", "d", "a", "c"])

        let hits = day.models.map { hit($0) }
        XCTAssertEqual(Discover.spotlight(hits).map(\.id), ["b/Popular-27B", "a/Strong-30B", "c/Tiny-3B"])
        XCTAssertEqual(Discover.trending(hits, most: 2)[1].id, "e/Huge-600B")
        XCTAssertEqual(Discover.bestAtCoding(hits, key).map(\.id), ["a/Strong-30B", "b/Popular-27B", "c/Tiny-3B"]); XCTAssertEqual(Discover.small(hits).map(\.id), ["c/Tiny-3B"])
        XCTAssertEqual(Discover.facts(hit(strong), day, all: hits), ["74.1 on SWE, the top coding score of today’s models that fit here", "Calls tools, thinks and reads images"])
        let alike = Discover.alike(hit(popular), hits, day)
        XCTAssertEqual(alike.first?.differs, "Scores higher on SWE"); XCTAssertEqual(Set(alike.map { $0.differs.split(separator: ",")[0] }).count, alike.count)
        XCTAssertGreaterThan(alike.count, 1)

        // A pressed filter stays while more is typed.
        let joined = Discover.join(Discover.parse("nova under 12 gb"), Discover.quick[1].ask)
        XCTAssertEqual(joined.name, "nova"); XCTAssertEqual(joined.underGb, 12); XCTAssertTrue(joined.images && joined.fits)
        // A link or owner/name is that model, whatever was kept from the last search.
        let pasted = Discover.join(Discover.parse("https://huggingface.co/acme/Nova-30B"), Discover.quick[1].ask)
        XCTAssertEqual(pasted.repository, "acme/Nova-30B"); XCTAssertFalse(pasted.anyNeed, "kept filters don't hide it")
        XCTAssertEqual(Discover.buildName(HubBuild(file: "x/Nova-30B-NVFP4-00001-of-00002.gguf", bytes: 1, sha256: "")), "NVFP4"); XCTAssertEqual(Discover.buildName(build("UD-Q4_K_XL", 1)), "Q4_K_XL"); XCTAssertEqual(Discover.buildName(HubBuild(file: "Nova-30B-bf16.gguf", bytes: 1, sha256: "")), "BF16")
        var heavy = strong; heavy.parameters = 30_000_000_000
        XCTAssertEqual(Discover.weightBeside(heavy), ""); heavy.id = "a/Strong"; XCTAssertEqual(Discover.weightBeside(heavy), "30B")

        func new(_ day: [DiscoverHit], _ inUse: DiscoverModel?, _ away: Set<String> = []) -> String? { Discover.newAndFits(day, codingKey: key, inUse: inUse, putAway: away, now: now)?.id }
        var unscored = popular; unscored.scores = []
        var old = strong; old.created = now.addingTimeInterval(-31 * 86400)
        XCTAssertEqual(new(hits, popular), "a/Strong-30B"); XCTAssertNil(new(hits, strong)); XCTAssertNil(new(hits, popular, ["a/Strong-30B"])); XCTAssertNil(new(hits, unscored)); XCTAssertNil(new([hit(old)], popular))
    }

    func testAFileHereIsMatchedByNameOrByItself() {
        let strong = model("a/Strong-30B", 1, nil, 14.6), here = DiscoverHere(memory: memory)
        func matches(_ name: String, _ bytes: Int64 = 1) -> Bool { Discover.isFile(strong, name: name, path: "/m/\(name).gguf", bytes: bytes) }
        XCTAssertTrue(matches("Strong-30B-Q4_K_M")); XCTAssertTrue(matches("Strong-30B-UD-Q4_K_XL")); XCTAssertTrue(matches("Strong_30B-Q8_0-00001-of-00002")); XCTAssertFalse(matches("Other-Q4_K_M")); XCTAssertFalse(matches("Strong-30B-Coder-Q4_K_M"))
        var renamed = strong; renamed.id = "a/Another"
        XCTAssertTrue(Discover.isFile(renamed, name: "Strong-30B-Q4_K_M", path: "/x/Strong-30B-Q4_K_M.gguf", bytes: strong.build!.builds[0].bytes))
        XCTAssertFalse(Discover.isFile(renamed, name: "Strong-30B-Q4_K_M", path: "/x/Strong-30B-Q4_K_M.gguf", bytes: 5))
        XCTAssertEqual(here.hit(strong).fit.here, "")
        let file = LocalModel(name: "Strong-30B-Q4_K_M", path: "/m/Strong-30B-Q4_K_M.gguf", bytes: 5_000_000, source: "")
        var used = DiscoverHere(memory: memory, files: [file], inUse: file.path, context: 65536)
        XCTAssertEqual(used.hit(strong).fit.text, "In use, 64K context"); XCTAssertEqual(used.inUse([renamed, strong])?.id, strong.id)
        used.inUse = nil
        XCTAssertEqual(used.hit(strong).fit.text, "On this computer")
    }

    func testTheBuildThatIsHereIsTheOneShown() {
        let m = model("n/Nova-30B", 1, nil, 10, images: true), small = m.build!.builds[0], large = m.build!.builds[1]
        func file(_ name: String, _ bytes: Int64) -> LocalModel { LocalModel(name: name, path: "/m/\(name).gguf", bytes: bytes, source: "") }
        let own = file("Nova-30B-Q4_K_M", small.bytes), other = file("Nova-30B-Q3_K_M", 7_000_000_000), sharp = file("Nova-30B-Q8_0", large.bytes)
        XCTAssertEqual(Discover.mine(m, own), small)
        XCTAssertEqual(Discover.mine(m, other)?.file, "Nova-30B-Q3_K_M.gguf"); XCTAssertEqual(m.bytes(Discover.mine(m, other)!), 7_000_000_000, "a file from elsewhere keeps its own size")
        XCTAssertNil(Discover.mine(m, own, quant: "Q8_0")); XCTAssertNil(Discover.mine(m, sharp, underGb: 15)); XCTAssertNotNil(Discover.mine(m, own, quant: "q4_k_m", underGb: 15))

        // A build that is here is as large as what is on the disk; one that isn't is as large as its download.
        var whole = own; whole.reader = "/m/mmproj-F16.gguf"; whole.readerBytes = 500_000_000
        var seeing = m; seeing.build = HubRepository(id: m.build!.id, revision: "", license: "", gated: false, builds: [small, large, build("mmproj-F16", 1)], task: "image-text-to-text")
        XCTAssertGreaterThan(seeing.bytes(small), small.bytes)
        for one in [own, whole] { XCTAssertEqual(DiscoverHere(memory: memory, files: [one]).hit(seeing, build: small).fit.bytes, one.onDisk) }
        XCTAssertEqual(DiscoverHere(memory: memory, files: [own]).hit(seeing, build: large).fit.bytes, seeing.bytes(large))
        let between = (Double(own.onDisk) + 250_000_000) / 1_073_741_824
        XCTAssertNotNil(Discover.mine(m, own, underGb: between)); XCTAssertNil(Discover.mine(m, whole, underGb: between))

        let best = DiscoverHere(memory: memory).hit(m).fit.build!
        for one in [other, best == small ? sharp : own] {
            let here = DiscoverHere(memory: memory, files: [one]), hit = here.hit(m)
            XCTAssertEqual(hit.fit.here, "On this computer"); XCTAssertEqual(hit.fit.bytes, one.bytes); XCTAssertEqual(here.hit(m, best: true).fit.build, best); XCTAssertEqual(here.hit(m, best: true).fit.here, "")
            let block = DiscoverFitBlock(m, fit: hit.fit, best: here.hit(m, best: true).fit, card: nil)
            XCTAssertNotEqual(block.label, DiscoverWords.bestFit); XCTAssertFalse(block.isBest)
            // It stands among the others, which can all still be picked.
            let list = DiscoverBuilds(here.withFiles(m), chosen: hit.fit.build, all: false, open: false) { build, _ in build.map { here.hit(m, build: $0).fit } ?? here.hit(m, best: true).fit }
            XCTAssertEqual(list.rows.first { $0.tag == "Best fit" }?.step.build, best); XCTAssertEqual(list.rows.filter(\.chosen).map(\.here), ["On this computer"])
            XCTAssertEqual(list.count, one == other ? 3 : 2)
            XCTAssertEqual(here.hit(m, build: best).fit.here, "", "another build that is picked can still be had")
        }
        // A size or a precision the file doesn't have shows the build that does; of two files, the one that was asked for.
        XCTAssertEqual(DiscoverHere(memory: memory, files: [own]).hit(m, ask: DiscoverAsk().with { $0.quant = "Q8_0" }).fit.build, large)
        let both = DiscoverHere(memory: memory, files: [own, sharp]).hit(m, ask: DiscoverAsk().with { $0.quant = "Q8_0" }).fit
        XCTAssertEqual(both.build, large); XCTAssertEqual(both.here, "On this computer")
        XCTAssertEqual(DiscoverHere(memory: memory, files: [own, sharp], inUse: sharp.path).hit(m).fit.build, large, "the one in use first")
        for files in [[own, sharp], [sharp, own]] { XCTAssertEqual(DiscoverHere(memory: memory, files: files).hit(m).fit.build, best, "of two files the best fit, not the first by name") }
    }

    func testTheWayBackLeadsWhereItCameFrom() {
        var trail = DiscoverTrail()
        trail.home(searching: true); trail.go(.model("a/b")); trail.go(.model("a/b")); trail.go(.made("a/b", kind: "finetune"))
        XCTAssertEqual(trail.behind, [.home, .search, .model("a/b")]); XCTAssertFalse(trail.onPage)
        trail.back(); XCTAssertEqual(trail.at, .model("a/b")); trail.back(); XCTAssertEqual(trail.at, .search); trail.back(); trail.back()
        XCTAssertEqual(trail.at, .home); XCTAssertTrue(trail.onPage)
    }

    func testTheSearchKeepsItsFiltersAndAnswersFromTheDayFirst() {
        let strong = model("a/Strong-30B", 50, 74.1, 14.6, images: true), tiny = model("c/Micro-3B", 20, 21.2, 2.6)
        let day = DiscoverDay(at: now, models: [strong, tiny], codingKey: key)
        var search = DiscoverSearch()
        func hits() -> DiscoverFound { search.hits(day, judge: { m, _ in hit(m) }, now: now) }
        func ids() -> [String] { let all = hits(); return (all.today + all.more).map(\.id) }
        search.start(Discover.quick[1].ask); XCTAssertEqual(ids(), ["a/Strong-30B"]); XCTAssertEqual(search.text, "")
        // More is typed, and the pressed filter stays; removing it leaves the name in the box and the rest as chips.
        search.text = "micro under 10 gb"; search.read()
        XCTAssertTrue(search.ask.images && search.ask.fits); XCTAssertEqual(ids(), [])
        search.remove(Discover.chips(search.ask).first { $0.label == "Reads images" }!)
        XCTAssertEqual(search.text, "micro"); XCTAssertEqual(search.ask.underGb, 10); XCTAssertEqual(ids(), ["c/Micro-3B"])
        search.start(DiscoverAsk().with { $0.maker = "A" }); XCTAssertEqual(ids(), ["a/Strong-30B"], "only that maker's")
        search.found = [tiny]; XCTAssertEqual(ids(), ["a/Strong-30B"], "the day's list stays where it is, and another maker's model isn't added")
        // Typed by hand, owner/name lists what it can still become; pasted, it opens at once.
        search.start(""); for text in ["a", "a/", "a/S"] { XCTAssertFalse(search.type(text)) }
        XCTAssertEqual(ids(), ["a/Strong-30B"]); search.found = [tiny]; XCTAssertFalse(search.type("a/St")); XCTAssertNil(search.found, "the old results don't stay under it")
        search.start(""); XCTAssertTrue(search.type("https://huggingface.co/a/Strong-30B")); XCTAssertFalse(search.type("https://huggingface.co/a/Strong-30Bx"), "typed on"); search.start(""); XCTAssertFalse(search.type("nova under"))
        search.start("micro"); XCTAssertNil(search.found); XCTAssertEqual(ids(), ["c/Micro-3B"])
        // What Hugging Face has besides comes under it, each model once.
        search.found = [model("z/Micro-7B", 90, nil, 4), tiny]
        XCTAssertEqual(hits().today.map(\.id), ["c/Micro-3B"]); XCTAssertEqual(hits().more.map(\.id), ["z/Micro-7B"])
        search.showAll(); XCTAssertTrue(search.ask.isEmpty); XCTAssertEqual(ids(), ["a/Strong-30B", "c/Micro-3B"]); XCTAssertNotNil(search.found, "there is nothing to ask Hugging Face")
    }

    func testRowsPutAwayAreKept() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-discover-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: home) }
        XCTAssertEqual(DiscoverKept.load(home: home), DiscoverKept())
        var kept = DiscoverKept()
        for n in 0..<210 { kept.putAway("a/\(n)") }
        XCTAssertEqual(kept.putAway.count, 200); XCTAssertEqual(kept.putAway.last, "a/209")
        kept.save(home: home)
        XCTAssertEqual(DiscoverKept.load(home: home), kept)
        // A file from when Mason still had its coding test: the tests that waited are not read, the rows still are.
        let file = home.appendingPathComponent(DiscoverKept.file)
        try #"{"putAway":["a/b","c/d"],"toTest":["Nova-Q4_K_M.gguf|5000000"]}"#.write(to: file, atomically: true, encoding: .utf8)
        var old = DiscoverKept.load(home: home)
        XCTAssertEqual(old.putAway, ["a/b", "c/d"])
        old.putAway("e/f"); old.save(home: home)
        let saved = try String(contentsOf: file, encoding: .utf8)
        XCTAssertFalse(saved.contains("toTest")); XCTAssertEqual(DiscoverKept.load(home: home).putAway, ["a/b", "c/d", "e/f"])
        // A file with only the old list, or none of the keys, is an empty one.
        try #"{"toTest":["x.gguf|1"]}"#.write(to: file, atomically: true, encoding: .utf8)
        XCTAssertEqual(DiscoverKept.load(home: home), DiscoverKept())
    }

    func testTheFitIsTheCardsOnceItsHeaderIsRead() throws {
        let m = model("a/Strong-30B", 1, nil, 14.6), best = hit(m).fit
        let early = DiscoverFitBlock(m, fit: best, best: best, card: nil)
        func tags(_ chosen: HubBuild?) -> [String] {
            DiscoverBuilds(m, chosen: chosen, all: false, open: false) { build, _ in build.map { Discover.fit(m, build: $0, memory: memory) } ?? best }.rows.map { $0.name + " " + $0.tag }
        }
        XCTAssertEqual(early.label, "Best fit for this Mac"); XCTAssertEqual(early.headline, best.text); XCTAssertEqual(early.note, DiscoverWords.fromSize); XCTAssertEqual(tags(best.build), ["Q4_K_M Best fit", "Q8_0 Sharpest"])
        let mac = CardMemory(ceiling: Int64(24 * ModelMemory.gib), physical: Int64(32 * ModelMemory.gib), others: 0, loaded: [])
        func card(_ build: HubBuild) -> ModelCard {
            let profile = ModelMemoryProfile(weightBytes: Double(build.bytes), kvBytesPerToken: 2000, workspaceBytes: ModelMemory.gib, maxContext: 262_144)
            return ModelCard(name: "Strong 30B", path: "x", setup: CardSetup.placed(profile, memory: memory), running: nil, inUse: nil, memory: mac, profile: profile, graphics: "Apple M4 Max", repository: "a/b")
        }
        let own = DiscoverFitBlock(m, fit: best, best: best, card: card(best.build!))
        XCTAssertEqual(own.label, "Best fit for this Mac"); XCTAssertEqual(own.headline, "256K context"); XCTAssertTrue(own.note.hasPrefix("All on your Apple M4 Max, full speed. ")); XCTAssertEqual(own.lines.count, 3)
        let sharp = m.build!.builds[1], picked = Discover.fit(m, build: sharp, memory: memory)
        let other = DiscoverFitBlock(m, fit: picked, best: best, card: card(sharp))
        XCTAssertTrue(other.tooBig); XCTAssertTrue(other.headline.hasPrefix("Needs ")); XCTAssertEqual(picked.word.text, "Too big"); XCTAssertEqual(tags(sharp), ["Q4_K_M Best fit", "Q8_0 Sharpest"], "picking another moves and renames nothing")
        var none = m; none.build = nil
        XCTAssertEqual(DiscoverFitBlock(none, fit: hit(none).fit, best: hit(none).fit, card: nil).headline, "No build to run yet")
    }

    func testWords() {
        XCTAssertEqual(DiscoverWords.onYourComputer, "On your computer"); XCTAssertFalse(DiscoverWords.codingNote.contains("test"), "Mason has no coding test to point at")
        XCTAssertEqual([0.5, 74.1, 1200].map(Discover.meter), [0.005, 0.741, 1]); XCTAssertNil(Discover.page("not a repo")); XCTAssertEqual(DiscoverKind.of("finetune").words(1), "fine-tune")
        XCTAssertEqual(DiscoverWords.models(1), "1 model"); XCTAssertEqual(Discover.quick.count, 6)
        var m = DiscoverModel("a/b"); m.downloads = 41_200_000; m.builds = 1941; m.parameters = 30_000_000_000; m.created = now
        XCTAssertEqual(DiscoverWords.counts(m), "41.2M downloads, 1,941 builds"); XCTAssertEqual(DiscoverWords.about(m, maker: "Acme", now: now), "Acme, 30B, this week"); XCTAssertEqual(DiscoverWords.about(m, maker: "Acme", now: now, released: true, licence: true), "Acme, 30B, released this week, Not stated")
        m.fineTunes = 1; XCTAssertEqual(DiscoverWords.copies(m), "1,941 builds, 1 fine-tune")
        XCTAssertTrue(DiscoverWords.from(now, why: DiscoverWords.silent).hasSuffix(" Dec. Hugging Face didn’t answer."))
    }

    // MARK: the reader

    /// A stand-in for Hugging Face: one model with two copies, a page, scores, a benchmark and a maker.
    final class FakeHub: @unchecked Sendable {
        private let lock = NSLock()
        private var log: [String] = []
        var busy = false, down = false
        var asked: Int { lock.lock(); defer { lock.unlock() }; return log.count }

        func read(_ url: URL, _ most: Int) async throws -> HubAnswer {
            let text = url.absoluteString.removingPercentEncoding!.replacingOccurrences(of: "https://huggingface.co", with: "")
            note(text)
            if down { throw MasonError("no network") }
            if busy { return HubAnswer(status: 429, type: "", data: Data()) }
            guard let body = answer(text) else { return HubAnswer(status: 404, type: "", data: Data()) }
            return HubAnswer(status: 200, type: text.hasSuffix(".png") ? "image/png" : "application/json", data: Data(body.utf8))
        }
        private func note(_ text: String) { lock.lock(); log.append(text); lock.unlock() }
        private func answer(_ url: String) -> String? {
            let made = #""baseModels":{"relation":"quantized","models":[{"id":"acme/Nova-30B"}]}"#, hash = String(repeating: "a", count: 64), sha = String(repeating: "b", count: 40)
            if url.hasPrefix("/api/models?") {
                if url.contains("base_model:quantized:acme/Nova-30B") {
                    return #"[{"id":"u/Nova-30B-GGUF","downloads":500,"tags":["gguf"],"gguf":{"total":30000000000,"context_length":262144,"architecture":"nova","chat_template":"{% if tools %}{% for tool in tools %}<tool_call>{% endfor %}{% endif %}"}}]"#
                }
                if url.contains("search=nothing") { return "[]" }
                return #"[{"id":"u/Nova-30B-GGUF","pipeline_tag":"image-text-to-text","tags":["gguf"],"trendingScore":40,"# + made + #"},{"id":"w/Nova-30B-Wild-GGUF","tags":["gguf"],"trendingScore":2,"# + made
                    + #"},{"id":"v/Speak","pipeline_tag":"text-to-speech","trendingScore":90}]"#
            }
            if url.hasPrefix("/api/models/acme/Nova-30B?") {
                return #"{"id":"acme/Nova-30B","pipeline_tag":"image-text-to-text","tags":[],"downloads":2000000,"createdAt":"2026-12-10T00:00:00.000Z","cardData":{"license":"mit"},"childrenModelCount":{"quantized":338,"finetune":83,"adapter":19,"drafter":12},"evalResults":[{"verified":false,"data":{"dataset":{"id":"b/swe","task_id":"m"},"value":74.1}}]}"#
            }
            if url.hasPrefix("/api/models/u/Nova-30B-GGUF?blobs") {
                let files = [("Nova-30B-Q4_K_M.gguf", 15_000_000_000), ("Nova-30B-Q8_0.gguf", 30_000_000_000), ("mmproj-F16.gguf", 900_000_000)]
                return #"{"id":"u/Nova-30B-GGUF","sha":""# + sha + #"","tags":["gguf"],"siblings":["# + files.map { #"{"rfilename":"\#($0.0)","size":\#($0.1),"lfs":{"sha256":"\#(hash)","size":\#($0.1)}}"# }.joined(separator: ",") + "]}"
            }
            if url.hasPrefix("/api/models/u/Nova-30B-GGUF?") { return #"{"id":"u/Nova-30B-GGUF","tags":["gguf"],"# + made + "}" }
            switch url {
            case "/acme/Nova-30B/raw/main/README.md": return "# Nova\n\nNova 30B is a model for coding and long agent work on your own computer. It reads images."
            case "/api/organizations/acme/overview": return #"{"fullname":"Acme Inc.","avatarUrl":"https://cdn-avatars.huggingface.co/a.png"}"#
            case "https://cdn-avatars.huggingface.co/a.png": return "png"
            default: return nil
            }
        }
    }

    func testTheReaderGroupsKeepsAndStaysKind() async throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-discover-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: home) }
        let hub = FakeHub(), headers = Counter()
        func reader() -> DiscoverReader {
            let made = DiscoverReader(home: home, web: hub.read, header: { build, _, _ in
                headers.add()
                let profile = ModelMemoryProfile(weightBytes: Double(build.bytes), kvBytesPerToken: 2000, workspaceBytes: ModelMemory.gib + 900_000_000, maxContext: 262_144, architecture: "nova").seeing(900_000_000)
                return HubFile.Reading(file: HubFile(profile: profile, declared: DeclaredAbilities(source: "file"), bytes: build.bytes))
            }, engine: { nil })
            made.again = 0
            return made
        }
        let first = reader()
        XCTAssertNil(first.saved()); XCTAssertEqual(hub.asked, 0, "nothing is asked before Discover opens")
        let day = try await first.day()
        XCTAssertEqual(day.models.map(\.id), ["acme/Nova-30B"])
        let one = day.models[0]
        XCTAssertEqual(one.trending, 42); XCTAssertEqual(one.downloads, 2_000_500); XCTAssertEqual([one.builds, one.fineTunes, one.addOns, one.speedHelpers], [338, 83, 19, 12]); XCTAssertEqual(one.license, "mit"); XCTAssertEqual(one.context, 262_144)
        XCTAssertEqual(one.images, true); XCTAssertEqual(one.tools, true); XCTAssertEqual(one.architecture, "nova"); XCTAssertEqual(one.parameters, 30_000_000_000)
        XCTAssertEqual(one.build?.id, "u/Nova-30B-GGUF"); XCTAssertNotNil(one.build?.projectorForDownload, "the reader of images comes with the download"); XCTAssertTrue(one.words.hasPrefix("Nova 30B is a model")); XCTAssertEqual(one.scores.count, 1)
        XCTAssertNotNil(one.created); XCTAssertEqual(day.makers["acme"]?.name, "Acme")
        XCTAssertEqual(reader().saved()?.models, day.models, "the day's list is kept and read again")
        let picture = await first.picture("acme"), evil = await first.picture("../evil")
        XCTAssertTrue(FileManager.default.fileExists(atPath: try XCTUnwrap(picture).path)); XCTAssertNil(evil)

        // One header holds for every build and every model of its shape, also the next time Mason opens.
        var tune = one; tune.id = "x/Nova-30B-Tune"
        await first.learn([one, tune], most: 6); await first.learn([one], most: 6)
        XCTAssertEqual(headers.count, 1)
        let sharp = try XCTUnwrap(one.build?.builds.first { $0.quant == "Q8_0" }), small = try XCTUnwrap(one.build?.builds.first { $0.quant == "Q4_K_M" })
        let need = try XCTUnwrap(reader().known(tune, sharp))
        XCTAssertEqual(need.weightBytes, 30e9, accuracy: 1); XCTAssertEqual(need.projectorBytes, 900_000_000); XCTAssertEqual(need.workspaceBytes, ModelMemory.gib + 1_800_000_000, accuracy: 1)
        XCTAssertEqual(try XCTUnwrap(first.known(one, small)).weightBytes, 15e9, accuracy: 1)

        let before = hub.asked
        let found = try await first.search(Discover.parse("nova"), day: day)
        XCTAssertEqual(found.map(\.id), ["acme/Nova-30B"]); XCTAssertLessThanOrEqual(hub.asked - before, 2, "a model read before isn't read again")
        let nothing = try await first.search(Discover.parse("nothing"), day: day), linked = try await first.model("u/Nova-30B-GGUF")
        XCTAssertTrue(nothing.isEmpty); XCTAssertEqual(linked?.id, "acme/Nova-30B", "a build's link opens its model")
        let made = try await first.madeFrom("acme/Nova-30B", kind: "quantized")
        XCTAssertEqual(made.map(\.id), ["u/Nova-30B-GGUF"])

        // Searches are kept: the same words again, also after a restart, ask nothing.
        let searches = home.appendingPathComponent(DiscoverReader.searchFile)
        func older(_ hours: Double) throws {
            var all = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(contentsOf: searches)) as? [[String: Any]])
            for i in all.indices { all[i]["at"] = ISO8601DateFormatter().string(from: Date().addingTimeInterval(-hours * 3600)) }
            try JSONSerialization.data(withJSONObject: all).write(to: searches)
        }
        var calledBefore = hub.asked
        let fresh = reader(), again = try await fresh.search(Discover.parse("NOVA reads images"), day: day)
        XCTAssertEqual(again.map(\.id), ["acme/Nova-30B"]); XCTAssertNotNil(again.first?.build); XCTAssertEqual(hub.asked, calledBefore, "answered from here, whatever filters stand beside it")
        XCTAssertEqual(fresh.makerOf("acme")?.name, "Acme")
        try older(2); _ = try await reader().search(Discover.parse("nova"), day: day)
        XCTAssertGreaterThan(hub.asked, calledBefore, "after an hour it is asked again")
        try older(2); hub.down = true
        let away = try await reader().search(Discover.parse("nova"), day: day)
        XCTAssertEqual(away.map(\.id), ["acme/Nova-30B"], "without a network the older answer is shown")
        do { _ = try await reader().search(Discover.parse("other words"), day: day); XCTFail("silent") } catch {}
        XCTAssertFalse(try String(contentsOf: searches, encoding: .utf8).contains("other words"), "no answer isn't kept")
        hub.down = false; try Data("[ broken".utf8).write(to: searches); calledBefore = hub.asked
        let mended = try await reader().search(Discover.parse("nova"), day: day)
        XCTAssertEqual(mended.count, 1); XCTAssertGreaterThan(hub.asked, calledBefore)

        hub.busy = true
        do { _ = try await reader().day(); XCTFail("busy") } catch { XCTAssertTrue(error is HubBusy) }
        hub.busy = false; hub.down = true
        let calls = hub.asked
        do { _ = try await reader().day(); XCTFail("down") } catch { XCTAssertFalse(error is HubBusy) }
        XCTAssertLessThanOrEqual(hub.asked - calls, 2); XCTAssertNotNil(reader().saved(), "the last list stays")
    }
    final class Counter: @unchecked Sendable {
        private let lock = NSLock(); private var n = 0
        func add() { lock.lock(); n += 1; lock.unlock() }
        var count: Int { lock.lock(); defer { lock.unlock() }; return n }
    }
}
private extension ModelMemoryProfile {
    func seeing(_ bytes: Double) -> ModelMemoryProfile { var other = self; other.add(projector: bytes); return other }
}
