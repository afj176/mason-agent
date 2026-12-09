import Foundation

/// What one test showed (docs/design/test-proof.md §3). `before` is "failed", "missing" or "".
public struct ProofTest: Codable, Equatable, Sendable {
    public var suite: String
    public var id: String
    public var verdict: String
    public var message: String
    public var file: String?
    public var before: String = ""
    public init(suite: String, id: String, verdict: String, message: String = "", file: String? = nil, before: String = "") {
        self.suite = suite; self.id = id; self.verdict = verdict; self.message = message; self.file = file; self.before = before
    }
}

/// One suite's runs. `problem` says why the after run could not be used; `beforeProblem` why the before run could not.
public struct ProofSuite: Codable, Equatable, Sendable {
    public var key: String
    public var name: String
    public var folder: String
    public var command: String
    public var reader: String
    public var comparedBefore = false
    public var stillPassing = 0
    public var uncompared = 0
    public var problem = ""
    public var beforeProblem = ""
    public init(key: String, name: String, folder: String, command: String, reader: String, comparedBefore: Bool = false, stillPassing: Int = 0,
                uncompared: Int = 0, problem: String = "", beforeProblem: String = "") {
        self.key = key; self.name = name; self.folder = folder; self.command = command; self.reader = reader; self.comparedBefore = comparedBefore
        self.stillPassing = stillPassing; self.uncompared = uncompared; self.problem = problem; self.beforeProblem = beforeProblem
    }
}

/// A request's before-and-after test proof, kept on its turn.
public struct TestProofResult: Codable, Equatable, Sendable {
    public var suites: [ProofSuite] = []
    public var tests: [ProofTest] = []
    /// Files someone changed while Mason had the original code back; they were left as they were.
    public var conflicts: [String] = []
    public var onlyTestsChanged = false
    public init(suites: [ProofSuite] = [], tests: [ProofTest] = [], conflicts: [String] = [], onlyTestsChanged: Bool = false) {
        self.suites = suites; self.tests = tests; self.conflicts = conflicts; self.onlyTestsChanged = onlyTestsChanged
    }
    public var blocking: [ProofTest] { tests.filter { $0.verdict == TestVerdicts.broke || $0.verdict == TestVerdicts.fails } }
    public var proven: Int { tests.filter { $0.verdict == TestVerdicts.proven }.count }
}

public enum TestVerdicts {
    public static let proven = "proven", new = "new", doesntProve = "doesnt-prove", broke = "broke", fails = "fails",
                      alreadyFailing = "already-failing", flaky = "flaky"
}

/// A test command's result, as the proof needs it.
public struct TestCommandResult: Sendable {
    public var exitCode: Int
    public var output: String
    public var timedOut = false
    public var truncated = false
    public init(exitCode: Int, output: String, timedOut: Bool = false, truncated: Bool = false) {
        self.exitCode = exitCode; self.output = output; self.timedOut = timedOut; self.truncated = truncated
    }
}

/// One run of one suite: the per-test results, or why it could not be used.
public struct TestRun: Sendable {
    public var usable: Bool
    public var problem: String
    public var results: [TestOutcome]
    public var exitCode: Int
    public init(usable: Bool, problem: String, results: [TestOutcome], exitCode: Int) { self.usable = usable; self.problem = problem; self.results = results; self.exitCode = exitCode }
    public subscript(_ id: String) -> TestOutcome? { results.first { $0.id == id } }
}

public struct TestProofContext {
    public var workspace: Workspace
    /// Mason's data home: snapshots, the journal and the records live there.
    public var home: URL
    public var startSnapshot: UUID
    /// Runs a command line from a folder through the session's shell, within a time limit (seconds).
    public var run: (_ line: String, _ folder: String, _ limit: TimeInterval) async throws -> TestCommandResult
    /// Runs one of the project's workflows by name (the verify workflow).
    public var workflow: ((String) async throws -> TestCommandResult)?
    /// Runs one of the project's workflows by name from another folder: the "before" worktree.
    public var workflowIn: ((String, String) async throws -> TestCommandResult)?
    /// Runs git with these arguments in the project and returns what it printed; nil leaves out the "before" run.
    public var git: (([String]) async throws -> String)?
    public var hasWorkflow: ((String) -> Bool)?
    public var limit: TimeInterval = 600
    /// Told before each run, for the status line: "Running pytest on the code before your change".
    public var progress: ((String) -> Void)?
    public init(workspace: Workspace, home: URL, startSnapshot: UUID, run: @escaping (String, String, TimeInterval) async throws -> TestCommandResult) {
        self.workspace = workspace; self.home = home; self.startSnapshot = startSnapshot; self.run = run
    }
}

