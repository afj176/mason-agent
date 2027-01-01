import Foundation
import XCTest
@testable import MasonCore

/// docs/design/agent-loop.md §16: what a model thought goes back with its earlier replies when its template keeps it, and gives
/// way before anything else when the context fills up.
final class KeptThinkingTests: XCTestCase {
    /// A scripted model whose template keeps earlier thinking.
    private final class ThinkingModel: ChatModel {
        let name = "scripted"
        var replies: [ModelReply], seen: [[ChatMessage]] = [], keeps: Bool, window: Int?
        init(_ replies: [ModelReply], keeps: Bool = true, window: Int? = nil) { self.replies = replies; self.keeps = keeps; self.window = window }
        func contextWindow() async -> Int? { window }
        func keepsThinking() async -> Bool { keeps }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            seen.append(messages)
            guard !replies.isEmpty else { throw MasonError("The script ran out of replies.") }
            return replies.removeFirst()
        }
    }
    private var folder: URL!, home: URL!
    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("kept-thinking-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "alpha\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    private func thoughts(_ messages: [ChatMessage]) -> Int { messages.filter { $0.reasoning?.isEmpty == false }.count }

    func testItGoesBackOnlyWhenTheTemplateKeepsIt() async throws {
        for native in [true, false] {
            for keeps in [true, false] {
                let server = try AskedServer { request in
                    if request.path == "/props" { return .init(200, #"{"chat_template_caps": {"supports_preserve_reasoning": \#(keeps)}, "default_generation_settings": {"n_ctx": 8192}}"#) }
                    guard request.path == "/v1/chat/completions" else { return .init(404, "{}") }
                    if !native, request.json["tools"] != nil { return .init(400, #"{"error": "tools are not supported"}"#) }
                    return .init(200, OddReplyTests.wire(#"{"delta":{"content":"Done."},"finish_reason":"stop"}"#) + "data: [DONE]\n\n", headers: ["Content-Type": "text/event-stream"])
                }
                defer { server.stop() }
                let client = try OpenAIClient(ModelEndpoint(url: server.url + "/", model: "nova"))
                let says = await client.keepsThinking(), window = await client.contextWindow()
                XCTAssertEqual(says, keeps); XCTAssertEqual(window, 8192)
                let call = ToolCall(id: "c1", name: "read_file", arguments: #"{"path": "a.txt"}"#)
                let messages = [ChatMessage(role: "system", content: "sys"), ChatMessage(role: "user", content: "Check a.txt"),
                                ChatMessage(role: "assistant", content: "", toolCalls: [call], reasoning: "I should read a.txt."), ChatMessage(role: "tool", content: "alpha", toolCallId: "c1")]
                _ = try await client.complete(messages: messages, tools: [ToolSpec(name: "read_file", description: "Reads a file.", parameters: [:])]) { _ in }
                let sent = try XCTUnwrap(server.requests.last { $0.path == "/v1/chat/completions" }?.json["messages"] as? [[String: Any]])
                let back = sent.map { $0["reasoning_content"] as? String }
                XCTAssertEqual(back, [nil, nil, keeps ? "I should read a.txt." : nil, nil], "native \(native), keeps \(keeps)")
            }
        }
    }

    func testARunSendsItWithTheNextStep() async throws {
        for keeps in [true, false] {
            let store = try SessionStore(home: home)
            var session = Session(workspace: folder.path); session.permission = .readOnly
            var look = ModelReply(text: ""), answer = ModelReply(text: "It says alpha.")
            look.toolCalls = [ToolCall(id: "c1", name: "read_file", arguments: #"{"path": "a.txt"}"#)]
            look.reasoning = "I should read a.txt."; answer.reasoning = "It says alpha."
            let model = ThinkingModel([look, answer], keeps: keeps)
            let agent = Agent(store: store, model: model, approve: { _ in false }, emit: { _ in })
            await agent.run(&session, request: "What does a.txt say?")
            XCTAssertEqual(model.seen.count, 2)
            XCTAssertEqual(thoughts(model.seen.last ?? []), keeps ? 1 : 0)
            XCTAssertEqual(thoughts(session.messages), keeps ? 2 : 0)
            let saved = try JSONDecoder().decode(Session.self, from: JSONEncoder().encode(session))
            XCTAssertEqual(thoughts(saved.messages), keeps ? 2 : 0)
            XCTAssertTrue(session.turns.last?.reasoning?.contains("I should read a.txt.") == true, "either way the thread shows it")
        }
    }

    private func long(steps: Int, thinking: Int, result: Int) -> Session {
        var session = Session(workspace: folder.path)
        session.messages = [ChatMessage(role: "system", content: "sys"), ChatMessage(role: "user", content: "Count the lines.")]
        for index in 0..<steps {
            let id = "c\(index)"
            session.messages.append(ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: id, name: "read_file", arguments: #"{"path": "a.txt"}"#)],
                                                reasoning: thinking == 0 ? nil : String(repeating: "t", count: thinking)))
            session.messages.append(ChatMessage(role: "tool", content: String(repeating: "x", count: result), toolCallId: id))
        }
        PromptSize.count(PromptSize.tokens(session.messages), &session)
        return session
    }

    func testOldThinkingGivesWayFirst() async throws {
        XCTAssertEqual(Compacted(at: 0, before: 900, after: 500, thinking: true).line, "Cleared old thinking to make room")
        var light = long(steps: 20, thinking: 4000, result: 200)
        let window = Int(Double(light.promptTokens ?? 0) / 0.8), quiet = ThinkingModel([])
        let done = try await Compaction.makeRoom(&light, model: quiet, keep: 6, window: window)
        let left = thoughts(light.messages)
        XCTAssertEqual(done, "thinking"); XCTAssertTrue(quiet.seen.isEmpty)
        XCTAssertGreaterThan(left, 1); XCTAssertLessThan(left, 20)
        XCTAssertTrue(light.messages.filter { $0.role == "assistant" }.suffix(left).allSatisfy { $0.reasoning != nil }, "the newest stays")
        XCTAssertFalse(light.messages.contains { $0.content.hasPrefix("[Cleared") }, "no result was cleared")
        let share = Double(PromptSize.tokens(light.messages)) / Double(window)
        XCTAssertLessThan(share, 0.6); XCTAssertGreaterThan(share, 0.5, "no more than it takes")

        // When that is not enough, old results are cleared as well. The newest thought stays.
        var heavy = long(steps: 20, thinking: 400, result: 4000)
        let both = try await Compaction.makeRoom(&heavy, model: quiet, keep: 6, window: Int(Double(heavy.promptTokens ?? 0) / 0.8))
        XCTAssertEqual(both, "cleared"); XCTAssertEqual(thoughts(heavy.messages), 1)

        // A model that is not sent its thinking is shortened as before.
        var other = long(steps: 20, thinking: 400, result: 4000)
        let plain = try await Compaction.makeRoom(&other, model: ThinkingModel([], keeps: false), keep: 6, window: Int(Double(other.promptTokens ?? 0) / 0.8))
        XCTAssertEqual(plain, "cleared"); XCTAssertEqual(thoughts(other.messages), 20)

        // One thought can be longer than a small context. It does not stop the run.
        var tiny = long(steps: 1, thinking: 24_000, result: 200)
        _ = try await Compaction.makeRoom(&tiny, model: quiet, keep: 6, window: 4096)
        XCTAssertEqual(thoughts(tiny.messages), 0)
    }
}
