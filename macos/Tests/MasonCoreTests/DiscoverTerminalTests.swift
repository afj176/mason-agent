import XCTest
@testable import MasonCore

/// Discover in the terminal (docs/design/discover.md, section 11): what /discover means, the lines it prints, the keys and
/// the full-screen browser, all without a terminal and without Hugging Face.
final class DiscoverTerminalTests: XCTestCase {
    func model(_ id: String, _ trending: Double, _ score: Double?, _ gib: Double, images: Bool = false) -> DiscoverModel {
        func build(_ quant: String, _ gib: Double) -> HubBuild { HubBuild(file: "\(Discover.repo(id))-\(quant).gguf", bytes: Int64(gib * ModelMemory.gib), sha256: String(repeating: "a", count: 64)) }
        var m = DiscoverModel(id)
        m.trending = trending; m.downloads = Int64(trending * 1000); m.created = now.addingTimeInterval(-5 * 86400); m.context = 262_144; m.license = "apache-2.0"
        m.images = images; m.tools = true; m.thinks = true; m.scores = score.map { [DiscoverScore("b/swe", "main", $0)] } ?? []
        m.build = HubRepository(id: id + "-GGUF", revision: String(repeating: "0", count: 40), license: "", gated: false, builds: [build("Q4_K_M", gib), build("Q8_0", gib * 1.8)])
        return m
    }
    let memory = MemoryReading(freeBytes: 24 * ModelMemory.gib, totalBytes: 32 * ModelMemory.gib, label: MemoryReading.shared, ceilingBytes: 24 * ModelMemory.gib)
    var now: Date { DiscoverTests.now }

    func day() -> DiscoverDay {
        var strong = model("a/Strong-30B", 50, 74.1, 14.6, images: true), small = model("c/Micro-3B", 20, 21.2, 2.6)
        strong.words = "Strong 30B is a model for coding."; strong.builds = 1941; strong.fineTunes = 1; strong.downloads = 41_200_000; strong.parameters = 30_000_000_000
        small.words = "Micro 3B\u{1B}[31m is \u{202E}small.\u{7}"
        let huge = model("d/Huge-400B", 90, 80, 200), more = (0..<4).map { model("e/More\($0)-9B", 10 - Double($0), nil, 9) }
        return DiscoverDay(at: now, models: [strong, small, huge] + more, codingKey: "b/swe|main", codingName: "DeepSWE")
    }
    func lines(_ day: DiscoverDay?) -> DiscoverLines {
        let lines = DiscoverLines { ["a": "Acme\u{9B}2J", "c": "Café 模型"][$0] ?? $0 }
        lines.now = { DiscoverTests.now }
        lines.here = DiscoverHere(memory: memory)
        lines.memory = CardMemory(ceiling: Int64(24 * ModelMemory.gib), physical: Int64(32 * ModelMemory.gib), others: 0, loaded: [])
        lines.graphics = "Apple M4 Pro"
        lines.day = day
        return lines
    }
    /// Colours that can be told apart from anything that came from outside.
    func inked(_ day: DiscoverDay?) -> DiscoverLines {
        let lines = self.lines(day)
        lines.ink.accent = "\u{1B}[36m"; lines.ink.bold = "\u{1B}[1m"; lines.ink.dim = "\u{1B}[2m"; lines.ink.green = "\u{1B}[32m"; lines.ink.selected = "\u{1B}[7m"; lines.ink.reset = "\u{1B}[0m"
        return lines
    }

