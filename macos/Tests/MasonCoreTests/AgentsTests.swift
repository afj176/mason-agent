import XCTest
@testable import MasonCore

/// A model that takes a while to answer and counts how many of its requests run at once.
final class SlowModel: ChatModel, @unchecked Sendable {
    let name = "slow"
    let delay: UInt64
    private let lock = NSLock()
    private var running = 0
    private(set) var most = 0
    private(set) var order: [String] = []
    init(delay: UInt64) { self.delay = delay }
    func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
        lock.lock(); running += 1; most = max(most, running); order.append(messages.last?.content ?? ""); lock.unlock()
        try await Task.sleep(nanoseconds: delay)
        lock.lock(); running -= 1; lock.unlock()
        return ModelReply(text: "ok")
    }
}

final class Box2<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: T
    init(_ value: T) { stored = value }
    var value: T { get { lock.lock(); defer { lock.unlock() }; return stored } set { lock.lock(); stored = newValue; lock.unlock() } }
}

func tool(_ name: String, _ json: String) -> ModelReply { ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)]) }

final class HelperTests: XCTestCase {
    var folder: URL!, home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-helpers-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "def add(a, b):\n    return a - b\n".write(to: folder.appendingPathComponent("calc.py"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func testAHelperChangesOnlyItsFilesAndReportsBack() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        // One model for the main run and its helper, as in a real run: the replies come in the order the two ask.
        let model = ScriptedModel([
            tool("delegate_task", #"{"task":"Make add return the sum.\nDone when add(2, 3) is 5.","files":["./calc.py"],"check":"python3 -c 'from calc import add; assert add(2, 3) == 5'"}"#),
            // The helper: a write outside its files, a nested helper, a path Mason corrects, a command, the edit.
            call("write_file", ["path": "other.py", "content": "x = 1\n"]),
            tool("delegate_task", #"{"task":"More","files":["calc.py"]}"#),
            call("read_file", ["path": "/workspace/calc.py"]),
            call("run_shell", ["command": "true"]),
            call("edit_file", ["path": "calc.py", "old_text": "a - b", "new_text": "a + b"]),
            ModelReply(text: "Changed add to return a + b. The check was not run."),
            // The main run again.
            ModelReply(text: "Done."),
        ])
        var asked: [String] = []
        var helperEvents = 0
        await Agent(store: store, model: model, approve: { asked.append($0.tool + " " + $0.subject); return true }, emit: { event in
            if case .helper = event { helperEvents += 1 }
        }).run(&session, request: "Fix add")
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual(session.activities.count, 1, "the helper is one call of the main run")
        let call = session.activities[0]
        XCTAssertEqual(call.tool, "delegate_task")
        XCTAssertEqual(call.state, .completed)

        // The report the main run's next turn sees.
        let report = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(call.result.utf8)) as? [String: Any])
        XCTAssertEqual(Set(report.keys), ["done", "summary", "files_changed", "checks", "caught", "steps"])
        XCTAssertEqual(report["done"] as? Bool, true)
        XCTAssertEqual(report["summary"] as? String, "Changed add to return a + b. The check was not run.")
        XCTAssertEqual((report["files_changed"] as? [[String: Any]])?.first?["path"] as? String, "calc.py")
        XCTAssertEqual((report["files_changed"] as? [[String: Any]])?.first?["added"] as? Int, 1)
        XCTAssertEqual((report["files_changed"] as? [[String: Any]])?.first?["removed"] as? Int, 1)
        XCTAssertEqual((report["checks"] as? [[String: Any]])?.first?["passed"] as? Bool, true)
        XCTAssertEqual(report["caught"] as? Int, 1, "the corrected path")
        XCTAssertEqual(report["steps"] as? Int, 5)
        XCTAssertEqual(model.seen[7].last?.content, call.result, "the report reaches the main run like any tool result")

        // Mason refused the write outside the files, and the nested helper.
        let trace = try XCTUnwrap(call.helper)
        XCTAssertEqual(trace.steps.map(\.state), [.denied, .failed, .completed, .completed, .completed])
        XCTAssertEqual(trace.files, ["calc.py"])
        XCTAssertEqual(trace.caught, ["path"])
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("other.py").path))
        // A helper has no step or time limit of its own, so no limits line ends its steps without a user limit.
        let helperResults = model.seen.dropFirst(2).prefix(2).compactMap { $0.last?.content }
        XCTAssertFalse(model.seen.dropFirst(1).prefix(5).contains { $0.contains { $0.content.contains("Limits: ") } })
        XCTAssertEqual(helperResults[0], "Error: Not written: this helper may only change calc.py.")
        XCTAssertEqual(helperResults[1], "Error: " + HelperWords.nested)
        XCTAssertEqual(HelperWords.row(trace.steps[4]), "Edited calc.py +1 −1")

