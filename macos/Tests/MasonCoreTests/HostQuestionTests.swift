import XCTest
@testable import MasonCore

/// A question about a site that a command wants to reach waits in line with the request's other questions, and goes when its
/// command has ended, on Stop and at the end of the run (docs/design/review-fixes.md §16).
final class HostQuestionTests: XCTestCase {
    var base: URL!, line: QuestionLine!, session: Session!, agent: Agent!
    var home: URL { base.appendingPathComponent("home") }

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-sites-" + UUID().uuidString)
        let folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let store = try SessionStore(home: home)
        session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .auto)
        line = QuestionLine(session: session.id)
        agent = Agent(store: store, model: ScriptedModel([]), approve: line.approve, emit: { _ in })
    }
    override func tearDownWithError() throws {
        line.close(); agent.network?.stop()
        try? FileManager.default.removeItem(at: base)
    }

    /// Runs a command that asks the relay for sites, as one in the sandbox does, and gives each so many seconds to answer.
    func reach(_ sites: String..., seconds: Int) throws -> Task<String, Error> {
        let relay = try XCTUnwrap(agent.relay(session)), workspace = try Workspace(path: session.workspace)
        var script = ""
        for (index, site) in sites.enumerated() { script += "exec \(index + 3)<>/dev/tcp/127.0.0.1/\(relay.port); printf 'CONNECT \(site):443 HTTP/1.1\\r\\n\\r\\n' >&\(index + 3); " }
        for index in sites.indices { script += "if read -t \(seconds) -u \(index + 3) said; then echo \"$said\"; else echo gave up; fi; " }
        return Task { [script] in try await Shell.run("/bin/bash -c " + Shell.quote(script), in: workspace, sandboxed: false, timeout: 60, network: relay).output }
    }
    /// The questions in line once there are so many of them.
    func asked(_ count: Int, file: StaticString = #filePath, at: UInt = #line) async throws -> [String] {
        for _ in 0..<1000 where line.waiting.count != count { try await Task.sleep(nanoseconds: 10_000_000) }
        XCTAssertEqual(line.waiting.count, count, file: file, line: at)
        return line.waiting.map { if case .approval(let request) = $0.kind { return request.subject } else { return "" } }
    }
    func edit(_ file: String) -> ApprovalRequest { ApprovalRequest(tool: "edit_file", title: "Edit " + file, detail: "", subject: file) }

    func testItGoesWithItsCommandAndTheNextCommandAsksAgain() async throws {
        let first = try reach("slow.example.org", seconds: 1)
        var questions = try await asked(1)
        XCTAssertEqual(questions, ["slow.example.org"])
        let gaveUp = try await first.value
        XCTAssertTrue(gaveUp.contains("gave up"), gaveUp)
        _ = try await asked(0)
        XCTAssertEqual(agent.networkNote(since: 0), "\n[Network: not answered in time: slow.example.org]")
        // Nobody said no, so the site is asked about again. This answer is one, and it stands.
        let second = try reach("slow.example.org", seconds: 30)
        questions = try await asked(1)
        XCTAssertEqual(questions, ["slow.example.org"])
        line.resolve(try XCTUnwrap(line.current).id, .no)
        let refused = try await second.value
        XCTAssertTrue(refused.contains("403"), refused)
        let again = try await reach("slow.example.org", seconds: 30).value
        XCTAssertTrue(again.contains("403") && line.current == nil, again)
        XCTAssertEqual(agent.networkNote(since: 1), "\n[Network: denied by you: slow.example.org; denied by you: slow.example.org]")
    }

    func testAllThatACommandStillAsksGoesWithIt() async throws {
        let running = try reach("one.example.org", "two.example.org", seconds: 1)
        _ = try await asked(1)
        // The run goes on with a question of its own, which is the next on the screen.
        async let next = line.approve(edit("index.html"))
        _ = try await asked(2)
        _ = try await running.value
        let left = try await asked(1)
        XCTAssertEqual(left, ["index.html"])
        try await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(line.waiting.count, 1, "the command's other site is not asked about any more")
        XCTAssertEqual(agent.networkNote(since: 0), "\n[Network: not answered in time: one.example.org; not answered in time: two.example.org]")
        line.resolve(try XCTUnwrap(line.current).id, .yes)
        line.close()
        let answer = await next
        XCTAssertTrue(answer, "its answer is its own")
    }

    func testStopAndTheEndOfTheRunTakeItBack() async throws {
        let stopped = try reach("slow.example.org", seconds: 30)
        _ = try await asked(1)
        stopped.cancel()
        _ = try await asked(0)
        let result = await stopped.result
        XCTAssertThrowsError(try result.get())
        let last = try reach("other.example.org", seconds: 30)
        let questions = try await asked(1)
        XCTAssertEqual(questions, ["other.example.org"])
        agent.network?.stop()
        _ = try await asked(0)
        let output = try await last.value
        XCTAssertTrue(output.contains("gave up"), output)
    }

    /// A rule saved on the card before it answers it, for a command and for a page.
    func testARuleSavedMeanwhileAnswersIt() async throws {
        agent.webTransport = FakeWeb(); agent.webResolve = { _ in [[93, 184, 216, 34]] }
        async let first = line.approve(edit("index.html"))
        _ = try await asked(1)
        let running = try reach("bad.example.org", seconds: 30)
        _ = try await asked(2)
        let page = Task { [agent, session] in try await agent!.webReader(session!).fetch("https://bad.example.org/a", offset: 0, pageCharacters: 1000) }
        let questions = try await asked(3)
        XCTAssertEqual(questions, ["index.html", "bad.example.org", "bad.example.org"])
        var rules = ApprovalRules(home: home, workspace: session.listedProject)
        try rules.add(ApprovalRules.Rule(tool: "network", prefix: "bad.example.org", deny: true))
        line.resolve(try XCTUnwrap(line.current).id, .yes)
        let answer = await first
        XCTAssertTrue(answer && line.current == nil, "\(line.waiting.count) still wait")
        line.close()
        let output = try await running.value, read = await page.result
        XCTAssertTrue(output.contains("403"), output)
        XCTAssertThrowsError(try read.get()) { XCTAssertTrue($0 is WebDenied, "\($0)") }
    }
}
