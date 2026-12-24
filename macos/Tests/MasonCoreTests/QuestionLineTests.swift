import XCTest
@testable import MasonCore

/// Questions wait in line, one card at a time (docs/design/review-fixes.md §16), and belong to the session that asked (§5).
final class QuestionLineTests: XCTestCase {
    let session = UUID()
    override func tearDown() { SessionAllow.clear(session) }

    func request(_ title: String, tool: String = "edit_file") -> ApprovalRequest {
        ApprovalRequest(tool: tool, title: title, detail: "", subject: title)
    }
    func title(_ question: QuestionLine.Question?) -> String? {
        switch question?.kind {
        case .approval(let request), .choice(let request): return request.title
        case .images(let card): return card.title
        case nil: return nil
        }
    }
    /// Waits until as many questions are in line.
    func waits(_ line: QuestionLine, _ count: Int, file: StaticString = #filePath, at: UInt = #line) async throws {
        for _ in 0..<500 where line.waiting.count != count { try await Task.sleep(nanoseconds: 5_000_000) }
        XCTAssertEqual(line.waiting.count, count, file: file, line: at)
    }

    func testTheyAreAskedOneAfterAnotherAndEachGetsItsOwnAnswer() async throws {
        let changes = Box2(0), line = QuestionLine(session: session, changed: { changes.value += 1 })
        XCTAssertNil(line.current)
        async let first = line.approve(request("one"))
        try await waits(line, 1)
        async let second = line.choose(request("two"))
        try await waits(line, 2)
        async let third = line.approve(request("three"))
        try await waits(line, 3)
        XCTAssertEqual(line.waiting.map { title($0) }, ["one", "two", "three"])
        let one = try XCTUnwrap(line.current)
        XCTAssertEqual(title(one), "one")
        XCTAssertTrue(line.resolve(one.id, .no))
        XCTAssertFalse(line.resolve(one.id, .yes), "it has had its answer")
        XCTAssertEqual(title(line.current), "two", "answering one asks the next")
        XCTAssertTrue(line.resolve(try XCTUnwrap(line.current).id, .picked(1)))
        XCTAssertTrue(line.resolve(try XCTUnwrap(line.current).id, .yes))
        XCTAssertNil(line.current)
        let answers = await (first, second, third)
        XCTAssertFalse(answers.0); XCTAssertEqual(answers.1, 1); XCTAssertTrue(answers.2)
        XCTAssertEqual(changes.value, 6)
    }

    func testStopAnswersEveryoneAndWhoeverAsksAfterIt() async throws {
        let line = QuestionLine(session: session)
        async let first = line.approve(request("one"))
        async let second = line.choose(request("two"))
        async let third = line.approve(request("three"))
        try await waits(line, 3)
        line.close()
        let answers = await (first, second, third)
        XCTAssertFalse(answers.0); XCTAssertNil(answers.1); XCTAssertFalse(answers.2)
        XCTAssertNil(line.current)
        let late = await line.approve(request("four"))
        XCTAssertFalse(late, "nothing is asked for a request that was stopped")
        XCTAssertNil(line.current)
    }

    func testAStoppedHelperLeavesTheLineByItself() async throws {
        let line = QuestionLine(session: session)
        let first = Task { await line.approve(request("one")) }
        try await waits(line, 1)
        let second = Task { await line.approve(request("two")) }
        try await waits(line, 2)
        first.cancel()
        let answer = await first.value
        XCTAssertFalse(answer)
        XCTAssertEqual(title(line.current), "two")
        // Stopped before it asks: it never stands in line.
        let third = Task { () -> Bool in
            while !Task.isCancelled { await Task.yield() }
            return await line.approve(request("three"))
        }
        third.cancel()
        let refused = await third.value
        XCTAssertFalse(refused)
        XCTAssertEqual(line.waiting.map { title($0) }, ["two"])
        line.close()
        let last = await second.value
        XCTAssertFalse(last)
    }

    func testManyAtOnceAllGetAnAnswer() async throws {
        let line = QuestionLine(session: session)
        let answered = await withTaskGroup(of: Bool.self) { group -> Int in
            for index in 0..<200 {
                group.addTask {
                    let asking = Task { await line.approve(ApprovalRequest(tool: "edit_file", title: "\(index)", detail: "", subject: "")) }
                    if index % 3 == 0 { asking.cancel() }
                    return await asking.value
                }
            }
            group.addTask {
                // One card after another, for as long as any comes.
                var quiet = 0
                while quiet < 50 {
                    if let question = line.current { line.resolve(question.id, .yes); quiet = 0 } else { quiet += 1; try? await Task.sleep(nanoseconds: 2_000_000) }
                }
                return false
            }
            return await group.reduce(0) { $0 + ($1 ? 1 : 0) }
        }
        XCTAssertGreaterThanOrEqual(answered, 133, "every one that was not stopped had its yes")
        XCTAssertNil(line.current)
    }

    func testAllowingEveryCommandCoversTheCommandsBehindIt() async throws {
        let line = QuestionLine(session: session)
        async let first = line.approve(request("npm install", tool: "run_shell"))
        try await waits(line, 1)
        async let second = line.approve(request("index.html"))
        try await waits(line, 2)
        async let third = line.approve(request("npm test", tool: "run_shell"))
        try await waits(line, 3)
        SessionAllow.allowCommands(session)
        line.resolve(try XCTUnwrap(line.current).id, .yes)
        XCTAssertEqual(line.waiting.map { title($0) }, ["index.html"], "an edit still asks")
        // A helper that was already running asks as a session of its own: its commands are covered as well.
        let later = await line.approve(request("npm run build", tool: "run_shell"))
        XCTAssertTrue(later)
        line.resolve(try XCTUnwrap(line.current).id, .no)
        let answers = await (first, second, third)
        XCTAssertTrue(answers.0); XCTAssertFalse(answers.1); XCTAssertTrue(answers.2)
    }

