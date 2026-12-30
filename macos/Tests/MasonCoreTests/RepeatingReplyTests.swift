import XCTest
@testable import MasonCore

/// A reply that repeats itself is stopped, and a model that is squeezed too far says so (docs/design/repeating-replies.md).
/// shared/tests/repeating-replies.json holds the cases every platform runs.
final class RepeatingReplyTests: XCTestCase {
    /// `[text, times]` or `[tool, arguments, times]`.
    private struct Part: Decodable {
        var texts: [String] = [], times = 0
        init(from decoder: Decoder) throws {
            var list = try decoder.unkeyedContainer()
            while !list.isAtEnd { if let text = try? list.decode(String.self) { texts.append(text) } else { times = try list.decode(Int.self) } }
        }
    }
    /// `[name, numbers, type, offset]`.
    private struct Tensor: Decodable {
        var name: String, elements: Double, type: UInt32, offset: UInt64
        init(from decoder: Decoder) throws {
            var list = try decoder.unkeyedContainer()
            name = try list.decode(String.self); elements = try list.decode(Double.self); type = try list.decode(UInt32.self); offset = try list.decode(UInt64.self)
        }
    }
    private struct Shared: Decodable {
        struct Text: Decodable { var name: String, kind: String, parts: [Part], keeps: Int? }
        struct Calls: Decodable { var name: String, calls: [Part], stops: Bool }
        struct Squeezed: Decodable { var name: String, numbers: Double, layerBits: Double, tooFar: Bool }
        struct List: Decodable { var name: String, tensors: [Tensor], file: Int64, numbers: Double, layerBits: Double }
        var texts: [Text], calls: [Calls], squeezed: [Squeezed], lists: [List]
    }
    private func shared() throws -> Shared {
        var root = URL(fileURLWithPath: #filePath)
        while root.path != "/", !FileManager.default.fileExists(atPath: root.appendingPathComponent("shared/tests/repeating-replies.json").path) { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Shared.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/repeating-replies.json")))
    }
    private static func many(_ text: String, _ times: Int) -> String { (0..<times).map { text.replacingOccurrences(of: "{n}", with: "\($0 + 1)") }.joined() }
    private static let line = "- The site will be a simple, single-page, and will have no external links.\n"

    // MARK: the rule

    func testTheSharedTextsStopWhereTheyDoEverywhere() throws {
        for one in try shared().texts {
            let text = one.parts.map { Self.many($0.texts[0], $0.times) }.joined(), letters = Array(text)
            for size in [1, 3, 399, 400, 401, 5000, letters.count] {
                var watch = ReplyRepeats(written: one.kind == "written"), fed = 0, units = 0
                while fed < letters.count, !watch.found {
                    let piece = String(letters[fed..<min(fed + size, letters.count)])
                    watch.add(piece); fed += size; units += piece.utf16.count
                }
                XCTAssertEqual(watch.found ? units - watch.excess : nil, one.keeps, "\(one.name) in pieces of \(size)")
            }
        }
    }

    func testTheSameCallManyTimesInOneReplyStopsIt() throws {
        for one in try shared().calls {
            var assembler = StreamAssembler(), index = 0, stopped = false
            do {
                for call in one.calls {
                    for number in 1...call.times {
                        _ = try assembler.deltas(line: OddReplyTests.calls(OddReplyTests.piece("\(index)", "c\(index)", call.texts[0], call.texts[1].replacingOccurrences(of: "{n}", with: "\(number)"))))
                        index += 1
                    }
                }
                try assembler.callFinished()
            } catch let error as MasonError where error.repeated { stopped = true }
            XCTAssertEqual(stopped, one.stops, one.name)
        }
    }

    // MARK: squeezed too far

    func testASmallModelInFewBitsSaysSo() throws {
        let cases = try shared()
        for one in cases.squeezed {
            var profile = ModelMemoryProfile(weightBytes: 1e9, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 65_536)
            profile.numbers = one.numbers; profile.layerBits = one.layerBits
            let good = CardLine(.good, "Enough for coding sessions"), far = CardLine(.caution, "Squeezed too far to follow instructions. Try a 4-bit size.")
            XCTAssertEqual(profile.squeezedTooFar, one.tooFar, one.name)
            XCTAssertEqual(ModelCard.codingLine(65_536, record: nil, profile: profile), one.tooFar ? far : good, one.name)
            if one.tooFar { XCTAssertEqual(ModelCard.codingLine(2048, record: nil, profile: profile), far, "whatever the context") }
        }
        let plain = ModelMemoryProfile(weightBytes: 1e9, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 65_536)
        XCTAssertEqual(ModelCard.codingLine(2048, record: nil, profile: plain).text, "Small for coding. Short chats only.")
        for one in cases.lists {
            let list = one.tensors.map { GgufTensors.Entry(name: $0.name, elements: $0.elements, type: $0.type, offset: $0.offset) }
            let known = try XCTUnwrap(GgufTensors.from(list, data: 0, length: one.file), one.name), both = try XCTUnwrap(GgufTensors.sum([known, known]), one.name)
            XCTAssertEqual(known.numbers, one.numbers, one.name); XCTAssertEqual(known.layerBits, one.layerBits, accuracy: 0.001, one.name)
            XCTAssertEqual(both.numbers, 2 * one.numbers, "in two files"); XCTAssertEqual(both.layerBits, one.layerBits, accuracy: 0.001, one.name)
        }
    }

    func testAnotherBuildHasTheSameNumbersInFewerBits() {
        var fine = ModelMemoryProfile(weightBytes: 2.4e9, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 65_536)
        fine.numbers = 4e9; fine.layerBits = 4.8; fine.layerBytes = [2.4e9]
        let small = HubFile.scale(fine, bytes: 2_400_000_000, to: HubBuild(file: "Q2_K.gguf", bytes: 1_200_000_000, sha256: ""))
        XCTAssertFalse(fine.squeezedTooFar); XCTAssertTrue(small.squeezedTooFar)
        XCTAssertEqual(small.layerBits, 2.4, accuracy: 0.001)
    }

    // MARK: in a session

    /// A reply that arrives in small pieces, the way a model writes. It has no end: only one that is stopped gets past it.
    private static func pieces(_ text: String, size: Int = 7, _ delta: (String) -> String) -> String {
        let letters = Array(text)
        return stride(from: 0, to: letters.count, by: size).map { OddReplyTests.wire("{\"delta\":" + delta(String(letters[$0..<min($0 + size, letters.count)])) + "}") }.joined()
    }
    private static func content(_ piece: String) -> String { "{\"content\":" + CutOffReplyTests.json(piece) + "}" }
    private static func thought(_ piece: String) -> String { "{\"reasoning_content\":" + CutOffReplyTests.json(piece) + "}" }
    private static func arguments(_ piece: String) -> String { "{\"tool_calls\":[" + OddReplyTests.piece("0", "", "", piece) + "]}" }
    private static func says(_ text: String) -> String { OddReplyTests.wire("{\"delta\":" + content(text) + ",\"finish_reason\":\"stop\"}") + OddReplyTests.done }
    private static func writes(_ path: String, _ text: String) -> String {
        OddReplyTests.calls(OddReplyTests.piece("0", "w", "write_file", "{\"path\":\"\(path)\",\"content\":" + CutOffReplyTests.json(text) + "}")) + OddReplyTests.end
    }
    private static let inWords = pieces("I will build it.\n\n" + many(line, 400), content)

    /// Answers each chat request with the next of these, and the last one from then on.
    private final class Asked: @unchecked Sendable {
        private let lock = NSLock()
        private var kept: [[String: Any]] = []
        private var server: AskedServer!
        var bodies: [[String: Any]] { lock.withLock { kept } }
        var url: String { server.url }
        init(_ replies: [String]) throws {
            server = try AskedServer { [weak self] request in
                guard let self, request.path.hasSuffix("/chat/completions") else { return .init(404) }
                let count = self.lock.withLock { () -> Int in self.kept.append(request.json); return self.kept.count }
                return .init(200, replies[min(count, replies.count) - 1], headers: ["Content-Type": "text/event-stream"])
            }
        }
        func stop() { server.stop() }
    }
    private final class Shown: @unchecked Sendable {
        private let lock = NSLock()
        private var turn = LiveTurn()
        func apply(_ event: AgentEvent) { lock.withLock { turn.apply(event) } }
        var items: [LiveItem] { lock.withLock { turn.items } }
    }

    private var base: URL!, project: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-repeating-" + UUID().uuidString); project = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        try "alpha\n".write(to: project.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    private func run(_ replies: [String], shown: Shown? = nil) async throws -> (session: Session, bodies: [[String: Any]]) {
        let server = try Asked(replies)
        defer { server.stop() }
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        var session = try store.create(workspace: try Workspace(path: project.path).root.path, permission: .workspaceEdits)
        await Agent(store: store, model: try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")), approve: { _ in true }, emit: { shown?.apply($0) }).run(&session, request: "Build me a site.")
        return (session, server.bodies)
    }
    private func texts(_ body: [String: Any], role: String) -> [String] {
        (body["messages"] as? [[String: Any]] ?? []).filter { $0["role"] as? String == role }.compactMap { $0["content"] as? String }
    }

    func testARepeatingReplyIsThrownAwayAndAskedAgain() async throws {
        let calls = (0..<60).map { OddReplyTests.calls(OddReplyTests.piece("\($0)", "c\($0)", "read_file", OddReplyTests.read)) }.joined()
        let file = OddReplyTests.calls(OddReplyTests.piece("0", "w", "write_file", "{\"path\":\"index.html\",\"content\":\"<html>\\n"))
        let loops = [
            ("its words", Self.inWords),
            ("its thinking", Self.pieces(Self.many("So 17 + 26 is 43. The answer is 43. ", 900), Self.thought)),
            ("a file it writes", file + Self.pieces(Self.many("</body>\\n</html>\\n", 900), size: 11, Self.arguments)),
            ("the same call", calls),
        ]
        for (how, body) in loops {
            let shown = Shown(), (session, bodies) = try await run([body, body, Self.says("It is built.")], shown: shown)
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertEqual(session.turns.last?.answer, "It is built.", how); XCTAssertTrue(session.activities.isEmpty, how)
            XCTAssertEqual(bodies.count, 3, how)
            guard bodies.count == 3 else { continue }
            // The model never reads its own loop.
            XCTAssertEqual(texts(bodies[2], role: "user").filter { $0.hasPrefix(ReplyRepeats.askAgain) }.count, 2, how)
            XCTAssertTrue(texts(bodies[2], role: "assistant").isEmpty, how)
            XCTAssertNil(bodies[0]["repeat_penalty"], how); XCTAssertEqual(bodies[1]["repeat_penalty"] as? Double, 1.18, how)
            XCTAssertEqual(session.turns.last?.caught?.map(\.kind), ["loop", "loop"], how)
            // What it wrote leaves the thread.
            XCTAssertEqual(shown.items.filter { [.text, .thinking, .tool].contains($0.kind) }.map(\.text), ["It is built."], how)

            // The third in a row ends the run.
            let (stuck, asked) = try await run([body])
            XCTAssertEqual(asked.count, 3, how); XCTAssertEqual(stuck.state, "Stopped", how); XCTAssertEqual(stuck.ending?.code, "model_loop", how)
            XCTAssertEqual(stuck.repeatStop, RepeatStop(tool: "", subject: "", times: 3, model: "stub"), how)
            XCTAssertEqual(stuck.detail, "stub kept repeating itself, so Mason stopped it. Nothing was changed.", how)
            XCTAssertEqual(stuck.repeatStop?.explanation(kept: false), "stub wrote the same text over and over, 3 replies in a row. Mason stopped here instead of looping. Nothing was changed.", how)
        }
    }

    func testOnlyRepliesInARowCountAndTheWorkIsKept() async throws {
        let (session, bodies) = try await run([Self.inWords, Self.inWords, Self.writes("b.txt", "beta\n"), Self.inWords])
        XCTAssertEqual(bodies.count, 6); XCTAssertEqual(session.ending?.code, "model_loop")
        XCTAssertTrue(session.detail.hasSuffix("Your work so far is kept."), session.detail)
        XCTAssertEqual(try String(contentsOf: project.appendingPathComponent("b.txt"), encoding: .utf8), "beta\n")
    }

    func testAFileWithTheSameLineManyTimesIsWritten() async throws {
        let list = "<ul>\n" + Self.many("  <li>Lorem ipsum dolor sit amet</li>\n", 60) + "</ul>\n"
        let (session, _) = try await run([Self.writes("list.html", list), Self.says("Done.")])
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(try String(contentsOf: project.appendingPathComponent("list.html"), encoding: .utf8), list)
    }

    // MARK: in Chat and the terminal

    func testChatSaysSoAndKeepsTheQuestion() async throws {
        let store = try ChatStore(home: base.appendingPathComponent("chats"))
        func ask(_ reply: String) async throws -> (why: String, chat: ChatConversation, asked: Int) {
            let server = try Asked([reply])
            defer { server.stop() }
            var chat = ChatConversation(), why = ""
            do { try await Chat.send(&chat, text: "Tell me.", model: try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")), store: store, onText: { _ in }) } catch { why = "\(error)" }
            return (why, chat, server.bodies.count)
        }
        let looping = try await ask(Self.inWords)
        XCTAssertEqual(looping.why, "The model kept repeating itself, so Mason stopped the reply. Try again, or choose another model.")
        XCTAssertEqual(looping.chat.messages.last?.role, "user"); XCTAssertEqual(looping.asked, 1)
        // An answer may say the same line forty times.
        let forty = Self.many(Self.line, 40), poem = try await ask(Self.says(forty))
        XCTAssertEqual(poem.why, "")
        XCTAssertEqual(poem.chat.messages.last?.content.trimmingCharacters(in: .whitespacesAndNewlines), forty.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    func testTheTerminalEndsTheLineOfAReplyThatIsThrownAway() {
        var plain = LiveTranscript(straight: true)
        XCTAssertEqual(plain.take([.modelCallStarted("step"), .text("Round and")]), [.raw("Round and")])
        XCTAssertEqual(plain.take([.replyDiscarded, .modelCallStarted("step"), .text("Done.\n")]), [.raw("\n"), .raw("Done.\n")])
        var styled = LiveTranscript()
        XCTAssertEqual(styled.take([.modelCallStarted("step"), .text("One line.\nand half")]), [.lines(["One line."])])
        XCTAssertEqual(styled.take([.replyDiscarded]), [], "what was held back is not printed")
        XCTAssertTrue(styled.live().isEmpty)
        XCTAssertEqual(styled.take([.modelCallStarted("step"), .text("Done.\n")]), [.lines(["Done."])])
        // What came before that reply stays.
        let call = Activity(tool: "read_file", subject: "a.txt", state: .completed, result: "alpha")
        var turn = LiveTurn()
        for event in [AgentEvent.modelCallStarted("step"), .text("I read it."), .toolCallStarted(index: 0, name: "read_file"), .activityStarted(call), .activityFinished(call),
                      .modelCallStarted("step"), .reasoning("Round"), .text("and round"), .toolCallStarted(index: 0, name: "read_file"), .replyDiscarded] { turn.apply(event) }
        XCTAssertEqual(turn.items.map(\.kind), [.text, .tool]); XCTAssertEqual(turn.items.first?.text, "I read it.")
    }
}