    func testTextFromOutsideCantDriveTheTerminal() {
        XCTAssertEqual(DiscoverText.plain("a\u{1B}[2Jb\u{9B}c\u{202E}d\u{200B}e\u{2028}f\r\n\tg\u{7}"), "a[2Jbcdefg")
        XCTAssertEqual(DiscoverText.plain("Café 模型 “x”"), "Café 模型 “x”")
        XCTAssertEqual(DiscoverText.columns("模型 a"), 6); XCTAssertEqual(DiscoverText.columns("\u{1B}[1mab\u{1B}[0m"), 2); XCTAssertEqual(DiscoverText.columns("e\u{301}"), 1)
        XCTAssertEqual(DiscoverText.cut("模型模型", 5), "模型…"); XCTAssertEqual(DiscoverText.cut("abc", 3), "abc"); XCTAssertEqual(DiscoverText.cut("abcd", 3), "ab…"); XCTAssertEqual(DiscoverText.cut("abc", 0), "")
        XCTAssertEqual(DiscoverText.fill("\u{1B}[1mabcdef\u{1B}[0m", 4), "abc…"); XCTAssertEqual(DiscoverText.fill("ab", 4), "ab  "); XCTAssertEqual(DiscoverText.right("ab", 4), "  ab")
        XCTAssertEqual(DiscoverText.wrap("one two three", 7), ["one two", "three"])
        // Everything the models and makers say goes through it: only Mason's own colours are left.
        let lines = inked(day()), browser = DiscoverBrowser(lines: lines), micro = lines.day!.models[1]
        browser.dayRead(lines.day)
        let all = lines.printDay(width: 100).lines + lines.printDetails(micro, listed: [], width: 100)
            + lines.printSearch(DiscoverSearch(), width: 100).lines + browser.draw(width: 100, height: 40)
        for line in all { XCTAssertEqual(DiscoverText.bare(line), DiscoverText.plain(DiscoverText.bare(line)), line) }
    }

    func testCommandsAreRead() throws {
        func parse(_ text: String) throws -> DiscoverCommand { try DiscoverCommand.parse(text) }
        XCTAssertEqual(try parse("  "), .day); XCTAssertEqual(try parse("3"), .details("3")); XCTAssertEqual(try parse("a/B-7B"), .details("a/B-7B"))
        XCTAssertEqual(try parse("https://huggingface.co/a/B-7B/tree/main"), .details("a/B-7B"))
        XCTAssertEqual(try parse("get 2"), .get("2", build: "")); XCTAssertEqual(try parse("GET a/B q5_k_m"), .get("a/B", build: "q5_k_m")); XCTAssertEqual(try parse("get https://hf.co/a/B"), .get("a/B", build: ""))
        XCTAssertEqual(try parse("2 builds"), .builds("2")); XCTAssertEqual(try parse("a/B-7B BUILDS"), .builds("a/B-7B"))
        guard case .search = try parse("nova builds") else { return XCTFail("a name isn't a number or a repository") }
        // Models are not put side by side any more: the word is searched for like any other.
        guard case .search = try parse("compare 1 2") else { return XCTFail("compare is no command") }
        guard case .search(let ask) = try parse("reads images under 20 GB") else { return XCTFail("a search") }
        XCTAssertTrue(ask.images); XCTAssertEqual(ask.underGb, 20)
        guard case .search = try parse("get smart models") else { return XCTFail("words that only start like a command") }
    }

    func testTheListsArePrintedWithNumbersThatStay() {
        let lines = self.lines(day()), printed = lines.printDay(width: 100), text = printed.lines.joined(separator: "\n")
        XCTAssertEqual(printed.listed.first?.id, "d/Huge-400B"); XCTAssertEqual(Set(printed.listed.map(\.id)).count, printed.listed.count, "a model in two sections keeps its number")
        XCTAssertTrue(printed.lines.contains("  Discover   Apple M4 Pro, 32 GB shared memory"))
        XCTAssertTrue(text.contains(" 2  Strong 30B                           14.6 GB  "), text); XCTAssertTrue(text.contains("too big"))
        XCTAssertTrue(text.contains("Best at coding that fits")); XCTAssertTrue(text.contains("    74.1  DeepSWE"), text)
        XCTAssertEqual(printed.lines.last, "  /discover 1 details   /discover get 1 download   /discover reads images under 20 GB search in plain words")
        lines.outside = true; XCTAssertEqual(lines.printDay(width: 100).lines.last, "  mason discover d/Huge-400B details")
        lines.problem = DiscoverWords.silent; XCTAssertTrue(lines.printDay(width: 100).lines[2].hasSuffix("Dec. Hugging Face didn’t answer."))
        let none = self.lines(nil); none.problem = DiscoverWords.busy
        XCTAssertEqual(none.printDay(width: 100).lines[1], "  " + DiscoverWords.busy); XCTAssertTrue(none.printDay(width: 100).listed.isEmpty)
    }

