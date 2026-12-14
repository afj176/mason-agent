import XCTest
@testable import MasonCore

/// Fixes from the harness-speed review (docs/design/harness-speed.md): kept language servers, sessions saved by
/// older versions, what the model saw after a helper or hook, the context default, loose edits, the sandbox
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

    // MARK: sessions and records saved by older versions

    func testATurnSavedWithChecksAndProofsStillDecodes() throws {
        let old = #"""
        {"id":"6F9619FF-8B86-D011-B42D-00C04FC964FF","request":"Do it","answer":"Done.","changes":[],"undone":false,"firstActivity":0,
         "verification":{"workflow":"verify","command":"sh -c true","verdict":"passed","exitCode":0,"output":"","repairs":0},
         "checks":{"results":[{"check":{"unit":1,"feature":"A heading","kind":"browser_heading","path":"index.html","target":"","expected":"Orders"},"state":"passed","detail":""}],"unverified":["Make it pretty"],"repairs":1},
         "testProof":{"suites":[{"name":"npm test","tests":[{"id":"adds","verdict":"proves"}]}]},
         "verifyBaseline":{"exitCode":0,"timedOut":false,"output":"ok"},"proofStart":"6F9619FF-8B86-D011-B42D-00C04FC964FF"}
        """#
        let turn = try JSONDecoder().decode(Turn.self, from: Data(old.utf8))
        XCTAssertEqual(turn.request, "Do it")
        XCTAssertEqual(turn.answer, "Done.")
        XCTAssertNil(RunEnding.style("unverified"), "an ending only checks gave shows as the session's state did")
        let coding = try JSONDecoder().decode(ModelRecord.Coding.self, from: Data(#"{"runs":3,"completed":1,"needsVerification":1,"stopped":1,"failed":0}"#.utf8))
        XCTAssertEqual([coding.runs, coding.completed, coding.stopped, coding.failed], [3, 1, 1, 0])
    }

    /// An older version put a project's original code back to run its tests on it, and journaled the swap. If it
    /// stopped there, the user's change is put back as Mason starts; a file changed since is left alone.
    func testAChangeAnOlderVersionSetAsideIsPutBackAtStart() throws {
        let workspace = try Workspace(path: folder.path)
        let root = workspace.root.path
        func snapshot(_ files: [String: String]) throws -> UUID {
            let base = StoredSnapshots.folder(home, root)
            try FileManager.default.createDirectory(at: base.appendingPathComponent("blobs"), withIntermediateDirectories: true)
            var listed: [StoredSnapshots.File] = []
            for (path, text) in files.sorted(by: { $0.key < $1.key }) {
                let hash = StoredSnapshots.hash(Data(text.utf8))
                try Data(text.utf8).write(to: base.appendingPathComponent("blobs").appendingPathComponent(hash))
                listed.append(StoredSnapshots.File(path: path, hash: hash))
            }
            let manifest = StoredSnapshots.Manifest(id: UUID(), files: listed, complete: true)
            try JSONEncoder().encode(manifest).write(to: base.appendingPathComponent(manifest.id.uuidString + ".json"))
            return manifest.id
        }
        // The original code is in place; the user's change to a.txt and their new b.txt are only in the snapshot.
        let original = try snapshot(["a.txt": "old\n", "c.txt": "old\n"])
        let changed = try snapshot(["a.txt": "new\n", "b.txt": "added\n", "c.txt": "new\n"])
        try workspace.write("a.txt", "old\n")
        try workspace.write("c.txt", "edited since\n")
        let journal = StoredSnapshots.journal(home, root)
        try FileManager.default.createDirectory(at: journal.deletingLastPathComponent(), withIntermediateDirectories: true)
        try JSONEncoder().encode(StoredSnapshots.Swap(after: changed, from: original)).write(to: journal)

        XCTAssertEqual(StoredSnapshots.putBackInterrupted(home: home, workspaces: [root, root]), [root])
        XCTAssertEqual(try workspace.read("a.txt"), "new\n", "the change is back")
        XCTAssertEqual(try workspace.read("b.txt"), "added\n", "and the file it added")
        XCTAssertEqual(try workspace.read("c.txt"), "edited since\n", "a file changed meanwhile is left alone")
        XCTAssertFalse(FileManager.default.fileExists(atPath: journal.path), "the journal is dropped")
        XCTAssertEqual(StoredSnapshots.putBackInterrupted(home: home, workspaces: [root]), [], "nothing to put back the second time")
    }

    // MARK: the verify cache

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

    func testAModelThatDeclaresNoContextGetsSizesUpTo32K() {
        let undeclared = ModelMemoryProfile(weightBytes: 1_000_000, kvBytesPerToken: 1, workspaceBytes: 0, maxContext: 4096, contextDeclared: false)
        XCTAssertEqual(ContextSizes.ladder(undeclared).last, ContextSizes.undeclaredTop)
        XCTAssertEqual(ModelMemory.label(ContextSizes.undeclaredTop), "32K")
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
    }
}

/// A count several tasks add to.
final class StartCounter: @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0
    func add() { lock.lock(); count += 1; lock.unlock() }
    var value: Int { lock.lock(); defer { lock.unlock() }; return count }
}
