import XCTest
@testable import MasonCore

/// Fixes from the harness-speed review (docs/design/harness-speed.md): kept language servers, Continue's baseline,
/// the verify cache, what the model saw after a helper or hook, the context default, loose edits, the sandbox
/// question, stale language checks, the project's internet and precision from the scan.
extension HarnessSpeedTests {
    // MARK: kept language servers

    func testTwoChecksArrivingTogetherShareOneKeptServerStart() async throws {
        let key = "/project-" + UUID().uuidString + "\u{0}fake"
        let counter = StartCounter()
        let start: @Sendable () async throws -> LanguageSession = {
            counter.add()
            try await Task.sleep(nanoseconds: 200_000_000)
            return LanguageSession(server: LanguageServers.Server(name: "fake", command: ["fake"], languageId: "c"))
        }
        async let first = LanguageSessions.keptOrStarted(key, start: start)
        async let second = LanguageSessions.keptOrStarted(key, start: start)
        let (a, b) = try await (first, second)
        XCTAssertEqual(counter.value, 1, "the second check waits for the first one's start")
        XCTAssertTrue(a.0 === b.0)
        XCTAssertNotEqual(a.fresh, b.fresh, "only the caller that started it gets the longer first wait")
        let third = try await LanguageSessions.keptOrStarted(key, start: start)
        XCTAssertTrue(third.0 === a.0 && !third.fresh, "later checks use the kept server")
        await LanguageSessions.stopKept()
    }

    // MARK: Continue keeps the request's baseline

    func testATurnSavedBeforeBaselinesExistedStillDecodes() throws {
        let old = #"{"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","request":"Do it","answer":"","changes":[],"undone":false,"firstActivity":0}"#
        let turn = try JSONDecoder().decode(Turn.self, from: Data(old.utf8))
        XCTAssertNil(turn.verifyBaseline)
        XCTAssertNil(turn.proofStart)
        let kept = VerifyBaseline(CommandResult(exitCode: 0, output: "ok", truncated: false, timedOut: false))
        XCTAssertEqual(kept.result?.exitCode, 0)
        XCTAssertNil(VerifyBaseline(nil).result, "a baseline that could not run compares with nothing")
    }