    func testASearchAndDetailsArePrinted() {
        let lines = self.lines(day())
        var search = DiscoverSearch(); search.start("reads images under 20 GB")
        let found = lines.printSearch(search, width: 100), text = found.lines.joined(separator: "\n")
        XCTAssertEqual(found.lines[1], "  Reads images, under 20 GB, fits this computer"); XCTAssertEqual(found.listed.first?.id, "a/Strong-30B")
        // In their groups, with numbers that go on.
        XCTAssertEqual(found.lines[3], "  On today’s list"); XCTAssertTrue(text.contains(" 1  Strong 30B")); XCTAssertTrue(text.contains(" 14.6 GB  " + lines.fit(lines.day!.models[0]).text), text)
        XCTAssertTrue(found.lines.contains("  Close to what you asked"), text); XCTAssertEqual(found.listed[1].id, "c/Micro-3B"); XCTAssertTrue(text.contains(" 2  Micro 3B")); XCTAssertTrue(text.contains("Can’t read images"))
        search.start("micro"); search.found = [model("z/Micro-7B", 1, nil, 4)]
        let more = lines.printSearch(search, width: 100)
        XCTAssertEqual(more.listed.map(\.id), ["c/Micro-3B", "z/Micro-7B"]); XCTAssertTrue(more.lines.contains("  More on Hugging Face"))
        search.start("zzz"); let nothing = lines.printSearch(search, typed: "zzz", width: 100).lines
        XCTAssertTrue(nothing.contains("  No model is called “zzz”.")); XCTAssertTrue(nothing.contains("  " + DiscoverWords.searchedAll))
        // "None" is only said of an answer.
        search.problem = DiscoverWords.silent; let silent = lines.printSearch(search, typed: "zzz", width: 100).lines
        XCTAssertTrue(silent.contains("  " + DiscoverWords.silent + " " + DiscoverWords.noFurther)); XCTAssertEqual(silent.last, "  /discover zzz tries again")

        let strong = lines.day!.models[0], details = lines.printDetails(strong, listed: found.listed, width: 100).joined(separator: "\n")
        for part in ["Strong 30B   Acme2J, this week, Apache 2.0", "✓ calls tools  ✓ thinks  ✓ reads images", "best fit", "Builds", "14.6 GB", "Q4_K_M", "How it scores", "1,941 builds, 1 fine-tune", "https://huggingface.co/a/Strong-30B",
                     "From Acme2J. Estimated from the file’s size.", "/discover get 1 gets the best fit   /discover get 1 q8_0 gets another"] {
            XCTAssertTrue(details.contains(part), part + "\n" + details)
        }
        lines.outside = true; XCTAssertEqual(lines.printDetails(strong, listed: found.listed, width: 100).last, "  mason discover get a/Strong-30B q8_0 gets another"); lines.outside = false
        let every = lines.printDetails(strong, listed: found.listed, every: true, width: 100).joined(separator: "\n")
        XCTAssertTrue(every.contains("Q8_0")); XCTAssertFalse(every.contains("How it scores"))
        XCTAssertEqual(lines.build(strong, named: "q8_0")?.quant, "Q8_0"); XCTAssertEqual(lines.build(strong, named: "best fit")?.quant, "Q4_K_M"); XCTAssertNil(lines.build(strong, named: "q2"))
        XCTAssertEqual(lines.noBuild(strong, named: "q2"), "Strong 30B has no build called q2. It has Q4_K_M, Q8_0")
        XCTAssertNil(lines.refused(strong, nil)); var bare = strong; bare.build = nil; lines.forget()
        XCTAssertEqual(lines.refused(bare, nil)?.text, "Nobody has made a build of Strong 30B that Mason can run yet.")
        bare.unread = true; XCTAssertEqual(lines.refused(bare, nil)?.text, "Mason couldn’t read the builds of Strong 30B. Hugging Face didn’t answer.")
        let unread = lines.printDetails(bare, listed: found.listed, width: 100)
        XCTAssertTrue(unread.contains("  Mason couldn’t read the builds. Hugging Face didn’t answer.")); XCTAssertTrue(unread.contains("  /discover 1 tries again"))
        let build = strong.build!.builds[0]
        lines.here.files = [LocalModel(name: "Strong-30B-Q4_K_M", path: "/m/" + build.file, bytes: build.bytes, source: "x")]
        XCTAssertEqual(lines.refused(strong, build)?.text, "Strong 30B is on this computer. /models start Strong-30B-Q4_K_M loads it."); XCTAssertNil(lines.refused(strong, strong.build!.builds[1]), "another build of it can still be had")
        XCTAssertTrue(lines.fitWord(lines.fit(strong)).contains("downloaded"))
    }

