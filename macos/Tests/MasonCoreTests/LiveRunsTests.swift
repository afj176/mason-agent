import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// A stand-in for a local model server that streams like a real one (docs/design/live-runs.md, "Proof"): thinking,
/// a sentence before a large write_file call, then a Markdown answer with a table, each piece a pause apart. It
/// notes when it sent the pieces the tests time against.
final class StreamingStubServer: @unchecked Sendable {
    let port: Int
    let pause: TimeInterval
    private let listener: Int32
    private let lock = NSLock()
    private var marks: [String: Date] = [:]
    static let preamble = "I'll write the page first, then check it."
    static let answer = "## Summary\n\nThe page has **two** parts:\n\n- a heading\n- a list\n\n| part | lines |\n|---|---|\n| heading | 1 |\n| list | 60 |\n\nThat is all.\n"

    init(pause: TimeInterval = 0.025) throws {
        self.pause = pause
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = 0
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard descriptor >= 0, bound == 0, named == 0, listen(descriptor, 16) == 0 else { throw MasonError("The streaming stub could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        Thread { [self] in serve() }.start()
    }

    var url: String { "http://127.0.0.1:\(port)" }
    func mark(_ name: String) -> Date? { lock.lock(); defer { lock.unlock() }; return marks[name] }
    private func note(_ name: String) { lock.lock(); if marks[name] == nil { marks[name] = Date() }; lock.unlock() }

    func stop() {
        #if canImport(Darwin)
        shutdown(listener, SHUT_RDWR)
        #else
        shutdown(listener, Int32(SHUT_RDWR))
        #endif
        close(listener)
    }

    private func serve() {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 { return }
            #if canImport(Darwin)
            var on: Int32 = 1
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
            #endif
            Thread { [self] in handle(client); close(client) }.start()
        }
    }

    @discardableResult
    private func send(_ client: Int32, _ text: String) -> Bool {
        let bytes = [UInt8](text.utf8)
        var sent = 0
        while sent < bytes.count {
            let wrote = bytes[sent...].withUnsafeBufferPointer { pointer -> Int in
                #if canImport(Darwin)
                return Darwin.send(client, pointer.baseAddress, pointer.count, 0)
                #else
                return Glibc.send(client, pointer.baseAddress, pointer.count, Int32(MSG_NOSIGNAL))
                #endif
            }
            if wrote <= 0 { return false }
            sent += wrote
        }
        return true
    }

    private func handle(_ client: Int32) {
        var received = Data()
        var buffer = [UInt8](repeating: 0, count: 65536)
        var headerEnd: Range<Data.Index>?
        while headerEnd == nil {
            let read = recv(client, &buffer, buffer.count, 0)
            if read <= 0 { return }
            received.append(contentsOf: buffer[0..<read])
            headerEnd = received.range(of: Data("\r\n\r\n".utf8))
        }
        let head = String(decoding: received[..<headerEnd!.lowerBound], as: UTF8.self)
        let length = head.components(separatedBy: "\r\n").first { $0.lowercased().hasPrefix("content-length:") }.flatMap { Int($0.split(separator: ":")[1].trimmingCharacters(in: .whitespaces)) } ?? 0
        while received.count - headerEnd!.upperBound < length {
            let read = recv(client, &buffer, buffer.count, 0)
            if read <= 0 { return }
            received.append(contentsOf: buffer[0..<read])
        }
        guard head.hasPrefix("POST"), head.contains("/chat/completions") else {
            send(client, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
            return
        }
        let body = (try? JSONSerialization.jsonObject(with: received[headerEnd!.upperBound...]) as? [String: Any]) ?? [:]
        let messages = body["messages"] as? [[String: Any]] ?? []
        let answered = messages.contains { $0["role"] as? String == "tool" }
        guard send(client, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n") else { return }
        func event(_ object: [String: Any]) {
            let data = (try? JSONSerialization.data(withJSONObject: object)).map { String(decoding: $0, as: UTF8.self) } ?? "{}"
            send(client, "data: " + data + "\n\n")
            Thread.sleep(forTimeInterval: pause)
        }
        func delta(_ fields: [String: Any], finish: String? = nil) {
            event(["choices": [["index": 0, "delta": fields, "finish_reason": finish ?? NSNull()] as [String: Any]]])
        }
        for word in ["Let ", "me ", "think ", "about ", "the ", "page."] { delta(["reasoning_content": word]) }
        if !answered {
            for word in StreamingStubServer.preamble.split(separator: " ", omittingEmptySubsequences: false).enumerated().map({ $0.offset == 0 ? String($0.element) : " " + $0.element }) {
                note("preamble"); delta(["content": word])
            }
            note("tool name"); delta(["tool_calls": [["index": 0, "id": "call_1", "type": "function", "function": ["name": "write_file", "arguments": ""]]]])
            delta(["tool_calls": [["index": 0, "function": ["arguments": "{\"path\": \"index.html\", \"content\": \""]]]])
            for line in 0..<60 { delta(["tool_calls": [["index": 0, "function": ["arguments": "<p>line \(line)</p>\\n"]]]]) }
            note("arguments end"); delta(["tool_calls": [["index": 0, "function": ["arguments": "\"}"]]]], finish: "tool_calls")
        } else {
            var rest = Substring(StreamingStubServer.answer)
            while !rest.isEmpty {
                let piece = rest.prefix(6); rest = rest.dropFirst(6)
                note("answer"); delta(["content": String(piece)])
            }
            note("answer end"); delta([:], finish: "stop")
        }
        event(["choices": [] as [Any], "usage": ["prompt_tokens": 120, "completion_tokens": 90]])
        send(client, "data: [DONE]\n\n")
    }
}

final class LiveRunsTests: XCTestCase {
    // MARK: the model stream

    func testThinkTagsAreTakenOutOfTheAnswerEvenWhenSplit() {
        var splitter = ThinkSplitter()
        var pieces: [ModelDelta] = []
        for piece in ["Hi <th", "ink>plan", " it</thi", "nk>\nDone <", "b>"] { pieces += splitter.feed(piece) }
        pieces += splitter.flush()
        let text = pieces.compactMap { if case .text(let t) = $0 { return t } else { return nil } }.joined()
        let thought = pieces.compactMap { if case .reasoning(let t) = $0 { return t } else { return nil } }.joined()
        XCTAssertEqual(text, "Hi Done <b>")
        XCTAssertEqual(thought, "plan it")
    }

    func testTheAssemblerReportsThinkingAndToolCallsAsTheyStart() throws {
        var assembler = StreamAssembler()
        XCTAssertEqual(try assembler.deltas(line: #"data: {"choices":[{"delta":{"reasoning_content":"Hmm"}}]}"#), [.reasoning("Hmm")])
        XCTAssertEqual(try assembler.deltas(line: #"data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"write_file","arguments":""}}]}}]}"#),
                       [.toolCallStarted(index: 0, name: "write_file")], "the row can show before any argument arrives")
        XCTAssertEqual(try assembler.deltas(line: #"data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"path\": \"a.html\", \"content\": \"one\\ntwo"}}]}}]}"#),
                       [.toolArgs(index: 0, bytes: 39, lines: 2, subject: "a.html")])
        _ = try assembler.deltas(line: #"data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\\nthree\"}"}}]}}]}"#)
        let reply = assembler.finish()
        XCTAssertEqual(reply.reasoning, "Hmm")
        XCTAssertEqual(reply.toolCalls.first?.name, "write_file")
        XCTAssertEqual(reply.toolCalls.first?.arguments, #"{"path": "a.html", "content": "one\ntwo\nthree"}"#)
    }

    // MARK: the live turn

    func testTheLiveTurnKeepsThePreambleAndUpdatesRowsInPlace() {
        var turn = LiveTurn()
        let call = Activity(tool: "write_file", subject: "index.html", state: .running, result: "")
        var done = call; done.state = .completed
        let events: [AgentEvent] = [
            .modelCallStarted("step"), .reasoning("Let me"), .reasoning(" think"), .text("I'll write "), .text("the page."),
            .toolCallStarted(index: 0, name: "write_file"), .toolArgs(index: 0, bytes: 40, lines: 12, subject: "index.html"),
        ]
        for event in events { turn.apply(event) }
        XCTAssertEqual(turn.items.map(\.kind), [.thinking, .text, .tool])
        XCTAssertEqual(turn.items[2].text, "Writing index.html · 12 lines", "the row shows while the model is still writing the call")
        XCTAssertNil(turn.items[2].ended)
        turn.apply(.activityStarted(call))
        turn.apply(.activityFinished(done))
        turn.apply(.modelCallStarted("step"))
        turn.apply(.text("Done."))
        turn.apply(.check("Checking the page"))
        turn.apply(.checkFinished(passed: false))
        turn.finish()
        XCTAssertEqual(turn.items.map(\.kind), [.thinking, .text, .tool, .text, .check], "the call took the row it announced")
        XCTAssertEqual(turn.items[1].text, "I'll write the page.", "the preamble is never cleared")
        XCTAssertEqual(turn.items[2].state, .completed)
        XCTAssertEqual(turn.items[3].text, "Done.")
        XCTAssertEqual(turn.items[4].state, .failed)
        XCTAssertEqual(turn.items.map(\.id), [0, 1, 2, 3, 4], "ids are stable and only ever appended")
        XCTAssertTrue(turn.items[0].thinkingLabel().hasPrefix("Thought for "))
    }

    func testAFinishedTurnShowsItsNotesBetweenItsCalls() {
        var turn = Turn(request: "Go", firstActivity: 2)
        turn.notes = [TurnNote(at: 2, text: "First I read."), TurnNote(at: 3, text: "Now I write.")]
        turn.thought = 4
        let calls = [Activity(tool: "read_file", subject: "a.js", state: .completed, result: ""), Activity(tool: "write_file", subject: "b.js", state: .failed, result: "")]
        let items = LiveTurn.finished(turn, activities: calls)
        XCTAssertEqual(items.map(\.kind), [.thinking, .text, .tool, .text, .tool])
        XCTAssertEqual(items.map(\.text), ["", "First I read.", "Reading a.js", "Now I write.", "Writing b.js"])
        XCTAssertEqual(items[0].thinkingLabel(), "Thought for 4s")
        XCTAssertEqual(items[4].state, .failed)
    }

    func testTheActivityLineNamesThePhaseAndEachRowTimesOnlyItsStep() {
        let start = Date(timeIntervalSince1970: 1000)
        var turn = LiveTurn(started: start)
        XCTAssertEqual(turn.status, "Getting ready")
        turn.apply(.modelCallStarted("step"), now: start)
        turn.apply(.reasoning("Hmm"), now: start)
        XCTAssertEqual(turn.status, "Thinking")
        turn.apply(.text("I'll write it."), now: start.addingTimeInterval(1))
        XCTAssertEqual(turn.status, "Writing")
        turn.apply(.toolCallStarted(index: 0, name: "write_file"), now: start.addingTimeInterval(2))
        turn.apply(.toolArgs(index: 0, bytes: 900, lines: 40, subject: "index.html"), now: start.addingTimeInterval(3))
        XCTAssertEqual(turn.status, "Working", "the line never repeats the row's label or its counts")
        XCTAssertEqual(turn.items[2].text, "Writing index.html · 40 lines", "the row carries them")
        let call = Activity(tool: "write_file", subject: "index.html", state: .running, result: "")
        turn.apply(.activityStarted(call), now: start.addingTimeInterval(4))
        turn.apply(.status("Running command"), now: start.addingTimeInterval(4))
        XCTAssertEqual(turn.status, "Working", "a status said inside a call stays on its row")
        var done = call; done.state = .completed
        turn.apply(.activityFinished(done), now: start.addingTimeInterval(6))
        XCTAssertEqual(turn.items[2].elapsed(now: start.addingTimeInterval(60)), 4, "a finished row's timer stops at its own step")
        turn.apply(.modelCallStarted("step"), now: start.addingTimeInterval(7))
        turn.apply(.toolCallStarted(index: 0, name: "read_file"), now: start.addingTimeInterval(7))
        turn.apply(.modelCallStarted("step"), now: start.addingTimeInterval(9))
        XCTAssertEqual(turn.items[3].elapsed(now: start.addingTimeInterval(60)), 2, "a call that never ran stops counting at the next model call")
        turn.apply(.check("Checking the page"), now: start.addingTimeInterval(10))
        XCTAssertEqual(turn.status, "Checking", "a check's own label stays on its row")
        XCTAssertEqual(turn.items.last?.text, "Checking the page")
    }

    func testListsAreRealListsWithTheirDepthAndNumbers() {
        let text = "## Plan\n\n1. Read `app.js`\n2. Change **total**\n   - keep the name\n     * and the tests\n   - fix the sum\n3. Run it\n   which takes a while\n\n- one\n+ two\n> quoted\n**Bold** is not a bullet"
        let blocks = MarkdownBlocks.split(text, final: true)
        let lines = blocks.flatMap { ProseLine.parse($0.text) }
        XCTAssertEqual(lines.map(\.kind), [
            .heading(2),
            .item(depth: 0, marker: "1."), .item(depth: 0, marker: "2."), .item(depth: 1, marker: "•"), .item(depth: 2, marker: "•"),
            .item(depth: 1, marker: "•"), .item(depth: 0, marker: "3."),
            .item(depth: 0, marker: "•"), .item(depth: 0, marker: "•"), .quote, .text,
        ])
        XCTAssertEqual(lines[1].text, "Read `app.js`", "inline code is kept for the view to style")
        XCTAssertEqual(lines[2].text, "Change **total**")
        XCTAssertEqual(lines[6].text, "Run it which takes a while", "an indented line continues its item")
        XCTAssertEqual(lines[10].text, "**Bold** is not a bullet")
        // A blank line between items splits the block; a nested item after it is still one level in.
        XCTAssertEqual(ProseLine.parse("  - nested after a gap").map(\.kind), [.item(depth: 1, marker: "•")])
        XCTAssertEqual(ProseLine.listMarker("10) ten")?.0, "10.")
        XCTAssertNil(ProseLine.listMarker("---"))
    }

    func testASessionAnswersTableIsLaidOutOnceItCloses() {
        let answer = "Two files:\n\n| file | lines |\n|---|---|\n| `a.txt` | 3 |\n| b.md | 5 |\n\nThat is all."
        let blocks = MarkdownBlocks.split(answer, final: true)
        XCTAssertEqual(blocks.map(\.kind), [.prose, .table, .prose])
        let table = Tables.find(in: blocks[1].text).first
        XCTAssertEqual(table?.headers, ["file", "lines"])
        XCTAssertEqual(table?.rows.count, 2)
        // While it streams the table is held as text, then laid out once a line that is not a row follows it.
        let streaming = MarkdownBlocks.split(String(answer.prefix(answer.count - 15)))
        XCTAssertEqual(streaming.last?.kind, .table)
        XCTAssertEqual(streaming.last?.closed, false)
    }

    // MARK: Markdown as it streams

    func testBlocksCloseAsTextFollowsThem() {
        var blocks = MarkdownBlocks.split("Intro line\n\n| a | b |\n|---|---|\n| 1 | 2 |\n")
        XCTAssertEqual(blocks.map(\.kind), [.prose, .table])
        XCTAssertEqual(blocks.map(\.closed), [true, false], "a table stays open until a line that is not a row")
        blocks = MarkdownBlocks.split("Intro line\n\n| a | b |\n|---|---|\n| 1 | 2 |\nAfter")
        XCTAssertEqual(blocks.map(\.kind), [.prose, .table, .prose])
        XCTAssertEqual(blocks.map(\.closed), [true, true, false])
        blocks = MarkdownBlocks.split("```swift\nlet a = 1\n")
        XCTAssertEqual(blocks.first?.kind, .code)
        XCTAssertEqual(blocks.first?.language, "swift")
        XCTAssertEqual(blocks.first?.closed, false)
        XCTAssertEqual(MarkdownBlocks.split("```\nx\n```\nok", final: true).map(\.closed), [true, true])
    }

    func testTheTerminalGetsEachLineAsItCompletesAndFencesAndTablesWhole() {
        var lines = StreamLines()
        XCTAssertEqual(lines.feed("Hello wor"), [])
        XCTAssertEqual(lines.tail, "Hello wor")
        XCTAssertEqual(lines.feed("ld\nNext"), [["Hello world"]])
        XCTAssertEqual(lines.feed("\n```\ncode\n"), [["Next"]])
        XCTAssertTrue(lines.holding, "an open fence is held back")
        XCTAssertEqual(lines.feed("```\n| a |\n|---|\n"), [["```", "code", "```"]])
        XCTAssertEqual(lines.feed("| 1 |\nDone"), [])
        XCTAssertEqual(lines.finish(), [["| a |", "|---|", "| 1 |"], ["Done"]])
        var long = StreamLines()
        _ = long.feed("one two three four five six seven eight nine ten eleven twelve")
        XCTAssertEqual(long.takeRows(25), ["one two three four five", "six seven eight nine ten"], "a long line joins the output a row at a time")
        XCTAssertEqual(long.tail, "eleven twelve")
    }

    // MARK: a streamed run, end to end

    /// The proof the spec asks for: text is there within a frame of arriving, the tool row shows before the call's
    /// arguments finish, the preamble is still there at the end, items are only appended or updated, and the
    /// terminal writes the answer as it streams rather than in one burst.
    func testAStreamedRunShowsEachPieceAsItArrives() async throws {
        let server = try StreamingStubServer()
        defer { server.stop() }
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-live-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: base) }
        let folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        // The GPU turn file and the model's track record go to this test's own data folder.
        setenv("MASON_DATA_HOME", base.appendingPathComponent("home").path, 1)
        defer { unsetenv("MASON_DATA_HOME") }
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .reviewEdits)
        let model = try OpenAIClient(ModelEndpoint(url: server.url, model: "stub"))

        final class Record: @unchecked Sendable {
            let lock = NSLock()
            var events: [(at: Date, event: AgentEvent)] = []
            func add(_ event: AgentEvent) { lock.lock(); events.append((Date(), event)); lock.unlock() }
        }
        let record = Record()
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: record.add)
        agent.stepLimit = 4
        agent.timeLimit = 60
        await agent.run(&session, request: "Make the page")
        XCTAssertEqual(session.state, "Completed", session.detail)
        let events = record.events

        // First text within one frame (33 ms) of the server sending it, with room for a busy test machine.
        let firstText = try XCTUnwrap(events.first { if case .text = $0.event { return true } else { return false } })
        let sent = try XCTUnwrap(server.mark("preamble"))
        XCTAssertLessThan(firstText.at.timeIntervalSince(sent), 0.25, "text is reported as it arrives")

        // The tool row shows before the call's arguments finish.
        let started = try XCTUnwrap(events.first { if case .toolCallStarted = $0.event { return true } else { return false } })
        let argumentsEnd = try XCTUnwrap(server.mark("arguments end"))
        XCTAssertLessThan(started.at, argumentsEnd.addingTimeInterval(-0.5), "the row is there while the model still writes the call")
        XCTAssertTrue(events.contains { if case .reasoning = $0.event { return true } else { return false } })

        // Replayed frame by frame, the live turn only ever appends or updates items, and keeps the preamble.
        var turn = LiveTurn()
        var closed: [Int: LiveItem] = [:]
        var frameStart = events.first?.at ?? Date()
        for (at, event) in events {
            turn.apply(event, now: at)
            if at.timeIntervalSince(frameStart) >= 1.0 / 30.0 {
                frameStart = at
                for item in turn.items where !item.open {
                    if let before = closed[item.id] { XCTAssertEqual(before, item, "a closed item never changes") }
                    closed[item.id] = item
                }
            }
        }
        turn.finish()
        XCTAssertEqual(turn.items.first { $0.kind == .text }?.text, StreamingStubServer.preamble, "the preamble stays in the thread")
        XCTAssertEqual(turn.items.first { $0.kind == .tool }?.text, "Writing index.html · 61 lines")
        XCTAssertEqual(turn.lastText?.text, StreamingStubServer.answer)
        XCTAssertEqual(session.turns.last?.notes?.map(\.text), [StreamingStubServer.preamble], "a finished turn shows it too")
        XCTAssertGreaterThan(session.turns.last?.thought ?? 0, 0)

        // The terminal: answer lines are printed while the answer is still streaming, not in a burst at the end.
        var transcript = LiveTranscript()
        var printedAt: [Date] = []
        for (at, event) in events {
            for output in transcript.take([event], now: at) { if case .lines = output { printedAt.append(at) } }
        }
        let answerEnd = try XCTUnwrap(server.mark("answer end"))
        XCTAssertGreaterThan(printedAt.filter { $0 < answerEnd.addingTimeInterval(-0.2) }.count, 3, "answer lines join the output as they complete")
    }
}
