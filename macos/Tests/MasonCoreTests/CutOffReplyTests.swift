import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §6: a reply can stop in the middle of a tool call. The complete calls before it run; the one
/// it stopped inside of never does, and the model reads why.
final class CutOffReplyTests: XCTestCase {
    static let words = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts: for a long file, write the first part with write_file, then add the rest with edit_file."
    static let half = "from http.server import HTTPServer\n\ndef main():\n    print(\"star", full = "print('small')\n"
    /// The JSON text of a value, as a model writes it.
    static func json(_ value: Any) -> String {
        String(decoding: try! JSONSerialization.data(withJSONObject: value, options: [.fragmentsAllowed, .sortedKeys, .withoutEscapingSlashes]), as: UTF8.self)
    }
    static func write(_ path: String, _ content: String) -> String { "{\"path\":" + json(path) + ",\"content\":" + json(content) + "}" }
    static let halfArguments = "{\"path\":\"server.py\",\"content\":" + json(half).dropLast()

    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-cut-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// One request in a new project, with a model that gives these replies.
    func work(_ replies: [ModelReply]) async throws -> (session: Session, model: ScriptedModel, folder: URL) {
        let folder = base.appendingPathComponent("project-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        let model = ScriptedModel(replies)
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Write server.py.")
        return (session, model, folder)
    }
    func text(_ folder: URL, _ path: String) -> String? { try? String(contentsOf: folder.appendingPathComponent(path), encoding: .utf8) }
    static func calls(_ finish: String?, _ calls: (String, String)...) -> ModelReply {
        ModelReply(toolCalls: calls.map { ToolCall(id: UUID().uuidString, name: $0.0, arguments: $0.1) }, finishReason: finish)
    }
    static func reply(_ message: String, _ calls: [(String, String)]) -> String {
        "{\"version\":2,\"message\":" + json(message) + ",\"tools\":[" + calls.map { "{\"name\":\"\($0.0)\",\"arguments\":\($0.1)}" }.joined(separator: ",") + "]}"
    }

    func testHalfAFileIsNeverSavedHoweverTheCallArrivedAndWhateverTheServerSays() async throws {
        let named = "{\"name\":\"write_file\",\"arguments\":" + Self.halfArguments
        let blocks = "<function=write_file>\n<parameter=path>\nserver.py\n</parameter>\n<parameter=content>\n" + Self.half
        let ways: [(how: String, native: Bool, first: (String?) -> ModelReply)] = [
            ("a native call", true, { Self.calls($0, ("write_file", Self.halfArguments)) }),
            ("a call between markers", true, { ModelReply(text: "Writing it.\n<tool_call>\n" + named, finishReason: $0) }),
            ("a call in a code block", true, { ModelReply(text: "```json\n" + named, finishReason: $0) }),
            ("a function block between markers", true, { ModelReply(text: "<tool_call>\n" + blocks, finishReason: $0) }),
            ("a function block", true, { ModelReply(text: blocks, finishReason: $0) }),
            ("a reply in Mason's JSON format", false, { ModelReply(text: "{\"version\":2,\"message\":\"Writing it.\",\"tools\":[" + named, finishReason: $0) }),
        ]
        for way in ways {
            for finish in ["length", "stop", nil] {
                let what = "\(way.how) that stops in the middle of a file (finish reason \(finish ?? "missing"))"
                let again = Self.write("server.py", Self.full)
                let (session, model, folder) = try await work([
                    way.first(finish),
                    way.native ? Self.calls("tool_calls", ("write_file", again)) : ModelReply(text: Self.reply("", [("write_file", again)]), finishReason: "stop"),
                    ModelReply(text: way.native ? "Wrote a smaller server.py." : Self.reply("Wrote a smaller server.py.", []), finishReason: "stop"),
                ])
                XCTAssertEqual(text(folder, "server.py"), Self.full, what)
                XCTAssertEqual(session.state, "Completed", what)
                XCTAssertEqual(session.turns.last?.answer, "Wrote a smaller server.py.", what)
                XCTAssertEqual(session.activities.map(\.state), [.failed, .completed], what)
                XCTAssertEqual(session.activities.first?.result, Self.words, what)
                XCTAssertEqual(model.seen.count, 3, what)
                XCTAssertTrue(model.seen.count > 1 && model.seen[1].contains { $0.role == "tool" && $0.content.contains(Self.words) }, "the model reads why: " + what)
                XCTAssertFalse(session.messages.contains { ($0.content + ($0.toolCalls ?? []).map(\.arguments).joined()).contains("HTTPServer") }, "half a file stays nowhere in the conversation: " + what)
                XCTAssertFalse((session.turns.last?.notes ?? []).contains { $0.text.contains("HTTPServer") }, "nor in the thread: " + what)
            }
        }
    }

    func testACallThatLacksOnlyItsClosingBracketRunsUnlessTheReplyReachedItsLimit() async throws {
        let bracket = String(Self.write("server.py", Self.full).dropLast())
        for (finish, runs) in [("tool_calls", true), ("length", false)] {
            let (session, _, folder) = try await work([Self.calls(finish, ("write_file", bracket)), ModelReply(text: "Done.", finishReason: "stop")])
            XCTAssertEqual(session.state, "Completed", finish)
            XCTAssertEqual(text(folder, "server.py"), runs ? Self.full : nil, finish)
            XCTAssertEqual(session.activities.first?.state, runs ? .completed : .failed, finish)
        }
    }

    func testCompleteCallsBeforeACutOneRunAndNothingAfterIt() async throws {
        let small = Self.write("a.txt", "one\n"), named = "{\"name\":\"write_file\",\"arguments\":"
        for (how, first, last) in [
            ("native calls", Self.calls("length", ("write_file", small), ("write_file", Self.halfArguments)), "Stopped there."),
            ("calls between markers", ModelReply(text: "<tool_call>\n" + named + small + "}\n</tool_call>\n<tool_call>\n" + named + Self.halfArguments, finishReason: "length"), "Stopped there."),
            ("calls in Mason's JSON format", ModelReply(text: "{\"version\":2,\"message\":\"Two files.\",\"tools\":[" + named + small + "}," + named + Self.halfArguments, finishReason: "length"), Self.reply("Stopped there.", [])),
        ] {
            let (session, _, folder) = try await work([first, ModelReply(text: last, finishReason: "stop")])
            XCTAssertEqual(session.state, "Completed", how)
            XCTAssertEqual(text(folder, "a.txt"), "one\n", how + ": the complete one runs")
            XCTAssertNil(text(folder, "server.py"), how + ": the one the reply stopped inside of does not")
            XCTAssertEqual(session.activities.map(\.state), [.completed, .failed], how)
        }
        let bare = try await work([Self.calls("length", ("list_files", ""), ("list_files", "")), ModelReply(text: "Stopped there.", finishReason: "stop")])
        XCTAssertEqual(bare.session.activities.map(\.state), [.completed, .failed], "a call without arguments counts as complete once another one follows it")
        let broken = try await work([Self.calls("tool_calls", ("write_file", Self.halfArguments), ("write_file", small)), ModelReply(text: "Stopped there.", finishReason: "stop")])
        XCTAssertEqual(broken.session.state, "Completed")
        XCTAssertEqual(broken.session.activities.count, 1)
        XCTAssertNil(text(broken.folder, "a.txt"), "calls after an unfinished one wait")
        XCTAssertTrue(broken.session.messages.contains { $0.role == "tool" && $0.content.hasPrefix("Not run") }, "and get a result that says so")
    }

    func testAFileAboutToolCallsIsSavedWhole() async throws {
        let about = "Write <tool_call>{\"name\":…}</tool_call> or\n```json\n{\"a\":[1,2,]}\n```\n</parameter></function>\nEnd.\n"
        let raw = "Write <tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call> or\n```json\n{\"name\":\"read_file\"}\n```\n</function>\nEnd."
        let call = "{\"name\":\"write_file\",\"arguments\":" + Self.write("calls.md", about) + "}"
        let block = "<function=write_file>\n<parameter=path>\ncalls.md\n</parameter>\n<parameter=content>\n" + raw + "\n</parameter>\n</function>"
        for (how, reply, saved) in [
            ("JSON between markers", "<tool_call>\n" + call + "\n</tool_call>", about),
            ("JSON in a code block", "```json\n" + call + "\n```", about),
            ("JSON alone", call, about),
            ("a function block between markers", "<tool_call>\n" + block + "\n</tool_call>", raw),
            ("a function block", block, raw),
        ] {
            let (_, _, folder) = try await work([ModelReply(text: reply, finishReason: "stop"), ModelReply(text: "Done.", finishReason: "stop")])
            XCTAssertEqual(text(folder, "calls.md"), saved, how)
        }
    }

    /// The whole way from the server: its own finish reason arrives, and a call it stopped inside of is not run.
    func testAStreamThatStopsInsideACallSavesNothing() async throws {
        for finish in ["\"length\"", "\"stop\"", "null"] {
            let pieces = [Self.halfArguments.prefix(30), Self.halfArguments.dropFirst(30)].map(String.init)
            func event(_ delta: String, _ finish: String = "null") -> String { "data: {\"choices\":[{\"index\":0,\"delta\":\(delta),\"finish_reason\":\(finish)}]}\n\n" }
            let first = event("{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"\"}}]}")
                + pieces.map { event("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\(Self.json($0))}}]}") }.joined() + event("{}", finish) + "data: [DONE]\n\n"
            let second = event("{\"content\":\"I could not write it.\"}") + event("{}", "\"stop\"") + "data: [DONE]\n\n"
            var asked = 0
            let server = try AskedServer { request in
                guard request.path.hasSuffix("chat/completions") else { return .init(404) }
                asked += 1
                return .init(200, asked == 1 ? first : second, headers: ["Content-Type": "text/event-stream"])
            }
            defer { server.stop() }
            let folder = base.appendingPathComponent("stream-" + UUID().uuidString)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            let store = try SessionStore(home: base.appendingPathComponent("home"))
            var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
            let model = try OpenAIClient(ModelEndpoint(url: server.url, model: "scripted"))
            await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Write server.py.")
            XCTAssertNil(text(folder, "server.py"), finish)
            XCTAssertEqual(session.activities.map(\.state), [.failed], finish)
            XCTAssertEqual(session.activities.first?.result, Self.words, finish)
            XCTAssertEqual(session.turns.last?.answer, "I could not write it.", finish)
        }
    }

    func testChatDoesNotRunACutCallEither() async throws {
        for (how, first) in [("a native call", Self.calls("length", ("web_search", "{\"query\":\"rain in Ber"))),
                             ("a call written as text", ModelReply(text: "<tool_call>\n{\"name\":\"web_search\",\"arguments\":{\"query\":\"rain in Ber", finishReason: "length"))] {
            let home = base.appendingPathComponent("chat-" + UUID().uuidString), store = try ChatStore(home: home), web = FakeWeb()
            var chat = try store.create(), steps: [ChatStep] = []
            let model = ScriptedModel([first, ModelReply(text: "I could not search.", finishReason: "stop")])
            let tools = ChatTools(home: home, approve: { _ in .once }, onStep: { steps.append($0) })
            tools.webTransport = web
            tools.webResolve = { _ in [[93, 184, 216, 34]] }
            try await Chat.send(&chat, text: "Look it up.", model: model, store: store, tools: tools) { _ in }
            XCTAssertTrue(web.requested.isEmpty && web.sent.isEmpty, "half a question is not looked up: " + how)
            XCTAssertEqual(steps.map(\.outcome), ["not run · the reply was cut off"], how)
            XCTAssertEqual(steps.map(\.state), [.failed], how)
            let why = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts."
            XCTAssertTrue(model.seen.count == 2 && model.seen[1].contains { $0.role == "tool" && $0.content.hasSuffix(why) }, "the model reads why: " + how)
            XCTAssertEqual(chat.messages.last?.content, "I could not search.", how)
            XCTAssertFalse(chat.messages.contains { ($0.content + ($0.toolCalls ?? []).map(\.arguments).joined()).contains("rain in Ber") }, "nor kept: " + how)
        }
    }
}