    func testWhatFitsWithNothingElseOpenIsPrinted() {
        let lines = self.lines(day()), strong = lines.day!.models[0]
        XCTAssertEqual(lines.countLine, "")
        // Other apps hold 12 GB: without them the 14.6 GB build fits.
        lines.memory = CardMemory(ceiling: Int64(24 * ModelMemory.gib), physical: Int64(32 * ModelMemory.gib), others: Int64(12 * ModelMemory.gib), loaded: [])
        lines.here = DiscoverHere(memory: lines.memory.reading(stopping: []))
        lines.here.open = memory
        let printed = lines.printDay(width: 100).lines
        XCTAssertTrue(printed.contains("  Discover   Apple M4 Pro, 12.0 of 32 GB free"), printed[1]); XCTAssertTrue(printed.contains("  Other apps are using 12.0 GB of this computer’s memory."))
        XCTAssertTrue(lines.countLine.hasSuffix(" of today’s 7 models fit right now, 6 with nothing else open."), lines.countLine); XCTAssertTrue(printed.contains("  " + lines.countLine))
        // Two columns where there is room for them, else a line.
        let details = lines.printDetails(strong, listed: [], width: 100), narrow = lines.table(strong, marked: nil, all: false, width: 30)
        XCTAssertTrue(details.contains { $0.contains("right now") && $0.contains("nothing else open") }, details.joined(separator: "\n"))
        XCTAssertTrue(details.contains { $0.contains("Q4_K_M") && $0.contains("too big") && $0.contains(" context") }); XCTAssertFalse(narrow.two)
        XCTAssertEqual(lines.aloneLines(strong, lines.fit(strong)).last?.hasPrefix("With nothing else open: "), true)
        for width in [80, 100, 140] { XCTAssertTrue(lines.printDetails(strong, listed: [], width: width).allSatisfy { DiscoverText.columns($0) <= width }) }
        // A list with the same answer has one column, and a model that is still worked out isn't counted.
        XCTAssertFalse(lines.table(lines.day!.models[2], marked: nil, all: true, width: 100).two)
        lines.here.checking = { _ in true }; XCTAssertEqual(lines.countLine, ""); XCTAssertEqual(lines.fitWord(lines.fit(strong)), "checking…")
    }

