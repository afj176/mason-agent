import XCTest
@testable import MasonCore

/// The before-and-after test proof (docs/design/test-proof.md). The reader, detection and verdict cases are the shared
/// fixtures in shared/test-proof/fixtures, which Windows and Linux check too. Mirrors Windows' TestProofChecks.
final class TestProofTests: XCTestCase {
    /// shared/test-proof in the repository, found from this source file (not the build folder).
    static let shared = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        .deletingLastPathComponent().appendingPathComponent("shared").appendingPathComponent("test-proof")

    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-test-proof-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func fixture(_ name: String) throws -> [[String: Any]] {
        let data = try Data(contentsOf: Self.shared.appendingPathComponent("fixtures").appendingPathComponent(name))
        return try XCTUnwrap((try JSONSerialization.jsonObject(with: data) as? [String: Any])?["cases"] as? [[String: Any]])
    }

    // MARK: catalog

    func testTheBuiltInCatalogIsTheSharedFile() throws {
        let file = try Data(contentsOf: Self.shared.appendingPathComponent("frameworks.json"))
        XCTAssertEqual(Data(TestFrameworks.catalogJSON.utf8), file, "TestFrameworksCatalog.swift must be shared/test-proof/frameworks.json byte for byte; regenerate it as its header says")
        let rows = TestFrameworks.catalog
        XCTAssertEqual(rows.map(\.key), try TestFrameworks.parse(String(decoding: file, as: UTF8.self)).map(\.key))
        let readers = ["junit", "trx", "tap", "go-json", "dart-json", "jest-json", "rspec-json", "cargo-text", "nextest-text", "unittest-text", "minitest-text", "exit"]
        XCTAssertTrue(rows.allSatisfy { readers.contains($0.reader) && !$0.markers.isEmpty && !$0.program.isEmpty && !$0.command.isEmpty && !$0.report.isEmpty },
                      "every framework names a known reader, markers, a program, a command and where its results are")
        XCTAssertTrue(Set(rows.map(\.key)).count == rows.count && rows.count >= 45, "each framework has its own key (\(rows.count) frameworks)")
        XCTAssertTrue(rows.filter { $0.command.contains("{report}") }.allSatisfy { $0.report.contains("{report}") } && rows.filter { $0.buildDirs != nil }.allSatisfy { $0.command.contains("{buildDir}") },
                      "a framework that writes a report reads that report, and one that needs a build folder uses it")
        XCTAssertTrue(TestFrameworks.globMatches("**/test_*.py", "test_a.py") && TestFrameworks.globMatches("**/test_*.py", "a/b/test_a.py") &&
                      !TestFrameworks.globMatches("**/test_*.py", "a/b/atest_a.py") && TestFrameworks.globMatches("src/*.ts", "src/a.ts") &&
                      !TestFrameworks.globMatches("src/*.ts", "src/x/a.ts") && TestFrameworks.globMatches("**/__tests__/**", "src/__tests__/a/b.js"),
                      "globs: ** spans folders, * stays inside one")
    }

    // MARK: shared fixtures

    func testEveryReaderCase() throws {
        for c in try fixture("readers.json") {
            let results = TestReports.read(c["reader"] as! String, (c["documents"] as! [String]))
            let expected = c["expected"] as! [[String: String]]
            let ok = results.count == expected.count && expected.allSatisfy { e in
                guard let r = results.first(where: { $0.id == e["id"] }) else { return false }
                return r.outcome == e["outcome"] && (e["file"] == nil || r.file == e["file"]) && (e["message"] == nil || r.message.contains(e["message"]!))
            }
            XCTAssertTrue(ok, "reader: \(c["name"] as! String) → " + results.map { $0.id + "=" + $0.outcome + ($0.file.map { "@" + $0 } ?? "") }.joined(separator: "; "))
        }
    }

