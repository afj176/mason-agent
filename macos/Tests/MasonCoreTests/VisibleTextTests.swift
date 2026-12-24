import XCTest
@testable import MasonCore

/// Text from the model, a project or a program as a terminal and a question show it (docs/design/review-fixes.md §22).
final class VisibleTextTests: XCTestCase {
    func testControlCharactersShowAsSigns() {
        XCTAssertEqual(Visible.text("a\u{1B}[2Kb\rc"), "a\u{241B}[2Kb\u{240D}c")
        XCTAssertEqual(Visible.text("one\r\ntwo\n\tthree"), "one\r\ntwo\n\tthree", "line breaks and tabs stay")
        XCTAssertEqual(Visible.text("\0\u{7}\u{8}\u{7F}"), "\u{2400}\u{2407}\u{2408}\u{2421}")
        XCTAssertEqual(Visible.text("a\u{202E}b\u{2069}c\u{9B}d"), "a<U+202E>b<U+2069>c<U+009B>d", "so do marks that turn the text after them around")
        XCTAssertEqual(Visible.text("x\r"), "x\u{240D}")
        XCTAssertEqual(Visible.text(""), "")
        let plain = "né e\u{301} \u{1F469}\u{200D}\u{1F4BB} 👍🏽 שלום \u{200F}עולם\u{200E} مرحبا 日本語 \u{A0} \u{FEFF} ← “q” ẞ"
        XCTAssertTrue(Visible.text(plain).unicodeScalars.elementsEqual(plain.unicodeScalars), "emoji, combining letters and right-to-left text stay as they are")

        // Nothing a terminal acts on is left.
        var all = String.UnicodeScalarView()
        all.append(contentsOf: (0..<0x3000).compactMap(Unicode.Scalar.init))
        for scalar in Visible.text(String(all)).unicodeScalars where scalar != "\n" && scalar != "\t" {
            XCTAssertFalse(scalar.properties.generalCategory == .control || (0x202A...0x202E).contains(scalar.value) || (0x2066...0x2069).contains(scalar.value), String(scalar.value, radix: 16))
        }
    }

    func testANameStaysOnOneLine() {
        XCTAssertEqual(Visible.line("a\nb\tc\r\nd\u{1B}"), "a\u{240A}b c\u{240A}d\u{241B}")
        XCTAssertEqual(Visible.line("git status"), "git status")
    }

    /// Wrapped for a question: every line fits, and put together again nothing is missing.
    func testALongCommandIsWrappedWhole() {
        func together(_ text: String, _ width: Int) -> String { Visible.wrap(text, width: width).enumerated().map { $0.offset == 0 ? $0.element : String($0.element.dropFirst(2)) }.joined() }
        let words = (0..<90).map { "word\($0)" }.joined(separator: " "), solid = String(repeating: "x", count: 333) + "; rm -rf build"
        XCTAssertEqual(together(words, 40), words)
        XCTAssertTrue(Visible.wrap(words, width: 40).allSatisfy { $0.count <= 41 && !$0.trimmingCharacters(in: .whitespaces).hasSuffix("wor") }, "it breaks at blanks")
        XCTAssertEqual(together(solid, 30), solid)
        XCTAssertTrue(Visible.wrap(solid, width: 30).allSatisfy { $0.count <= 31 }, "and inside a word only when that is longer than the line")
        XCTAssertEqual(Visible.wrap("one\r\n\r\ntwo\u{1B}", width: 20), ["one", "", "two\u{241B}"], "its own lines stay")
        XCTAssertEqual(Visible.wrap("", width: 20), [""])
        XCTAssertEqual(Visible.wrap("日本語日本語", width: 6), ["日本語", "  日本", "  語"], "wide characters count twice")
        XCTAssertEqual(together("👩‍💻👩‍💻👩‍💻", 4), "👩‍💻👩‍💻👩‍💻", "no picture is cut in two")
        XCTAssertEqual(Visible.wrap("git push\u{2028}ls", width: 40), ["git push", "ls"], "a line separator ends a line too")
    }

    /// A long text for a list says how much of it is not there.
    func testWhatIsLeftOutIsCounted() {
        XCTAssertEqual(Visible.lines("+ one\r\n- two\u{1B}[2K\n\n"), ["+ one", "- two\u{241B}[2K", "", ""])
        XCTAssertEqual(Visible.lines("a\nb\nc", most: 3), ["a", "b", "c"])
        XCTAssertEqual(Visible.lines("a\nb\nc\nd", most: 2), ["a", "b", "… 2 more lines"])
        XCTAssertEqual(Visible.lines("a\nb\nc\nd", most: 3).last, "… 1 more line")
    }