        // A fresh context: the helper's prompt, the task, its files with their content; no helper or question tools.
        let first = model.seen[1]
        XCTAssertEqual(first.count, 2)
        XCTAssertTrue(first[0].content.hasPrefix("You are a helper of Mason Agent"))
        XCTAssertTrue(first[1].content.contains("You may change only: calc.py") && first[1].content.contains("2\t    return a - b") && first[1].content.contains("Check: python3"))
        XCTAssertFalse(model.seenTools[1].contains("delegate_task") || model.seenTools[1].contains("ask_user"))
        XCTAssertTrue(model.seenTools[0].contains("delegate_task"), "delegate_task is offered at once, not in a group to load first")
        XCTAssertNil(Agent.group(of: "delegate_task"))
        XCTAssertEqual(ToolCatalogue.entries.first { $0.name == "delegate_task" }?.group, "code", "still listed in the catalogue")

        // Its command asked through the main run's approvals, with the main run's permission (not Auto).
        XCTAssertEqual(asked, ["run_command true"], "run_shell runs, and asks, as run_command")
        XCTAssertGreaterThan(helperEvents, 3, "the card follows the helper step by step")
        // What the helper changed is part of the request, so it can be undone with it.
        XCTAssertEqual(session.turns[0].changes.map(\.path), ["calc.py"])
        _ = try Agent.undoLatest(&session, store: store)
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("calc.py"), encoding: .utf8), "def add(a, b):\n    return a - b\n")
        XCTAssertEqual(store.sessions.count, 1, "the helper's own session is never saved")

        // The track record: the helper's job, and its tools and what Mason caught in the model's totals.
        let record = try XCTUnwrap(ModelRecords.record(ModelRecords.key(for: model, home: home), home: home))
        XCTAssertEqual(record.jobs.helper.runs, 1)
        XCTAssertEqual(record.jobs.helper.done, 1)
        XCTAssertEqual(record.caught["path"], 1)
        XCTAssertEqual(record.tools["edit"]?.ok, 1)
        XCTAssertEqual(record.jobs.coding.runs, 1)
    }

    func testAHelperStopsAtItsStepLimitAndAReadOnlyRunHasNone() async throws {
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .workspaceEdits)
        var replies = [tool("delegate_task", #"{"task":"Look around","files":["calc.py"]}"#)]
        // A helper has no cap of its own: it works to the step limit the user set (here 6).
        replies += (1...6).map { call("search_files", ["query": "q\($0)"]) }
        replies.append(ModelReply(text: "The helper ran out of steps."))
        let model = ScriptedModel(replies)
        let main = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        main.stepLimit = 6
        await main.run(&session, request: "Go")
        let report = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(session.activities[0].result.utf8)) as? [String: Any])
        XCTAssertEqual(report["done"] as? Bool, false)
        XCTAssertEqual(report["stopped_because"] as? String, "step limit")
        XCTAssertEqual(report["steps"] as? Int, 6)
        XCTAssertEqual(session.activities[0].state, .failed)
        XCTAssertEqual(HelperWords.line(try XCTUnwrap(session.activities[0].helper)), "↳ helper · Look around · calc.py only · stopped: step limit")
        XCTAssertEqual(ModelRecords.record("scripted", home: home)?.jobs.helper.done, 0)

        // A read-only run is never offered a helper, and is refused one.
        var reading = try store.create(workspace: session.workspace, permission: .readOnly)
        reading.askOnly = true
        XCTAssertFalse(Agent.extraTools(session: reading, workspace: try Workspace(path: folder.path)).contains { $0.name == "delegate_task" })
        let asked = ScriptedModel([tool("delegate_task", #"{"task":"x","files":["calc.py"]}"#), ModelReply(text: "ok")])
        await Agent(store: store, model: asked, approve: { _ in true }, emit: { _ in }).run(&reading, request: "Go")
        XCTAssertTrue(reading.activities[0].result.contains("needs an access level that can change files"), reading.activities[0].result)
    }

    func testTheHelperWords() {
        var trace = HelperTrace(task: "Fix the total in cart.js\nand its test", files: ["cart.js", "cart.css"], check: nil, model: "qwen3-coder", contextTokens: 3210)
        XCTAssertEqual(HelperWords.title(trace), "Helper · Fix the total in cart.js")
        XCTAssertEqual(HelperWords.subtitle(trace), "qwen3-coder · fresh context 3.2K · may edit cart.js, cart.css · same permissions as this run")
        trace.steps = [HelperStep(tool: "read_file", subject: "cart.js", state: .completed)]
        XCTAssertEqual(HelperWords.line(trace), "↳ helper · Fix the total in cart.js · cart.js, cart.css only · running step 2")
        trace.running = false; trace.done = true; trace.summary = "Totals use cents now."
        XCTAssertEqual(HelperWords.closing(trace), "Report sent back to the main run: Totals use cents now.")
        XCTAssertEqual(HelperWords.outsideScope(["a.js", "b.js"]), "Not written: this helper may only change a.js, b.js.")
        XCTAssertEqual(HelperWords.thousands(41_200), "41K")
    }

    func testReadOnlyHelperCitationsAreCheckedAndItsBudgetIsFour() async throws {
        let files = [(path: "calc.py", text: "def add(a, b):\n    return a - b\n")]
        XCTAssertThrowsError(try ReadonlyHelper.check("It subtracts.", files: files), "a reply without findings is refused")
        XCTAssertThrowsError(try ReadonlyHelper.check(#"{"findings":[{"answer":"x","path":"other.py","line":1,"quote":"def"}]}"#, files: files), "a file it was not given")
        XCTAssertEqual(try ReadonlyHelper.check(#"{"findings":[]}"#, files: files).kept, [])
        XCTAssertEqual(ReadonlyHelper.report(try ReadonlyHelper.check(#"{"findings":[]}"#, files: files)), "The files do not answer the question.")

        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .readOnly)
        let finding = ModelReply(text: #"{"findings":[{"answer":"Subtracts.","path":"calc.py","line":2,"quote":"a - b"}]}"#)
        var replies: [ModelReply] = []
        for index in 1...4 { replies += [tool("delegate_readonly", #"{"question":"Q\#(index)?","paths":["calc.py"]}"#), finding] }
        replies += [tool("delegate_readonly", #"{"question":"Q5?","paths":["calc.py"]}"#), ModelReply(text: "Done.")]
        await Agent(store: store, model: ScriptedModel(replies), approve: { _ in true }, emit: { _ in }).run(&session, request: "Ask")
        XCTAssertEqual(session.activities.map(\.state), [.completed, .completed, .completed, .completed, .failed])
        XCTAssertTrue(session.activities[4].result.contains("already asked 4 times"))
        XCTAssertEqual(ActivityScenes.kind(of: "delegate_readonly"), .read, "shown as a Read scene")
    }
}

final class BackgroundRunTests: XCTestCase {
    var base: URL!, folder: URL!, home: URL!
    let endpoint = ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted")

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-bg-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "def add(a, b):\n    return a - b\n".write(to: folder.appendingPathComponent("calc.py"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws {
        // Worktrees live inside this test's own folder; git forgets them with the repository.
        try? FileManager.default.removeItem(at: base)
    }

    func text(_ path: String, in root: URL? = nil) throws -> String { try String(contentsOf: (root ?? folder).appendingPathComponent(path), encoding: .utf8) }

    func testABackgroundRunWorksInItsOwnWorktreeAndTheUserAppliesWhatTheyChoose() async throws {
        let workspace = try Workspace(path: folder.path)
        let made = try await Shell.run("git init -q . && git add . && git -c user.name=t -c user.email=t@t.invalid commit -qm start", in: workspace, sandboxed: false)
        try XCTSkipIf(made.exitCode != 0, "git is not available: " + made.output)
        // A dirty checkout: an uncommitted edit and an untracked file. The run starts with both.
        try "def add(a, b):\n    return a - b\n\n\ndef twice(a):\n    return a * 2\n".write(to: folder.appendingPathComponent("calc.py"), atomically: true, encoding: .utf8)
        try "draft\n".write(to: folder.appendingPathComponent("notes.txt"), atomically: true, encoding: .utf8)

        var launched: [BackgroundTask] = []
        let said = try await BackgroundTasks.command("Fix add and write a readme", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home, launch: { launched.append($0) })
        let task = try XCTUnwrap(launched.first)
        let branch = try XCTUnwrap(task.branch)
        XCTAssertTrue(branch.hasPrefix("mason/fix-add-and-write-a-"), branch)
        XCTAssertTrue(said.contains("Started in the background: Fix add and write a readme\nWorks in its own copy of the project (a worktree) on " + branch), said)
        let worktree = URL(fileURLWithPath: try XCTUnwrap(task.runIn))
        XCTAssertTrue(try text("calc.py", in: worktree).contains("twice") && (try text("notes.txt", in: worktree)) == "draft\n", "the worktree has the uncommitted and untracked files")

        // States: Running → Needs your OK → Running → Done, with a notification for the OK and for done.
        var notified: [String] = []
        let watch = BackgroundWatch { _, title, _ in notified.append(title) }
        watch.poll(BackgroundTasks.all(home: home))
        let seen = Box2<[String]>([])
        let model = ScriptedModel([
            call("write_file", ["path": "calc.py", "content": "def add(a, b):\n    return a + b\n\n\ndef twice(a):\n    return a * 2\n"]),
            call("write_file", ["path": "README.md", "content": "# Calc\n"]),
            ModelReply(text: "Fixed add and wrote a readme."),
        ])
        let id = task.id, where_ = home!
        model.onRequest = { _ in seen.value.append((try? BackgroundTasks.status(id, home: where_).state) ?? "?") }
        async let finished = BackgroundTasks.work(task.id, home: home, model: model)
        var state = try BackgroundTasks.status(task.id, home: home)
        for _ in 0..<100 where state.state != BackgroundTasks.needsOK { try await Task.sleep(nanoseconds: 50_000_000); state = try BackgroundTasks.status(task.id, home: home) }
        XCTAssertEqual(state.state, "Needs your OK")
        watch.poll(BackgroundTasks.all(home: home))
        let listing = try await BackgroundTasks.command("", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        XCTAssertTrue(listing.hasPrefix("1  Needs your OK  ·  Fix add and write a readme\n     wants to: Edit calc.py · in worktree " + branch), listing)
        _ = try await BackgroundTasks.command("allow 1", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        var tries = 0
        while tries < 100, (try BackgroundTasks.status(task.id, home: home)).approval?.title != "Create README.md" {
            tries += 1
            try await Task.sleep(nanoseconds: 50_000_000)
        }
        _ = try await BackgroundTasks.command("allow 1", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        let code = await finished
        XCTAssertEqual(code, 0)
        let done = try BackgroundTasks.status(task.id, home: home)
        XCTAssertEqual(done.state, "Done")
        XCTAssertEqual(seen.value, ["Running", "Running", "Running"], "it runs between its questions")
        watch.poll(BackgroundTasks.all(home: home))
        XCTAssertEqual(notified, ["Background: Fix add and write a readme needs your OK", "Background: Fix add and write a readme is done"])

        // Its edits landed only in the worktree, and its session is in the session list under the project.
        XCTAssertFalse(try text("calc.py").contains("a + b"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("README.md").path))
        XCTAssertTrue(try text("calc.py", in: worktree).contains("a + b"))
        let session = try XCTUnwrap(try SessionStore(home: home).sessions.first { $0.id.uuidString == done.session })
        XCTAssertEqual(session.title, "Background: Fix add and write a readme")
        XCTAssertEqual(session.listedProject, workspace.root.path)
        XCTAssertEqual(session.background, task.id)
        XCTAssertEqual(BackgroundTasks.doneHeader(task, done), "In worktree \(branch) · Mason caught 0")

        // /bg apply lists the files, then applies the chosen ones.
        let files = try await BackgroundTasks.command("apply 1", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        XCTAssertTrue(files.contains("1  README.md  +1 −0  ·  1 hunk\n2  calc.py  +1 −1  ·  1 hunk"), files)
        let applied = try await BackgroundTasks.command("apply 1 2", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        XCTAssertEqual(applied, "Applied 1 file to this project: calc.py.")
        XCTAssertTrue(try text("calc.py").contains("return a + b") && (try text("calc.py")).contains("twice"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent("README.md").path), "only the chosen file")
        let after = try await BackgroundTasks.command("", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        XCTAssertTrue(after.contains("1  Done  ·  Fix add and write a readme\n     2 files changed · applied 1 file · in worktree " + branch), after)

        // Discard asks first, then removes the worktree and the branch.
        let warning = try await BackgroundTasks.command("discard 1", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        XCTAssertTrue(warning.contains("/bg discard 1 yes") && FileManager.default.fileExists(atPath: worktree.path), warning)
        _ = try await BackgroundTasks.command("discard 1 yes", workspace: workspace, endpoint: endpoint, permission: .reviewEdits, program: "/bin/sh", home: home)
        XCTAssertFalse(FileManager.default.fileExists(atPath: worktree.path))
        let branches = try await Shell.run("git branch --list 'mason/*'", in: workspace, sandboxed: false).output
        XCTAssertEqual(branches.trimmingCharacters(in: .whitespacesAndNewlines), "", "the branch is gone")
        XCTAssertTrue(BackgroundTasks.outcome(task.id, home: home).discarded)
    }

    func testTheStatesSayTheSameWordsEverywhere() {
        var task = BackgroundTask(id: "abcd12340000", workspace: "/p", prompt: "Fix the login form\nand its test", endpoint: endpoint, auto: true, created: Date())
        task.branch = "mason/fix-the-login-form-abcd"
        var status = TaskStatus(state: "Running", detail: "", pid: 1, started: Date())
        status.step = 4; status.caught = 1
        XCTAssertEqual(BackgroundTasks.stateLine(task, status), "step 4 · Mason caught 1 · in worktree mason/fix-the-login-form-abcd")
        XCTAssertEqual(BackgroundTasks.listRow(2, task, status), "2  Running  ·  Fix the login form\n     step 4 · Mason caught 1 · in worktree mason/fix-the-login-form-abcd")
        status.state = GpuLock.waitingWords
        XCTAssertEqual(BackgroundTasks.pill(status), "Waiting for the GPU")
        XCTAssertTrue(status.active)
        status.state = "Waiting for qwen3 to be free"
        XCTAssertTrue(status.active)
        status.state = "Stopped"; status.detail = "Paused at the step limit: Stopped after 64 steps."
        XCTAssertEqual(BackgroundTasks.stateLine(task, status), "Paused at the step limit: Stopped after 64 steps. · in worktree mason/fix-the-login-form-abcd")
        XCTAssertFalse(status.active)
        status.state = "Done"; status.filesChanged = 3
        XCTAssertEqual(BackgroundTasks.notification(task, status)?.title, "Background: Fix the login form is done")
        XCTAssertEqual(BackgroundTasks.doneHeader(task, status), "In worktree mason/fix-the-login-form-abcd · Mason caught 1")
        XCTAssertEqual(BackgroundTasks.slug("Fix the login form, now!", id: "abcd1234"), "fix-the-login-form-now-abcd")
    }

    func testAFolderThatIsNotARepositoryIsAskedAboutOrRunsInPlace() async throws {
        let workspace = try Workspace(path: folder.path)
        do {
            _ = try await BackgroundTasks.command("Tidy up the readme", workspace: workspace, endpoint: endpoint, permission: .auto, program: "/bin/sh", home: home, launch: { _ in XCTFail("not started") })
            XCTFail("a folder without Git is asked about first")
        } catch { XCTAssertTrue("\(error)".contains("/bg init REQUEST") && "\(error)".contains("/bg here REQUEST"), "\(error)") }
        var launched: [BackgroundTask] = []
        let said = try await BackgroundTasks.command("here Tidy", workspace: workspace, endpoint: endpoint, permission: .auto, program: "/bin/sh", home: home, launch: { launched.append($0) })
        XCTAssertTrue(said.contains("No git repository: this run edits your project folder directly."), said)
        XCTAssertNil(launched.first?.runIn)
        XCTAssertEqual(launched.first?.folder, workspace.root.path)
        XCTAssertThrowsError(try BackgroundTasks.decide(try XCTUnwrap(launched.first?.id), request: "x", allow: true, home: home))
    }

    func testTheGpuLockMakesRunsTakeTurnsAndTheForegroundGoesFirst() async throws {
        let slow = SlowModel(delay: 150_000_000)
        let waits = Box2<[Bool]>([])
        let foreground = GpuTurns(slow, home: home, priority: .foreground)
        let background = GpuTurns(slow, home: home, priority: .background, onWait: { waits.value.append($0) })
        // Someone holds the GPU (another open of the same lock file behaves as another process would).
        let held = try await GpuLock.acquire(home: home, priority: .foreground)
        XCTAssertTrue(FileManager.default.fileExists(atPath: GpuLock.file(home).path), "the lock is <profile>/inference/gpu0.lock")
        async let two = background.complete(messages: [ChatMessage(role: "user", content: "b1")], tools: []) { _ in }
        try await Task.sleep(nanoseconds: 60_000_000)
        async let one = foreground.complete(messages: [ChatMessage(role: "user", content: "f1")], tools: []) { _ in }
        async let three = foreground.complete(messages: [ChatMessage(role: "user", content: "f2")], tools: []) { _ in }
        try await Task.sleep(nanoseconds: 150_000_000)
        XCTAssertEqual(slow.order, [], "nothing runs while the GPU is held")
        held.release()
        _ = try await (one, two, three)
        XCTAssertEqual(slow.most, 1, "never two model requests at once")
        XCTAssertEqual(slow.order.count, 3)
        XCTAssertEqual(slow.order.last, "b1", "the background run waited first, but the foreground goes first")
        XCTAssertEqual(waits.value, [true, false], "it said it was waiting for the GPU, then that it had it")
        XCTAssertEqual(GpuLock.waitingWords, "Waiting for the GPU")
    }
}
