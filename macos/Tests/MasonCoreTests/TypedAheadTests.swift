import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §5: letters typed for the next message never answer a question, a pasted text is one
/// message, and what was typed is still there afterwards. The bytes come from a text, not from a terminal.
final class TypedAheadTests: XCTestCase {
    private func presses(_ bytes: String) -> [TypedKey] {
        var left = Array(bytes.utf8)[...], found: [TypedKey] = []
        while let first = left.popFirst() { found.append(TypedKey.read(first) { left.popFirst() }) }
        return found
    }
    private func typed(_ bytes: String) -> TypedText {
        var text = TypedText()
        for press in presses(bytes) { text.add(press) }
        return text
    }

    func testCharactersKeysAndPastedText() {
        XCTAssertEqual(typed("naïve 日本 👍!").message, "naïve 日本 👍!")
        XCTAssertEqual(typed("ab\u{7F}c").message, "ac")
        XCTAssertEqual(typed("a👍\u{7F}\u{7F}b").message, "b")
        XCTAssertEqual(typed("one\rtwo\nthree").message, "one\ntwo\nthree")
        XCTAssertEqual(presses("\u{1B}").map(\.kind), [.escape])
        XCTAssertEqual(presses("\u{1B}\u{1B}").map(\.kind), [.escape])
        XCTAssertEqual(presses("\u{3}").map(\.kind), [.interrupt])
        XCTAssertEqual(typed("a\u{1B}[A\u{1B}[1;5C\u{1B}OP\u{1B}[3~b").message, "ab")
        XCTAssertEqual(typed("a\u{1B}[200~first\r\nsecond\rthird\n\tfourth\u{1B}[31m\u{1B}[201~b").message, "afirst\nsecond\nthird\n\tfourth[31mb")
        XCTAssertEqual(typed("\u{1B}[200~the end is missing").message, "the end is missing")
    }

    /// A question asked at 0, with the times keys are pressed at.
    private struct Asked {
        var text: TypedText, question: QuestionKeys
        init(_ keys: String, before: String = "") { text = TypedText(before); question = QuestionKeys(keys, after: text, now: 0) }
        mutating func press(_ bytes: String, at time: TimeInterval) -> Character? {
            var left = Array(bytes.utf8)[...]
            let first = left.popFirst()!
            return question.take(TypedKey.read(first) { left.popFirst() }, into: &text, now: time)
        }
    }

    func testLettersOfAMessageDoNotAnswer() {
        // The words were on their way when the question came: none of their letters answers it.
        var letters = Asked("yan", before: "make it ")
        for (index, letter) in "faster, any way you can".enumerated() { XCTAssertNil(letters.press(String(letter), at: 0.15 * Double(index))) }
        XCTAssertEqual(letters.press("y", at: 4.2), "y")
        XCTAssertEqual(letters.text.message, "make it faster, any way you can")

        // An answer that came too early counts when it is given again, and was no text.
        var early = Asked("yan")
        XCTAssertNil(early.press("Y", at: 0.2))
        XCTAssertEqual(early.press("y", at: 1), "y")
        XCTAssertTrue(early.text.isEmpty)

        // A letter that answers nothing starts the moment again.
        var other = Asked("12")
        XCTAssertNil(other.press("x", at: 0.9))
        XCTAssertNil(other.press("1", at: 1.2))
        XCTAssertEqual(other.press("1", at: 1.95), "1")
        XCTAssertEqual(other.text.message, "x1")

        var enter = Asked("yan", before: "send this")
        XCTAssertNil(enter.press("\r", at: 0.1))
        XCTAssertEqual(enter.press("n", at: 1), "n")
        XCTAssertEqual(enter.text.message, "send this")
    }

    func testEscapeAnswersAndArrowsDoNot() {
        var keys = Asked("yan")
        XCTAssertNil(keys.press("\u{1B}", at: 0.1))
        XCTAssertNil(keys.press("\u{1B}[A", at: 0.9))
        XCTAssertNil(keys.press("\u{1B}[200~y\u{1B}[201~", at: 1.7))
        XCTAssertEqual(keys.press("\u{1B}", at: 2.5), QuestionKeys.escape)
        var interrupted = Asked("yan")
        XCTAssertEqual(interrupted.press("\u{3}", at: 0.01), QuestionKeys.escape)
    }

    func testWhatIsShown() {
        XCTAssertEqual(TypedText("short").tail(20), "short")
        XCTAssertEqual(TypedText("one\ntwo").tail(20), "one two")
        XCTAssertEqual(TypedText("one two three").tail(8), "…o three")
        XCTAssertLessThanOrEqual(DiscoverText.columns(TypedText("日本日本日本日本").tail(8)), 8)
        XCTAssertFalse(TypedText("a\u{1B}[2Kb").tail(20).contains("\u{1B}"))

        func rows(_ text: String, _ width: Int, _ height: Int) -> [String] { TypedText(text).rows(prompt: "> ", more: "  … ", width: width, height: height) }
        XCTAssertEqual(rows("one two", 40, 24), ["> one two"])
        XCTAssertEqual(rows("one\ntwo", 40, 24), ["> one", "  … two"])
        XCTAssertEqual(rows(String(repeating: "a", count: 60), 40, 24), ["> " + String(repeating: "a", count: 37), String(repeating: "a", count: 23)])
        // A text longer than the window shows its end.
        let end = rows(String(repeating: "a", count: 1200) + "z", 40, 10)
        XCTAssertEqual(end.count, 9)
        XCTAssertEqual(end.last?.last, "z")
    }

    func testAMessageThatIsTooLongSaysHowLongItIs() async throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-long-" + UUID().uuidString), folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: base) }
        let store = try SessionStore(home: base.appendingPathComponent("home")), model = ScriptedModel([])
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: String(repeating: "a", count: 17_000))
        XCTAssertTrue(session.state == "Failed" && session.turns.isEmpty && model.seen.isEmpty)
        XCTAssertEqual(session.detail, "A message has at most 16,000 characters, and this one has 17,000. Put the long part in a file and name the file instead.")
    }
}