    func testEveryDetectionCase() throws {
        for (n, c) in try fixture("detection.json").enumerated() {
            let project = base.appendingPathComponent("detect").appendingPathComponent(String(n + 1))
            for (name, content) in c["files"] as! [String: String] {
                let file = project.appendingPathComponent(name)
                try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
                try content.write(to: file, atomically: true, encoding: .utf8)
            }
            let missing = Set(c["missing"] as? [String] ?? [])
            let changed = c["changed"] as! [String]
            let root = try Workspace(path: project.path).root.path
            let suites = TestFrameworks.detect(root, changed: changed, hasWorkflow: { _ in true }, find: { framework, _ in missing.contains(framework.key) ? nil : framework.key })
            let expected = (c["expected"] as! [[String: String]]).map { $0["key"]! + "@" + $0["folder"]! }
            let found = suites.map { $0.framework.key + "@" + $0.relative }
            var ok = found == expected
            if ok, let first = suites.first, let tests = c["tests"] as? [String] { ok = tests.allSatisfy { TestFrameworks.isTestFile(first, root: root, path: $0) } }
            if ok, let first = suites.first, let sources = c["sources"] as? [String] { ok = sources.allSatisfy { !TestFrameworks.isTestFile(first, root: root, path: $0) } }
            XCTAssertTrue(ok, "detection: \(c["name"] as! String) → " + found.joined(separator: ", "))
        }
    }

    static func run(_ results: [[String]], usable: Bool = true) -> TestRun {
        TestRun(usable: usable, problem: usable ? "" : "it didn't build", results: results.map { TestOutcome(id: $0[0], outcome: $0[1], file: $0.count > 2 ? $0[2] : nil) }, exitCode: 0)
    }

    func testEveryVerdictCase() throws {
        let pytest = try XCTUnwrap(TestFrameworks.catalog.first { $0.key == "pytest" })
        let temp = base.path
        let suite = TestSuite(framework: pytest, folder: temp, program: "python", buildDir: nil)
        for c in try fixture("verdicts.json") {
            let after = Self.run(c["after"] as! [[String]])
            let before = (c["before"] as? [String: Any]).map { Self.run($0["results"] as! [[String]], usable: $0["usable"] as! Bool) }
            let confirm = (c["confirm"] as? [[String]]).map { Self.run($0) }
            let flaky = Set(c["flaky"] as? [String] ?? []), fresh = Set(c["newTests"] as? [String] ?? [])
            let judged = TestProof.judge(suite, after: after, before: before, confirm: confirm, testFiles: Set(c["testFiles"] as! [String]), sourceFiles: Set(c["sourceFiles"] as! [String]),
                                         root: temp, flaky: { flaky.contains($0) }, isNew: { fresh.contains($0.id) })
            let expected = (c["expected"] as! [[String: String]]).map { [$0["id"]!, $0["verdict"]!, $0["before"]!] }
            let ok = judged.tests.map { [$0.id, $0.verdict, $0.before] } == expected && judged.still == c["still"] as! Int && judged.uncompared == c["uncompared"] as! Int
            XCTAssertTrue(ok, "verdict: \(c["name"] as! String) → " + judged.tests.map { "\($0.id)=\($0.verdict)/\($0.before)" }.joined(separator: "; ") + " still \(judged.still) uncompared \(judged.uncompared)")
        }
    }

    // MARK: records and card

    func testFlakyRecords() throws {
        let home = base.appendingPathComponent("records"), project = base.appendingPathComponent("records-project").path
        let records = TestRecords.load(home: home, root: project)
        records.add("pytest", Self.run([["a", "passed"], ["b", "passed"]]), fingerprint: "fp1")
        records.add("pytest", Self.run([["a", "failed"], ["b", "failed"]]), fingerprint: "fp2")
        try records.save()
        let again = TestRecords.load(home: home, root: project)
        XCTAssertFalse(again.isFlaky("pytest", "a"), "a test that passed on one code and failed on another is not flaky")
        again.add("pytest", Self.run([["a", "passed"]]), fingerprint: "fp2")
        XCTAssertTrue(again.isFlaky("pytest", "a") && !again.isFlaky("pytest", "b"), "a test that passed and failed on the same code is flaky, and the record survives a reload")
        again.add("pytest", Self.run([["b", "passed"]], usable: false), fingerprint: "fp2")
        XCTAssertFalse(again.isFlaky("pytest", "b"), "an unusable run is not recorded")
    }

