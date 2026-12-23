import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §25 Terminal: what /bg makes of what was typed.
final class BackgroundCommandTests: XCTestCase {
    private func read(_ typed: String, of count: Int = 3) throws -> BackgroundCommand { try BackgroundCommand.read(typed, of: count) }

    private func refused(_ typed: String, of count: Int = 3) -> String {
        do { return "read as \(try read(typed, of: count).verb)" } catch { return (error as? MasonError)?.description ?? "\(error)" }
    }

    private func check(_ typed: String, _ wanted: BackgroundCommand, line: UInt = #line) {
        XCTAssertEqual(try read(typed), wanted, "/bg " + typed, line: line)
    }

    func testACommandTakesSeveralRuns() {
        check("allow 1 2", BackgroundCommand(verb: .allow, runs: [1, 2]))
        check("deny 2", BackgroundCommand(verb: .deny, runs: [2]))
        check("Stop 1 3", BackgroundCommand(verb: .stop, runs: [1, 3]))
        check("discard 2 1", BackgroundCommand(verb: .discard, runs: [2, 1]))
        check("open 3", BackgroundCommand(verb: .open, runs: [3]))
        check("apply 1", BackgroundCommand(verb: .apply, runs: [1]))
        let ways = ["allow 1, 2", "allow 1,2", "allow #1 #2", "allow #1 and #2", "allow 1 and 2", "allow runs 1 & 2", "allow 1 2 1", "  allow 1\n2 "]
        for typed in ways { check(typed, BackgroundCommand(verb: .allow, runs: [1, 2])) }
        check("discard 1 2 yes", BackgroundCommand(verb: .discard, runs: [1, 2], confirmed: true))
        check("discard 3 Yes", BackgroundCommand(verb: .discard, runs: [3], confirmed: true))
    }

    func testAloneItListsTheRunsAndHelpSaysWhatThereIs() {
        for typed in ["", "  ", "list", "List"] { check(typed, BackgroundCommand(verb: .list)) }
        for typed in ["help", "--help"] { check(typed, BackgroundCommand(verb: .help)) }
    }

    func testARequestMayBeginWithACommandsWord() {
        let requests = ["stop the flicker in the header", "allow 3 retries in the downloader", "open the settings when the gear is clicked", "apply the new colours",
                        "list the todo comments", "help me with the login page", "discard unused imports", "pick a better name for the project", "Add a footer", "fix 123",
                        "修复登录页面的错误", "stop\nthe flicker"]
        for typed in requests { check(typed, BackgroundCommand(verb: .start, request: typed)) }
        check("here  stop the flicker", BackgroundCommand(verb: .here, request: "stop the flicker"))
        check("init stop 2", BackgroundCommand(verb: .initialise, request: "stop 2"))
    }

    func testAWordThatIsNoCommandIsStartedOnlyAfterAsking() {
        for typed in ["status", "cancel 1", "show 2", "remove 1 2", "pick 1 2", "list 1"] { check(typed, BackgroundCommand(verb: .start, request: typed, doubtful: true)) }
        XCTAssertEqual(try read("cancel 1", of: 0), BackgroundCommand(verb: .start, request: "cancel 1"), "there is no run 1")
    }

    func testACommandWithoutARunsNumberSaysWhatIsMissing() {
        for typed in ["stop", "allow", "open", "apply", "discard", "stop all", "stop run", "allow 1-3", "allow 1 yes", "discard yes", "apply all"] {
            let word = typed.prefix { $0 != " " }
            XCTAssertEqual(refused(typed), "Choose a run by its number, for example /bg \(word) 1. /bg lists them.", typed)
        }
        XCTAssertEqual(refused("allow 4"), "Choose a run from 1 to 3. /bg lists them.")
        XCTAssertEqual(refused("allow 1 0"), "Choose a run from 1 to 3. /bg lists them.")
        XCTAssertEqual(refused("stop 1", of: 0), "No background runs in this project. /bg REQUEST starts one.")
        XCTAssertEqual(refused("here"), "Use /bg here REQUEST.")
        let option = refused("--worktree fix it")
        XCTAssertTrue(option.hasPrefix("--worktree is not an option of /bg.\n/bg REQUEST"), option)
    }