/// The before-and-after test proof (docs/design/test-proof.md). Runs the project's own test suites after the change
/// and, when source files changed, on the original source with the current tests, then compares them test by test.
/// The same behaviour as Windows' CodeTestProof and Linux's.
public enum TestProof {
    static let scratchPrefix = "test-proof-"

    static func journal(_ home: URL, _ root: String) -> URL {
        home.appendingPathComponent("test-proof").appendingPathComponent(StoredSnapshots.key(root) + ".json")
    }

    /// The journal of a swap: restoring from `from` to `after` puts the change back.
    struct Swap: Codable { var after: UUID; var from: UUID }

    /// Puts a change back if Mason stopped while the original code was in place. Returns files it could not restore
    /// because they changed meanwhile.
    @discardableResult
    public static func recover(home: URL, workspace: Workspace) -> [String] {
        let path = journal(home, workspace.root.path)
        guard FileManager.default.fileExists(atPath: path.path) else { return [] }
        var conflicts: [String] = []
        if let data = try? Data(contentsOf: path), let swap = try? JSONDecoder().decode(Swap.self, from: data) {
            conflicts = (try? StoredSnapshots.restore(home: home, workspace: workspace, from: swap.from, to: swap.after).conflicts) ?? []
        }
        try? FileManager.default.removeItem(at: path)
        return conflicts
    }

    /// Puts back every journaled change under Mason's data home, as Mason starts. Returns the projects it touched.
    @discardableResult
    public static func recoverAll(home: URL, workspaces: [String]) -> [String] {
        var touched: [String] = []
        for path in Set(workspaces) {
            guard let workspace = try? Workspace(path: path), FileManager.default.fileExists(atPath: journal(home, workspace.root.path).path) else { continue }
            recover(home: home, workspace: workspace); touched.append(path)
        }
        return touched
    }