    func testTheCardSaysWhatEachTestShowed() {
        let proof = TestProofResult(
            suites: [ProofSuite(key: "pytest", name: "pytest", folder: "", command: "python -m pytest", reader: "junit", comparedBefore: true, stillPassing: 41)],
            tests: [ProofTest(suite: "pytest", id: "tests.test_calc.test_total", verdict: TestVerdicts.proven, file: "tests/test_calc.py", before: "failed"),
                    ProofTest(suite: "pytest", id: "tests.test_calc.test_weak", verdict: TestVerdicts.doesntProve, file: "tests/test_calc.py"),
                    ProofTest(suite: "pytest", id: "tests.test_cart.test_add", verdict: TestVerdicts.broke, message: "AssertionError: assert 2 == 3\nmore", file: "tests/test_cart.py", before: "passed")])
        let card = CheckWords.build(nil, proof: proof, state: "Needs verification", detail: "1 test fails. See activity.", running: false)
        XCTAssertEqual(card.groups.count, 1)
        let group = card.groups[0], rows = group.rows
        XCTAssertEqual(group.label, "Tests · pytest")
        XCTAssertEqual(rows[0].what, "`test_add` broke", "a broken test leads the Tests group")
        XCTAssertEqual(rows[0].saw, "AssertionError: assert 2 == 3")
        XCTAssertEqual(rows[0].expected, "Passes, as before")
        XCTAssertEqual(rows[1].what, "`test_total` proves the change")
        XCTAssertEqual(rows[1].how, "Failed before your change, passes now")
        XCTAssertEqual(rows[2].what, "`test_weak` passes with or without your change")
        XCTAssertEqual(rows[3].what, "41 other tests still pass")
        XCTAssertEqual(rows[3].how, "Ran before and after your change")
        XCTAssertEqual(card.headline, "1 of 4 checks failed")
        XCTAssertEqual(card.tone, .bad)
        let text = CheckWords.text(card)
        XCTAssertTrue(!text.contains("doesnt-prove") && !text.contains("junit") && !text.contains("broke\"") && text.contains("Tests · pytest"), "no verdict codes or reader names reach the words")
        let only = CheckWords.build(nil, proof: TestProofResult(suites: [ProofSuite(key: "zig", name: "zig build test", folder: "", command: "zig build test", reader: "exit", comparedBefore: true)],
                                                                tests: [ProofTest(suite: "zig", id: "", verdict: TestVerdicts.proven, before: "failed")]), state: "Completed", detail: "", running: false)
        XCTAssertEqual(only.groups[0].rows.map(\.what), ["The project's tests prove the change"], "a whole-suite proof reads as the project's tests")
        XCTAssertEqual(only.headline, "The check passed")
        XCTAssertEqual(TestProof.shortName("lib::tests::sums"), "sums")
        XCTAssertEqual(TestProof.shortName("CartTest#test_totals"), "test_totals")
        XCTAssertEqual(ActivityScenes.kind(of: "test_proof"), .command)
    }

    // MARK: end to end

    static let oldTests = "import unittest\nfrom calc import total\n\nclass CalcTest(unittest.TestCase):\n    def test_type(self):\n        self.assertIsInstance(total([1]), int)\n"
    static let newTests = oldTests + "\n    def test_total(self):\n        self.assertEqual(total([1, 2]), 3)\n"
    static func calc(_ body: String) -> String { "def total(xs):\n    " + body + "\n" }

    final class Counter: @unchecked Sendable { var runs = 0 }

    func python(_ project: URL) throws -> Workspace {
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        let workspace = try Workspace(path: project.path)
        let unittest = try XCTUnwrap(TestFrameworks.catalog.first { $0.key == "unittest" })
        try XCTSkipIf(TestFrameworks.findProgram(unittest, folder: workspace.root.path) == nil, "no Python on this computer")
        // The run on the code before the change happens in a temporary Git worktree, so the project is a repository.
        let git = Process()
        git.executableURL = URL(fileURLWithPath: "/usr/bin/env")
        git.arguments = ["sh", "-c", "git init -q && git -c user.name=t -c user.email=t@t.invalid commit -q --allow-empty -m start"]
        git.currentDirectoryURL = project
        try git.run(); git.waitUntilExit()
        try XCTSkipIf(git.terminationStatus != 0, "git is not available")
        return workspace
    }

    func proofContext(_ workspace: Workspace, _ home: URL, _ start: UUID, _ run: @escaping (String, String, TimeInterval) async throws -> TestCommandResult) -> TestProofContext {
        var context = TestProofContext(workspace: workspace, home: home, startSnapshot: start, run: run)
        context.git = { arguments in try await Experiments.git(workspace, arguments, identity: false) }
        return context
    }

    func write(_ text: String, _ path: String, in workspace: Workspace) throws { try workspace.write(path, text) }
    func read(_ path: String, in workspace: Workspace) throws -> String { try workspace.read(path) }