    func testOneRunIsOpenedOrAppliedAtATime() {
        XCTAssertEqual(refused("open 1 2"), "One run at a time: /bg open 1.")
        for typed in ["apply 2, 1", "apply 2,1", "apply #2 #1", "apply 2 and 1"] { XCTAssertEqual(refused(typed), "One run at a time: /bg apply 2.", typed) }
        // After its run, apply takes files.
        let chosen: [(typed: String, files: [String])] = [("2 1", ["1"]), ("2 2", ["2"]), ("2 1 3", ["1", "3"]), ("2 1,3", ["1", "3"]), ("#2 1, 3", ["1", "3"]),
                                                          ("2 1 and 3", ["1", "3"]), ("run 2 ALL", ["all"])]
        for (typed, files) in chosen { check("apply " + typed, BackgroundCommand(verb: .apply, runs: [2], files: files)) }
    }
}

/// What the command does with several runs. No model and no worker: the runs are records in a folder of their own.
final class BackgroundAnswersTests: XCTestCase {
    private var base: URL!, home: URL!, workspace: Workspace!
    private let endpoint = ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted")

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-bg-" + UUID().uuidString)
        let folder = base.appendingPathComponent("project")
        home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        workspace = try Workspace(path: folder.path)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// A run made at this second, waiting for an OK or in `state`. The newest is number 1.
    private func record(_ request: String, _ second: TimeInterval, _ state: String = BackgroundTasks.needsOK) throws -> BackgroundTask {
        let id = String(UUID().uuidString.lowercased().replacingOccurrences(of: "-", with: "").prefix(12))
        let place = BackgroundTasks.folder(id, home)
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        let made = Date(timeIntervalSince1970: second)
        let task = BackgroundTask(id: id, workspace: realPath(workspace.root.path), prompt: request, endpoint: endpoint, auto: false, created: made)
        BackgroundTasks.write(task, place.appendingPathComponent("request.json"))
        setState(task, state)
        return task
    }
    private func setState(_ task: BackgroundTask, _ state: String) {
        var status = TaskStatus(state: state, detail: "", pid: 0, started: Date())
        if state == BackgroundTasks.needsOK { status.approval = TaskApproval(id: "q-" + task.id, tool: "run_shell", title: "Run it for: " + task.prompt, detail: "", subject: "") }
        BackgroundTasks.write(status, file(task, "status.json"))
    }
    private func file(_ task: BackgroundTask, _ name: String) -> URL { BackgroundTasks.folder(task.id, home).appendingPathComponent(name) }

    /// How a run was answered: "allow", "deny" or nothing. Only an answer to the question it asks counts.
    private func answer(_ task: BackgroundTask) -> String? {
        guard let said = BackgroundTasks.read([String: String].self, file(task, "decision.json")), said["request"] == "q-" + task.id else { return nil }
        return said["decision"]
    }

    /// What /bg says; after "refused: " when it is an error.
    private func bg(_ typed: String, launch: @escaping (BackgroundTask) throws -> Void = { XCTFail("started: " + $0.prompt) }) async -> String {
        do { return try await BackgroundTasks.command(typed, workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home, launch: launch) }
        catch { return "refused: " + ((error as? MasonError)?.description ?? "\(error)") }
    }

    func testSeveralRunsAreAnsweredAtOnce() async throws {
        let third = try record("Third", 1), second = try record("Second", 2), first = try record("First", 3)
        var said = await bg("allow 1 2")
        XCTAssertEqual(said, "Run 1 · Allowed: Run it for: First\nRun 2 · Allowed: Run it for: Second")
        XCTAssertEqual([answer(first), answer(second), answer(third)], ["allow", "allow", nil], "these two and no other")
        said = await bg("deny 3")
        XCTAssertEqual(said, "Denied: Run it for: Third")
        XCTAssertEqual(answer(third), "deny")
    }

    func testARunThatWaitsForNothingIsNamedAndTheOthersAreAnswered() async throws {
        let second = try record("Second", 1)
        _ = try record("First", 2, "Done")
        var said = await bg("allow 1 2")
        XCTAssertEqual(said, "Run 1 is not waiting for an OK.\nRun 2 · Allowed: Run it for: Second")
        XCTAssertEqual(answer(second), "allow")
        said = await bg("allow 1")
        XCTAssertEqual(said, "refused: Run 1 is not waiting for an OK.")
    }

    func testSeveralRunsAreStopped() async throws {
        let third = try record("Third", 1, "Running")
        let second = try record("Second", 2, "Done"), first = try record("First", 3)
        let said = await bg("stop 1, 2 and 3")
        XCTAssertEqual(said, "Asked run 1 to stop.\nRun 2 is not running.\nAsked run 3 to stop.")
        XCTAssertEqual([first, second, third].map { FileManager.default.fileExists(atPath: file($0, "cancel").path) }, [true, false, true])
    }

