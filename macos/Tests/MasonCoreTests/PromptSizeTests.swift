import XCTest
@testable import MasonCore

/// How Mason knows how large a prompt is, and what a chat says about how it was sent (docs/design/review-fixes.md §9, §25).
final class PromptSizeTests: XCTestCase {
    func testWhatServersSayAboutAPromptThatDoesNotFit() {
        func refused(_ status: Int = 400, _ answer: String) -> MasonError {
            var error = MasonError.http(status, "The model server returned HTTP \(status).")
            error.answer = answer
            return error
        }
        let answers: [(String, PromptSize.Refusal)] = [
            (#"{"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error","n_prompt_tokens":9000,"n_ctx":8192}}"#, PromptSize.Refusal(prompt: 9000, window: 8192)),
            (#"{"error":{"message":"This model's maximum context length is 8192 tokens. However, your messages resulted in 9000 tokens.","code":"context_length_exceeded"}}"#, .init(prompt: 9000, window: 8192)),
            (#"{"object":"error","message":"This model's maximum context length is 32,768 tokens. However, you requested 40,000 tokens (39,000 in the messages, 1,000 in the completion)."}"#, .init(prompt: 40_000, window: 32_768)),
            ("Trying to keep the first 5000 tokens when context the overflows. However, the model is loaded with context length of only 4096 tokens, which is not enough.", .init(prompt: 5000, window: 4096)),
            ("the request (9000 tokens) exceeds the available context size (8192 tokens), try increasing it", .init(prompt: 9000, window: 8192)),
            ("This model's maximum context length is 8192 tokens. Please shorten the messages.", .init(window: 8192)),
            (#"{"error":"Prompt is too long for the context"}"#, .init()),
            (#"{"object":"error","message":"This model's maximum context length is 65,536 tokens. However, your request has 90,000 input tokens. Please reduce the length of the input messages."}"#, .init(prompt: 90_000, window: 65_536)),
            ("The input (90000 tokens) is longer than the model's context length (65536 tokens).", .init(prompt: 90_000, window: 65_536)),
            ("Input length (90000 tokens) exceeds the maximum allowed length (65536 tokens). Use a shorter input.", .init(prompt: 90_000, window: 65_536)),
            ("'max_tokens' is too large: 8192. This model's maximum context length is 65536 tokens and your request has 60000 input tokens.", .init(window: 65_536)),
            (#"{"error":{"message":"exceeds the context","n_prompt_tokens":"many","n_ctx":-5}}"#, .init()),
            (#"{"error":{"message":"exceeds the context","n_prompt_tokens":-3,"n_ctx":8192}}"#, .init(window: 8192)),
            ("The context length 99999999999999999999 is exceeded.", .init()),
        ]
        for (answer, expected) in answers { XCTAssertEqual(PromptSize.refusal(refused(400, answer)), expected, answer) }
        XCTAssertEqual(PromptSize.refusal(refused(413, "Prompt is too long for the context")), PromptSize.Refusal())
        // Some servers start the reply and say it there.
        XCTAssertEqual(PromptSize.refusal(ServerWords.reported("the request exceeds the available context size (8192 tokens), try increasing it")), PromptSize.Refusal(window: 8192))
        for answer in [#"{"error":"messages must alternate in this context"}"#, "out of memory", "Failed to parse tool call arguments as JSON", ""] { XCTAssertNil(PromptSize.refusal(refused(400, answer)), answer) }
        XCTAssertNil(PromptSize.refusal(refused(429, "Your context quota is exceeded.")), "too many requests")
        XCTAssertNil(PromptSize.refusal(ServerWords.reported("out of memory")))
        XCTAssertNil(PromptSize.refusal(MasonError("The context size is exceeded.")), "only an answer of the server counts")
        XCTAssertNil(PromptSize.refusal(CancellationError()))
    }

    /// While a session is shortened its size is reckoned from the last count.
    func testWhatIsLeftAfterClearingIsMeasured() {
        var session = Session(workspace: "/tmp")
        let read = String(repeating: "1 ", count: 2_000)
        session.messages = [ChatMessage(role: "system", content: "Rules."), ChatMessage(role: "user", content: String(repeating: "word ", count: 1_600))]
        session.promptTokens = 6_000; session.countedMessages = 2
        let tool = ToolSpec(name: "look", description: String(repeating: "about ", count: 1_300), parameters: [:])
        session.messages += (0..<2).map { ChatMessage(role: "tool", content: read, toolCallId: "\($0)") }
        let measure = PromptSize.Measure(session, tools: [tool])
        // 8,000 characters of messages and 7,800 of tools were 6,000 tokens. The two results take a token for 2.5 characters.
        XCTAssertEqual(Double(measure.next(session.messages)), 6_000 + 3_200, accuracy: 40)
        session.messages[2].content = ""
        XCTAssertEqual(Double(measure.next(session.messages)), 6_000 + 1_600, accuracy: 40, "one result less")
        session.messages[1].content = ""
        XCTAssertEqual(Double(measure.next(session.messages)), 3_000 + 1_600, accuracy: 60, "the tools stay as large as they are")
        // A server that counted twice the usual: so do the results.
        session.promptTokens = 12_000
        session.messages[1].content = String(repeating: "word ", count: 1_600)
        XCTAssertEqual(Double(PromptSize.Measure(session, tools: [tool]).next(session.messages)), 12_000 + 3_000, accuracy: 60)
    }

    func testASessionOfAnEarlierVersionIsMeasuredFromItsLastAnswer() {
        var session = Session(workspace: "/tmp")
        session.messages = [ChatMessage(role: "system", content: "Rules."), ChatMessage(role: "user", content: String(repeating: "x", count: 4_000)),
                            ChatMessage(role: "assistant", content: String(repeating: "y", count: 400)), ChatMessage(role: "user", content: String(repeating: "z", count: 800))]
        session.promptTokens = 5_000
        XCTAssertEqual(PromptSize.next(session), 5_300)
        session.countedMessages = 3
        XCTAssertEqual(PromptSize.next(session), 5_200)
        session.countedMessages = 9
        XCTAssertEqual(PromptSize.next(session), 1_301, "a count of messages that are gone says nothing")
    }

    func testWithoutACountAllThatIsSentIsReckoned() {
        var session = Session(workspace: "/tmp")
        session.messages = [ChatMessage(role: "system", content: String(repeating: "r", count: 2_000)), ChatMessage(role: "user", content: String(repeating: "x", count: 4_000))]
        let tool = ToolSpec(name: "look", description: String(repeating: "about ", count: 1_000), parameters: [:])
        // 12,000 characters with the tool, three a token as long as no server has counted.
        XCTAssertEqual(Double(PromptSize.next(session, tools: [tool])), 4_000, accuracy: 10)
        PromptSize.count(2_500, &session)
        XCTAssertEqual(PromptSize.next(session, tools: [tool]), 2_500)
        session.promptTokens = nil
        XCTAssertEqual(Double(PromptSize.next(session, tools: [tool])), 3_000, accuracy: 10, "after a summary, with a server that counts")
        PromptSize.count(2_500, &session)
        PromptSize.count(nil, &session)
        XCTAssertNil(session.promptTokens, "a reply without a count takes the old one away")
        XCTAssertEqual(Double(PromptSize.next(session, tools: [tool])), 4_000, accuracy: 10)
        // While it is shortened it is measured alike.
        let measure = PromptSize.Measure(session, tools: [tool])
        XCTAssertEqual(Double(measure.next(session.messages)), 4_000, accuracy: 10)
        XCTAssertEqual(Double(measure.usual(session.messages)), 4_000, accuracy: 10)
        session.messages[1].content = ""
        XCTAssertEqual(Double(measure.next(session.messages)), 2_667, accuracy: 10)
    }

    // MARK: the line under a chat

    func testTheLineUnderAChatSaysWhatTheModelDoesNotRead() throws {
        var chat = ChatConversation()
        chat.messages = [ChatMessage(role: "system", content: "Rules."), ChatMessage(role: "user", content: "One"), ChatMessage(role: "assistant", content: "", toolCalls: []),
                         ChatMessage(role: "tool", content: "A page"), ChatMessage(role: "assistant", content: "1"), ChatMessage(role: "user", content: "Two"), ChatMessage(role: "assistant", content: "2")]
        XCTAssertNil(chat.contextNote)
        chat.summary = ChatSummary(covered: 5, text: "Notes.", words: ["One"])
        XCTAssertEqual(chat.contextNote, "The 2 oldest messages are summarized for the model. They stay in the conversation.")
        let kept = try JSONDecoder().decode(ChatConversation.self, from: JSONEncoder().encode(chat))
        XCTAssertEqual(kept, chat)
        chat.notice = ChatContext.fillsMost
        XCTAssertEqual(chat.contextNote, ChatContext.fillsMost, "what was left out of the last message comes first")
        chat.messages.append(ChatMessage(role: "user", content: "Three"))
        XCTAssertNil(chat.contextNote, "it was about the last answer")
        chat.messages.removeLast()
        chat.notice = nil
        chat.summary?.covered = 40
        XCTAssertNil(chat.contextNote)
    }

    /// Version 2.38.2 put its summary into the user's next message and moved the replaced ones aside.
    func testAChatOfAnEarlierVersionGoesOn() async throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-older-chat-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: home) }
        let store = try ChatStore(home: home)
        var chat = try store.create()
        chat.messages = [ChatMessage(role: "system", content: "Rules."),
                         ChatMessage(role: "user", content: Compaction.heading + "\nThe user is called Zoë.\n\nWhat is next?"), ChatMessage(role: "assistant", content: "This.")]
        chat.archived = [ChatMessage(role: "user", content: "I am Zoë."), ChatMessage(role: "assistant", content: "Hello.")]
        chat.compactions = 1; chat.promptTokens = 300
        let model = ScriptedModel([ModelReply(text: "Yes.", promptTokens: 320)])
        model.window = 4_096
        try await Chat.send(&chat, text: "Go on.", model: model, store: store) { _ in }
        XCTAssertEqual(model.seen.count, 1)
        XCTAssertTrue(model.seen[0][1].content.contains("The user is called Zoë."), "its summary still reaches the model")
        XCTAssertEqual(chat.archived?.count, 2)
        XCTAssertEqual(chat.promptTokens, 320)
        XCTAssertEqual(ChatContext.words(chat.messages[1...], letters: 1_000), ["Go on."], "and is not taken for the user's own words")
    }

    func testTheUsersWordsAreKeptWithoutTheirFiles() {
        func user(_ text: String) -> ChatMessage { ChatMessage(role: "user", content: text) }
        let attached = Chat.compose("Look at this.", attachments: [ChatAttachment(name: "a.txt", content: "secret plan")])
        let messages = [user("First\nof  all."), ChatMessage(role: "assistant", content: "Yes."), user(attached), user(String(repeating: "long ", count: 200))]
        let words = ChatContext.words(messages[...], letters: 1_000)
        XCTAssertEqual(words.prefix(2), ["First of all.", "Look at this."])
        XCTAssertTrue(words[2].count < 460 && words[2].contains("characters left out"), words[2])
        XCTAssertEqual(ChatContext.words(messages[...], letters: 440).count, 1, "the newest have room first")
    }
}