    func testTheBuildsOfAFileArePrinted() {
        let lines = self.lines(day()), strong = lines.day!.models[0], build = strong.build!.builds[0]
        let file = LocalModel(name: "Strong-30B-Q4_K_M", path: "/m/" + build.file, bytes: build.bytes, source: "x")
        lines.here.files = [file]; lines.here.inUse = file.path
        let all = lines.printBuilds(file, name: "Strong 30B", family: strong, files: [file], problem: "", again: "", width: 100)
        XCTAssertEqual(all[1], "  Strong 30B   1 of 2 builds is on this computer"); XCTAssertTrue(all.contains { $0.contains("› Q4_K_M") && $0.contains("in use") }, all.joined(separator: "\n"))
        XCTAssertEqual(all.last, "  /discover get a/Strong-30B-GGUF q8_0 gets another")
        // Without an answer the file that is here is still listed, and the way to try again is said.
        let alone = lines.printBuilds(file, name: "Strong 30B", family: nil, files: [file], problem: DiscoverWords.silent, again: "/models builds", width: 100)
        XCTAssertEqual(alone[1], "  Strong 30B"); XCTAssertTrue(alone.contains { $0.contains("Q4_K_M") })
        XCTAssertTrue(alone.contains("  Mason couldn’t read the other builds. Hugging Face didn’t answer.")); XCTAssertEqual(alone.last, "  /models builds tries again")
    }

    func testKeysAreReadFromTheBytesATerminalSends() {
        func keys(_ text: String, last: Bool = true) -> [DiscoverKey] { var bytes = Array(text.utf8); return DiscoverKey.read(&bytes, last: last) }
        XCTAssertEqual(keys("\u{1B}[A\u{1B}OB\u{1B}[C\u{1B}[1;5D"), [.up, .down, .right, .left]); XCTAssertEqual(keys("\u{1B}[H\u{1B}[4~\u{1B}[5~\u{1B}[6~\u{1B}[3~"), [.home, .end, .pageUp, .pageDown])
        XCTAssertEqual(keys("ab\r\n\u{7F}\u{17}\u{3}"), [.text("ab"), .enter, .backspace, .eraseWord, .interrupt]); XCTAssertEqual(keys("\u{1B}"), [.escape]); XCTAssertEqual(keys("\u{1B}\u{1B}"), [.escape, .escape])
        XCTAssertEqual(keys("é模\u{9B}"), [.text("é模")])
        // A key that comes in two pieces is one key.
        var bytes: [UInt8] = [27]
        XCTAssertEqual(DiscoverKey.read(&bytes, last: false), []); bytes += Array("[".utf8); XCTAssertEqual(DiscoverKey.read(&bytes, last: false), [])
        bytes += Array("B".utf8); XCTAssertEqual(DiscoverKey.read(&bytes, last: false), [.down]); XCTAssertTrue(bytes.isEmpty)
        bytes = Array(Array("é".utf8).prefix(1)); XCTAssertEqual(DiscoverKey.read(&bytes, last: false), []); XCTAssertEqual(bytes.count, 1)
        bytes = [0xFF, 0xC3, 0x28, 0x61]; _ = DiscoverKey.read(&bytes, last: true); XCTAssertTrue(bytes.isEmpty, "bytes that are no text don't stay")
    }

