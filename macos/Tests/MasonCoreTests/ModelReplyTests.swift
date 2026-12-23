import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §7: what a run does when the model's reply is empty or the server answers with an error.
/// Nothing here ends as completed without an answer, and a server's own words are shown.
final class ModelReplyTests: XCTestCase {
    static let note = "Your reply was empty. Continue the request with a tool call, or answer in plain text."
    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-reply-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// A new session in a project with one file, a.txt.
    func session() throws -> (store: SessionStore, session: Session) {
        let folder = base.appendingPathComponent("project-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "alpha\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits))
    }
    func run(_ session: inout Session, _ store: SessionStore, _ model: ChatModel, _ request: String = "What does a.txt say?") async {
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: request)
    }

    static let empties: [(how: String, native: Bool, reply: ModelReply)] = {
        func reply(_ text: String = "", thinking: String = "", _ finish: String? = "stop") -> ModelReply {
            var made = ModelReply(text: text, finishReason: finish)
            made.reasoning = thinking
            return made
        }
        return [("nothing at all", true, reply()), ("only thinking", true, reply(thinking: "I should answer now.")),
                ("only thinking, up to its length limit", true, reply(thinking: "Let me think about this for a long", "length")), ("only spaces", true, reply(" \n")),
                ("nothing, with tool_calls as the reason", true, reply("", "tool_calls")), ("nothing and no reason", true, reply("", nil)),
                ("an empty answer in Mason's JSON format", false, reply("{\"version\":2,\"message\":\" \",\"tools\":[]}")),
                ("an empty answer in the older JSON format", false, reply("{\"version\":1,\"message\":\"\",\"tool\":null}"))]
    }()

    func testAnEmptyReplyIsAskedAgainUpToTwoTimes() async throws {
        for (how, native, empty) in Self.empties {
            var (store, session) = try session()
            let model = ScriptedModel([empty, empty, ModelReply(text: native ? "It says alpha." : "{\"version\":2,\"message\":\"It says alpha.\",\"tools\":[]}", finishReason: "stop")])
            await run(&session, store, model)
            XCTAssertEqual(session.state, "Completed", how)
            XCTAssertEqual(session.turns.last?.answer, "It says alpha.", how)
            XCTAssertEqual(model.seen.count, 3, how)
            for asked in model.seen.dropFirst() { XCTAssertTrue(asked.last?.role == "user" && asked.last?.content.contains(Self.note) == true, "the model reads why it is asked again: " + how) }
            // What the thread, the export, /history and Rewind show comes from these.
            XCTAssertFalse(session.messages.contains { $0.content.contains("Your reply was empty") }, "Mason's note is not kept as the user's words: " + how)
            XCTAssertFalse(session.messages.contains { $0.role == "assistant" && $0.content.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }, "nor is the empty reply: " + how)
            XCTAssertEqual(session.turns.map(\.request), ["What does a.txt say?"], how)
        }
    }

    func testThreeEmptyRepliesPauseTheRun() async throws {
        for (how, _, empty) in Self.empties {
            var (store, session) = try session()
            let model = ScriptedModel([empty, empty, empty, ModelReply(text: "Too late.")])
            await run(&session, store, model)
            XCTAssertEqual(session.state, "Stopped", how)
            XCTAssertEqual(session.ending?.code, "empty_reply", how)
            XCTAssertEqual(session.detail, "The model sent an empty reply three times.", how)
            XCTAssertEqual(model.seen.count, 3, how)
            XCTAssertTrue(Agent.continuable(session), "it offers Continue: " + how)
            XCTAssertEqual(session.turns.last?.answer, "", how)
            // Continue asks again, in the same request.
            await run(&session, store, ScriptedModel([ModelReply(text: "It says alpha.")]), "/continue")
            XCTAssertEqual(session.state, "Completed", how)
            XCTAssertEqual(session.turns.last?.answer, "It says alpha.", how)
            XCTAssertEqual(session.turns.count, 1, how)
        }
    }

    func testOnlyEmptyRepliesInARowCount() async throws {
        var (store, session) = try session()
        let empty = ModelReply(finishReason: "stop")
        let model = ScriptedModel([empty, empty, call("read_file", ["path": "a.txt"]), empty, empty, ModelReply(text: "It says alpha.")])
        await run(&session, store, model)
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(model.seen.count, 6)
        // After the tool's result the note stands in a message of its own, and later requests don't carry it.
        XCTAssertEqual(model.seen[4].suffix(2).map(\.role), ["tool", "user"])
        XCTAssertFalse(model.seen[3].contains { $0.content.contains("Your reply was empty") })
    }

    func testAnEmptyReplyAfterWorkKeepsTheWork() async throws {
        var (store, session) = try session()
        let empty = ModelReply(finishReason: "length")
        await run(&session, store, ScriptedModel([call("write_file", ["path": "b.txt", "content": "beta\n"]), empty, empty, empty]), "Write b.txt.")
        XCTAssertEqual(session.ending?.code, "empty_reply")
        XCTAssertEqual(session.ending?.kept, 1)
        XCTAssertEqual(session.turns.last?.changes.map(\.path), ["b.txt"])
    }

    func testThePausedRunSaysWhatToDoNext() throws {
        let style = try XCTUnwrap(RunEnding.style("empty_reply"))
        XCTAssertEqual([style.glyph, style.headline, style.cause], ["⏸", "Paused: the model sent no answer", "model"])
        XCTAssertEqual(style.tone, .warning)
        XCTAssertEqual(RunEnding.hint("empty_reply"), "Type /continue to ask again, or choose another model with /model.")
        XCTAssertEqual(RunEnding.hint("empty_reply", terminal: false), "Continue asks again, or choose another model.")
        XCTAssertTrue(RunEnding.carded.contains("empty_reply"), "the app offers Continue on a card")
        XCTAssertEqual(HelperWords.stoppedBecause("empty_reply"), "empty replies")
    }

    // MARK: the server's own words

    static func event(_ delta: [String: Any], _ finish: String? = nil) -> String {
        "data: " + CutOffReplyTests.json(["choices": [["index": 0, "delta": delta, "finish_reason": finish as Any? ?? NSNull()] as [String: Any]]]) + "\n\n"
    }
    /// How a run ends when a server answers this. Errors worth asking again are asked again at once.
    func ending(_ answer: AskedServer.Answer) async throws -> Session {
        let server = try AskedServer { $0.path.hasSuffix("/chat/completions") ? answer : .init(404) }
        defer { server.stop() }
        let waits = OpenAIClient.backoff
        OpenAIClient.backoff = [0, 0]
        defer { OpenAIClient.backoff = waits }
        var (store, session) = try session()
        await run(&session, store, try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")))
        return session
    }

    func testAServersOwnWordsAreShown() async throws {
        let own = "Failed to parse tool call arguments as JSON", stream = ["Content-Type": "text/event-stream"]
        let error = CutOffReplyTests.json(["error": ["code": 500, "message": own, "type": "server_error"] as [String: Any]])
        for (how, answer, shown) in [
            ("an error in the middle of a reply", AskedServer.Answer(200, Self.event(["content": "Let me"]) + "data: " + error + "\n\n", headers: stream), "The model server reported: " + own),
            ("an error an older llama.cpp sends", .init(200, "error: " + CutOffReplyTests.json(["code": 500, "message": own] as [String: Any]) + "\n\n", headers: stream), "The model server reported: " + own),
            ("an error in plain text", .init(200, "data: " + CutOffReplyTests.json(["error": own]) + "\n\n", headers: stream), "The model server reported: " + own),
            ("an error without choices", .init(200, "data: " + CutOffReplyTests.json(["object": "error", "message": own]) + "\n\n", headers: stream), "The model server reported: " + own),
            ("a refused request", .init(400, CutOffReplyTests.json(["error": ["code": 400, "message": "the request exceeds the available context size"] as [String: Any]])), "The model server returned HTTP 400. the request exceeds the available context size"),
            ("a refused request in plain text", .init(404, "model 'x' not found"), "The model server returned HTTP 404. model 'x' not found"),
            ("a refused request with a detail", .init(422, CutOffReplyTests.json(["detail": "messages must alternate"])), "The model server returned HTTP 422. messages must alternate"),
        ] {
            let ended = try await ending(answer)
            XCTAssertEqual(ended.state, "Failed", how)
            XCTAssertEqual(ended.detail, shown, how)
        }
    }

    func testAWebPageInPlaceOfAnErrorIsNotShown() async throws {
        let ended = try await ending(.init(403, "<html><body>Forbidden</body></html>", headers: ["Content-Type": "text/html"]))
        XCTAssertEqual(ended.detail, "The model server returned HTTP 403.")
    }

    func testAnEventThatIsNotPartOfTheReplyIsPassedOver() async throws {
        let ended = try await ending(.init(200, "data: {\"type\":\"ping\"}\n\n" + Self.event(["content": "Hello."]) + Self.event([:], "stop") + "data: [DONE]\n\n", headers: ["Content-Type": "text/event-stream"]))
        XCTAssertEqual(ended.state, "Completed", ended.detail)
        XCTAssertEqual(ended.turns.last?.answer, "Hello.")
    }

    // MARK: summaries

    /// A model whose summaries are these, one after another (the last again and again), and whose steps are the script.
    final class Summaries: ChatModel {
        let name = "summaries"
        var steps: [ModelReply]
        let texts: [String], error: Error?, window: Int
        private(set) var asked = 0, sent: [[ChatMessage]] = []
        init(window: Int, steps: [ModelReply], texts: [String] = [], error: Error? = nil) { self.window = window; self.steps = steps; self.texts = texts; self.error = error; Agent.checksAlongside = false }
        func contextWindow() async -> Int? { window }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            if ModelPurpose.current == "digest" {
                asked += 1
                if let error { throw error }
                return ModelReply(text: texts[min(asked, texts.count) - 1], finishReason: "stop")
            }
            sent.append(messages)
            guard !steps.isEmpty else { throw MasonError("The script ran out of replies.") }
            return steps.removeFirst()
        }
    }
    /// A few steps, each with the prompt size the server counted, then the answer.
    static func steps(_ prompts: Int...) -> [ModelReply] {
        prompts.enumerated().map { index, tokens in
            var reply = call("write_file", ["path": "f\(index).txt", "content": "\(index)"])
            reply.promptTokens = tokens
            return reply
        } + [ModelReply(text: "Done.", finishReason: "stop")]
    }

    func testAnEmptySummaryIsAskedForOnceMore() async throws {
        var (store, session) = try session()
        let model = Summaries(window: 10_000, steps: Self.steps(100, 200, 300, 7_800), texts: ["", "## The request\nWrite the files."])
        await run(&session, store, model, "Write the files.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(model.asked, 2)
        XCTAssertEqual(session.compactions, 1)
        XCTAssertTrue(session.messages.contains { $0.content.contains("## The request\nWrite the files.") })
    }

    func testTheRunGoesOnWithoutShorteningWhileItStillFits() async throws {
        for (how, texts, error, most) in [("empty again", [""], nil as Error?, 2), ("a server that is down", [], MasonError.unavailable("The model server did not answer."), 2)] {
            var (store, session) = try session()
            // 7,900 and 8,000 of 10,000: over three quarters, with room for another step.
            let model = Summaries(window: 10_000, steps: Self.steps(100, 200, 300, 7_800, 7_900, 8_000), texts: texts, error: error)
            await run(&session, store, model, "Write the files.")
            XCTAssertEqual(session.state, "Completed", how + ": " + session.detail)
            XCTAssertNil(session.compactions, "nothing is shortened: " + how)
            XCTAssertTrue((session.archived ?? []).isEmpty, how)
            XCTAssertEqual(session.messages.filter { $0.role == "tool" }.count, 6, how)
            XCTAssertLessThanOrEqual(model.asked, most, "it is not asked for again at every step: " + how)
        }
    }

    func testAConversationThatNoLongerFitsIsShortenedWithoutASummary() async throws {
        var (store, session) = try session()
        let model = Summaries(window: 10_000, steps: Self.steps(100, 200, 300, 9_700), texts: [""])
        await run(&session, store, model, "Write the files.")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.compactions, 1)
        XCTAssertFalse((session.archived ?? []).isEmpty, "the older steps are archived, not lost")
    }
}
