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
        let all = lines.printDay(width: 100).lines + lines.printDetails(micro, listed: [], width: 100) + lines.printCompare([micro, lines.day!.models[0]], width: 100)
            + lines.printSearch(DiscoverSearch(), width: 100).lines + browser.draw(width: 100, height: 40)
        for line in all { XCTAssertEqual(DiscoverText.bare(line), DiscoverText.plain(DiscoverText.bare(line)), line) }
    }

    func testCommandsAreRead() throws {
        func parse(_ text: String) throws -> DiscoverCommand { try DiscoverCommand.parse(text) }
        XCTAssertEqual(try parse("  "), .day); XCTAssertEqual(try parse("3"), .details("3")); XCTAssertEqual(try parse("a/B-7B"), .details("a/B-7B"))
        XCTAssertEqual(try parse("https://huggingface.co/a/B-7B/tree/main"), .details("a/B-7B"))
        XCTAssertEqual(try parse("get 2"), .get("2", build: "")); XCTAssertEqual(try parse("GET a/B q5_k_m"), .get("a/B", build: "q5_k_m")); XCTAssertEqual(try parse("get https://hf.co/a/B"), .get("a/B", build: ""))
        XCTAssertEqual(try parse("compare 1 a/B 3"), .compare(["1", "a/B", "3"]))
        XCTAssertThrowsError(try parse("compare 1")) { XCTAssertEqual(($0 as? MasonError)?.description, DiscoverCommand.compareUse) }
        XCTAssertThrowsError(try parse("compare 1 2 3 4"))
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

    func testASearchDetailsAndACompareArePrinted() {
        let lines = self.lines(day())
        var search = DiscoverSearch(); search.start("reads images under 20 GB")
        let found = lines.printSearch(search, width: 100), text = found.lines.joined(separator: "\n")
        XCTAssertEqual(found.lines[1], "  Reads images, under 20 GB, fits this computer"); XCTAssertEqual(found.listed.first?.id, "a/Strong-30B")
        XCTAssertTrue(text.contains("DeepSWE 74.1 from Acme2J."), text); XCTAssertTrue(text.contains("  Close:  2  "), text)
        search.start("zzz"); XCTAssertTrue(lines.printSearch(search, width: 100).lines.contains("  Nothing on Hugging Face matches that. Try fewer words."))

        let strong = lines.day!.models[0], details = lines.printDetails(strong, listed: found.listed, width: 100).joined(separator: "\n")
        for part in ["Strong 30B   Acme2J, this week, Apache 2.0", "✓ calls tools  ✓ thinks  ✓ reads images", "best fit", "Builds", "14.6 GB", "Q4_K_M", "How it scores", "1,941 builds, 1 fine-tune", "https://huggingface.co/a/Strong-30B", "/discover get 1 q8_0 picks one"] {
            XCTAssertTrue(details.contains(part), part + "\n" + details)
        }
        lines.outside = true; XCTAssertTrue(lines.printDetails(strong, listed: found.listed, width: 100).last!.contains("mason discover get a/Strong-30B downloads"))
        let compare = lines.printCompare([strong, lines.day!.models[2]], width: 100)
        XCTAssertTrue(compare.contains { $0.hasPrefix("  DeepSWE") && $0.contains("74.1") && $0.contains("80.0") }); XCTAssertTrue(compare.allSatisfy { DiscoverText.columns($0) <= 100 })

        XCTAssertEqual(lines.build(strong, named: "q8_0")?.quant, "Q8_0"); XCTAssertEqual(lines.build(strong, named: "best fit")?.quant, "Q4_K_M"); XCTAssertNil(lines.build(strong, named: "q2"))
        XCTAssertEqual(lines.noBuild(strong, named: "q2"), "Strong 30B has no build called q2. It has Q4_K_M, Q8_0")
        XCTAssertNil(lines.refused(strong, nil)); var bare = strong; bare.build = nil; lines.forget()
        XCTAssertEqual(lines.refused(bare, nil)?.text, "Nobody has made a build of Strong 30B that Mason can run yet.")
        let build = strong.build!.builds[0]
        lines.here.files = [LocalModel(name: "Strong-30B-Q4_K_M", path: "/m/" + build.file, bytes: build.bytes, source: "x")]
        XCTAssertEqual(lines.refused(strong, build)?.text, "Strong 30B is on this computer. /models start Strong-30B-Q4_K_M loads it."); XCTAssertNil(lines.refused(strong, strong.build!.builds[1]), "another build of it can still be had")
        XCTAssertTrue(lines.fitWord(lines.fit(strong)).contains("downloaded"))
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

    func testTheBrowserMovesSearchesComparesAndLeaves() {
        let lines = self.lines(nil), browser = DiscoverBrowser(lines: lines), day = self.day()
        var asked: [DiscoverAsk] = [], read: [String] = [], got: [String] = [], opened: [URL] = [], days = 0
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

        // Compare: one is picked, the second opens it, x starts over.
        type(.text("c")); XCTAssertTrue(browser.note.hasSuffix("is picked. Press c on another to compare them.")); XCTAssertEqual(browser.marks, ["a/Strong-30B"])
        type(.up, .text("c")); XCTAssertEqual(browser.sight, .compare); XCTAssertTrue(screen().contains("Context here")); type(.text("x")); XCTAssertEqual(browser.sight, .home); XCTAssertEqual(browser.marks, [])

        // Search: the day's list answers while typing, Return asks Hugging Face, an old answer is dropped.
        type(.text("/"), .text("m"), .text("icro")); XCTAssertEqual(browser.sight, .search); XCTAssertTrue(screen().contains("1 model")); XCTAssertTrue(screen().contains("Enter looks on Hugging Face"))
        type(.enter); XCTAssertEqual(asked.map(\.name), ["micro"]); XCTAssertTrue(screen().contains("Looking on Hugging Face"))
        browser.found([], for: DiscoverAsk().with { $0.name = "old" }); XCTAssertTrue(screen().contains("Micro 3B"))
        browser.found(nil, problem: DiscoverWords.slow, for: asked[0]); XCTAssertTrue(screen().contains(DiscoverWords.slow + " " + DiscoverWords.fromDay))
        type(.text("s")); XCTAssertEqual(browser.search.order, .trending); type(.text("/"), .backspace); XCTAssertEqual(browser.search.text, "micr"); type(.eraseWord); XCTAssertEqual(browser.sight, .home)
        // An owner/name opens with Return, a pasted one at once; one that isn't there says so.
        for letter in ["x", "/", "y"] { type(.text(letter)) }
        type(.enter); XCTAssertEqual(read, ["x/y"]); browser.modelRead("x/y", nil); XCTAssertTrue(screen().contains("Mason couldn’t find that model.")); XCTAssertTrue(screen().contains("x/y isn’t on Hugging Face"))
        type(.escape, .text("/https://huggingface.co/z/w")); XCTAssertEqual(read, ["x/y", "z/w"]); browser.modelRead("z/w", day.models[1]); XCTAssertTrue(screen().contains("Micro 3B")); type(.escape)
        // Pasted words outside the box are no keys.
        let before = got.count; type(.text("ggg")); XCTAssertEqual(got.count, before)
        // "All N trending" lists the whole day.
        while !screen().contains("› All 7 trending") { type(.down) }
        type(.enter); XCTAssertTrue(screen().contains("7 models")); XCTAssertTrue(screen().contains("Every model of today’s list, trending first")); type(.escape)

        // Leaving during a download warns once.
        browser.download = DiscoverDownload(name: "Strong 30B", received: 50, total: 100)
        XCTAssertTrue(screen().contains("Getting Strong 30B")); XCTAssertTrue(screen().contains("50%"))
        type(.escape); XCTAssertFalse(browser.quit); XCTAssertTrue(screen(140).contains("Esc again leaves.")); type(.escape); XCTAssertTrue(browser.quit)
        let other = DiscoverBrowser(lines: lines); other.press(.interrupt); XCTAssertTrue(other.quit)
    }
}