    func testTheBrowserMovesSearchesAndLeaves() {
        let lines = self.lines(nil), browser = DiscoverBrowser(lines: lines), day = self.day()
        var asked: [DiscoverAsk] = [], read: [String] = [], got: [String] = [], opened: [URL] = [], days = 0
        var time = now
        browser.clock = { time }
        browser.work.readDay = { days += 1 }; browser.work.search = { asked.append($0) }; browser.work.readModel = { read.append($0) }
        browser.work.get = { got.append($0.id + " " + ($1?.quant ?? "-")); return "" }; browser.work.open = { opened.append($0) }
        func screen(_ width: Int = 140, _ height: Int = 44) -> String { browser.draw(width: width, height: height).joined(separator: "\n") }
        func type(_ keys: DiscoverKey...) { keys.forEach { browser.press($0); _ = screen() } }

        browser.start(); XCTAssertEqual(days, 1); XCTAssertTrue(screen().contains("The first time takes a few seconds."))
        browser.dayRead(nil, problem: DiscoverWords.silent); XCTAssertTrue(screen().contains("Press r to try again.")); type(.text("r")); XCTAssertEqual(days, 2)
        browser.dayRead(day)
        XCTAssertTrue(screen().contains("› Huge 400B")); XCTAssertTrue(screen().contains("All 7 trending")); XCTAssertEqual(screen(79, 40), DiscoverBrowser.tooSmall)
        // Every size gives exactly the window, with no line wider than it.
        for (width, height) in [(80, 20), (100, 30), (160, 50)] {
            let page = browser.draw(width: width, height: height)
            XCTAssertEqual(page.count, height); XCTAssertTrue(page.allSatisfy { DiscoverText.columns($0) <= width })
        }
        type(.down); XCTAssertTrue(screen().contains("› Strong 30B")); XCTAssertTrue(screen().contains("DeepSWE 74.1, reported by Acme2J"))
        type(.text("g")); XCTAssertEqual(got, ["a/Strong-30B Q4_K_M"])
        type(.text("o")); XCTAssertEqual(opened.map(\.absoluteString), ["https://huggingface.co/a/Strong-30B"])

        // A model: its builds, g gets the one under the cursor, a number opens one like it.
        type(.enter); XCTAssertEqual(browser.sight, .model); XCTAssertTrue(screen().contains("All 2 builds from Acme2J")); type(.down, .text("g")); XCTAssertEqual(got.last, "a/Strong-30B Q8_0")
        XCTAssertTrue(screen().contains("If you like this")); type(.text("1")); XCTAssertEqual(browser.sight, .model); type(.escape); XCTAssertTrue(screen().contains("Strong 30B"))
        type(.escape); XCTAssertEqual(browser.sight, .home); XCTAssertTrue(screen().contains("› Strong 30B"), "the way back leads to the same row")

        // c and x are no keys: models are not put side by side any more.
        type(.text("c"), .up, .text("c"), .text("x")); XCTAssertEqual(browser.sight, .home); XCTAssertFalse(screen().contains("compare"))

        // Search: the day's list answers while typing, a pause or Return asks Hugging Face, an old answer is dropped.
        type(.text("/"), .text("m"), .text("icro")); XCTAssertEqual(browser.sight, .search); XCTAssertTrue(screen().contains("On today’s list")); XCTAssertTrue(screen().contains("Searching…")); XCTAssertTrue(screen().contains("enter search now"))
        browser.tick(); XCTAssertTrue(asked.isEmpty, "not while it is typed")
        type(.enter); XCTAssertEqual(asked.map(\.name), ["micro"]); XCTAssertTrue(screen().contains("Searching…"))
        time += 5; browser.tick(); XCTAssertEqual(asked.count, 1, "and once")
        browser.found([], for: DiscoverAsk().with { $0.name = "old" }); XCTAssertTrue(screen().contains("Searching…"))
        browser.found(nil, problem: DiscoverWords.slow, for: asked[0]); XCTAssertTrue(screen().contains("Micro 3B")); XCTAssertTrue(screen().contains(DiscoverWords.slow)); XCTAssertTrue(screen().contains(DiscoverWords.moreThanToday))
        type(.text("r")); XCTAssertEqual(asked.count, 2); browser.found([model("z/Micro-7B", 1, nil, 4)], for: asked[1])
        XCTAssertTrue(screen().contains("More on Hugging Face")); XCTAssertTrue(screen().contains("Micro 7B"))
        type(.text("s")); XCTAssertEqual(browser.search.order, .trending); type(.text("/"), .backspace); XCTAssertEqual(browser.search.text, "micr"); type(.eraseWord); XCTAssertEqual(browser.sight, .home)
        // An owner/name opens with Return, a pasted one at once; one that isn't there says so.
        for letter in ["x", "/", "y"] { type(.text(letter)) }
        type(.enter); XCTAssertEqual(read, ["x/y"]); browser.modelRead("x/y", nil); XCTAssertTrue(screen().contains("Mason couldn’t find that model.")); XCTAssertTrue(screen().contains("x/y isn’t on Hugging Face"))
        type(.escape, .text("/https://huggingface.co/z/w")); XCTAssertEqual(read, ["x/y", "z/w"]); browser.modelRead("z/w", day.models[1]); XCTAssertTrue(screen().contains("Micro 3B")); type(.escape)
        // One that got no answer isn't one that isn't there.
        type(.text("/z/silent")); browser.modelRead("z/silent", nil, answered: false); XCTAssertTrue(screen().contains("Hugging Face didn’t answer.")); XCTAssertTrue(screen().contains("r tries again")); XCTAssertFalse(screen().contains(DiscoverWords.missing))
        type(.text("r")); XCTAssertEqual(read, ["x/y", "z/w", "z/silent", "z/silent"]); type(.escape)
        // After a pause in the typing Hugging Face is asked without a key.
        type(.text("/"), .text("nova")); time += DiscoverBrowser.pause + 0.1; browser.tick(); XCTAssertEqual(asked.last?.name, "nova"); XCTAssertEqual(asked.count, 3); type(.escape, .escape); XCTAssertEqual(browser.sight, .home)
        // Pasted words outside the box are no keys.
        let before = got.count; type(.text("ggg")); XCTAssertEqual(got.count, before)
        // "All N trending" lists the whole day.
        while !screen().contains("› All 7 trending") { type(.down) }
        type(.enter); XCTAssertTrue(screen().contains("Every model of today’s list, trending first")); XCTAssertFalse(screen().contains("Searching…")); XCTAssertEqual(asked.count, 3); type(.escape)

        // Leaving during a download warns once.
        browser.download = DiscoverDownload(name: "Strong 30B", received: 50, total: 100)
        XCTAssertTrue(screen().contains("Getting Strong 30B")); XCTAssertTrue(screen().contains("50%"))
        type(.escape); XCTAssertFalse(browser.quit); XCTAssertTrue(screen(140).contains("Esc again leaves.")); type(.escape); XCTAssertTrue(browser.quit)
        let other = DiscoverBrowser(lines: lines); other.press(.interrupt); XCTAssertTrue(other.quit)
    }