    func testABuildBrokenBeforeAPauseIsStillARegressionAfterContinue() async throws {
        try write("mason.workflows.json", #"{"version": 1, "workflows": {"verify": {"executable": "sh", "arguments": ["-c", "test ! -f broken.txt"]}}}"#)
        var (store, session) = try session()
        var rules = ApprovalRules(home: home, workspace: session.workspace)
        try rules.add(tool: "run_workflow", prefix: "workflow verify")
        let first = Agent(store: store, model: ScriptedModel([reply(call("write_file", ["path": "broken.txt", "content": "x\n"]))]), approve: { _ in true }, emit: { _ in })
        first.derivesChecks = false
        first.stepLimit = 1
        await first.run(&session, request: "Change things")
        XCTAssertEqual(session.ending?.code, "step_limit")
        XCTAssertEqual(session.turns.last?.verifyBaseline?.exitCode, 0, "the baseline before the first change is kept with the turn")
        // A new agent, as after the app or command line was opened again.
        let second = Agent(store: store, model: ScriptedModel([reply(call("write_file", ["path": "other.txt", "content": "y\n"])), ModelReply(text: "Done.")]),
                           approve: { _ in true }, emit: { _ in })
        second.derivesChecks = false
        await second.run(&session, request: "/continue")
        XCTAssertEqual(session.turns.count, 1)
        XCTAssertEqual(session.turns.last?.verification?.verdict, .regression, "it passed before the request, not just before Continue")
    }

    // MARK: the verify cache

    func testARememberedVerifyResultLapsesWithTimeACommandOrAnotherNetworkSetting() throws {
        try write("a.txt", "a\n")
        let workspace = try Workspace(path: folder.path)
        let captured = Snapshot.capture(workspace, previous: [:])
        let plain = try XCTUnwrap(Agent.baselineKey(captured, root: folder.path, command: "make", sandboxed: true, network: nil))
        XCTAssertNotEqual(plain, Agent.baselineKey(captured, root: folder.path, command: "make", sandboxed: true, network: "ask"))
        XCTAssertNotEqual(plain, Agent.baselineKey(captured, root: folder.path, command: "make", sandboxed: false, network: nil))
        let result = CommandResult(exitCode: 0, output: "", truncated: false, timedOut: false)
        Agent.cacheBaseline(result, keys: [plain])
        XCTAssertEqual(Agent.cachedBaseline(plain), result)
        XCTAssertNil(Agent.cachedBaseline(plain, now: Date().addingTimeInterval(Agent.baselineLife + 1)), "older than ten minutes")
        Agent.cacheBaseline(result, keys: [plain])
        Agent.commandRan()
        XCTAssertNil(Agent.cachedBaseline(plain), "a command ran since it was remembered")
    }

    // MARK: what the model saw

    func testFilesRewrittenByAHookOrHelperAreNoLongerTakenAsSeen() async throws {
        try write("a.txt", "formatted\n"); try write("b.txt", "same\n")
        let (store, _) = try session()
        let agent = Agent(store: store, model: ScriptedModel([]), approve: { _ in true }, emit: { _ in })
        agent.seen = ["a.txt": "as written\n", "b.txt": "same\n"]
        agent.forgetRewrittenSeen(try Workspace(path: folder.path))
        XCTAssertNil(agent.seen["a.txt"], "the formatter changed it: the next edit is not refused as changed on disk")
        XCTAssertEqual(agent.seen["b.txt"], "same\n")
    }

    // MARK: the context default

    func testTheRoughEstimateNeverSuggestsMoreThan32K() {
        XCTAssertEqual(MemoryFit.context(weights: 1_000_000, budget: 1 << 40), 32768)
        XCTAssertEqual(MemoryFit.context(weights: 1_000_000, budget: 1_000_000_000), 4096)
    }

    // MARK: loose edits

    func testReplaceAllGivesEachMatchItsOwnIndentation() {
        let text = "a:\n  x = 1\nb:\n      x = 1\n"
        let located = try! XCTUnwrap(FileTools.locate("x = 1 ", in: text))
        XCTAssertEqual(FileTools.replacing(located, in: text, with: "x = 2\ny = 3", old: "x = 1 "), "a:\n  x = 2\n  y = 3\nb:\n      x = 2\n      y = 3\n")
    }

    func testIndentationTheFileDoesNotHaveIsRefusedNotWritten() {
        XCTAssertNil(FileTools.locate("        x = 1", in: "def f():\n    x = 1\n"), "deeper than the file")
        XCTAssertNil(FileTools.locate("\tx = 1", in: "def f():\n    x = 1\n"), "a tab for spaces")
    }

    func testALooseMatchReplacedWithNothingRemovesItsLines() {
        let text = "keep\n    drop one\n    drop two\nend\n"
        let located = try! XCTUnwrap(FileTools.locate("drop one\ndrop two\n", in: text))
        XCTAssertEqual(FileTools.replacing(located, in: text, with: "", old: "drop one\ndrop two\n"), "keep\nend\n")
        let last = "keep\n  gone"
        let atEnd = try! XCTUnwrap(FileTools.locate("gone  ", in: last))
        XCTAssertEqual(FileTools.replacing(atEnd, in: last, with: "", old: "gone  "), "keep")
    }

    func testAnExactEditInACRLFFileWritesCRLF() {
        let text = "one\r\ntwo\r\n"
        let located = try! XCTUnwrap(FileTools.locate("one", in: text))
        XCTAssertFalse(located.loose)
        XCTAssertEqual(FileTools.replacing(located, in: text, with: "one\nmore", old: "one"), "one\r\nmore\r\ntwo\r\n")
    }

    // MARK: the sandbox question

    func testOnlyARealSandboxRefusalToStartAsksTheUser() {
        let workspace = "/work/project"
        XCTAssertNil(SandboxBlock.detect("Use a shell command of 1–8,000 characters.", workspace: workspace))
        XCTAssertNil(SandboxBlock.detect("The command could not start: The file doesn’t exist.", workspace: workspace))
        XCTAssertNotNil(SandboxBlock.detect("The command could not start: Operation not permitted", workspace: workspace))
    }

    // MARK: language checks carried to the next step

    func testACarriedCheckIsDroppedWhenTheNextStepEditsTheSameFile() async {
        let old = Task<Int, Never> { 1 }, other = Task<Int, Never> { 2 }, newer = Task<Int, Never> { 3 }
        let kept = Agent.stillCurrent([("a.c", old), ("b.c", other)], started: [("a.c", newer)])
        XCTAssertEqual(kept.map(\.path), ["b.c"])
        XCTAssertTrue(old.isCancelled)
    }

    // MARK: the project's internet

    func testAllowInternetForThisProjectIsKeptForTheProject() throws {
        var session = Session(workspace: folder.path)
        XCTAssertNil(NetworkSettings.project(home: home, workspace: folder.path))
        try NetworkSettings.setComputer("web", home: home)
        XCTAssertEqual(NetworkSettings.mode(session, home: home), "web")
        try NetworkSettings.setProject("ask", home: home, workspace: folder.path)
        XCTAssertEqual(NetworkSettings.mode(session, home: home), "ask", "a new session in the project follows the project")
        session.network = "off"
        XCTAssertEqual(NetworkSettings.mode(session, home: home), "off", "a session's own choice still wins")
    }

    // MARK: precision from the scan

    func testTheScanStoresEachModelsPrecision() throws {
        let models = folder.appendingPathComponent("models-precision")
        try FileManager.default.createDirectory(at: models, withIntermediateDirectories: true)
        try Data(count: 2_000_000).write(to: models.appendingPathComponent("small-Q8_0.gguf"))
        let found = try XCTUnwrap(ModelLibrary.scan([("Test", models)]).first)
        XCTAssertEqual(found.precision, ModelPrecision.of(found))
        XCTAssertEqual(found.precisionLabel, "Q8_0")
    }
}

/// A count several tasks add to.
final class StartCounter: @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0
    func add() { lock.lock(); count += 1; lock.unlock() }
    var value: Int { lock.lock(); defer { lock.unlock() }; return count }
}
