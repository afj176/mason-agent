import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §7: how a model server's reply ends. Its last line counts without a line break, also when the
/// connection breaks right after it: the reason why the server stopped, the last words of an answer, its end and what was
/// counted. A reply that stopped in the middle is asked for again.
final class StreamEndTests: XCTestCase {
    static let reason = #"{"error":{"message":"CUDA out of memory"}}"#, shown = "The model server reported: CUDA out of memory"
    static let begun = line(#"{"delta":{"content":"It is "}}"#) + "\n\n", whole = line(#"{"delta":{"content":"It is four."}}"#) + "\n\n"
    static let end = line(#"{"delta":{},"finish_reason":"stop"}"#), done = "data: [DONE]"
    static func line(_ choice: String) -> String { "data: {\"choices\":[" + choice + "]}" }

    override func setUp() { super.setUp(); OpenAIClient.backoff = [0, 0] }
    override func tearDown() { OpenAIClient.backoff = [1, 2, 4, 8, 16]; super.tearDown() }

    /// A server whose first reply is this one, whole or with the connection breaking off behind it. Asked again, it says so.
    func server(_ first: String, broken: Bool) throws -> AskedServer {
        var asked = 0
        return try AskedServer { request in
            guard request.path.hasSuffix("/chat/completions") else { return .init(404) }
            asked += 1
            let stream = ["Content-Type": "text/event-stream"]
            if asked > 1 { return .init(200, Self.line(#"{"delta":{"content":"Asked again."},"finish_reason":"stop"}"#) + "\n\n", headers: stream) }
            return .init(200, first, headers: stream, length: broken ? first.utf8.count + 1 : nil)
        }
    }
    func asked(_ server: AskedServer) -> Int { server.requests.filter { $0.path.hasSuffix("/chat/completions") }.count }

    /// Each reply gives these words after one question, however the connection ends.
    func check(_ replies: [(how: String, body: String)], _ expected: String, asked times: Int = 1) async throws {
        for (how, body) in replies {
            for broken in [false, true] {
                let server = try server(body, broken: broken)
                defer { server.stop() }
                let client = try OpenAIClient(ModelEndpoint(url: server.url, model: "stub"))
                var said = ""
                do { said = try await client.stream(messages: [ChatMessage(role: "user", content: "What is two and two?")], tools: []) { _ in }.text } catch { said = "\(error)" }
                let what = how + (broken ? ", then the connection breaks" : "")
                XCTAssertEqual(said, expected, what)
                XCTAssertEqual(asked(server), times, "asked: " + what)
            }
        }
    }

    func testTheServersReasonIsShownWhereverItWritesIt() async throws {
        try await check([
            ("alone", Self.reason), ("with a line break", Self.reason + "\n"), ("with an empty line", Self.reason + "\r\n\r\n"), ("before the closing marker", Self.reason + "\n\n" + Self.done + "\n\n"),
            ("after the first words", Self.begun + Self.reason), ("as an event", Self.begun + "data: " + Self.reason), ("as an older llama.cpp writes it", Self.begun + "error: " + Self.reason),
            ("as a detail", #"{"detail":"CUDA out of memory"}"#), ("on several lines", "{\n  \"error\": {\n    \"message\": \"CUDA out of memory\"\n  }\n}\n"),
        ], Self.shown)
    }

    func testAnAnswerIsWholeWithoutALineBreakAfterItsEnd() async throws {
        try await check([
            ("the last words with their end", Self.begun + Self.line(#"{"delta":{"content":"four."},"finish_reason":"stop"}"#)), ("the end alone", Self.whole + Self.end),
            ("the closing marker", Self.whole + Self.done), ("the closing marker and half a line break", Self.whole + Self.done + "\r"),
            ("after signs of life", "{\"type\":\"ping\"}\n{\"error\":null}\n" + Self.whole + Self.done + "\n\n"),
        ], "It is four.")
    }

    func testAReplyThatStopsInTheMiddleIsAskedForAgain() async throws {
        try await check([
            ("inside the last words", Self.begun + #"data: {"choices":[{"delta":{"content":"fo"#), ("after words without an end", Self.begun + Self.line(#"{"delta":{"content":"four."}}"#)),
            ("inside the end", Self.whole + Self.end.dropLast(12)), ("inside the closing marker", Self.whole + "data: [DO"), ("inside a reason", Self.begun + Self.reason.prefix(30)),
            ("with an end that says nothing", Self.line(#"{"delta":{"content":"It is "},"finish_reason":""}"#) + "\n\n"),
        ], "Asked again.", asked: 2)
    }

    func testWhatWasCountedOnTheLastLineCounts() async throws {
        for broken in [false, true] {
            let server = try server(Self.whole + Self.end + "\n\n" + #"data: {"choices":[],"usage":{"prompt_tokens":7,"completion_tokens":3}}"#, broken: broken)
            defer { server.stop() }
            let reply = try await OpenAIClient(ModelEndpoint(url: server.url, model: "stub")).stream(messages: [ChatMessage(role: "user", content: "What is two and two?")], tools: []) { _ in }
            XCTAssertEqual([reply.promptTokens, reply.completionTokens], [7, 3])
        }
    }

    func testARunAndChatSayWhyTheServerStopped() async throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-stream-end-" + UUID().uuidString), project = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: base) }
        for body in [Self.reason, Self.begun + Self.reason] {
            let first = try server(body, broken: true)
            defer { first.stop() }
            let store = try SessionStore(home: base.appendingPathComponent("home"))
            var session = try store.create(workspace: try Workspace(path: project.path).root.path, permission: .workspaceEdits)
            await Agent(store: store, model: try OpenAIClient(ModelEndpoint(url: first.url, model: "stub")), approve: { _ in true }, emit: { _ in }).run(&session, request: "What is two and two?")
            XCTAssertEqual(session.state, "Failed")
            XCTAssertEqual(session.detail, Self.shown)
            XCTAssertEqual(asked(first), 1)

            let second = try server(body, broken: true)
            defer { second.stop() }
            let chats = try ChatStore(home: base.appendingPathComponent("home"))
            var chat = try chats.create(), said = ""
            do { try await Chat.send(&chat, text: "What is two and two?", model: try OpenAIClient(ModelEndpoint(url: second.url, model: "stub")), store: chats) { _ in } } catch { said = "\(error)" }
            XCTAssertEqual(said, Self.shown)
            XCTAssertEqual(asked(second), 1)
        }
    }
}