    func testTheBrowserFillsWhileTheFirstListArrives() {
        let lines = self.lines(nil), browser = DiscoverBrowser(lines: lines), day = self.day()
        func screen() -> String { browser.draw(width: 140, height: 44).joined(separator: "\n") }
        var learned: [Int] = []
        browser.work.learn = { models, _, _ in learned.append(models.count) }
        browser.start(); browser.dayArriving([], of: 7); XCTAssertTrue(screen().contains("Reading today’s list, 0 of 7 models"))
        browser.dayArriving(Array(day.models.prefix(2)), of: 7)
        XCTAssertTrue(screen().contains("Reading today’s list, 2 of 7 models")); XCTAssertTrue(screen().contains("› Strong 30B")); XCTAssertTrue(screen().contains("checking…"), "what isn't known yet isn't guessed")
        browser.dayArriving(Array(day.models.prefix(1)), of: 7); XCTAssertTrue(screen().contains("2 of 7"), "it never goes back")
        browser.dayRead(day); XCTAssertFalse(screen().contains("of 7 models")); XCTAssertTrue(screen().contains("All 7 trending")); XCTAssertEqual(learned, [7])
        // An earlier list stays while a newer one is read.
        browser.press(.text("r")); browser.dayArriving(Array(day.models.prefix(1)), of: 9); XCTAssertTrue(screen().contains("All 7 trending"))
    }
}