    public static func prove(_ c: TestProofContext) async throws -> TestProofResult? {
        let root = c.workspace.root.path
        recover(home: c.home, workspace: c.workspace)
        guard let start = StoredSnapshots.read(home: c.home, root: root, id: c.startSnapshot) else { return nil }
        let after = try StoredSnapshots.capture(home: c.home, workspace: c.workspace, keeping: [start.id])
        var startFiles: [String: String] = [:], afterFiles: [String: String] = [:]
        for f in start.files { startFiles[f.path] = f.hash }
        for f in after.files { afterFiles[f.path] = f.hash }
        let changed = Set(startFiles.keys).union(afterFiles.keys).filter { startFiles[$0] != afterFiles[$0] }.sorted()
        if changed.isEmpty { return nil }
        let suites = TestFrameworks.detect(root, changed: changed, hasWorkflow: c.hasWorkflow)
        if suites.isEmpty { return nil }

        let testFiles = Set(changed.filter { path in suites.contains { TestFrameworks.isTestFile($0, root: root, path: path) } })
        let sourceFiles = Set(changed.filter { !testFiles.contains($0) })
        var result = TestProofResult(onlyTestsChanged: sourceFiles.isEmpty)

        let scratch = c.workspace.root.appendingPathComponent(".mason-sandbox").appendingPathComponent(scratchPrefix + String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(12)).lowercased())
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: scratch) }

        var afterRuns: [Int: TestRun] = [:]
        for (index, suite) in suites.enumerated() {
            c.progress?("Running \(suite.framework.name) on your change")
            afterRuns[index] = try await runSuite(c, suite, scratch.appendingPathComponent("after-" + suite.framework.key))
        }

        // The "before" run happens in a temporary Git worktree holding the original source with the current tests,
        // never in the user's files (docs/design/agent-loop.md §2). Outside a Git repository there is no before run.
        var beforeRuns: [Int: TestRun] = [:]
        var swapped: StoredSnapshots.Manifest?
        if !sourceFiles.isEmpty, afterRuns.values.contains(where: { $0.usable }), let git = c.git {
            let tree = scratch.appendingPathComponent("before")
            func removeTree() async {
                _ = try? await git(["worktree", "remove", "--force", tree.path])
                try? FileManager.default.removeItem(at: tree)
                _ = try? await git(["worktree", "prune"])
            }
            // A worktree Git could not make is said on each suite, never a before run that silently didn't happen.
            var added = true
            do { _ = try await git(["worktree", "add", "--detach", tree.path, "HEAD"]) } catch {
                added = false
                let said = lastLine(String(describing: error))
                for (index, _) in suites.enumerated() where afterRuns[index]!.usable {
                    beforeRuns[index] = TestRun(usable: false, problem: "Git could not make the temporary worktree" + (said.isEmpty ? "" : ": " + said), results: [], exitCode: -1)
                }
                await removeTree()
            }
            if added {
                do {
                    try await fillBefore(c, tree: tree, start: start, sourceFiles: sourceFiles, testFiles: testFiles, git: git)
                    swapped = start
                    for (index, suite) in suites.enumerated() where afterRuns[index]!.usable {
                        try Task.checkCancellation()
                        let there = moved(suite, from: root, to: tree.path)
                        // The before run happens only inside the worktree, never in the user's files.
                        guard there.folder == tree.path || there.folder.hasPrefix(tree.path + "/") else {
                            beforeRuns[index] = TestRun(usable: false, problem: "its folder is not inside the temporary worktree", results: [], exitCode: -1)
                            continue
                        }
                        c.progress?("Running \(suite.framework.name) on the code before your change")
                        beforeRuns[index] = try await runSuite(c, there, scratch.appendingPathComponent("before-" + suite.framework.key), root: tree.path)
                    }
                } catch {
                    await removeTree()
                    throw error
                }
                await removeTree()
            }
        }

        // A test that passed before and fails now is run once more, so a flaky one is not taken for a break.
        var confirmRuns: [Int: TestRun] = [:]
        for (index, suite) in suites.enumerated() {
            guard let b = beforeRuns[index], b.usable, let a = afterRuns[index] else { continue }
            if !a.results.contains(where: { $0.outcome == "failed" && b[$0.id]?.outcome == "passed" }) { continue }
            c.progress?("Running \(suite.framework.name) again to confirm a failure")
            confirmRuns[index] = try await runSuite(c, suite, scratch.appendingPathComponent("confirm-" + suite.framework.key))
        }

        let records = TestRecords.load(home: c.home, root: root)
        for (index, suite) in suites.enumerated() {
            let fpAfter = fingerprint(after, suite)
            records.add(suite.framework.key, afterRuns[index]!, fingerprint: fpAfter)
            if let b = beforeRuns[index], let swapped { records.add(suite.framework.key, b, fingerprint: fingerprint(swapped, suite)) }
            if let again = confirmRuns[index] { records.add(suite.framework.key, again, fingerprint: fpAfter) }
        }
        try? records.save()

        for (index, suite) in suites.enumerated() {
            let judged = judge(suite, after: afterRuns[index]!, before: beforeRuns[index], confirm: confirmRuns[index], testFiles: testFiles, sourceFiles: sourceFiles,
                               root: root, flaky: { records.isFlaky(suite.framework.key, $0) }, isNew: { isNew(c, suite, start: start, testFiles: testFiles, test: $0) })
            result.tests += judged.tests
            let before = beforeRuns[index], a = afterRuns[index]!
            result.suites.append(ProofSuite(key: suite.framework.key, name: suite.framework.name, folder: suite.relative, command: command(suite, report: "{report}", reportDir: "{reportDir}"),
                                            reader: suite.framework.reader, comparedBefore: before?.usable == true, stillPassing: judged.still, uncompared: judged.uncompared,
                                            problem: a.usable ? "" : a.problem, beforeProblem: before.map { $0.usable ? "" : $0.problem } ?? ""))
        }
        return result
    }

    /// Makes the worktree (checked out at HEAD) the project as it was before the change, with the current tests: each
    /// changed source file as it was at the start of the request, every other file that differs from HEAD as it is now.
    static func fillBefore(_ c: TestProofContext, tree: URL, start: StoredSnapshots.Manifest, sourceFiles: Set<String>, testFiles: Set<String>,
                           git: ([String]) async throws -> String) async throws {
        let root = c.workspace.root.path
        let listed = try await git(["status", "--porcelain=v1", "-z", "--untracked-files=all"])
        var paths = sourceFiles.union(testFiles)
        var fields = listed.split(separator: "\u{0}", omittingEmptySubsequences: true).map(String.init)[...]
        while let entry = fields.popFirst() {
            guard entry.count > 3 else { continue }
            let code = entry.prefix(2), path = String(entry.dropFirst(3))
            paths.insert(path)
            if code.contains("R") || code.contains("C"), let old = fields.popFirst() { paths.insert(old) }
        }
        for path in paths.sorted() where !path.hasPrefix(".mason-sandbox/") {
            try Task.checkCancellation()
            let target = tree.appendingPathComponent(path)
            var data: Data?
            if sourceFiles.contains(path) {
                if let hash = start.hash(path) {
                    guard let saved = StoredSnapshots.content(home: c.home, root: root, hash: hash) else { throw MasonError("The saved copy of \(path) is missing.") }
                    data = saved
                }
            } else {
                data = FileManager.default.contents(atPath: c.workspace.root.appendingPathComponent(path).path)
            }
            if let data {
                try FileManager.default.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
                try data.write(to: target)
            } else {
                try? FileManager.default.removeItem(at: target)
            }
        }
    }

    /// The same suite in another copy of the project.
    static func moved(_ suite: TestSuite, from root: String, to tree: String) -> TestSuite {
        var copy = suite
        // Suites' folders are standardized, which on macOS drops "/private" from /private/var and /private/tmp, while
        // the workspace root is the real path: either spelling of the root moves.
        let roots = Array(Set([root, TestFrameworks.trimmed(root), realPath(root)])).sorted { $0.count > $1.count }
        func move(_ path: String) -> String {
            for r in roots {
                if path == r { return tree }
                if path.hasPrefix(r + "/") { return tree + String(path.dropFirst(r.count)) }
            }
            return path
        }
        copy.folder = move(suite.folder)
        copy.buildDir = suite.buildDir.map(move)
        return copy
    }

    /// Writes the original version of each changed source file (removing ones the change added), keeps the current
    /// tests, and journals the swap so an interrupted run can be put back. Kept for recovering older runs; the proof
    /// now runs the "before" side in a worktree.
    static func putBack(_ c: TestProofContext, start: StoredSnapshots.Manifest, sourceFiles: Set<String>, after: StoredSnapshots.Manifest) throws -> StoredSnapshots.Manifest {
        let root = c.workspace.root.path
        let path = journal(c.home, root)
        try FileManager.default.createDirectory(at: path.deletingLastPathComponent(), withIntermediateDirectories: true)
        // The journal is written before anything moves. Restoring from the start snapshot to the after one puts back
        // every file still in its original state, so it is right whether Mason stops halfway through the swap or after it.
        try JSONEncoder().encode(Swap(after: after.id, from: start.id)).write(to: path, options: .atomic)
        for file in sourceFiles.sorted() {
            try Task.checkCancellation()
            if let hash = start.hash(file) {
                guard let data = StoredSnapshots.content(home: c.home, root: root, hash: hash) else { throw MasonError("The saved copy of \(file) is missing.") }
                try c.workspace.write(file, data: data)
            } else { try c.workspace.delete(file) }
        }
        return try StoredSnapshots.capture(home: c.home, workspace: c.workspace, keeping: [start.id, after.id])
    }

    /// A hash of the suite folder's files as a snapshot recorded them: the same code gives the same fingerprint.
    public static func fingerprint(_ snapshot: StoredSnapshots.Manifest, _ suite: TestSuite) -> String {
        let prefix = suite.relative.isEmpty ? "" : (suite.relative.hasSuffix("/") ? suite.relative : suite.relative + "/")
        var text = ""
        for file in snapshot.files.filter({ $0.path.lowercased().hasPrefix(prefix.lowercased()) }).sorted(by: { Array($0.path.utf16).lexicographicallyPrecedes(Array($1.path.utf16)) }) {
            text += file.path + "\u{0}" + file.hash + "\n"
        }
        return String(StoredSnapshots.hash(Data(text.utf8)).prefix(24))
    }

    static func quote(_ path: String) -> String { path.contains(" ") ? "\"" + path + "\"" : path }

    public static func command(_ suite: TestSuite, report: String, reportDir: String) -> String {
        suite.framework.command.replacingOccurrences(of: "{program}", with: suite.program).replacingOccurrences(of: "{report}", with: report)
            .replacingOccurrences(of: "{reportDir}", with: reportDir).replacingOccurrences(of: "{buildDir}", with: suite.buildDir.map(quote) ?? "")
    }

    static func runSuite(_ c: TestProofContext, _ suite: TestSuite, _ folder: URL, root: String? = nil) async throws -> TestRun {
        let reportDir = folder.appendingPathComponent("reports")
        try FileManager.default.createDirectory(at: reportDir, withIntermediateDirectories: true)
        let report = folder.appendingPathComponent("report.xml").path
        let started = Date().addingTimeInterval(-2)
        let run: TestCommandResult
        if suite.program.hasPrefix("workflow:") {
            let name = String(suite.program.dropFirst("workflow:".count))
            if let root {
                guard let workflowIn = c.workflowIn else { return TestRun(usable: false, problem: "The project's workflows can't run there.", results: [], exitCode: -1) }
                run = try await workflowIn(name, root)
            } else {
                guard let workflow = c.workflow else { return TestRun(usable: false, problem: "The project's workflows can't run here.", results: [], exitCode: -1) }
                run = try await workflow(name)
            }
        } else {
            run = try await c.run(command(suite, report: quote(report), reportDir: quote(reportDir.path)), suite.folder, c.limit)
        }
        try Task.checkCancellation()
        if run.timedOut { return TestRun(usable: false, problem: "timed out after \(Int((c.limit / 60).rounded())) minutes", results: [], exitCode: run.exitCode) }
        if run.exitCode == 127 {
            let said = lastLine(run.output)
            return TestRun(usable: false, problem: said.isEmpty ? "its program didn't start" : said, results: [], exitCode: run.exitCode)
        }
        let framework = suite.framework
        if framework.reader == "exit" {
            return TestRun(usable: true, problem: "", results: [TestOutcome(id: "", outcome: run.exitCode == 0 ? "passed" : "failed", message: run.exitCode == 0 ? "" : tail(run.output))], exitCode: run.exitCode)
        }
        var documents: [String] = []
        if framework.report == "stdout" { documents.append(run.output) }
        else {
            let pattern = framework.report.replacingOccurrences(of: "{report}", with: report).replacingOccurrences(of: "{reportDir}", with: reportDir.path)
                .replacingOccurrences(of: "{buildDir}", with: suite.buildDir ?? "")
            let files: [String]
            if pattern.hasPrefix("/"), !pattern.contains("*") { files = TestFrameworks.isFile(pattern) ? [pattern] : [] }
            else if pattern.hasPrefix("/") {
                let base = globRoot(pattern)
                files = TestFrameworks.glob(base, String(pattern.dropFirst(base.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/")))
            } else { files = TestFrameworks.glob(suite.folder, pattern) }
            for file in files.prefix(2000) {
                guard let attributes = try? FileManager.default.attributesOfItem(atPath: file), let modified = attributes[.modificationDate] as? Date,
                      modified >= started, ((attributes[.size] as? NSNumber)?.intValue ?? 0) <= 64 << 20, let data = FileManager.default.contents(atPath: file) else { continue }
                documents.append(String(decoding: data, as: UTF8.self))
            }
        }
        let results = TestReports.read(framework.reader, documents).map { r -> TestOutcome in
            var r = r; if r.file == nil { r.file = guessFile(suite, r.id) }; return r
        }
        // A run that stops with an error and prints nothing still says so, never an empty reason that reads as "no checks".
        let line = lastLine(run.output)
        let said = line.isEmpty ? "it stopped without printing anything" : line
        if results.isEmpty, run.exitCode != 0 {
            return TestRun(usable: false, problem: documents.isEmpty && framework.report != "stdout" ? "it wrote no results · " + said : said, results: [], exitCode: run.exitCode)
        }
        if !results.isEmpty, run.exitCode != 0, !results.contains(where: { $0.outcome == "failed" }) {
            return TestRun(usable: false, problem: said, results: [], exitCode: run.exitCode)
        }
        return TestRun(usable: true, problem: "", results: results, exitCode: run.exitCode)
    }

    /// A test is new with the change when its file is new, or its name is not in the file's original version.
    static func isNew(_ c: TestProofContext, _ suite: TestSuite, start: StoredSnapshots.Manifest, testFiles: Set<String>, test: TestOutcome) -> Bool {
        guard let file = rootRelative(c.workspace.root.path, suite, test.file), let changed = testFiles.first(where: { $0.lowercased() == file.lowercased() }) else { return false }
        guard let hash = start.hash(changed) else { return true }
        guard let data = StoredSnapshots.content(home: c.home, root: c.workspace.root.path, hash: hash) else { return false }
        return !mentions(String(decoding: data, as: UTF8.self), test.id)
    }

    /// Whether source text names a test: its last name part ("test_total"), or for a sentence-like id ("cart adds an
    /// item") its last words as they appear in the test's title.
    public static func mentions(_ text: String, _ id: String) -> Bool {
        if id.isEmpty { return true }
        if !id.contains(" ") { return text.contains(shortName(id)) }
        let words = id.split(separator: " ").map(String.init)
        var k = words.count
        while k >= min(2, words.count) {
            if text.contains(words.suffix(k).joined(separator: " ")) { return true }
            k -= 1
        }
        return false
    }

    /// A test's file as a path relative to the project root, from an absolute path or one relative to its suite.
    static func rootRelative(_ root: String, _ suite: TestSuite, _ file: String?) -> String? {
        guard let file else { return nil }
        let path = file.replacingOccurrences(of: "\\", with: "/")
        if path.hasPrefix("/") {
            let base = TestFrameworks.trimmed(root), full = TestFrameworks.trimmed(path)
            if full.hasPrefix(base + "/") { return String(full.dropFirst(base.count + 1)) }
            // Outside the project: as Windows' relative path, it matches no project file.
            return "../" + full
        }
        return !suite.relative.isEmpty && !path.lowercased().hasPrefix(suite.relative.lowercased() + "/") ? suite.relative + "/" + path : path
    }

    /// The fixed part of an absolute glob: the folder up to the first segment with a wildcard.
    static func globRoot(_ pattern: String) -> String {
        let star = pattern.firstIndex(of: "*")!
        var fixed = String(pattern[..<star])
        if let slash = fixed.lastIndex(of: "/") { fixed = String(fixed[..<slash]) }
        return fixed.isEmpty ? "/" : fixed
    }

    /// pytest's JUnit ids carry the module ("tests.test_calc.TestCalc.test_total"); the module's file is the test's file.
    static func guessFile(_ suite: TestSuite, _ id: String) -> String? {
        let parts = id.split(separator: ".", omittingEmptySubsequences: false).map(String.init)
        var n = parts.count - 1
        while n >= 1 {
            let candidate = parts.prefix(n).joined(separator: "/") + ".py"
            if TestFrameworks.isFile(suite.folder + "/" + candidate) { return candidate }
            n -= 1
        }
        return nil
    }

    static func lastLine(_ output: String) -> String {
        let lines = output.replacingOccurrences(of: "\r", with: "").split(separator: "\n").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        let line = lines.last { $0.contains("rror") || $0.contains("not found") || $0.contains("not recognized") || $0.contains("No module") } ?? lines.last ?? ""
        return line.count > 160 ? String(line.prefix(157)) + "…" : line
    }

    static func tail(_ output: String) -> String { output.count <= 1200 ? output.trimmingCharacters(in: .whitespacesAndNewlines) : "…" + String(output.suffix(1200)).trimmingCharacters(in: .whitespacesAndNewlines) }

    /// The verdicts for one suite (docs/design/test-proof.md §3). `before` is nil when only tests changed; `confirm`
    /// is the repeated after run, when one happened. `isNew`: the test's name is not in its file's original version.
    public static func judge(_ suite: TestSuite, after: TestRun, before: TestRun?, confirm: TestRun?, testFiles: Set<String>, sourceFiles: Set<String>, root: String,
                             flaky: (String) -> Bool, isNew: (TestOutcome) -> Bool) -> (tests: [ProofTest], still: Int, uncompared: Int) {
        var tests: [ProofTest] = []
        var still = 0, uncompared = 0
        guard after.usable else { return ([], 0, 0) }
        let key = suite.framework.key
        func changed(_ t: TestOutcome, _ set: Set<String>) -> String? {
            guard let file = rootRelative(root, suite, t.file) else { return nil }
            return set.first { $0.lowercased() == file.lowercased() }
        }
        for a in after.results {
            if a.outcome == "skipped" { continue }
            let isFlaky = flaky(a.id)
            func verdict(_ v: String, _ beforeOutcome: String = "") -> ProofTest {
                let shown = isFlaky && [TestVerdicts.proven, TestVerdicts.broke, TestVerdicts.fails].contains(v) ? TestVerdicts.flaky : v
                return ProofTest(suite: key, id: a.id, verdict: shown, message: a.message, file: a.file, before: beforeOutcome)
            }
            guard let before else {
                if a.outcome == "passed" { still += 1 } else { tests.append(verdict(TestVerdicts.fails)) }
                continue
            }
            if !before.usable {
                if a.outcome == "passed" { uncompared += 1 } else { tests.append(verdict(TestVerdicts.fails)) }
                continue
            }
            let b = before[a.id]
            if a.outcome == "passed" {
                if b?.outcome == "failed" { tests.append(verdict(TestVerdicts.proven, "failed")) }
                else if b == nil {
                    // Missing before: a new test that needs the new code counts as failing before, as SWE-bench counts it.
                    // A test whose own file was put back did not exist then, so it proves nothing.
                    tests.append(changed(a, testFiles) != nil ? verdict(TestVerdicts.proven, "missing") : verdict(TestVerdicts.new))
                } else if b?.outcome == "passed", isNew(a) { tests.append(verdict(TestVerdicts.doesntProve)) }
                else { still += 1 }
            } else {
                if b?.outcome == "passed" {
                    if confirm?[a.id]?.outcome == "passed" { tests.append(ProofTest(suite: key, id: a.id, verdict: TestVerdicts.flaky, message: a.message, file: a.file)) }
                    else { tests.append(verdict(TestVerdicts.broke, "passed")) }
                } else if b?.outcome == "failed" { tests.append(verdict(TestVerdicts.alreadyFailing, "failed")) }
                else { tests.append(verdict(TestVerdicts.fails)) }
            }
        }
        return (tests, still, uncompared)
    }

    /// The activity receipt: the same plain words as the card, as text.
    public static func receipt(_ proof: TestProofResult) -> String {
        CheckWords.text(CheckWords.build(nil, proof: proof, state: "Completed", detail: "", running: false), details: true)
    }

    /// What the model is told when the proof sends the work back, or nil when nothing blocks.
    public static func handback(_ proof: TestProofResult) -> String? {
        let blocking = proof.blocking
        if blocking.isEmpty { return nil }
        var text = "The project's tests do not pass yet. Fix the code (or the test, if the test is wrong), then finish to run them again.\n"
        for t in blocking.prefix(8) {
            text += "- " + display(t) + (t.verdict == TestVerdicts.broke ? ": it passed before your change and fails now." : ": it fails.")
            if !t.message.isEmpty { text += "\n" + indent(t.message.count > 800 ? String(t.message.prefix(800)) + "…" : t.message) }
            text += "\n"
        }
        if blocking.count > 8 { text += "…and \(blocking.count - 8) more.\n" }
        return text
    }

    /// The once-per-request note for new or edited tests that pass with or without the change.
    public static func weakTests(_ proof: TestProofResult) -> String? {
        let weak = proof.tests.filter { $0.verdict == TestVerdicts.doesntProve }.prefix(6)
        if weak.isEmpty { return nil }
        let names = weak.map(display).joined(separator: ", ")
        return "\(names) \(weak.count == 1 ? "passes" : "pass") on the code before your change too, so \(weak.count == 1 ? "it doesn't" : "they don't") show the change works. "
            + "If a test is meant to prove the change, make it check the new behaviour. Otherwise, finish again."
    }

    /// A test's short name for people: the last part of its id, or "The project's tests" for a whole suite.
    public static func display(_ t: ProofTest) -> String { t.id.isEmpty ? "The project's tests" : "`" + shortName(t.id) + "`" }

    public static func shortName(_ id: String) -> String {
        var trimmed = id
        while trimmed.last?.isWhitespace == true { trimmed.removeLast() }
        // Sentences (rspec, jest) read better whole.
        if trimmed.contains(" ") { return trimmed.count > 80 ? String(trimmed.prefix(77)) + "…" : trimmed }
        let cuts = [trimmed.range(of: ".", options: .backwards), trimmed.range(of: "/", options: .backwards), trimmed.range(of: "::", options: .backwards), trimmed.range(of: "#", options: .backwards)]
            .compactMap { $0?.lowerBound }
        var name = trimmed
        if let cut = cuts.max(), trimmed.index(after: cut) < trimmed.endIndex {
            name = String(trimmed[trimmed.index(after: cut)...])
            while name.hasPrefix(":") { name.removeFirst() }
        }
        return name.count > 80 ? String(name.prefix(77)) + "…" : name
    }

    static func indent(_ text: String) -> String {
        text.replacingOccurrences(of: "\r", with: "").split(separator: "\n", omittingEmptySubsequences: false).prefix(12).map { "    " + $0 }.joined(separator: "\n")
    }
}

/// The per-project record of test results (docs/design/test-proof.md, "Flaky tests"): for each suite::test, the last
/// 20 results with the fingerprint of the code they ran on. A test that has passed and failed on the same fingerprint is
/// flaky. It only records runs Mason makes anyway.
public final class TestRecords {
    public static let keep = 20
    public struct Entry: Codable { public var fingerprint: String; public var outcome: String; public var at: Date }
    struct Document: Codable { var version = 1; var tests: [String: [Entry]] = [:] }

    let path: URL
    var document: Document

    init(path: URL, document: Document) { self.path = path; self.document = document }

    public static func path(home: URL, root: String) -> URL {
        home.appendingPathComponent("test-records").appendingPathComponent(StoredSnapshots.key(root) + ".json")
    }

    public static func load(home: URL, root: String) -> TestRecords {
        let file = path(home: home, root: root)
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        let document = (try? Data(contentsOf: file)).flatMap { try? decoder.decode(Document.self, from: $0) } ?? Document()
        return TestRecords(path: file, document: document)
    }

    static func key(_ suite: String, _ id: String) -> String { suite + "::" + id }

    public func add(_ suite: String, _ run: TestRun, fingerprint: String) {
        guard run.usable else { return }
        let now = Date()
        for result in run.results where result.outcome == "passed" || result.outcome == "failed" {
            var list = document.tests[TestRecords.key(suite, result.id)] ?? []
            list.append(Entry(fingerprint: fingerprint, outcome: result.outcome, at: now))
            if list.count > TestRecords.keep { list.removeFirst(list.count - TestRecords.keep) }
            document.tests[TestRecords.key(suite, result.id)] = list
        }
    }

    /// True when the test has both passed and failed on the same code.
    public func isFlaky(_ suite: String, _ id: String) -> Bool {
        guard let list = document.tests[TestRecords.key(suite, id)] else { return false }
        return Dictionary(grouping: list, by: \.fingerprint).values.contains { group in
            group.contains { $0.outcome == "passed" } && group.contains { $0.outcome == "failed" }
        }
    }

    public func save() throws {
        try FileManager.default.createDirectory(at: path.deletingLastPathComponent(), withIntermediateDirectories: true)
        // Keep the file bounded: the 5000 most recently run tests.
        if document.tests.count > 5000 {
            let newest = document.tests.sorted { ($0.value.last?.at ?? .distantPast) > ($1.value.last?.at ?? .distantPast) }.prefix(5000)
            document.tests = Dictionary(uniqueKeysWithValues: newest.map { ($0.key, $0.value) })
        }
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601
        try encoder.encode(document).write(to: path, options: .atomic)
    }
}

extension Agent {
    /// The before-and-after test proof for the running request (docs/design/test-proof.md): the project's own suites,
    /// run on the change and on the original source with the current tests. In Auto it runs in the sandbox, as the
    /// agent's commands do; in the edit modes it is asked about once, with the commands listed; read-only never.
    func proveWithTests(_ workspace: Workspace, session: inout Session, approved: inout Bool?) async throws -> TestProofResult? {
        await settleRequestStart()
        guard helperScope == nil, !session.askOnly, session.permission != .readOnly, let start = requestStart else { return nil }
        let auto = session.permission == .auto
        let sandboxed = auto && testsNeedSandbox
        if sandboxed, !Shell.sandboxAvailable { return nil }
        let workflows = (try? ProjectWorkflows.load(workspace))?.workflows ?? [:]
        let hasWorkflow: (String) -> Bool = { workflows[$0] != nil }
        let changed = session.turns[session.turns.count - 1].changes.map(\.path)
        let preview = TestFrameworks.detect(workspace.root.path, changed: changed, hasWorkflow: hasWorkflow)
        if preview.isEmpty { return nil }
        if !auto {
            if approved == nil {
                let detail = "Mason runs the tests on your change, then on the original source with the new tests in a temporary Git worktree; "
                    + "your files are not touched. A test that fails before and passes after proves the change works.\n\n"
                    + preview.map { $0.label + ": " + TestProof.command($0, report: "<report>", reportDir: "<reports>") }.joined(separator: "\n")
                approved = await allowed(ApprovalRequest(tool: "test_proof", title: "Run the project's tests before and after the change?", detail: detail,
                                                         subject: "test_proof " + preview.map(\.framework.key).joined(separator: " ")), session: &session)
                try Task.checkCancellation()
            }
            if approved != true { return nil }
        }
        var names: [String] = []
        for suite in preview where !names.contains(suite.framework.name) { names.append(suite.framework.name) }
        var activity = Activity(tool: "test_proof", subject: names.joined(separator: ", ") + " before and after your change", state: .running, result: "")
        session.activities.append(activity)
        let row = session.activities.count - 1
        emit(.activityStarted(activity))
        persist(session)
        func finish(_ state: Activity.State, _ result: String) {
            activity.state = state; activity.result = String(result.prefix(8000))
            session.activities[row] = activity
            emit(.activityFinished(activity))
            persist(session)
        }
        let through = auto ? relay(session) : nil
        var context = TestProofContext(workspace: workspace, home: home, startSnapshot: start) { line, folder, limit in
            let run = try await Shell.run(line, in: workspace, sandboxed: sandboxed, timeout: limit, folder: URL(fileURLWithPath: folder), network: through)
            return TestCommandResult(exitCode: Int(run.exitCode), output: run.output, timedOut: run.timedOut, truncated: run.truncated)
        }
        context.hasWorkflow = hasWorkflow
        context.git = { arguments in try await Experiments.git(workspace, arguments, identity: false) }
        context.workflowIn = { name, folder in
            guard let workflow = workflows[name] else { throw MasonError("The project has no \(name) workflow.") }
            let run = try await Shell.run(ProjectWorkflows.commandLine(workflow), in: workspace, sandboxed: sandboxed, timeout: 600, folder: URL(fileURLWithPath: folder), network: through)
            return TestCommandResult(exitCode: Int(run.exitCode), output: run.output, timedOut: run.timedOut, truncated: run.truncated)
        }
        context.workflow = { name in
            guard let workflow = workflows[name] else { throw MasonError("The project has no \(name) workflow.") }
            let run = try await Shell.run(ProjectWorkflows.commandLine(workflow), in: workspace, sandboxed: sandboxed, timeout: 600, network: through)
            return TestCommandResult(exitCode: Int(run.exitCode), output: run.output, timedOut: run.timedOut, truncated: run.truncated)
        }
        context.progress = { [emit] text in emit(.status(text)) }
        do {
            let proof = try await TestProof.prove(context)
            // Whatever the runs left behind is not part of the request's changes.
            snapshot = Snapshot.capture(workspace, previous: snapshot).entries
            guard let proof else {
                finish(.completed, "No file differs from the start of the request, so there was nothing to test.")
                return nil
            }
            session.turns[session.turns.count - 1].testProof = proof
            finish(proof.blocking.isEmpty ? .completed : .failed, TestProof.receipt(proof))
            return proof
        } catch is CancellationError {
            finish(.failed, "The test run was stopped. Your change is in place.")
            throw CancellationError()
        } catch {
            // The proof is evidence, not a gate: a failure to run it never fails the request.
            finish(.failed, "The tests couldn't run: " + ((error as? MasonError)?.description ?? error.localizedDescription))
            return nil
        }
    }
}