    /// `mason exec` prints JSON for scripts.
    func testALineOfJSONKeepsItsText() throws {
        let said = ["text": "a\u{202E}b\u{9B}2Kc\u{1B}[2K\u{7F} é 👩‍💻"]
        let line = Visible.json(String(decoding: try JSONSerialization.data(withJSONObject: said), as: UTF8.self))
        XCTAssertEqual(Visible.text(line), line, "nothing in it acts on a terminal")
        XCTAssertEqual(try JSONDecoder().decode([String: String].self, from: Data(line.utf8)), said)
        XCTAssertEqual(Visible.json("{\"text\":\"é\"}"), "{\"text\":\"é\"}")
    }

    func testOnlyMasonsOwnColoursReachTheTerminal() {
        let mark: Unicode.Scalar = "\u{E123}"
        XCTAssertEqual(Visible.print("\u{E123}[31mred\u{E123}[0m \u{1B}[31mnot\u{1B}[2K", mark: mark), "\u{1B}[31mred\u{1B}[0m \u{241B}[31mnot\u{241B}[2K")
        XCTAssertEqual(Visible.print("\u{E123}[1;38;5;208mbold\u{E123}[m", mark: mark), "\u{1B}[1;38;5;208mbold\u{1B}[m")
        let other = "\u{E123}[2K\u{E123}[1A\u{E123}]0;x\u{E123}"
        XCTAssertEqual(Visible.print(other, mark: mark), other, "a colour is all a line can change")
        XCTAssertEqual(Visible.print("plain", mark: mark), "plain")
        XCTAssertEqual(Visible.print("\(Visible.mark)[2mdim\(Visible.mark)[0m \u{1B}[2m"), "\u{1B}[2mdim\u{1B}[0m \u{241B}[2m")
        // An accent joins the letter or sign in front of it; the mark is still found.
        XCTAssertEqual(Visible.print("\u{E123}\u{301}[31m", mark: mark).unicodeScalars.contains("\u{1B}"), false)
        XCTAssertEqual(Visible.print("e\u{301}\u{E123}[31mx", mark: mark), "e\u{301}\u{1B}[31mx")
    }

    /// A question shows all of a command, or says how much it leaves out.
    func testAQuestionShowsAllOfACommand() async throws {
        let long = "echo " + String(repeating: "x", count: 90) + "; git status"
        let blocked = SandboxBlock.internet(host: "example.com").question(command: long, internetOff: true)
        XCTAssertTrue(blocked.detail.hasSuffix("from the sandbox.\n\n" + long), blocked.detail)
        XCTAssertFalse(SandboxBlock.read(path: "/x").question(command: "npm ci", internetOff: true).detail.contains("\n"), "a short one is in the sentence")

        // A background run puts its question in a file that another Mason reads.
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-shown-" + UUID().uuidString), id = "0123456789abcdef", place = BackgroundTasks.folder(id, home)
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: home) }
        let record = BackgroundTasks.StatusRecord(TaskStatus(state: "Running", detail: "", pid: getpid(), started: Date()), place.appendingPathComponent("status.json"))
        let line = QuestionLine(session: UUID())
        let asker = Task { await BackgroundTasks.ask(line, record: record, place: place, log: { _, _ in }) }
        async let answer = line.approve(ApprovalRequest(tool: "run_command", title: long, detail: String(repeating: "y", count: 4100), subject: long, place: "zsh · in src"))
        var shown: TaskApproval?
        for _ in 0..<500 where shown == nil { shown = (try? BackgroundTasks.status(id, home: home))?.approval; try await Task.sleep(nanoseconds: 10_000_000) }
        let approval = try XCTUnwrap(shown)
        XCTAssertEqual([approval.title, String(approval.detail.suffix(24)), approval.request.place], [long, "yy\n… 100 more characters", "zsh · in src"])
        try BackgroundTasks.decide(id, request: approval.id, allow: true, home: home)
        let allowed = await answer
        XCTAssertTrue(allowed)
        asker.cancel()
        await asker.value
    }

    /// A program can print a lot at once.
    func testALongTextIsReadAtOnce() {
        let long = String(repeating: "one line of a program's output\u{1B}[0m\n", count: 30_000)
        let started = Date()
        XCTAssertEqual(Visible.text(long).unicodeScalars.filter { $0 == "\u{241B}" }.count, 30_000)
        XCTAssertLessThan(Date().timeIntervalSince(started), 3)
    }
}