    func testANoAnswersTheSameQuestionBehindIt() async throws {
        let line = QuestionLine(session: session)
        let stopped = Task { await line.approve(request("docs.example.org", tool: "network")) }
        try await waits(line, 1)
        async let first = line.approve(request("docs.example.org", tool: "network"))
        try await waits(line, 2)
        async let other = line.approve(request("example.org", tool: "network"))
        try await waits(line, 3)
        async let second = line.approve(request("docs.example.org", tool: "network"))
        try await waits(line, 4)
        stopped.cancel()
        _ = await stopped.value
        XCTAssertEqual(line.waiting.map { title($0) }, ["docs.example.org", "example.org", "docs.example.org"], "a helper that was stopped said nothing about the site")
        line.resolve(try XCTUnwrap(line.current).id, .no)
        XCTAssertEqual(line.waiting.map { title($0) }, ["example.org"])
        async let third = line.approve(request("example.org", tool: "network"))
        try await waits(line, 2)
        line.resolve(try XCTUnwrap(line.current).id, .yes)
        XCTAssertEqual(line.waiting.map { title($0) }, ["example.org"], "a yes is for one question")
        line.close()
        let answers = await (first, second, other, third)
        XCTAssertFalse(answers.0); XCTAssertFalse(answers.1); XCTAssertTrue(answers.2); XCTAssertFalse(answers.3)
    }

    func testAnAnswerCountsOnlyForACardThatWasSeen() async throws {
        let line = QuestionLine(session: session)
        async let first = line.approve(request("one"))
        try await waits(line, 1)
        async let second = line.approve(request("two"))
        try await waits(line, 2)
        let one = line.waiting[0].id, two = line.waiting[1].id
        XCTAssertFalse(line.canAnswer(one), "it has only just appeared")
        XCTAssertTrue(line.canAnswer(one, at: Date().addingTimeInterval(1)))
        XCTAssertFalse(line.canAnswer(two, at: Date().addingTimeInterval(1)), "it is not on screen yet")
        line.resolve(one, .yes)
        XCTAssertFalse(line.canAnswer(two), "the second click of a double click is not for the next card")
        XCTAssertTrue(line.canAnswer(two, at: Date().addingTimeInterval(1)))
        // It waited while another session was open: a Return pressed as its own opens is not for the card either.
        try await Task.sleep(nanoseconds: 450_000_000)
        XCTAssertTrue(line.canAnswer(two))
        line.opened()
        XCTAssertFalse(line.canAnswer(two))
        XCTAssertTrue(line.canAnswer(two, at: Date().addingTimeInterval(1)))
        line.close()
        _ = await (first, second)
    }

    func testABackgroundRunPutsThemInItsRecordOneAfterAnother() async throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-line-" + UUID().uuidString), id = "0123456789abcdef"
        let place = BackgroundTasks.folder(id, home)
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: home) }
        let record = BackgroundTasks.StatusRecord(TaskStatus(state: "Running", detail: "", pid: getpid(), started: Date()), place.appendingPathComponent("status.json"))
        let line = QuestionLine(session: session)
        let asker = Task { await BackgroundTasks.ask(line, record: record, place: place, log: { _, _ in }) }
        async let first = line.approve(request("reach example.com", tool: "network"))
        try await waits(line, 1)
        async let second = line.approve(request("touch made", tool: "run_shell"))
        try await waits(line, 2)
        // The record shows one, then the other, and each answer goes to the one it was given for.
        func shown(_ title: String) async throws -> TaskApproval {
            for _ in 0..<500 {
                if let status = try? BackgroundTasks.status(id, home: home), status.state == BackgroundTasks.needsOK, let approval = status.approval, approval.title == title { return approval }
                try await Task.sleep(nanoseconds: 10_000_000)
            }
            throw MasonError("\(title) was never asked")
        }
        try BackgroundTasks.decide(id, request: try await shown("reach example.com").id, allow: false, home: home)
        try BackgroundTasks.decide(id, request: try await shown("touch made").id, allow: true, home: home)
        let answers = await (first, second)
        XCTAssertFalse(answers.0); XCTAssertTrue(answers.1)
        // A question the run no longer needs leaves the record by itself.
        let gone = Task { await line.approve(request("too late")) }
        _ = try await shown("too late")
        gone.cancel()
        _ = await gone.value
        for _ in 0..<200 where (try? BackgroundTasks.status(id, home: home))?.approval != nil { try await Task.sleep(nanoseconds: 10_000_000) }
        XCTAssertNil(try BackgroundTasks.status(id, home: home).approval)
        XCTAssertEqual(try BackgroundTasks.status(id, home: home).state, "Running")
        asker.cancel()
        await asker.value
    }

    func testOnlyTheSessionThatAskedShowsIt() async throws {
        let line = QuestionLine(session: session)
        async let answer = line.approve(request("one"))
        try await waits(line, 1)
        let question = try XCTUnwrap(line.current)
        XCTAssertTrue(question.isShown(in: session))
        XCTAssertFalse(question.isShown(in: UUID()))
        XCTAssertFalse(question.isShown(in: nil))
        line.close()
        _ = await answer
    }
}
