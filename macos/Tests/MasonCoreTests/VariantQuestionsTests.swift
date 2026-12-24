import XCTest
@testable import MasonCore

/// Design variants are made side by side, so several of them can ask at the same moment. Their questions wait in the line
/// of the request they are made for (docs/design/review-fixes.md §16), and what the user refuses one holds for all (§8).
final class VariantQuestionsTests: XCTestCase {
    var base: URL!

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-variants-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base.appendingPathComponent("project/design"), withIntermediateDirectories: true)
        try "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Home</h1>".write(to: base.appendingPathComponent("project/design/home.html"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// Each variant's helper makes calls of its own, one a reply, and then says it is done.
    private final class Drawing: ChatModel, @unchecked Sendable {
        let name = "drawing"
        private let calls: (String) -> [ModelReply]
        private let lock = NSLock()
        private var left: [String: [ModelReply]] = [:]
        /// The file whose helper waits for this before it begins.
        var last = "", mayBegin = Box2(true)
        init(_ calls: @escaping (String) -> [ModelReply]) { self.calls = calls }

        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            let said = messages.map(\.content).joined(separator: "\n")
            guard let file = Rx.first(#"as (design/home\.v\d\.html)"#, in: said)?.last else { throw MasonError("No variant was named.") }
            while file == last, !mayBegin.value { try await Task.sleep(nanoseconds: 5_000_000) }
            return lock.withLock {
                var mine = left[file] ?? calls(file)
                let reply = mine.isEmpty ? ModelReply(text: "Done.") : mine.removeFirst()
                left[file] = mine
                return reply
            }
        }
    }

    private static func draw(_ file: String) -> ModelReply { tool("write_file", "{\"path\":\"\(file)\",\"content\":\"<h1>\(file)</h1>\"}") }
    private static func read(_ page: String) -> ModelReply { tool("web_fetch", "{\"url\":\"https://docs.example.org/\(page)\"}") }
    private func written() throws -> [String] { try FileManager.default.contentsOfDirectory(atPath: base.appendingPathComponent("project/design").path).sorted() }
    private func subject(_ question: QuestionLine.Question?) -> String? {
        if case .approval(let request) = question?.kind { return request.subject }
        return nil
    }

    /// Asks for three variants, as the app does. `user` is given the line of their questions and what stops the request.
    private func make(_ permission: Permission, _ model: Drawing, user: (QuestionLine, @escaping () -> Void) async throws -> Void) async throws -> Session {
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        let session = try store.create(workspace: Workspace(path: base.appendingPathComponent("project").path).root.path, permission: permission)
        let line = QuestionLine(session: session.id)
        let agent = Agent(store: store, model: model, approve: line.approve, emit: { _ in })
        agent.webTransport = FakeWeb(); agent.webResolve = { _ in [[93, 184, 216, 34]] }
        let run = Task { () -> Session in
            var working = session
            await agent.designVariants(&working, frame: "design/home.html", count: 3, direction: "")
            return working
        }
        defer { run.cancel(); line.close() }
        try await user(line, { run.cancel(); line.close() })
        return try await bounded(60, "The variants") { await run.value }
    }
    private func waits(_ line: QuestionLine, _ count: Int, at: UInt = #line) async throws {
        for _ in 0..<2000 where line.waiting.count != count { try await Task.sleep(nanoseconds: 5_000_000) }
        XCTAssertEqual(line.waiting.count, count, line: at)
    }

    func testEachAnswerReachesTheVariantThatAsked() async throws {
        let session = try await make(.reviewEdits, Drawing { [VariantQuestionsTests.draw($0)] }) { line, _ in
            try await waits(line, 3)
            XCTAssertEqual(line.waiting.compactMap { subject($0) }.sorted(), ["design/home.v2.html", "design/home.v3.html", "design/home.v4.html"])
            while let question = line.current { line.resolve(question.id, subject(question) == "design/home.v3.html" ? .no : .yes) }
        }
        XCTAssertEqual(try written(), ["home.html", "home.v2.html", "home.v4.html"])
        XCTAssertEqual(session.turns.last?.changes.map(\.path).sorted(), ["design/home.v2.html", "design/home.v4.html"], "and Undo takes both back")
        XCTAssertEqual(session.state, "Completed", session.detail)
    }

    func testANoToOneVariantHoldsForTheOthers() async throws {
        let model = Drawing { [VariantQuestionsTests.read("one"), VariantQuestionsTests.read("two"), VariantQuestionsTests.draw($0)] }
        model.last = "design/home.v4.html"; model.mayBegin.value = false
        let session = try await make(.workspaceEdits, model) { line, _ in
            try await waits(line, 2)
            XCTAssertEqual(line.waiting.compactMap { subject($0) }, ["docs.example.org", "docs.example.org"])
            line.resolve(try XCTUnwrap(line.current).id, .no)
            XCTAssertNil(line.current, "the same question of another variant has its answer too")
            // Whatever is asked from now on is asked once too often.
            let again = Box2(0)
            let user = Task {
                while !Task.isCancelled {
                    if let question = line.current { again.value += 1; line.resolve(question.id, .no) }
                    try? await Task.sleep(nanoseconds: 2_000_000)
                }
            }
            defer { user.cancel() }
            model.mayBegin.value = true
            for _ in 0..<2000 where try written().count < 4 { try await Task.sleep(nanoseconds: 5_000_000) }
            XCTAssertEqual(again.value, 0, "a variant that comes to it later knows the answer")
        }
        XCTAssertEqual(try written(), ["home.html", "home.v2.html", "home.v3.html", "home.v4.html"])
        for step in session.activities {
            XCTAssertEqual(step.helper?.steps.map(\.tool), ["web_fetch", "web_fetch", "write_file"])
            XCTAssertEqual(step.helper?.steps.map(\.state), [.denied, .denied, .completed])
        }
    }

    func testStopAnswersThemAllWithNo() async throws {
        let session = try await make(.reviewEdits, Drawing { [VariantQuestionsTests.draw($0)] }) { line, stop in
            try await waits(line, 3)
            stop()
            XCTAssertNil(line.current)
        }
        XCTAssertEqual(session.state, "Stopped")
        XCTAssertEqual(try written(), ["home.html"])
    }
}
