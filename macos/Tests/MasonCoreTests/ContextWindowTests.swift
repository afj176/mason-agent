import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §9: the size of the model's context decides when a session is shortened, at three quarters.
/// What came since the server's last count is counted too, no prompt goes over the context, and no count of messages or
/// characters shortens anything earlier.
final class ContextWindowTests: XCTestCase {
    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-context-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// A model that counts every prompt as a server does, with its tools and pictures, and writes a summary when asked.
    final class CountingModel: ChatModel {
        let name = "counting"
        var window: Int?
        /// What the prompt holds beside the messages and tools.
        var fixed = 0
        /// How many characters of text and tools make ten tokens.
        var tenTokens = 37
        /// Whether it turns down a prompt that does not fit, as llama.cpp does, and how often it did.
        var strict = false
        /// Whether it writes the summary it is asked for.
        var writes = true
        /// Whether its replies say how many tokens the prompt took, whether it says how large its context is, and whether it
        /// names the sizes when a prompt does not fit.
        var counts = true, says = true, names = true
        private(set) var refused = 0
        private(set) var prompts: [Int] = [], summaries: [Int] = [], seen: [[ChatMessage]] = []
        private let answer: (Int) -> ModelReply
        init(window: Int?, _ answer: @escaping (Int) -> ModelReply = { _ in ModelReply(text: "Done.") }) {
            self.window = window; self.answer = answer
            Agent.overwriteNeedsSeen = false; Agent.checksAlongside = false
        }
        private func count(_ messages: [ChatMessage], _ tools: [ToolSpec]) -> Int {
            var letters = 0
            for message in messages {
                letters += message.content.utf8.count
                for call in message.toolCalls ?? [] { letters += call.name.utf8.count + call.arguments.utf8.count }
                if let images = message.images { letters += images.count * 3_000 }
            }
            return (letters + ContextWindowTests.letters(tools)) * 10 / tenTokens
        }
        func contextWindow() async -> Int? { says ? window : nil }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            let prompt = count(messages, tools)
            if strict, let window, prompt + fixed > window {
                refused += 1
                if !names { throw MasonError.http(400, "The model server returned HTTP 400. Prompt is too long for the context") }
                throw MasonError.http(400, "The model server returned HTTP 400. the request (\(prompt + fixed) tokens) exceeds the available context size (\(window) tokens), try increasing it")
            }
            if messages.first?.content.contains("You condense a coding session") == true {
                summaries.append(prompt)
                return ModelReply(text: writes ? "## The request\nRead the modules.\n## What's left\nNothing." : "", promptTokens: prompt)
            }
            prompts.append(prompt + fixed); seen.append(messages)
            var reply = answer(prompts.count)
            if counts { reply.promptTokens = prompt + fixed }
            return reply
        }
    }

    func project() throws -> (store: SessionStore, session: Session) {
        let folder = base.appendingPathComponent("project-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for index in 0..<10 { try ContextWindowTests.text(60_000, index).write(to: folder.appendingPathComponent("big\(index).txt"), atomically: true, encoding: .utf8) }
        try "alpha\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits))
    }
    static func letters(_ tools: [ToolSpec]) -> Int {
        var letters = 0
        for tool in tools {
            letters += tool.name.utf8.count + tool.description.utf8.count
            if let parameters = try? JSONSerialization.data(withJSONObject: tool.parameters) { letters += parameters.count }
        }
        return letters
    }
    static func text(_ size: Int, _ seed: Int) -> String {
        String((0...(size / 25)).map { "value_\(seed)_\($0) = \($0 * 7 % 1000)".padding(toLength: 24, withPad: " ", startingAt: 0) + "\n" }.joined().prefix(size))
    }
    /// A session that has read this many files of this size.
    func grown(_ steps: Int, _ size: Int) throws -> (store: SessionStore, session: Session) {
        var (store, session) = try project()
        session.messages = [ChatMessage(role: "system", content: "Rules."), ChatMessage(role: "user", content: "Read the modules.")]
        for index in 0..<steps {
            session.messages.append(ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: "c\(index)", name: "read_file", arguments: "{\"path\":\"module\(index).py\"}")]))
            session.messages.append(ChatMessage(role: "tool", content: ContextWindowTests.text(size, index), toolCallId: "c\(index)"))
        }
        session.messages.append(ChatMessage(role: "assistant", content: "Read."))
        var turn = Turn(request: "Read the modules.", firstActivity: 0)
        turn.answer = "Read."; turn.firstMessage = 1
        session.turns = [turn]
        session.state = "Completed"
        return (store, session)
    }
    func run(_ session: inout Session, _ store: SessionStore, _ model: ChatModel, _ request: String = "Go on.") async {
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: request)
    }
    static func reads(_ files: [String], _ step: Int = 0) -> ModelReply {
        ModelReply(toolCalls: files.enumerated().map { ToolCall(id: "r\(step)-\($0.offset)", name: "read_file", arguments: "{\"path\":\"\($0.element)\"}") })
    }
    private func shortened(_ session: Session) -> Bool { session.turns.last?.compacted?.isEmpty == false }

    // MARK: when

    func testThreeQuartersOfTheContextIsTheOnlyLimit() async throws {
        // How large the second prompt of such a session is.
        var (store, session) = try grown(60, 4_000)
        let roomy = CountingModel(window: 1_048_576)
        await run(&session, store, roomy)
        await run(&session, store, roomy)
        let prompt = roomy.prompts[1]
        XCTAssertFalse(shortened(session))
        for (share, shorter) in [(74, false), (76, true)] {
            var (store, session) = try grown(60, 4_000)
            await run(&session, store, CountingModel(window: 1_048_576))
            let model = CountingModel(window: prompt * 100 / share)
            await run(&session, store, model)
            XCTAssertEqual(session.state, "Completed", session.detail)
            XCTAssertEqual(shortened(session), shorter, "a prompt that fills \(share)% of the context")
        }
    }

    func testManyShortMessagesAreSentAsTheyAre() async throws {
        for window in [262_144, nil] {
            var (store, session) = try grown(300, 600)
            let model = CountingModel(window: window)
            await run(&session, store, model)
            await run(&session, store, model)
            XCTAssertEqual(session.state, "Completed", session.detail)
            XCTAssertFalse(shortened(session), "600 messages that fill \(model.prompts[1] * 100 / 262_144)% of the context")
            XCTAssertTrue(model.summaries.isEmpty)
            XCTAssertGreaterThan(model.seen[1].count, 600)
        }
    }

    func testWhatCameSinceTheLastCountIsCounted() {
        var session = Session(workspace: "/tmp")
        session.messages = [ChatMessage(role: "system", content: "Rules."), ChatMessage(role: "user", content: "Look."),
                            ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: "a", name: "read_file", arguments: "{\"path\":\"a.txt\"}")])]
        session.promptTokens = 6_000
        XCTAssertFalse(Compaction.needed(session, window: 10_000))
        var read = session
        read.messages.append(ChatMessage(role: "tool", content: ContextWindowTests.text(8_000, 1), toolCallId: "a"))
        XCTAssertTrue(Compaction.needed(read, window: 10_000), "a long result")
        var seen = session
        seen.messages.append(ChatMessage(role: "tool", content: "Two pictures.", toolCallId: "a"))
        XCTAssertFalse(Compaction.needed(seen, window: 10_000), "a short one leaves room")
        seen.messages[3].images = ["data:image/png;base64,AAAA", "data:image/png;base64,AAAA"]
        XCTAssertTrue(Compaction.needed(seen, window: 10_000), "pictures")
    }

    // MARK: no prompt goes over the context

    func testTheResultsOfAStepNeverOverfillTheContext() async throws {
        var (store, session) = try project()
        let probe = CountingModel(window: nil)
        await run(&session, store, probe, "Read the files.")
        let files = (0..<10).map { "big\($0).txt" }
        for spare in [6_000, 12_000, 40_000] {
            (store, session) = try project()
            let model = CountingModel(window: probe.prompts[0] + spare) { $0 < 5 ? Self.reads(files, $0) : ModelReply(text: "Done.") }
            // Code and figures take more tokens than prose.
            model.tenTokens = 30
            probe.tenTokens = 30
            await run(&session, store, model, "Read the files.")
            XCTAssertEqual(session.state, "Completed", session.detail)
            XCTAssertLessThanOrEqual(model.prompts.max() ?? 0, model.window ?? 0, "ten files a step with room for \(spare) tokens: \(model.prompts)")
            XCTAssertLessThanOrEqual(model.summaries.max() ?? 0, model.window ?? 0, "summaries: \(model.summaries)")
        }
    }

    /// Ten files read in one reply, each of about 2,000 tokens, in a context of 8,000.
    private func tenFiles() throws -> (store: SessionStore, session: Session, files: [String]) {
        let (store, session) = try project()
        let files = (0..<10).map { "part\($0).txt" }
        for (index, file) in files.enumerated() { try Self.text(7_400, index).write(toFile: session.workspace + "/" + file, atomically: true, encoding: .utf8) }
        return (store, session, files)
    }
    private func everyCallHasItsResult(_ messages: [ChatMessage], _ how: String) {
        let calls = messages.flatMap { $0.toolCalls ?? [] }.map(\.id), results = messages.filter { $0.role == "tool" }
        XCTAssertEqual(calls.count, 10, how)
        XCTAssertEqual(results.compactMap(\.toolCallId), calls, how)
        XCTAssertTrue(results.allSatisfy { !$0.content.isEmpty }, how)
    }

    func testTenFilesReadInOneReplyFitASmallContext() async throws {
        // Prose, code, and figures, which take a token for every two characters.
        for letters in [40, 30, 20] {
            var (store, session, files) = try tenFiles()
            // The model reads the first one again once it sees that it was cleared.
            let model = CountingModel(window: letters == 20 ? 11_000 : 8_000) { $0 == 1 ? Self.reads(files) : $0 == 2 ? Self.reads([files[0]], 1) : ModelReply(text: "Done.") }
            model.tenTokens = letters
            model.strict = true
            await run(&session, store, model, "Read the files.")
            let how = "\(letters) characters for ten tokens: \(model.prompts), \(model.refused) turned down"
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertEqual(session.turns.last?.answer, "Done.", how)
            XCTAssertEqual(model.refused, 0, how)
            guard model.seen.count == 3 else { return XCTFail(how) }
            everyCallHasItsResult(model.seen[1], how)
            let first = model.seen[1].filter { $0.role == "tool" }.map(\.content), then = model.seen[2].last { $0.role == "tool" }?.content ?? ""
            XCTAssertTrue(first[0].hasPrefix("[Cleared to save room: read_file part0.txt, "), how + ": " + first[0])
            XCTAssertTrue(first[9].contains("value_9_1 ") && first[9].contains("Read a smaller range"), how + ": the newest is as it was read")
            XCTAssertGreaterThan(first[9].count, 4_000, how)
            XCTAssertTrue(then.contains("value_0_1 ") && then.count > 4_000, how + ": " + then)
        }
    }

    /// The step was made in a large context, and the run goes on in a small one: nothing older is left to summarize.
    func testAPausedRunGoesOnInAContextSmallerThanItsLastStep() async throws {
        var (store, session, files) = try tenFiles()
        let large = Agent(store: store, model: CountingModel(window: 262_144) { _ in Self.reads(files) }, approve: { _ in true }, emit: { _ in })
        large.stepLimit = 1
        await large.run(&session, request: "Read the files.")
        XCTAssertEqual(session.ending?.code, "step_limit", session.detail)
        let model = CountingModel(window: 10_000)
        model.strict = true
        await run(&session, store, model, "/continue")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.turns.last?.answer, "Done.")
        XCTAssertEqual(model.refused, 0)
        everyCallHasItsResult(session.messages, "\(model.prompts)")
        let results = session.messages.filter { $0.role == "tool" }
        XCTAssertEqual(results.first?.content.hasPrefix("[Cleared to save room: read_file part0.txt, "), true, results.first?.content ?? "")
        XCTAssertGreaterThan(results.last?.content.count ?? 0, 7_400, "the newest results stay as long as they fit")
    }

    func testOneLongResultIsCutToTheSmallerContext() async throws {
        var (store, session) = try project()
        try Self.text(29_000, 3).write(toFile: session.workspace + "/long.txt", atomically: true, encoding: .utf8)
        let large = Agent(store: store, model: CountingModel(window: 262_144) { _ in Self.reads(["long.txt"]) }, approve: { _ in true }, emit: { _ in })
        large.stepLimit = 1
        await large.run(&session, request: "Read the file.")
        XCTAssertGreaterThan(session.messages.last?.content.count ?? 0, 29_000, "whole in the large context")
        let model = CountingModel(window: 8_000)
        model.strict = true
        await run(&session, store, model, "/continue")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.turns.last?.answer, "Done.")
        XCTAssertEqual(model.refused, 0)
        let result = session.messages.last { $0.role == "tool" }?.content ?? ""
        XCTAssertTrue(result.contains("value_3_1 ") && result.contains("characters left out of the middle to fit the model's context. Read a smaller range"), result)
        XCTAssertLessThan(result.count, 4_300)
    }

    func testARequestTooLongForTheContextDoesNotStopTheNextOnes() async throws {
        for writes in [true, false] {
            var (store, session) = try project()
            let model = CountingModel(window: 7_000)
            model.strict = true
            model.writes = writes
            await run(&session, store, model, "Read this:\n" + Self.text(15_800, 1))
            XCTAssertEqual(session.state, "Failed")
            XCTAssertTrue(session.detail.contains("exceeds the available context size"), session.detail)
            let refused = model.refused
            for request in ["Never mind. What is in a.txt?", "And now?"] {
                await run(&session, store, model, request)
                XCTAssertEqual(session.state, "Completed", session.detail)
                XCTAssertEqual(session.turns.last?.answer, "Done.")
                XCTAssertEqual(model.seen.last?.last?.content.hasSuffix(request), true)
            }
            XCTAssertEqual(model.refused, refused, "it is not sent again")
        }
    }

    /// Five long parts of a file at each step: every step fills half of the context.
    func testStepsThatReadALotGoOnWithAndWithoutASummary() async throws {
        for writes in [true, false] {
            var (store, session) = try project()
            try Self.text(376_000, 1).write(toFile: session.workspace + "/long.txt", atomically: true, encoding: .utf8)
            let model = CountingModel(window: 32_768) { step in
                guard step <= 6 else { return ModelReply(text: "Done.") }
                return ModelReply(toolCalls: (0..<5).map { part in
                    let offset = ((step - 1) * 5 + part) * 500 + 1
                    return ToolCall(id: "p\(step)-\(part)", name: "read_file", arguments: "{\"path\":\"long.txt\",\"offset\":\(offset),\"limit\":500}")
                })
            }
            model.strict = true
            model.writes = writes
            await run(&session, store, model, "Read it.")
            let how = (writes ? "with" : "without") + " a summary: \(model.prompts), \(model.summaries.count) summaries"
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertEqual(session.turns.last?.answer, "Done.", how)
            XCTAssertEqual(model.refused, 0, how)
            XCTAssertEqual(session.activities.filter { $0.tool == "read_file" && $0.state == .completed }.count, 30, how)
            XCTAssertTrue(shortened(session), how)
        }
    }

    func testALongSessionGoesOnInASmallContext() async throws {
        var (store, session) = try project()
        let probe = CountingModel(window: nil)
        await run(&session, store, probe)
        (store, session) = try grown(1000, 900)
        await run(&session, store, CountingModel(window: 1_048_576))
        XCTAssertFalse(shortened(session))
        let model = CountingModel(window: probe.prompts[0] + 6_000)
        await run(&session, store, model)
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertTrue(shortened(session))
        XCTAssertTrue((1...66).contains(model.summaries.count), "\(model.summaries.count) requests for a summary")
        XCTAssertLessThanOrEqual((model.prompts + model.summaries).max() ?? 0, model.window ?? 0)
    }

    func testShorteningByHandReadsTheHistoryInPartsThatFit() async throws {
        var (_, session) = try grown(80, 3_000)
        let model = CountingModel(window: 6_000)
        let done = try await Compaction.compact(&session, model: model, keep: 6)
        XCTAssertTrue(done)
        XCTAssertGreaterThan(model.summaries.count, 1)
        XCTAssertLessThanOrEqual(model.summaries.max() ?? 0, 6_000)
    }

    func testTheConversationIsNotShortenedAtEveryStep() async throws {
        var (store, session) = try project()
        let probe = CountingModel(window: nil)
        await run(&session, store, probe)
        // Rules and tools alone fill most of this context, so a summary cannot bring it under three quarters.
        let model = CountingModel(window: 40_000) { $0 <= 14 ? Self.reads(["a.txt"], $0) : ModelReply(text: "Done.") }
        model.fixed = 32_000 - probe.prompts[0]
        await run(&session, store, model)
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertLessThanOrEqual(model.summaries.count, 2, "\(model.prompts.count) steps")
    }

    // MARK: what the model has not answered yet

    private func results(_ messages: [ChatMessage]) -> [String] { messages.filter { $0.role == "tool" }.map(\.content) }

    /// What a prompt holds beside the conversation.
    private func beside() async throws -> Int {
        var (store, session) = try project()
        let probe = CountingModel(window: nil)
        await run(&session, store, probe)
        return probe.prompts[0]
    }

    /// A run that stopped at its step limit after it read a long file, in a context large enough for anything.
    private func paused(after steps: Int, _ size: Int = 4_000) async throws -> (store: SessionStore, session: Session, result: String) {
        var (store, session) = try grown(steps, size)
        try Self.text(29_000, 3).write(toFile: session.workspace + "/long.txt", atomically: true, encoding: .utf8)
        let agent = Agent(store: store, model: CountingModel(window: 262_144) { _ in Self.reads(["long.txt"]) }, approve: { _ in true }, emit: { _ in })
        agent.stepLimit = 1
        await agent.run(&session, request: "Read long.txt.")
        XCTAssertEqual(session.ending?.code, "step_limit", session.detail)
        let result = session.messages.last?.content ?? ""
        XCTAssertGreaterThan(result.count, 29_000)
        return (store, session, result)
    }

    func testEveryFileOfOneReplyIsReadWhenAllOfThemFit() async throws {
        // More files than the results that are never cleared, and as many in prose, which takes fewer tokens than code.
        for (count, letters) in [(10, 37), (8, 40)] {
            func read(_ window: Int) async throws -> (session: Session, model: CountingModel) {
                var (store, session, files) = try tenFiles()
                files = Array(files.prefix(count))
                let model = CountingModel(window: window) { $0 == 1 ? Self.reads(files) : ModelReply(text: "Done.") }
                model.tenTokens = letters
                model.strict = true
                await run(&session, store, model, "Read the files.")
                return (session, model)
            }
            let whole = try await read(262_144).model.prompts[1]
            let (session, model) = try await read(whole * 100 / 83)
            let how = "\(count) files, \(letters) characters for ten tokens: \(model.prompts) of \(model.window ?? 0)"
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            guard model.seen.count == 2 else { return XCTFail(how) }
            let seen = results(model.seen[1])
            XCTAssertEqual(seen.count, count, how)
            XCTAssertEqual(seen.filter { $0.hasPrefix("[Cleared to save room: ") }.count, 0, how)
            XCTAssertEqual(model.prompts[1], whole, how)
            XCTAssertEqual(model.refused, 0, how)
        }
    }

    /// The files of one reply fill 110% of this context.
    func testAsManyFilesOfOneReplyStayAsFit() async throws {
        func read(_ window: Int) async throws -> (session: Session, model: CountingModel) {
            var (store, session, files) = try tenFiles()
            let model = CountingModel(window: window) { $0 == 1 ? Self.reads(files) : ModelReply(text: "Done.") }
            model.strict = true
            await run(&session, store, model, "Read the files.")
            return (session, model)
        }
        let whole = try await read(262_144).model.prompts[1]
        let (session, model) = try await read(whole * 10 / 11)
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(model.refused, 0)
        guard model.seen.count == 2 else { return XCTFail("\(model.prompts)") }
        let cleared = results(model.seen[1]).map { $0.hasPrefix("[Cleared to save room: ") }
        XCTAssertEqual(cleared, [true, true, true] + Array(repeating: false, count: 7), "\(model.prompts) of \(model.window ?? 0)")
    }

    /// The last result takes more than a third of this context, and the user writes on instead of going on with the run.
    func testAResultTheModelHasNotSeenStaysBeforeTheNextMessage() async throws {
        var (store, session, result) = try await paused(after: 6)
        let model = CountingModel(window: try await beside() * 100 / 85 + 12_400)
        model.strict = true
        await run(&session, store, model, "What does it say?")
        let how = "\(model.prompts) of \(model.window ?? 0), \(model.summaries.count) summaries"
        XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
        XCTAssertEqual(model.refused, 0, how)
        XCTAssertEqual(model.summaries.count, 1, how)
        XCTAssertEqual(results(model.seen.first ?? []), [result], how)
    }

    /// Messages sent while a step runs go in after its result, and are part of the next prompt.
    func testAResultTheModelHasNotSeenStaysBeforeMessagesSentMeanwhile() async throws {
        var (store, session) = try grown(7, 7_400)
        try Self.text(29_000, 3).write(toFile: session.workspace + "/long.txt", atomically: true, encoding: .utf8)
        var agent: Agent?
        let model = CountingModel(window: try await beside() + 29_800) { step in
            guard step == 1 else { return ModelReply(text: "Done.") }
            for part in 0..<3 { try? agent?.sendWhileRunning(Self.text(15_900, part), steer: true) }
            return Self.reads(["long.txt"])
        }
        model.strict = true
        agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent?.run(&session, request: "Read long.txt.")
        let how = "\(model.prompts) of \(model.window ?? 0), \(model.summaries.count) summaries"
        XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
        XCTAssertEqual(model.refused, 0, how)
        guard model.seen.count == 2 else { return XCTFail(how) }
        let seen = results(model.seen[1])
        XCTAssertEqual(seen.count, 1, how)
        XCTAssertEqual(seen.last?.contains("value_3_1 "), true, how)
        XCTAssertGreaterThan(seen.last?.count ?? 0, 12_000, how + ": as it was read")
        XCTAssertEqual(model.seen[1].last?.content.contains("value_2_1 "), true, how)
    }

    func testShorteningByHandLeavesAResultTheModelHasNotSeen() async throws {
        var (_, session, result) = try await paused(after: 6)
        let done = try await Compaction.compact(&session, model: CountingModel(window: 262_144), keep: 0)
        XCTAssertTrue(done)
        XCTAssertEqual(session.messages.map(\.role), ["system", "user", "assistant", "tool"])
        XCTAssertEqual(session.messages.last?.content, result)
        XCTAssertNil(session.pendingNote)
    }

    func testARequestTooLongBehindAnUnreadResultDoesNotStopTheNextOnes() async throws {
        for writes in [true, false] {
            var (store, session, _) = try await paused(after: 0)
            let model = CountingModel(window: try await beside() + 4_000)
            model.strict = true
            model.writes = writes
            await run(&session, store, model, "Read this:\n" + Self.text(15_800, 1))
            XCTAssertEqual(session.state, "Failed")
            XCTAssertTrue(session.detail.contains("exceeds the available context size"), session.detail)
            let refused = model.refused
            for request in ["Never mind. What is in a.txt?", "And now?"] {
                await run(&session, store, model, request)
                let how = (writes ? "with" : "without") + " a summary, \(request) \(model.prompts) of \(model.window ?? 0)"
                XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
                XCTAssertEqual(session.turns.last?.answer, "Done.", how)
            }
            XCTAssertEqual(model.refused, refused, "it is not sent again")
        }
    }

    func testWhereWhatTheModelHasNotAnsweredBegins() {
        let user = ChatMessage(role: "user", content: "Go on."), answer = ChatMessage(role: "assistant", content: "Done.")
        let nothing = ChatMessage(role: "assistant", content: " \n"), result = ChatMessage(role: "tool", content: "1", toolCallId: "a")
        let calls = ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: "a", name: "read_file", arguments: "{}"), ToolCall(id: "b", name: "read_file", arguments: "{}")])
        func begins(_ messages: [ChatMessage], request: Int?) -> Int {
            var session = Session(workspace: "/tmp")
            session.messages = [ChatMessage(role: "system", content: "Rules.")] + messages
            session.turns = [Turn(request: "Go on.", firstActivity: 0)]
            session.turns[0].firstMessage = request
            return Compaction.unanswered(session)
        }
        // The request, when no result is waiting.
        XCTAssertEqual(begins([user], request: 1), 1)
        XCTAssertEqual(begins([user, answer, user], request: 3), 3)
        XCTAssertEqual(begins([user, user], request: 2), 2)
        XCTAssertEqual(begins([user, nothing, user], request: 1), 1)
        XCTAssertEqual(begins([user, calls, result, answer, user], request: 1), 5)
        // Else the calls.
        XCTAssertEqual(begins([user, calls, result, result], request: 1), 2)
        XCTAssertEqual(begins([user, calls, result, result, user], request: 1), 2)
        XCTAssertEqual(begins([user, calls, result, result, user], request: 5), 2)
        XCTAssertEqual(begins([user, calls, result, nothing, user], request: 1), 2)
        // The newest message always stays.
        XCTAssertEqual(begins([user, calls, result, answer], request: 1), 4)
        XCTAssertEqual(begins([user, user, answer], request: TurnPlaces.gone), 3)
        XCTAssertEqual(begins([user], request: nil), 0)
        XCTAssertEqual(Compaction.unanswered(Session(workspace: "/tmp")), 0)
    }

    // MARK: a server that does not count

    /// One or two parts of a long file at each of fifty steps.
    private func parts(_ step: Int) -> ModelReply {
        guard step <= 50 else { return ModelReply(text: "Done.") }
        return ModelReply(toolCalls: (0...(step % 2)).map { part in
            let offset = step * 100 + part * 50 + 1, limit = 60 + step * 37 % 90
            return ToolCall(id: "p\(step)-\(part)", name: "read_file", arguments: "{\"path\":\"long.txt\",\"offset\":\(offset),\"limit\":\(limit)}")
        })
    }
    /// A project with that file, in a session whose last server counted.
    private func counted(_ window: Int) async throws -> (store: SessionStore, session: Session) {
        var (store, session) = try project()
        try Self.text(150_000, 1).write(toFile: session.workspace + "/long.txt", atomically: true, encoding: .utf8)
        await run(&session, store, CountingModel(window: window), "Hello.")
        XCTAssertNotNil(session.promptTokens)
        return (store, session)
    }

    /// Mason has only its own reckoning of all it sends then, and the count of an earlier server says nothing.
    func testALongRunWithAServerThatNeverCounts() async throws {
        for window in [16_384, 32_768] {
            for letters in [40, 26] {
                var (store, session) = try await counted(window)
                let model = CountingModel(window: window, parts)
                model.tenTokens = letters
                model.strict = true
                model.counts = false
                await run(&session, store, model, "Read it all.")
                let how = "\(window) tokens, \(letters) characters for ten: \(model.prompts.count) prompts, the longest \(model.prompts.max() ?? 0), \(model.refused) refused, \(model.summaries.count) summaries"
                XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
                XCTAssertEqual(session.turns.last?.answer, "Done.", how)
                XCTAssertEqual(session.activities.filter { $0.tool == "read_file" && $0.state == .completed }.count, 75, how)
                XCTAssertEqual(model.refused, 0, how)
                XCTAssertTrue(shortened(session), how)
                XCTAssertNil(session.promptTokens, how)
            }
        }
    }

    /// It turns down what is too long without a number. The conversation is shortened and asked once more.
    func testAServerThatNamesNoNumbersAtAll() async throws {
        // It says how large its context is, and puts more into the prompt than Mason can know of.
        var (store, session) = try grown(6, 3_800)
        let small = CountingModel(window: 16_384)
        small.strict = true
        small.counts = false
        small.names = false
        small.fixed = 7_500
        await run(&session, store, small)
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(small.refused, 1)
        XCTAssertEqual(small.prompts.count, 1)
        XCTAssertTrue(shortened(session))
        // Nobody knows how large its context is. After the first refusal the conversation is shortened in time.
        (store, session) = try await counted(16_384)
        let unknown = CountingModel(window: 16_384, parts)
        unknown.strict = true
        unknown.counts = false
        unknown.names = false
        unknown.says = false
        await run(&session, store, unknown, "Read it all.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.activities.filter { $0.tool == "read_file" && $0.state == .completed }.count, 75)
        XCTAssertEqual(unknown.refused, 1, "\(unknown.prompts.count) prompts, \(unknown.summaries.count) summaries")
    }

    /// The sizes are reckoned alike before and after, so the line in the thread can name them.
    func testAShorteningWithoutACountNamesItsSizes() async throws {
        var (store, session) = try grown(0, 0)
        for number in 0..<12 {
            session.messages.append(ChatMessage(role: "user", content: Self.text(4_000, number)))
            session.messages.append(ChatMessage(role: "assistant", content: "Read."))
        }
        let model = CountingModel(window: 16_384)
        model.strict = true
        model.counts = false
        await run(&session, store, model)
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(model.refused, 0)
        let mark = try XCTUnwrap(session.turns.last?.compacted?.first), sent = try XCTUnwrap(model.prompts.first)
        XCTAssertGreaterThan(mark.before ?? 0, 16_384 * 3 / 4)
        XCTAssertGreaterThanOrEqual(mark.after ?? 0, sent, "what is left, with the tools")
        XCTAssertLessThan(mark.after ?? 0, sent * 3 / 2)
    }

    func testAZeroIsNoCount() throws {
        var stream = StreamAssembler()
        _ = try stream.deltas(line: #"data: {"choices":[{"delta":{"content":"Hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":0,"completion_tokens":0}}"#)
        XCTAssertNil(stream.reply.promptTokens)
        _ = try stream.deltas(line: #"data: {"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":1}}"#)
        XCTAssertEqual(stream.reply.promptTokens, 120)
    }

    /// Rules and tools fill most of this context, so nothing can be shortened at first. The thread does not say it was.
    func testTheThreadNamesAShorteningOnlyWhenASummaryIsWritten() async throws {
        for counts in [true, false] {
            var (store, session) = try project()
            let model = CountingModel(window: try await beside() * 5 / 4) { $0 <= 12 ? Self.reads(["a.txt"], $0) : ModelReply(text: "Done.") }
            model.counts = counts
            var rows = 0, calls = 0
            await Agent(store: store, model: model, approve: { _ in true }, emit: { event in
                if case .check(LiveWords.compacting) = event { rows += 1 }
                if case .modelCallStarted("compaction") = event { calls += 1 }
            }).run(&session, request: "Read a.txt.")
            let how = "\(model.prompts) of \(model.window ?? 0), \(model.summaries.count) summaries"
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertGreaterThan(model.summaries.count, 0, how)
            XCTAssertEqual(rows, session.turns.last?.compacted?.count, how)
            XCTAssertEqual(calls, rows, how)
        }
    }

    // MARK: a server that turns a prompt down

    /// A server that turns down the first prompts with this answer, and says nothing about its context elsewhere.
    private func server(_ refusal: AskedServer.Answer, times: Int) throws -> (server: AskedServer, asked: () -> (summaries: Int, steps: Int)) {
        let lock = NSLock()
        var left = times, summaries = 0, steps = 0
        func reply(_ text: String) -> AskedServer.Answer {
            .init(200, ModelReplyTests.event(["content": text]) + ModelReplyTests.event([:], "stop") + "data: [DONE]\n\n", headers: ["Content-Type": "text/event-stream"])
        }
        let made = try AskedServer { request in
            guard request.path.hasSuffix("/chat/completions") else { return .init(404) }
            lock.lock(); defer { lock.unlock() }
            let first = (request.json["messages"] as? [[String: Any]])?.first?["content"] as? String ?? ""
            if first.contains("You condense a coding session") { summaries += 1; return reply("## The request\nRead the modules.") }
            steps += 1
            if left > 0 { left -= 1; return refusal }
            return reply("Done.")
        }
        return (made, { lock.lock(); defer { lock.unlock() }; return (summaries, steps) })
    }
    private static func error(_ message: String, _ more: [String: Any] = [:]) -> String {
        var fields: [String: Any] = ["code": 400, "message": message]
        fields.merge(more) { $1 }
        return CutOffReplyTests.json(["error": fields])
    }

    /// A server that has started its reply when it finds the prompt too long.
    private static func begun(_ line: String) -> AskedServer.Answer { .init(200, line + "\n\n", headers: ["Content-Type": "text/event-stream"]) }

    func testAPromptTheServerTurnsDownIsShortenedAndAskedAgain() async throws {
        let answers: [(String, AskedServer.Answer, Int?)] = [
            ("llama.cpp", AskedServer.Answer(400, Self.error("the request exceeds the available context size, try increasing it", ["type": "exceed_context_size_error", "n_prompt_tokens": 90_000, "n_ctx": 65_536])), 65_536),
            ("in words", .init(400, Self.error("This model's maximum context length is 65,536 tokens. However, your messages resulted in 90,000 tokens.", ["code": "context_length_exceeded"])), 65_536),
            ("in plain text", .init(400, "Trying to keep the first 90000 tokens when context the overflows. However, the model is loaded with context length of only 65536 tokens, which is not enough."), 65_536),
            ("without its size", .init(400, Self.error("Prompt is too long for the context")), nil),
            ("SGLang", .init(400, Self.error("The input (90000 tokens) is longer than the model's context length (65536 tokens).")), 65_536),
            ("inside a reply", Self.begun("event: error\ndata: " + Self.error("Trying to keep the first 90000 tokens when context the overflows. However, the model is loaded with context length of only 65536 tokens, which is not enough.")), 65_536),
            ("on a line of its own", Self.begun("error: " + Self.error("the request exceeds the available context size, try increasing it")), nil),
        ]
        for (how, answer, window) in answers {
            var (store, session) = try grown(60, 4_000)
            let (server, asked) = try server(answer, times: 1)
            let agent = Agent(store: store, model: try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")), approve: { _ in true }, emit: { _ in })
            agent.stepLimit = 1 // a prompt the model never saw is not a step
            await agent.run(&session, request: "Go on.")
            server.stop()
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertTrue(shortened(session), how)
            XCTAssertEqual(asked().steps, 2, how)
            if let window { XCTAssertEqual(session.contextWindow, window, how) }
        }
    }

    func testAPromptThatIsTurnedDownAgainEndsWithTheServersWords() async throws {
        let answer = AskedServer.Answer(400, Self.error("the request exceeds the available context size", ["n_prompt_tokens": 90_000, "n_ctx": 65_536]))
        var (store, session) = try grown(60, 4_000)
        var (server, asked) = try server(answer, times: 5)
        await run(&session, store, try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")))
        server.stop()
        XCTAssertEqual(session.state, "Failed")
        XCTAssertTrue(session.detail.contains("the request exceeds the available context size"), session.detail)
        XCTAssertEqual(asked().steps, 2)
        // A new session has nothing to shorten, so it is not asked again.
        (store, session) = try project()
        (server, asked) = try self.server(answer, times: 5)
        await run(&session, store, try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")))
        server.stop()
        XCTAssertEqual(session.state, "Failed")
        XCTAssertTrue(session.detail.contains("the request exceeds the available context size"), session.detail)
        XCTAssertEqual(asked().steps, 1)
    }

    func testAnyOtherRefusalIsShownAtOnce() async throws {
        var (store, session) = try grown(60, 4_000)
        let (server, asked) = try server(.init(400, Self.error("messages must alternate in this context")), times: 5)
        await run(&session, store, try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")))
        server.stop()
        XCTAssertEqual(session.state, "Failed")
        XCTAssertTrue(session.detail.contains("messages must alternate"), session.detail)
        XCTAssertEqual(asked().steps, 1)
        XCTAssertFalse(shortened(session))
    }

    // MARK: shortening turned off, and going back

    func testWithShorteningOffAFullContextStopsTheRunBeforeItIsSent() async throws {
        var (store, session) = try project()
        let probe = CountingModel(window: nil)
        await run(&session, store, probe, "Read the files.")
        (store, session) = try project()
        session.automaticCompaction = false
        let files = (0..<10).map { "big\($0).txt" }
        let model = CountingModel(window: probe.prompts[0] + 6_000) { $0 < 5 ? Self.reads(files, $0) : ModelReply(text: "Done.") }
        model.tenTokens = 40
        await run(&session, store, model, "Read the files.")
        XCTAssertEqual(session.state, "Failed")
        XCTAssertEqual(session.detail, Compaction.fullMessage)
        XCTAssertTrue(model.summaries.isEmpty)
        XCTAssertLessThanOrEqual(model.prompts.max() ?? 0, model.window ?? 0, "\(model.prompts)")
        XCTAssertTrue(session.messages.contains { $0.content.contains("value_0_1 ") }, "nothing was removed")
    }

    func testAfterRewindTheRemovedMessagesNoLongerCount() async throws {
        var (store, session) = try grown(60, 4_000)
        let model = CountingModel(window: 1_048_576)
        await run(&session, store, model)
        XCTAssertGreaterThan(session.promptTokens ?? 0, 60_000)
        try Rewind.apply(&session, turn: 0, choice: .conversation, store: store)
        XCTAssertFalse(Compaction.needed(session, window: 65_536), "the short conversation is not shortened")
        XCTAssertNil(session.promptTokens, "nor shown as full")
    }
}