    /// A real Python project: the proof puts the original code back, runs unittest, and restores the change.
    func testARealPythonProjectIsProvenBrokenStoppedAndRecovered() async throws {
        let home = base.appendingPathComponent("home")
        let workspace = try python(base.appendingPathComponent("python"))
        let counter = Counter()
        let run: (String, String, TimeInterval) async throws -> TestCommandResult = { line, folder, limit in
            counter.runs += 1
            let r = try await Shell.run(line, in: workspace, sandboxed: false, timeout: limit, folder: URL(fileURLWithPath: folder))
            return TestCommandResult(exitCode: Int(r.exitCode), output: r.output, timedOut: r.timedOut, truncated: r.truncated)
        }
        try write(Self.calc("return sum(xs) - 1"), "calc.py", in: workspace)
        try write(Self.oldTests, "test_calc.py", in: workspace)

        // 1. The fix and a new test: the new test failed on the old code and passes now.
        var start = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write(Self.calc("return sum(xs)"), "calc.py", in: workspace)
        try write(Self.newTests, "test_calc.py", in: workspace)
        var proof = try await TestProof.prove(self.proofContext(workspace, home, start.id, run))
        XCTAssertEqual(proof?.tests.count, 1, "\(String(describing: proof))")
        XCTAssertTrue(proof?.tests.contains { $0.id.hasSuffix("test_total") && $0.verdict == TestVerdicts.proven && $0.before == "failed" } == true)
        XCTAssertEqual(proof?.suites.first?.stillPassing, 1)
        XCTAssertEqual(proof?.blocking.count, 0)
        XCTAssertEqual(try read("calc.py", in: workspace), Self.calc("return sum(xs)"), "the change is back in place after the proof")
        XCTAssertEqual(try read("test_calc.py", in: workspace), Self.newTests)
        let sandbox = workspace.root.appendingPathComponent(".mason-sandbox").path
        XCTAssertEqual((try? FileManager.default.contentsOfDirectory(atPath: sandbox)) ?? [], [], "its scratch folder is gone")

        // 2. A change that breaks a passing test is a break, confirmed by one more run.
        start = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write(Self.calc("return sum(xs) * 2"), "calc.py", in: workspace)
        counter.runs = 0
        proof = try await TestProof.prove(self.proofContext(workspace, home, start.id, run))
        XCTAssertTrue(proof?.blocking.contains { $0.id.hasSuffix("test_total") && $0.verdict == TestVerdicts.broke } == true, "\(String(describing: proof))")
        XCTAssertEqual(counter.runs, 3, "a break is confirmed by one more run")
        XCTAssertTrue(proof.flatMap { TestProof.handback($0) }?.contains("passed before your change and fails now") == true)

        // 3. Stopped while the original code is back: the change is restored anyway.
        start = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write(Self.calc("return sum(xs) + 0"), "calc.py", in: workspace)
        let calls = Counter()
        let stopping: (String, String, TimeInterval) async throws -> TestCommandResult = { line, folder, limit in
            calls.runs += 1
            if calls.runs == 2 { withUnsafeCurrentTask { $0?.cancel() }; try Task.checkCancellation() }
            return try await run(line, folder, limit)
        }
        let startId = start.id
        let stopped = await Task { () -> Bool in
            do { _ = try await TestProof.prove(self.proofContext(workspace, home, startId, stopping)); return false }
            catch is CancellationError { return true } catch { return false }
        }.value
        XCTAssertTrue(stopped)
        XCTAssertEqual(try read("calc.py", in: workspace), Self.calc("return sum(xs) + 0"), "stopping during the run on the original code leaves the change in place")

        // 4. A crash while the original code is back: the next run's recovery puts the change back.
        let after = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write(Self.calc("return 42"), "calc.py", in: workspace)
        let journal = TestProof.journal(home, workspace.root.path)
        func writeJournal() throws {
            try FileManager.default.createDirectory(at: journal.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONSerialization.data(withJSONObject: ["after": after.id.uuidString, "from": start.id.uuidString]).write(to: journal)
        }
        try writeJournal()
        let conflicts = TestProof.recover(home: home, workspace: workspace)
        XCTAssertEqual(try read("calc.py", in: workspace), Self.calc("return 42"), "recovery never overwrites a file that changed since Mason left it")
        XCTAssertEqual(conflicts, ["calc.py"], "and says which")
        XCTAssertFalse(FileManager.default.fileExists(atPath: journal.path))
        try write(Self.calc("return sum(xs) * 2"), "calc.py", in: workspace)
        try writeJournal()
        // Mason's start-up recovery, as the session store runs it for every project it has sessions in.
        XCTAssertEqual(TestProof.recoverAll(home: home, workspaces: [workspace.root.path, workspace.root.path]), [workspace.root.path])
        XCTAssertEqual(try read("calc.py", in: workspace), Self.calc("return sum(xs) + 0"), "after a crash with the original code in place, recovery puts the change back")
        XCTAssertFalse(FileManager.default.fileExists(atPath: journal.path))

        // 5. Only tests changed: nothing to compare, the tests just run.
        start = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write(Self.oldTests + "\n    def test_empty(self):\n        self.assertEqual(total([]), 0)\n", "test_calc.py", in: workspace)
        counter.runs = 0
        proof = try await TestProof.prove(self.proofContext(workspace, home, start.id, run))
        XCTAssertEqual(proof?.onlyTestsChanged, true)
        XCTAssertEqual(counter.runs, 1, "when only tests changed they run once, with nothing to compare")
        XCTAssertEqual(proof?.suites.first?.stillPassing, 2)

        // A test program that stops with an error and prints nothing (one that can't start, say) is a problem with a reason.
        start = try StoredSnapshots.capture(home: home, workspace: workspace)
        try write(Self.calc("return sum(xs) + 1"), "calc.py", in: workspace)
        let silent: (String, String, TimeInterval) async throws -> TestCommandResult = { _, _, _ in TestCommandResult(exitCode: 139, output: "", timedOut: false, truncated: false) }
        proof = try await TestProof.prove(self.proofContext(workspace, home, start.id, silent))
        XCTAssertEqual(proof?.suites.first?.problem, "it stopped without printing anything", "a silent failure says so instead of reading as no checks")
        XCTAssertEqual(proof?.tests.count, 0)
    }

    /// The agent's finish path: approval once in an edit mode, a broken test handed back, then the fix proven.
    func testTheAgentHandsBackABreakAndFinishesProven() async throws {
        let home = base.appendingPathComponent("agent-home")
        let workspace = try python(base.appendingPathComponent("agent-python"))
        try write(Self.calc("return sum(xs) - 1"), "calc.py", in: workspace)
        try write(Self.oldTests + "\n    def test_one(self):\n        self.assertEqual(total([5]), 4)\n", "test_calc.py", in: workspace)
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: workspace.root.path, permission: .workspaceEdits)
        let model = ScriptedModel([
            call("write_file", ["path": "calc.py", "content": Self.calc("return sum(xs)")]),
            ModelReply(text: "Fixed total."),
            call("write_file", ["path": "test_calc.py", "content": Self.newTests]),
            ModelReply(text: "Updated the test and added one."),
        ])
        let asking = Asked()
        let agent = Agent(store: store, model: model, approve: { request in asking.add(request.tool); return request.tool == "test_proof" }, emit: { _ in })
        agent.provesChangesOverride = true   // Settings › Prove changes with tests, off by default
        // Python runs the tests four times; a stalled interpreter fails here within the bound instead of holding the job.
        agent.timeLimit = 180
        let starting = session
        session = try await bounded(240, "Handing back the break and proving the fix") { () async throws -> Session in
            var running = starting
            await agent.run(&running, request: "Make total return the sum.")
            return running
        }
        let asked = asking.tools
        XCTAssertEqual(asked, ["test_proof"], "the edit modes ask once before running the tests")
        XCTAssertTrue(session.messages.contains { $0.role == "user" && $0.content.contains("`test_one`: it passed before your change and fails now.") },
                      "a test the change broke goes back to the model")
        XCTAssertTrue(session.turns.last?.caught?.contains { $0.kind == "regression" } == true)
        let proof = try XCTUnwrap(session.turns.last?.testProof)
        XCTAssertTrue(proof.blocking.isEmpty, "\(proof)")
        XCTAssertTrue(proof.tests.contains { $0.id.hasSuffix("test_total") && $0.verdict == TestVerdicts.proven }, "\(proof)")
        XCTAssertEqual(session.ending?.code, "done")
        XCTAssertEqual(session.detail, "Completed · 2 files changed · proven by 1 test")
        XCTAssertEqual(session.activities.filter { $0.tool == "test_proof" }.map(\.subject), ["unittest before and after your change", "unittest before and after your change"])
        XCTAssertTrue(CheckWords.text(CheckWords.build(nil, proof: proof, state: "Completed", detail: "", running: false)).contains("`test_total` proves the change"))
    }
}

/// The tools the approval callback was asked about, safe to fill from the agent's task.
final class Asked: @unchecked Sendable {
    private let lock = NSLock()
    private var list: [String] = []
    func add(_ tool: String) { lock.lock(); list.append(tool); lock.unlock() }
    var tools: [String] { lock.lock(); defer { lock.unlock() }; return list }
}