    func testNothingStartsFromAWordThatIsNoCommandOrFromACommandWithoutItsNumber() async throws {
        try await makeRepository()
        _ = try record("First", 1)
        var said = await bg("status")
        XCTAssertEqual(said, "refused: There is no /bg status. Nothing was started. /bg help lists the commands.")
        said = await bg("cancel 1")
        XCTAssertEqual(said, "refused: There is no /bg cancel 1. Nothing was started. /bg help lists the commands.")
        said = await bg("stop")
        XCTAssertEqual(said, "refused: Choose a run by its number, for example /bg stop 1. /bg lists them.")
        XCTAssertEqual(BackgroundTasks.all(workspace: workspace, home: home).count, 1)
    }

    func testADamagedRecordHidesNoOtherRun() async throws {
        let request = try record("No request", 4), status = try record("No status", 3)
        _ = try record("Second", 1); _ = try record("First", 2)
        try Data("{ \"id\": ".utf8).write(to: file(request, "request.json"))
        try Data().write(to: file(status, "status.json"))
        let list = await bg("")
        XCTAssertTrue(list.hasPrefix("1  Needs your OK  ·  First\n") && list.contains("\n2  Needs your OK  ·  Second\n"), list)
        XCTAssertFalse(list.contains("No request") || list.contains("No status"), list)
        let said = await bg("allow 2")
        XCTAssertEqual(said, "Allowed: Run it for: Second")
    }

    private func makeRepository() async throws {
        try "one\n".write(to: workspace.root.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        let made = try await Shell.run("git init -q . && git add . && git -c user.name=t -c user.email=t@t.invalid commit -qm start", in: workspace, sandboxed: false)
        try XCTSkipIf(made.exitCode != 0, "git is not available: " + made.output)
    }

    /// Three finished runs with worktrees of their own, the newest first.
    private func finished() async throws -> [BackgroundTask] {
        try await makeRepository()
        var runs: [BackgroundTask] = []
        for (at, request) in ["Third", "Second", "First"].enumerated() {
            var task = try await BackgroundTasks.create(workspace: workspace, prompt: request, endpoint: endpoint, permission: .auto, isolation: .worktree, home: home)
            task.created = Date(timeIntervalSince1970: Double(at + 1))
            BackgroundTasks.write(task, file(task, "request.json"))
            setState(task, "Done")
            runs.insert(task, at: 0)
        }
        return runs
    }
    private func hasWorktree(_ task: BackgroundTask) -> Bool { FileManager.default.fileExists(atPath: task.runIn ?? "") }

    func testSeveralRunsAreDiscarded() async throws {
        let runs = try await finished()
        setState(runs[1], "Running")
        // Nothing is removed before the yes, and what can't be removed is said first.
        var said = await bg("discard 1 2 3")
        let first = try XCTUnwrap(runs[0].branch), third = try XCTUnwrap(runs[2].branch)
        XCTAssertEqual(said, "This removes the worktree of run 1 and the branch \(first), with every change in them.\nRun 2 is still working. Stop it first with /bg stop 2.\n"
            + "This removes the worktree of run 3 and the branch \(third), with every change in them.\nType /bg discard 1 3 yes to do it.")
        XCTAssertEqual(runs.map(hasWorktree), [true, true, true])
        said = await bg("discard 1 3 yes")
        XCTAssertEqual(said, "Discarded run 1: removed its worktree and the branch \(first).\nDiscarded run 3: removed its worktree and the branch \(third).")
        XCTAssertEqual(runs.map(hasWorktree), [false, true, false])
        said = await bg("discard 2 yes")
        XCTAssertEqual(said, "refused: Run 2 is still working. Stop it first with /bg stop 2.")
        XCTAssertTrue(hasWorktree(runs[1]))
    }

    /// While something is asked, another run may start and move the others down.
    func testANumberKeepsMeaningTheRunItStoodFor() async throws {
        let runs = try await finished()
        let listed = BackgroundTasks.all(workspace: workspace, home: home)
        var command = try BackgroundCommand.read("discard 2", of: listed.count)
        _ = try record("Started meanwhile", 9)
        command.confirmed = true
        let said = try await BackgroundTasks.carryOut(command, on: listed, workspace: workspace, endpoint: endpoint, permission: .auto, program: "/bin/sh", home: home)
        XCTAssertTrue(said.hasPrefix("Discarded run 2"), said)
        XCTAssertEqual(runs.map(hasWorktree), [true, false, true])
    }
}
