import XCTest
@testable import MasonCore

/// A long chat is shortened and goes on (docs/design/review-fixes.md §25): every question is answered, with one more
/// request for each at most, what the user said is still known at the end, and nothing leaves the conversation.
final class ChatShorteningTests: XCTestCase {
    var home: URL!
    var store: ChatStore!
    override func setUpWithError() throws {
        home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-long-chat-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        store = try ChatStore(home: home)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: home) }

    static func prose(_ seed: Int, _ words: Int) -> String {
        let all = ["river", "stone", "garden", "window", "morning", "letter", "bridge", "market", "winter", "harbour", "silver", "travel", "copper", "island", "forest"]
        var state = UInt64(bitPattern: Int64(seed)) &* 6_364_136_223_846_793_005 &+ 1_442_695_040_888_963_407
        return (0..<words).map { index in
            state = state &* 6_364_136_223_846_793_005 &+ 1_442_695_040_888_963_407
            return all[Int(state >> 33) % all.count] + (index % 12 == 11 ? "." : "")
        }.joined(separator: " ")
    }

    /// A model with a context of its own. It counts every prompt, with its tools, and turns down what does not fit beside
    /// the answer's limit, as llama.cpp does. A # takes as much as eight letters.
    final class SmallModel: ChatModel {
        let name = "small"
        let size: Int
        /// Whether it says how large its context is.
        var says = true
        /// Whether it counts the prompts it reads.
        var tells = true
        /// Whether it has started its reply when it turns a prompt down.
        var begins = false
        /// The most tokens an answer may take.
        var output = 1
        /// Whether its template keeps what it thought in earlier answers.
        var keeps = false
        private(set) var seen: [[ChatMessage]] = [], counts: [Int] = [], summaries: [Int] = [], turnedDown = 0
        /// Its notes hold every part number and name that stands in what it was given.
        var notes: (String) throws -> ModelReply = { text in
            let found = (try? NSRegularExpression(pattern: "Part [0-9]+|Zoë Müller"))?.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap { Range($0.range, in: text).map { String(text[$0]) } } ?? []
            return ModelReply(text: "Exact facts: " + found.reduce(into: []) { if !$0.contains($1) { $0.append($1) } }.joined(separator: ", ") + ".\nDecisions and progress: none.\nOpen tasks: none.")
        }
        var answer: (Int) -> ModelReply = { ModelReply(text: "Answer. " + ChatShorteningTests.prose($0, 320)) }
        init(_ size: Int) { self.size = size }
        func contextWindow() async -> Int? { says ? size : nil }
        func keepsThinking() async -> Bool { keeps }
        static func all(_ messages: [ChatMessage]) -> String { messages.map(\.content).joined(separator: "\n") }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            let all = SmallModel.all(messages)
            var letters = all.utf8.count + ContextWindowTests.letters(tools)
            if keeps { for message in messages { letters += message.reasoning?.utf8.count ?? 0 } }
            letters += all.utf8.filter { $0 == UInt8(ascii: "#") }.count * 7
            for call in messages.flatMap({ $0.toolCalls ?? [] }) { letters += call.name.utf8.count + call.arguments.utf8.count }
            let prompt = letters * 10 / 37, notes = ModelPurpose.current == "digest"
            let most = ModelPurpose.maxTokens ?? (notes ? 1 : output)
            guard prompt + most <= size else {
                turnedDown += 1
                let said = "the request (\(prompt) tokens) exceeds the available context size (\(size) tokens), try increasing it"
                throw begins ? ServerWords.reported(said) : MasonError.http(400, "The model server returned HTTP 400. " + said)
            }
            seen.append(messages); counts.append(prompt)
            if notes { summaries.append(seen.count - 1); return try self.notes(SmallModel.all(messages)) }
            var reply = answer(seen.count)
            if tells { reply.promptTokens = prompt }
            if !reply.text.isEmpty { onText(reply.text) }
            return reply
        }
        /// Everything the model read in its last request.
        var last: String { SmallModel.all(seen.last ?? []) }
    }

    /// Sends one message, as the app and the command line do, and returns what the user was told about it.
    @discardableResult
    func ask(_ chat: inout ChatConversation, _ text: String, _ model: SmallModel, tools: ChatTools? = nil) async throws -> [String] {
        var told: [String] = []
        try await Chat.stream(&chat, text: text, model: model, store: store, tools: tools) { event in
            if case .compacted(let mark) = event { told.append(mark.line) }
        }
        return told
    }
    func grown(_ exchanges: Int, _ words: Int) throws -> ChatConversation {
        var chat = try store.create()
        chat.title = "Long"
        chat.messages = [ChatMessage(role: "system", content: "Rules.")]
        for index in 1...max(1, exchanges) where exchanges > 0 {
            chat.messages.append(ChatMessage(role: "user", content: "Question \(index). Part \(1000 + index). " + Self.prose(index, words / 4)))
            chat.messages.append(ChatMessage(role: "assistant", content: Self.prose(-index, words)))
        }
        return chat
    }
    private static func question(_ number: Int) -> String { "Question \(number). Part \(1000 + number). " + (number == 1 ? "I am Zoë Müller. " : "") + prose(number, 40) }

    /// Twenty questions, one after another: what was told, the most requests one of them took, and what went wrong.
    func twenty(_ chat: inout ChatConversation, _ model: SmallModel, tools: ChatTools? = nil) async -> (told: [String], most: Int, problem: String?) {
        var told: [String] = [], most = 0
        for number in 1...20 {
            let sent = model.seen.count
            do { told += try await ask(&chat, Self.question(number), model, tools: tools) }
            catch { return (told, most, "question \(number): " + ((error as? MasonError)?.description ?? "\(error)")) }
            most = max(most, model.seen.count - sent)
        }
        return (told, most, nil)
    }
    private func parts(_ numbers: ClosedRange<Int>, in text: String) -> [Int] { numbers.filter { !text.contains("Part \($0)") } }

    // MARK: what the model thought (docs/design/agent-loop.md §16)

    private static func thoughts(_ messages: [ChatMessage]) -> [String] { messages.compactMap(\.reasoning) }

    func testThinkingGoesBackOnlyWhenTheTemplateKeepsIt() async throws {
        for keeps in [true, false] {
            var chat = try store.create()
            let model = SmallModel(8_192)
            model.keeps = keeps
            model.answer = { number in var reply = ModelReply(text: "Answer \(number)."); reply.reasoning = "Thought \(number)."; return reply }
            _ = try await ask(&chat, "One.", model)
            _ = try await ask(&chat, "Two.", model)
            XCTAssertEqual(Self.thoughts(model.seen[1]), keeps ? ["Thought 1."] : [])
            XCTAssertEqual(Self.thoughts(chat.messages), ["Thought 1.", "Thought 2."], "it stays in the conversation")
        }
    }

    func testOldThinkingGivesWayBeforeAnythingThatWasSaid() async throws {
        // Ten answers with thoughts of about 600 tokens: some of them are enough.
        var chat = try grown(10, 60)
        for index in chat.messages.indices where chat.messages[index].role == "assistant" { chat.messages[index].reasoning = "Thought \(index / 2). " + Self.prose(index, 400) }
        let model = SmallModel(8_192)
        model.keeps = true
        let told = try await ask(&chat, "And now?", model)
        let kept = Self.thoughts(model.seen[0]).count
        XCTAssertTrue(told.isEmpty && model.summaries.isEmpty, "\(told)")
        XCTAssertTrue((1..<10).contains(kept), "\(kept) of 10")
        XCTAssertTrue(Self.thoughts(model.seen[0]).last?.hasPrefix("Thought 10.") == true, "the newest stay")
        XCTAssertEqual(model.seen[0].count, 22, "every message still goes")
        XCTAssertLessThan(model.counts[0] * 100, model.size * 62)
        // The next question starts from the same place, so the server knows the prompt's beginning.
        let from = chat.thinkingFrom
        _ = try await ask(&chat, "And then?", model)
        XCTAssertEqual(chat.thinkingFrom, from)
        XCTAssertEqual(try ChatStore(home: home).conversations.first { $0.id == chat.id }?.thinkingFrom, from)

        // Where the messages alone fill the context all of it goes, and then the older messages are summarized.
        var long = try grown(10, 500)
        for index in long.messages.indices where long.messages[index].role == "assistant" { long.messages[index].reasoning = "Thought." }
        _ = try await ask(&long, "And now?", model)
        XCTAssertEqual(model.summaries.count, 1)
        XCTAssertEqual(Self.thoughts(model.seen.last ?? []), [])
        XCTAssertEqual(Self.thoughts(long.messages).count, 10, "the conversation keeps it")
    }

    func testAFullChatThatMayNotBeShortenedGivesUpItsThinking() async throws {
        var chat = try grown(4, 60)
        chat.automaticCompaction = false
        for index in chat.messages.indices where chat.messages[index].role == "assistant" { chat.messages[index].reasoning = Self.prose(index, 2_000) }
        let model = SmallModel(8_192)
        model.keeps = true
        _ = try await ask(&chat, "And now?", model)
        XCTAssertEqual(model.seen[0].count, 10)
        XCTAssertTrue(model.summaries.isEmpty)
    }

    // MARK: twenty questions in a small context

    func testTwentyQuestionsInASmallContextAreAllAnswered() async throws {
        var chat = try store.create()
        let model = SmallModel(8_192)
        let (told, most, problem) = await twenty(&chat, model)
        XCTAssertNil(problem)
        XCTAssertLessThanOrEqual(most, 2, "one more request for a message at most")
        XCTAssertTrue((2...5).contains(model.summaries.count), "\(model.summaries.count) summaries for twenty questions")
        XCTAssertEqual(model.turnedDown, 0, "no prompt goes over the context")
        XCTAssertEqual(parts(1001...1020, in: model.last), [], "every part number since the first question still reaches the model")
        XCTAssertTrue(model.last.contains("Zoë Müller"))
        XCTAssertFalse(model.summaries.contains { SmallModel.all(model.seen[$0]).contains("\\u00") }, "a name keeps its letters in the request for a summary")
        XCTAssertTrue(told.allSatisfy { $0.hasPrefix("Context compacted") }, "\(told)")
        for (index, count) in model.counts.enumerated() where !model.summaries.contains(index) { XCTAssertLessThan(count * 100, model.size * 77, "a chat is shortened at three quarters, as a coding session is") }
        XCTAssertTrue(model.last.hasSuffix(Self.question(20)), "the new question goes as it is")
        XCTAssertTrue(model.last.contains(chat.messages[chat.messages.count - 3].content), "and so does the last answer")
        // What the user sees.
        XCTAssertEqual(chat.messages.filter { $0.role == "user" }.map(\.content), (1...20).map(Self.question), "every message stays in the conversation, as it was typed")
        XCTAssertEqual(chat.messages.filter { $0.role == "assistant" }.count, 20)
        XCTAssertEqual(try ChatStore(home: home).conversations.first { $0.id == chat.id }?.messages.count, 41, "also when it is opened again")
    }

    func testAModelThatWritesNoSummaryStillAnswers() async throws {
        let ways: [(String, (String) throws -> ModelReply)] = [
            ("writes nothing", { _ in ModelReply(text: "") }),
            ("only thinks", { _ in var reply = ModelReply(text: ""); reply.reasoning = "The notes should hold …"; return reply }),
            ("is cut off", { _ in var error = MasonError.unavailable("The model server's reply stopped before it ended."); error.incomplete = true; throw error }),
            ("answers with an error", { _ in throw MasonError.http(500, "The model server returned HTTP 500. out of memory") }),
        ]
        for (how, notes) in ways {
            var chat = try store.create()
            let model = SmallModel(8_192)
            model.notes = notes
            let (told, most, problem) = await twenty(&chat, model)
            XCTAssertNil(problem, how)
            XCTAssertLessThanOrEqual(most, 2, how)
            XCTAssertEqual(model.turnedDown, 0, how)
            XCTAssertEqual(parts(1012...1020, in: model.last), [], "the user's own words stand in for the summary: " + how)
            XCTAssertTrue(told.contains("The model wrote no summary of the older messages, so it got only what you wrote in them. They stay in the conversation."), how + ": \(told)")
            XCTAssertEqual(chat.messages.filter { $0.role == "user" }.count, 20, how)
        }
    }

    func testAfterAMissingSummaryTheNextOneCoversEverything() async throws {
        var chat = try store.create()
        let model = SmallModel(8_192), good = model.notes
        var asked = 0
        model.notes = { asked += 1; return asked == 1 ? ModelReply(text: "") : try good($0) }
        let (_, _, problem) = await twenty(&chat, model)
        XCTAssertNil(problem)
        XCTAssertGreaterThan(asked, 1)
        XCTAssertEqual(parts(1001...1020, in: model.last), [])
    }

    func testLongerQuestionsAndAnswersGoOnToo() async throws {
        let sizes: [(context: Int, question: Int, answer: Int, tells: Bool, writes: Bool)] = [
            (8_192, 1_000, 1_000, true, true), (4_096, 20, 130, true, true), (8_192, 40, 440, false, true), (8_192, 460, 440, true, false),
        ]
        for given in sizes {
            var chat = try store.create()
            let model = SmallModel(given.context)
            model.tells = given.tells
            if !given.writes { model.notes = { _ in ModelReply(text: "") } }
            model.answer = { ModelReply(text: "Answer. " + Self.prose($0, given.answer)) }
            for number in 1...20 { try await ask(&chat, "Question \(number). " + Self.prose(number, given.question), model) }
            XCTAssertEqual(model.turnedDown, 0, "\(given)")
            XCTAssertFalse(model.summaries.isEmpty, "\(given)")
            XCTAssertEqual(chat.messages.filter { $0.role == "assistant" }.count, 20, "\(given)")
            XCTAssertTrue(model.last.hasSuffix(Self.prose(20, given.question)), "\(given)")
        }
    }

    // MARK: a question that was never answered

    func testAQuestionThatWasStoppedIsJoinedByTheNextOne() async throws {
        var chat = try grown(1, 50)
        chat.messages.append(ChatMessage(role: "user", content: "Stopped before it was answered."))
        let model = SmallModel(8_192)
        try await ask(&chat, "And this one?", model)
        XCTAssertEqual(model.seen.last?.last?.content, "Stopped before it was answered.\n\nAnd this one?")
        XCTAssertEqual(chat.messages.map(\.role), ["system", "user", "assistant", "user", "assistant"])
    }

    /// An earlier version left it there, or the chat goes on with a smaller model.
    func testAQuestionTooLongForTheModelDoesNotStopTheNextOnes() async throws {
        for exchanges in [6, 0] {
            for says in [true, false] {
                let how = "\(exchanges) exchanges before it, a server that " + (says ? "says" : "does not say") + " how large its context is"
                var chat = try grown(exchanges, 150)
                let long = "Part 9000. " + Self.prose(6, 6_000)
                chat.messages.append(ChatMessage(role: "user", content: long))
                let model = SmallModel(8_192)
                model.says = says
                try await ask(&chat, "Never mind. What is next?", model)
                XCTAssertTrue(model.last.hasSuffix("Never mind. What is next?"), how)
                XCTAssertLessThanOrEqual(model.turnedDown, says ? 0 : 2, how)
                XCTAssertEqual(chat.messages.suffix(3).map(\.role), ["user", "user", "assistant"], how)
                XCTAssertEqual(chat.messages[chat.messages.count - 3].content, long, how + ": it stays in the conversation")
                let before = model.turnedDown
                model.says = true
                try await ask(&chat, "And then?", model)
                XCTAssertTrue(model.last.hasSuffix("And then?") && model.last.contains("Never mind."), how)
                XCTAssertEqual(model.turnedDown, before, how)
            }
        }
        // A model with room for it gets the two as one, so turns keep alternating.
        var chat = try grown(1, 50)
        chat.messages += [ChatMessage(role: "user", content: "One."), ChatMessage(role: "user", content: "Two."), ChatMessage(role: "assistant", content: "Yes.")]
        let large = SmallModel(262_144)
        try await ask(&chat, "Three.", large)
        XCTAssertEqual(large.seen[0].map(\.role), ["system", "user", "assistant", "user", "assistant", "user"])
        XCTAssertEqual(large.seen[0][3].content, "One.\n\nTwo.")
    }

    // MARK: long messages

    func testAMessageThatFillsTheContextIsSentAlone() async throws {
        var chat = try grown(6, 150)
        let model = SmallModel(8_192), big = "Part 77. " + Self.prose(5, 3_800)
        let told = try await ask(&chat, big, model)
        XCTAssertEqual(model.seen.count, 1, "no summary is asked for")
        XCTAssertGreaterThan(model.counts[0] * 100, model.size * 75)
        XCTAssertTrue(model.last.hasSuffix(big))
        XCTAssertEqual(told, ["This message fills most of the context, so it was sent without the earlier ones. They stay in the conversation."])
        XCTAssertEqual(chat.messages.count, 15)
        // The next short question has room for the earlier ones again.
        try await ask(&chat, "And now?", model)
        XCTAssertEqual(model.turnedDown, 0)
        XCTAssertTrue(model.last.contains("Part 1006"))
    }

    func testAMessageThatCannotFitGoesBackToTheUser() async throws {
        var chat = try grown(6, 150)
        try store.save(chat)
        let model = SmallModel(8_192), before = chat.messages.map(\.content), kept = chat
        do {
            try await ask(&chat, Self.prose(6, 6_000), model)
            XCTFail("it cannot be sent")
        } catch {
            let said = (error as? MasonError)?.description ?? ""
            XCTAssertTrue(said.contains("Shorten it or its attachments, or load a larger context."), said)
        }
        XCTAssertEqual(chat.messages.dropFirst().map(\.content), Array(before.dropFirst()), "it does not stand in the way of the next message")
        XCTAssertFalse(Chat.took(before: kept, after: store.conversations.first { $0.id == chat.id }), "the app puts it back into the box")
        XCTAssertEqual(model.seen.count, 0)
        try await ask(&chat, "A short one.", model)
        XCTAssertTrue(model.last.hasSuffix("A short one."))
        // The same as the first message of a chat.
        var fresh = try store.create()
        do { try await ask(&fresh, Self.prose(6, 6_000), model); XCTFail("it cannot be sent") } catch {}
        try await ask(&fresh, "Hello?", model)
        XCTAssertEqual(model.seen.last?.dropFirst().map(\.content), ["Hello?"])
        XCTAssertEqual(fresh.title, "Hello?")
    }

    func testALongAnswerIsWholeWhenTheNextQuestionIsAboutIt() async throws {
        var chat = try grown(8, 150)
        let long = Self.prose(9, 2_600) + " The end."
        chat.messages += [ChatMessage(role: "user", content: "Write it all out."), ChatMessage(role: "assistant", content: long)]
        let model = SmallModel(8_192)
        try await ask(&chat, "Now shorter, please.", model)
        XCTAssertTrue(model.last.contains(long))
        XCTAssertEqual(model.turnedDown, 0)
    }

    func testTheAnswersOwnLimitKeepsItsRoom() async throws {
        var chat = try grown(6, 150)
        chat.maxTokens = 4_000
        let model = SmallModel(8_192)
        model.output = 4_000
        try await ask(&chat, "Short question.", model)
        XCTAssertEqual(model.turnedDown, 0)
        XCTAssertLessThanOrEqual(model.counts.last ?? 0, 4_192)
    }

    // MARK: turned off

    func testWithShorteningOffAFullChatStopsAndTheMessageGoesBack() async throws {
        var chat = try grown(40, 200)
        chat.automaticCompaction = false
        let model = SmallModel(8_192), count = chat.messages.count
        do { try await ask(&chat, "Go on.", model); XCTFail("a full chat stops") }
        catch { XCTAssertTrue((error as? MasonError)?.description.contains("full") == true, "\(error)") }
        XCTAssertEqual(model.seen.count, 0)
        XCTAssertEqual(chat.messages.count, count)
    }

    // MARK: another context

    func testAChatGoesWholeToALargeContextAndOnInASmallOne() async throws {
        var chat = try grown(400, 200)
        let large = SmallModel(262_144)
        try await ask(&chat, "Go on.", large)
        XCTAssertEqual(large.seen.count, 1)
        XCTAssertEqual(large.seen[0].count, 802, "a chat of 800 messages goes whole to a model with room for it")
        let small = SmallModel(4_096)
        try await ask(&chat, "And now?", small)
        XCTAssertEqual(small.seen.count, 2, "one summary")
        XCTAssertEqual(small.turnedDown, 0)
        XCTAssertTrue(SmallModel.all(small.seen[0]).contains("Part 1398"), "the newest messages are in that summary")
        XCTAssertEqual(chat.messages.count, 805)
    }

    func testAServerThatDoesNotSayHowLargeItsContextIs() async throws {
        let model = SmallModel(1_048_576)
        model.says = false
        var chat = try grown(225, 30)
        let told = try await ask(&chat, "Go on.", model)
        XCTAssertEqual(model.seen.count, 1)
        XCTAssertLessThanOrEqual(model.last.components(separatedBy: "Question ").count, 201)
        XCTAssertTrue(model.last.contains("Part 1225"))
        XCTAssertTrue(told.first?.hasPrefix("This connection does not say how large its context is, so Mason sends at most 400 messages") == true, "\(told)")
        chat = try grown(30, 30)
        let nothing = try await ask(&chat, "Go on.", model)
        XCTAssertEqual(nothing, [])
        XCTAssertEqual(model.seen.last?.count, 62, "a shorter chat goes whole")
        // One that turns the prompt down has said it, in place of a reply or inside one.
        for begins in [false, true] {
            let small = SmallModel(8_192)
            small.says = false
            small.begins = begins
            chat = try grown(60, 200)
            try await ask(&chat, "Go on.", small)
            XCTAssertEqual(small.turnedDown, 1)
            XCTAssertTrue(small.last.hasSuffix("Go on.") && small.last.contains("Part 1060"))
            XCTAssertEqual(chat.messages.count, 123)
        }
    }

    // MARK: tools take room too

    /// A message that takes more tokens than its length says is found too long after a summary was written. There is no
    /// second summary: what fits beside the first one goes along, and what does not is told.
    func testAMessageFoundTooLongAfterASummaryAsksForNoSecondOne() async throws {
        let dense = String(repeating: "#", count: 3_000) + " What is this?"
        for writes in [true, false] {
            var chat = try grown(12, 400)
            let model = SmallModel(8_192)
            if !writes { model.notes = { _ in ModelReply(text: "") } }
            let told = try await ask(&chat, dense, model)
            XCTAssertEqual(model.summaries.count, 1, "one more request for a message at most")
            XCTAssertEqual(model.turnedDown, 1)
            XCTAssertEqual(model.seen.count, 2)
            XCTAssertTrue(model.last.hasSuffix(dense))
            XCTAssertTrue(model.last.contains(writes ? "Exact facts: Part 1001" : "The model wrote no summary of these messages."), "the summary goes along")
            XCTAssertTrue(model.last.contains("Part 1012"), "and so does the last exchange")
            if writes { XCTAssertFalse(model.last.contains("Part 1011")) }
            XCTAssertEqual(told.last, writes ? "Some earlier messages did not fit beside this one, so it was sent without them. They stay in the conversation." : ChatContext.noSummary)
            XCTAssertEqual(chat.contextNote, told.last)
            XCTAssertEqual(chat.messages.count, 27, "nothing leaves the conversation")
        }
    }

    func testToolsAreCounted() async throws {
        var chat = try store.create()
        let model = SmallModel(6_000)
        let (_, most, problem) = await twenty(&chat, model, tools: ChatTools(home: home, approve: { _ in .no }))
        XCTAssertNil(problem)
        XCTAssertEqual(model.turnedDown, 0)
        XCTAssertLessThanOrEqual(most, 2)
    }

    func testLongPagesReadForOneAnswerFitTheContext() async throws {
        let web = FakeWeb()
        web.page("https://pages.example.com/long", Self.prose(1, 9_000), type: "text/plain")
        let tools = ChatTools(home: home, approve: { _ in .once })
        tools.webTransport = web
        tools.webResolve = { _ in [[93, 184, 216, 34]] }
        var chat = try grown(4, 200)
        let model = SmallModel(8_192)
        model.answer = { number in
            guard number <= 6 else { return ModelReply(text: "Read.") }
            return ModelReply(toolCalls: [ToolCall(id: "p\(number)", name: "web_fetch", arguments: CutOffReplyTests.json(["url": "https://pages.example.com/long", "offset": number * 1_000] as [String: Any]))])
        }
        try await ask(&chat, "Read the whole page.", model, tools: tools)
        XCTAssertEqual(chat.messages.last?.content, "Read.")
        XCTAssertEqual(model.turnedDown, 0, "\(model.counts)")
        XCTAssertEqual(chat.steps?.count, 6)
    }
}
