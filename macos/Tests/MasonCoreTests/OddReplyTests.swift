import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §7: an odd reply doesn't end a run when it can be read. A call without a name is left out, one
/// without an id gets one, calls stay apart whatever numbers the server gives them, the first 32 run, and a broken
/// character becomes �.
final class OddReplyTests: XCTestCase {
    static let done = "data: [DONE]\n\n", read = #"{"path":"a.txt"}"#, other = #"{"path":"b.txt"}"#
    /// One choice as it stands on the wire.
    static func wire(_ choice: String) -> String { "data: {\"choices\":[" + choice + "]}\n\n" }
    static func calls(_ pieces: String..., finish: String = "null") -> String {
        wire("{\"index\":0,\"delta\":{\"tool_calls\":[" + pieces.joined(separator: ",") + "]},\"finish_reason\":" + finish + "}")
    }
    static let end = wire(#"{"index":0,"delta":{},"finish_reason":"tool_calls"}"#) + done
    /// A piece of a call. What is empty is left out, and the number stands there as it is given.
    static func piece(_ number: String, _ id: String, _ name: String, _ arguments: String) -> String {
        let numbered = number.isEmpty ? "" : "\"index\":" + number + ","
        let identified = id.isEmpty ? "" : "\"id\":\"" + id + "\","
        let named = name.isEmpty ? "" : "\"name\":\"" + name + "\","
        return "{" + numbered + identified + "\"type\":\"function\",\"function\":{" + named + "\"arguments\":" + CutOffReplyTests.json(arguments) + "}}"
    }
    /// What is read from a stream: its calls, its text and its thinking, or what was wrong with it.
    func reads(_ stream: String, _ expected: String, _ how: String, line: UInt = #line) {
        var assembler = StreamAssembler(), text = "", said = ""
        do {
            for line in stream.components(separatedBy: "\n") { text += try assembler.feed(line: line) ?? "" }
            let reply = assembler.finish()
            let calls = reply.toolCalls.map { $0.id + ":" + $0.name + $0.arguments }.joined(separator: " ")
            said = calls + "|" + reply.text + "|" + reply.reasoning + (assembler.ended ? "" : " cut")
        } catch { said = "\(error)" }
        XCTAssertEqual(said, expected, how, line: line)
    }

    func testCallsStayApartWhateverNumbersAndIdsTheyHave() {
        let first = "a:read_file" + Self.read, second = "b:list_files{}"
        reads(Self.calls(Self.piece("0", "a", "read_file", Self.read), Self.piece("1", "b", "", "{}"), Self.piece("2", "c", " ", "{}")) + Self.end, first + "||", "without a name")
        reads(Self.calls(Self.piece("0", "", "read_file", Self.read), Self.piece("1", "", "list_files", "{}")) + Self.end, "call_0:read_file" + Self.read + " call_1:list_files{}||", "without ids")
        reads(Self.calls(Self.piece("0", "a", "read_file", Self.read)) + Self.calls(Self.piece("0", "b", "list_files", "{}")) + Self.end, first + " " + second + "||", "all numbered 0")
        let twice = "call_0:read_file" + Self.read + " call_1:read_file" + Self.other + "||"
        reads(Self.calls(Self.piece("0", "", "read_file", Self.read)) + Self.calls(Self.piece("0", "", "read_file", Self.other)) + Self.end, twice, "all numbered 0, without ids")
        reads(Self.calls(Self.piece("", "", "read_file", Self.read), Self.piece("", "", "read_file", Self.other)) + Self.end, twice, "without numbers and ids")
        reads(Self.calls(Self.piece("3", "a", "read_file", Self.read), Self.piece("null", "b", "list_files", "{}")) + Self.end, first + " " + second + "||", "null as the number")
        reads(Self.calls(Self.piece("\"0\"", "a", "read_file", Self.read), Self.piece("\"1\"", "b", "list_files", "{}")) + Self.end, first + " " + second + "||", "text as the number")
        reads(Self.calls("null", Self.piece("0", "a", "read_file", Self.read)) + Self.end, first + "||", "with a piece that is none")
    }

    func testOneCallInPiecesStaysOne() {
        let whole = "a:read_file" + Self.read + "||", half = "{\"path\":", rest = "\"a.txt\"}"
        reads(Self.calls(Self.piece("0", "a", "read_file", half)) + Self.calls(Self.piece("0", "", "", rest)) + Self.end, whole, "as most servers send it")
        reads(Self.calls(Self.piece("0", "a", "read_file", half)) + Self.calls(Self.piece("0", "b", "", rest)) + Self.end, whole, "a new id with every piece")
        reads(Self.calls(Self.piece("0", "a", "read_file", half)) + Self.calls(Self.piece("0", "", "read_file", rest)) + Self.end, whole, "its name said again")
        reads(Self.calls(Self.piece("0", "a", "read_", "")) + Self.calls(Self.piece("0", "", "file", Self.read)) + Self.end, whole, "its name in two parts")
        reads(Self.calls(Self.piece("", "a", "read_file", half)) + Self.calls(Self.piece("", "", "", rest)) + Self.end, whole, "without a number")
        reads(Self.calls(#"{"index":0,"id":"a","type":"","function":{"name":"read_file","arguments":"# + Self.read + "}}") + Self.end, whole, "its arguments as an object")
    }

    func testTheFirst32CallsOfAReplyRun() throws {
        for (sent, run) in [(20, 20), (40, 32)] {
            // Different files: the same call many times is a loop.
            let files = (0..<sent).map { "{\"path\":\"\($0).txt\"}" }
            let pieces = files.enumerated().map { Self.piece("\($0)", "c\($0)", "read_file", $1) }
            var assembler = StreamAssembler(), shown: [Int] = []
            for delta in try assembler.deltas(line: Self.wire("{\"delta\":{\"tool_calls\":[" + pieces.joined(separator: ",") + "]}}")) {
                if case .toolCallStarted(let index, _) = delta { shown.append(index) }
            }
            XCTAssertEqual(assembler.finish().toolCalls.map(\.id), (0..<run).map { "c\($0)" })
            XCTAssertEqual(shown, Array(0..<run), "no more are shown while they arrive")
            let written = files.map { "<tool_call>{\"name\":\"read_file\",\"arguments\":" + $0 + "}</tool_call>\n" }.joined()
            XCTAssertEqual(ToolCallRecovery.recoverAll(from: written, tools: Agent.tools).calls.count, run, "written as text")
        }
    }

    func testARunWorksThroughSuchReplies() async throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-odd-reply-" + UUID().uuidString), project = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: base) }
        try "alpha\n".write(to: project.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        var replies = [
            Self.calls(Self.piece("null", "", "read_file", Self.read), Self.piece("null", "", "list_files", "{}"), finish: "\"function_call\"") + Self.done,
            Self.calls(Self.piece("0", "", "write_file", #"{"path":"b.txt","content":"one\n"}"#), Self.piece("0", "", "write_file", #"{"path":"c.txt","content":"two \ud83d\n"}"#), finish: "\"eos\"") + Self.done,
            Self.wire(#"{"delta":{"content":"Written."},"finish_reason":"end_turn"}"#),
        ]
        let server = try AskedServer { request in
            guard request.path.hasSuffix("/chat/completions"), !replies.isEmpty else { return .init(404) }
            return .init(200, replies.removeFirst(), headers: ["Content-Type": "text/event-stream"])
        }
        defer { server.stop() }
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        var session = try store.create(workspace: try Workspace(path: project.path).root.path, permission: .workspaceEdits)
        await Agent(store: store, model: try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")), approve: { _ in true }, emit: { _ in }).run(&session, request: "Write b.txt and c.txt.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.turns.last?.answer, "Written.")
        XCTAssertEqual(session.activities.map { $0.tool + " " + $0.state.rawValue }, ["read_file completed", "list_files completed", "write_file completed", "write_file completed"])
        for (name, text) in [("b.txt", "one\n"), ("c.txt", "two \u{FFFD}\n")] { XCTAssertEqual(try? String(contentsOf: project.appendingPathComponent(name), encoding: .utf8), text) }
    }

    func testTheEndOfAReplyAndItsThinking() {
        for word in ["eos", "content_filter", "end_turn"] { reads(Self.wire(#"{"delta":{"content":"Hello."},"finish_reason":""# + word + "\"}"), "|Hello.|", word) }
        reads(Self.wire(#"{"delta":{"content":"Hel"},"finish_reason":""}"#) + Self.wire(#"{"delta":{"content":"lo."},"finish_reason":"stop"}"#) + Self.done, "|Hello.|", "an empty finish word")
        reads(Self.wire(#"{"delta":{"content":"Hel"},"finish_reason":""}"#), "|Hel| cut", "an empty finish word says nothing")
        reads(Self.wire(#"{"delta":null}"#) + Self.wire("null") + "data: ping\n\ndata: \"\"\n\ndata: null\n\n" + Self.wire(#"{"delta":{"content":"Hello.","tool_calls":{}},"finish_reason":"stop"}"#) + Self.done, "|Hello.|", "signs of life")
        reads(Self.wire(#"{"delta":{"reasoning_content":"hm","reasoning":"hm"}}"#) + Self.wire(#"{"delta":{"reasoning_content":"","reasoning":", so"}}"#) + Self.wire(#"{"delta":{"content":"Hello."},"finish_reason":"stop"}"#), "|Hello.|hm, so", "thinking under both names")
    }

    func testNoPieceOfAReplyDisappears() {
        reads(Self.wire(#"{"delta":{"content":"Hel"}}"#) + "data: {\"choices\":[{\"index\":0,\"del\n\n" + Self.wire(#"{"delta":{"content":"lo."},"finish_reason":"stop"}"#) + Self.done, "A part of the model server's reply could not be read.", "a piece that can't be read")
        reads(Self.wire(#"{"delta":{"content":"hi \ud83d"}}"#) + Self.wire(#"{"delta":{"content":"\ude00 \ud83d\ude00 \\ud83d"},"finish_reason":"stop"}"#) + Self.done, "|hi \u{FFFD}\u{FFFD} 😀 \\ud83d|", "half a character")
        reads(Self.wire(#"{"delta":{"content":"Hello."},"finish_reason":"stop"}"#) + "data: {\"usage\":{\n\n" + Self.done, "|Hello.|", "half a piece behind the end")
        // In the arguments of a call, and in a call written as text.
        let path = "{\"path\":\"a\\ud83d.txt\"}"
        let written = ToolCallRecovery.recoverAll(from: "<tool_call>{\"name\":\"read_file\",\"arguments\":" + path + "}</tool_call>", tools: Agent.tools)
        for arguments in [WrittenJSON.arguments(path)?.json, written.calls.first?.arguments] {
            XCTAssertEqual(arguments.flatMap(WrittenJSON.object)?["path"] as? String, "a\u{FFFD}.txt")
        }
        XCTAssertEqual(WrittenJSON.mended(#"{"a":"\uD83D\uDE00\ud83d\\ud83d\u00e9\ude00\ud8"}"#), #"{"a":"\uD83D\uDE00\ufffd\\ud83d\u00e9\ufffd\ud8"}"#, "whole characters and written escapes stay")
    }
}
