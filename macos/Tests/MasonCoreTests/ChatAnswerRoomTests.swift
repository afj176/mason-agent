import XCTest
@testable import MasonCore

/// What a chat keeps free for the answer when the user has set how long one may be (docs/design/review-fixes.md §9): as
/// much as the limit, up to a quarter of the context. A higher limit costs the chat none of its earlier messages.
final class ChatAnswerRoomTests: XCTestCase {
    typealias SmallModel = ChatShorteningTests.SmallModel
    var home: URL!
    var store: ChatStore!
    override func setUpWithError() throws {
        home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-answer-room-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        store = try ChatStore(home: home)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: home) }

    /// A model that notes the limit that came with each question.
    final class LimitModel: ChatModel {
        let name = "small", inner: SmallModel
        private(set) var limits: [Int?] = []
        init(_ size: Int) { inner = SmallModel(size) }
        func contextWindow() async -> Int? { await inner.contextWindow() }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            if ModelPurpose.current != "digest" { limits.append(ModelPurpose.maxTokens) }
            return try await inner.complete(messages: messages, tools: tools, onText: onText)
        }
    }
    private func ask(_ chat: inout ChatConversation, _ text: String, _ model: ChatModel, tools: ChatTools? = nil) async throws -> [String] {
        var told: [String] = []
        try await Chat.stream(&chat, text: text, model: model, store: store, tools: tools) { event in
            if case .compacted(let mark) = event { told.append(mark.line) }
        }
        return told
    }
    private func grown(_ exchanges: Int, limit: Int?) throws -> ChatConversation {
        var chat = try store.create()
        chat.title = "Long"; chat.maxTokens = limit
        chat.messages = [ChatMessage(role: "system", content: "Rules.")]
        for index in 1...exchanges {
            chat.messages.append(ChatMessage(role: "user", content: "Question \(index). Part \(1000 + index). " + ChatShorteningTests.prose(index, 40)))
            chat.messages.append(ChatMessage(role: "assistant", content: ChatShorteningTests.prose(-index, 150)))
        }
        return chat
    }

    func testAHighLimitLeavesTheEarlierMessagesIn() async throws {
        for limit in [16, 4_096, 7_900, 8_192, 100_000, 1_000_000] {
            var chat = try grown(6, limit: limit)
            let model = LimitModel(8_192)
            let told = try await ask(&chat, "Short question.", model)
            XCTAssertEqual(told, [], "limit \(limit)")
            XCTAssertTrue(model.inner.last.contains("Part 1001"), "limit \(limit): the first message goes along")
            XCTAssertTrue(model.inner.last.hasSuffix("Short question."), "limit \(limit)")
            // What is asked for fits beside the prompt, and is never less than the room.
            let sent = try XCTUnwrap(model.limits.last ?? nil), prompt = try XCTUnwrap(model.inner.counts.last)
            XCTAssertLessThanOrEqual(prompt + sent, 8_192, "limit \(limit)")
            XCTAssertGreaterThanOrEqual(sent, min(limit, 2_048), "limit \(limit)")
            XCTAssertLessThanOrEqual(sent, limit)
            XCTAssertEqual(chat.maxTokens, limit, "the setting stays as it is")
        }
    }

    func testTwentyQuestionsWithAHighLimit() async throws {
        var chat = try grown(1, limit: 100_000)
        let model = SmallModel(8_192)
        var told: [String] = []
        for number in 1...20 {
            let before = model.seen.count
            told += try await ask(&chat, "Question \(number). Part \(2000 + number). " + ChatShorteningTests.prose(number, 40), model)
            XCTAssertLessThanOrEqual(model.seen.count - before, 2, "one more request for a message at most")
        }
        XCTAssertTrue(told.allSatisfy { $0.hasPrefix("Context compacted") }, "\(told)")
        XCTAssertTrue((2...5).contains(model.summaries.count), "\(model.summaries.count) summaries for twenty questions")
        XCTAssertEqual((2001...2020).filter { !model.last.contains("Part \($0)") }, [], "every part number still reaches the model")
    }

    /// Some servers count the limit with the prompt, and Mason only estimates what the prompt takes.
    func testALimitThatDoesNotFitBesideThePromptGivesWayBeforeAMessageDoes() async throws {
        let dense = String(repeating: "#", count: 1_500) + " What is this?"
        for exchanges in [0, 6] {
            var chat = exchanges == 0 ? try store.create() : try grown(exchanges, limit: nil)
            chat.maxTokens = 100_000
            let model = LimitModel(8_192)
            let told = try await ask(&chat, dense, model)
            XCTAssertEqual(told, [])
            XCTAssertEqual(model.inner.turnedDown, 1)
            XCTAssertEqual(model.limits.last, 2_048)
            XCTAssertTrue(model.inner.last.hasSuffix(dense))
            if exchanges > 0 { XCTAssertTrue(model.inner.last.contains("Part 1001"), "the earlier messages stay") }
        }
    }

    func testAMessageThatIsTooLongSaysWhatHelps() async throws {
        let long = ChatShorteningTests.prose(6, 6_000)
        for (limit, words) in [(nil, "Shorten it or its attachments, or load a larger context."), (4_096, "Shorten it or its attachments, choose Automatic output, or load a larger context.")] as [(Int?, String)] {
            for says in [true, false] {
                var chat = try grown(6, limit: limit)
                let model = SmallModel(8_192), before = chat.messages.count
                model.says = says
                do { _ = try await ask(&chat, long, model); XCTFail("it cannot be sent") } catch {
                    let said = (error as? MasonError)?.description ?? "\(error)"
                    XCTAssertTrue(said.hasPrefix("This message does not fit the model's context, even without the earlier ones. \(words) Nothing was removed."), said)
                }
                XCTAssertEqual(chat.messages.count, before)
            }
        }
    }

    /// What tools bring back leaves the answer its room too.
    func testLongPagesLeaveTheAnswerItsRoom() async throws {
        let web = FakeWeb()
        web.page("https://pages.example.com/long", ChatShorteningTests.prose(1, 9_000), type: "text/plain")
        let tools = ChatTools(home: home, approve: { _ in .once })
        tools.webTransport = web
        tools.webResolve = { _ in [[93, 184, 216, 34]] }
        var chat = try grown(2, limit: 2_000)
        let model = SmallModel(8_192)
        model.answer = { number in
            guard number <= 6 else { return ModelReply(text: "Read.") }
            return ModelReply(toolCalls: [ToolCall(id: "p\(number)", name: "web_fetch", arguments: CutOffReplyTests.json(["url": "https://pages.example.com/long", "offset": number * 1_000] as [String: Any]))])
        }
        _ = try await ask(&chat, "Read the whole page.", model, tools: tools)
        XCTAssertEqual(chat.messages.last?.content, "Read.")
        XCTAssertEqual(model.turnedDown, 0, "\(model.counts)")
        XCTAssertLessThanOrEqual(model.counts.max() ?? 0, 8_192 - 2_000)
    }

    func testTheServerGetsTheLimitThatFits() async throws {
        let server = try AskedServer { request in
            if request.path == "/props" { return .init(200, #"{"default_generation_settings": {"n_ctx": 8192}}"#) }
            guard request.path == "/v1/chat/completions" else { return .init(404) }
            return .init(200, "data: {\"choices\":[{\"delta\":{\"content\":\"Yes.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", headers: ["Content-Type": "text/event-stream"])
        }
        defer { server.stop() }
        for (limit, wanted) in [(nil, nil), (900, 900...900), (100_000, 5_000...8_191)] as [(Int?, ClosedRange<Int>?)] {
            var chat = try grown(6, limit: limit)
            _ = try await ask(&chat, "Short question.", try OpenAIClient(ModelEndpoint(url: server.url, model: "small")))
            let sent = server.requests.last { $0.path == "/v1/chat/completions" }?.json["max_tokens"] as? Int
            if let wanted { XCTAssertTrue(wanted.contains(sent ?? 0), "limit \(limit ?? 0): \(sent ?? 0)") } else { XCTAssertNil(sent) }
        }
    }
}
