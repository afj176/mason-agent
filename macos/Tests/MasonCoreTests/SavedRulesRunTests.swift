import XCTest
@testable import MasonCore

/// Saved rules in a run (docs/design/review-fixes.md §1): one that refuses holds for every tool at every access level, one
/// that allows skips the question, and what a question offers. A command that a rule has to stop does no harm if one ever
/// fails to.
final class SavedRulesRunTests: XCTestCase {
    typealias Rule = ApprovalRules.Rule
    private var area: URL!, home: URL!, store: SessionStore!
    private var asked: [ApprovalRequest] = [], answer = false
    private let web = FakeWeb()

    override func setUpWithError() throws {
        // A project is known by its real path, and a Mac's temporary folder is behind a link.
        area = URL(fileURLWithPath: realPath(FileManager.default.temporaryDirectory.path)).appendingPathComponent("mason-ruled-" + UUID().uuidString)
        home = area.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        store = try SessionStore(home: home)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: area) }

    /// A session in a project of its own.
    private func fresh(_ name: String, _ permission: Permission) throws -> Session {
        let project = area.appendingPathComponent(name)
        for path in ["secrets/key.txt", "src/a.txt", "notes.txt", "index.html"] {
            let file = project.appendingPathComponent(path)
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try "alpha\n".write(to: file, atomically: true, encoding: .utf8)
        }
        return try store.create(workspace: project.path, permission: permission)
    }
    private func save(_ session: Session, _ rules: Rule...) throws {
        var saved = ApprovalRules(home: home, workspace: session.listedProject)
        while !saved.rules.isEmpty { try saved.remove(at: 0) }
        for rule in rules { try saved.add(rule) }
    }
    private func text(_ session: Session, _ path: String) -> String? { try? String(contentsOfFile: session.workspace + "/" + path, encoding: .utf8) }

    /// The steps the model takes in one request.
    @discardableResult
    private func run(_ session: inout Session, _ replies: ModelReply...) async -> [Activity] { await run(&session, ScriptedModel(replies + [ModelReply(text: "Done.")])) }
    private func run(_ session: inout Session, _ model: ChatModel) async -> [Activity] {
        asked = []
        let before = session.activities.count
        let agent = Agent(store: store, model: model, approve: { [unowned self] in asked.append($0); return answer }, emit: { _ in })
        agent.userHome = home; agent.hooksNeedSandbox = false
        agent.webTransport = web; agent.webResolve = { _ in [[93, 184, 216, 34]] }
        await agent.run(&session, request: "Do it.")
        return Array(session.activities.dropFirst(before))
    }
    private func edit(_ path: String) -> ModelReply { call("edit_file", ["path": path, "old_text": "alpha", "new_text": "beta"]) }
    private func patch(_ text: String) -> ModelReply { call("apply_patch", ["input": "*** Begin Patch\n\(text)\n*** End Patch"]) }

    func testADeniedFolderIsNeverChangedAtAnyLevel() async throws {
        let never = "A saved rule for this project says never to change secrets/. Don't try it another way. If the request needs it, ask the user."
        answer = true
        for level in [Permission.reviewEdits, .workspaceEdits, .auto, .fullAccess] {
            var session = try fresh("deny-\(level)", level)
            try save(session, Rule(tool: EditRules.tool, prefix: "secrets/", deny: true), Rule(tool: EditRules.tool, prefix: "src/"))
            let steps = await run(&session, edit("secrets/key.txt"), edit("./SECRETS/key.txt"),
                                  call("write_file", ["path": "secrets/key.txt", "content": "beta\n"]), call("write_file", ["path": "secrets/new.txt", "content": "beta\n"]),
                                  patch("*** Update File: src/a.txt\n@@\n-alpha\n+beta\n*** Update File: secrets/key.txt\n@@\n-alpha\n+beta"),
                                  patch("*** Delete File: secrets/key.txt"),
                                  patch("*** Update File: secrets/key.txt\n*** Move to: src/key.txt\n@@\n-alpha\n+beta"),
                                  patch("*** Update File: src/a.txt\n*** Move to: secrets/a.txt\n@@\n-alpha\n+beta"),
                                  // Refused before the file is read, so nothing tells that its lines are others.
                                  patch("*** Update File: secrets/key.txt\n@@\n-omega\n+beta"),
                                  call("create_directory", ["path": "secrets/more"]))
            XCTAssertEqual(steps.count, 10)
            for step in steps {
                XCTAssertEqual(step.state, .denied, "\(level): \(step)")
                XCTAssertEqual(step.result, never, "\(level): \(step)")
                XCTAssertEqual(step.refusedBy, "Denied by project rule · secrets/")
            }
            XCTAssertTrue(asked.isEmpty, "\(level) asked: \(asked)")
            XCTAssertEqual([text(session, "secrets/key.txt"), text(session, "src/a.txt")], ["alpha\n", "alpha\n"])
            XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: session.workspace + "/secrets"), ["key.txt"])
        }
    }

    func testAnAllowedFolderSkipsTheQuestionForItsFilesOnly() async throws {
        var session = try fresh("allow-edits", .reviewEdits)
        try save(session, Rule(tool: EditRules.tool, prefix: "src/"))
        var steps = await run(&session, edit("src/a.txt"))
        XCTAssertTrue(asked.isEmpty)
        XCTAssertEqual(steps.map(\.state), [.completed])
        XCTAssertEqual(steps.first?.allowedBy, "Allowed by project rule · src/")
        XCTAssertNil(steps.first?.refusedBy)
        await run(&session, edit("notes.txt"))
        XCTAssertEqual(asked.map(\.offer), ["notes.txt"], "another file asks, and Always allow would save that file")
        await run(&session, patch("*** Update File: src/a.txt\n@@\n-beta\n+gamma\n*** Update File: notes.txt\n@@\n-alpha\n+gamma"))
        XCTAssertEqual(asked.map(\.offer), ["notes.txt"], "a patch asks while one of its files has no rule")
        XCTAssertEqual([text(session, "src/a.txt"), text(session, "notes.txt")], ["beta\n", "alpha\n"])
        await run(&session, patch("*** Update File: src/a.txt\n*** Move to: a.txt\n@@\n-beta\n+gamma"))
        XCTAssertEqual(asked.map(\.files), [["a.txt", "src/a.txt"]], "a file that moves away asks for its new place too")
        await run(&session, patch("*** Update File: src/a.txt\n*** Move to: src/b.txt\n@@\n-beta\n+gamma\n*** Update File: src/b.txt\n@@\n-gamma\n+delta"))
        XCTAssertTrue(asked.isEmpty)
        XCTAssertEqual([text(session, "src/a.txt"), text(session, "src/b.txt")], [nil, "delta\n"])

        // A rule that names nothing allows nothing, and refuses everything.
        try save(session, Rule(tool: "edit_file", prefix: ""), Rule(tool: "write_file", prefix: ""), Rule(tool: "run_command", prefix: ""))
        await run(&session, edit("notes.txt"))
        XCTAssertEqual(asked.count, 1)
        try save(session, Rule(tool: "edit_file", prefix: "", deny: true))
        session.permission = .workspaceEdits
        steps = await run(&session, call("write_file", ["path": "fresh.txt", "content": "x"]))
        XCTAssertEqual(steps.first?.refusedBy, "Denied by project rule · any")
        XCTAssertEqual(steps.first?.result.hasPrefix("A saved rule for this project says never to change any file."), true)
        XCTAssertTrue(asked.isEmpty)
        XCTAssertNil(text(session, "fresh.txt"))
    }

    /// Types a line into the terminal it started.
    private final class TypingModel: ChatModel {
        let name = "typing", program: String, line: String
        private var count = 0
        init(_ program: String, _ line: String) { self.program = program; self.line = line }
        func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
            count += 1
            if count == 1 { return call("start_terminal", ["command": program]) }
            let said = messages.last?.content ?? ""
            guard count == 2, let started = said.range(of: "Started terminal ") else { return ModelReply(text: "Done.") }
            return call("terminal_input", ["id": String(said[started.upperBound...].prefix(8)), "text": line])
        }
    }

    func testADeniedCommandNeverRunsWithAnyTool() async throws {
        let never = "A saved rule for this project says never to run \"git status\". Don't try it another way. If the request needs it, ask the user."
        var session = try fresh("deny-commands", .fullAccess)
        try save(session, Rule(tool: "run_command", prefix: "git status", deny: true))
        try #"{"version": 1, "workflows": {"report": {"executable": "git", "arguments": ["status"]}}}"#.write(toFile: session.workspace + "/mason.workflows.json", atomically: true, encoding: .utf8)
        Trust.trust(session.workspace, home: home)
        answer = true
        var steps = await run(&session, call("run_command", ["command": "git --version; git status --short"]), tool("run_command", #"{"program": "git", "arguments": ["status"]}"#),
                              call("start_job", ["command": "git -C . status"]), call("start_terminal", ["command": "sh -c 'git status'"]), call("run_workflow", ["name": "report"]))
        XCTAssertEqual(steps.count, 5)
        // A line typed into a terminal is a command like any other. A shell can be started in many ways, and later too.
        for program in ["sh", "exec $SHELL", "(sh)", "sh;", "python3 -i", "cat"] {
            let typed = await run(&session, TypingModel(program, "git status"))
            XCTAssertEqual(typed.map(\.tool), ["start_terminal", "terminal_input"], program)
            steps += typed.suffix(1)
        }
        for step in steps {
            XCTAssertEqual(step.state, .denied, "\(step)")
            XCTAssertEqual(step.result, never, "\(step)")
            XCTAssertEqual(step.refusedBy, "Denied by project rule · git status")
        }
        steps = await run(&session, TypingModel("cat", "git log"))
        XCTAssertEqual(steps.map(\.state), [.completed, .completed], "\(steps)")
        XCTAssertTrue(asked.isEmpty)
    }

    func testARuleForOneWorkflowLeavesAnotherToTheUser() async throws {
        var session = try fresh("workflows", .workspaceEdits)
        try #"{"version": 1, "workflows": {"report": {"executable": "git", "arguments": ["--version"]}}}"#.write(toFile: session.workspace + "/mason.workflows.json", atomically: true, encoding: .utf8)
        Trust.trust(session.workspace, home: home)
        try save(session, Rule(tool: "run_workflow", prefix: "workflow rep"))
        var steps = await run(&session, call("run_workflow", ["name": "report"]))
        XCTAssertEqual(asked.map(\.offer), ["workflow report"])
        XCTAssertEqual(steps.map(\.state), [.denied], "\(steps)")
        try save(session, Rule(tool: "run_workflow", prefix: "workflow report"))
        steps = await run(&session, call("run_workflow", ["name": "report"]))
        XCTAssertTrue(asked.isEmpty)
        XCTAssertEqual(steps.map(\.allowedBy), ["Allowed by project rule · workflow report"])
    }

    func testWhatTheQuestionForACommandOffers() async throws {
        var session = try fresh("offers", .workspaceEdits)
        await run(&session, call("run_command", ["command": "git status --short"]))
        XCTAssertEqual(asked.map(\.offer), ["git status"])
        await run(&session, tool("run_command", #"{"program": "git", "arguments": ["status"], "directory": "src"}"#))
        XCTAssertEqual(asked.map(\.offer), ["git status"])
        await run(&session, call("run_command", ["command": "git status > x.txt"]))
        XCTAssertEqual(asked.map(\.offer), [nil], "no rule could answer for this one")
        var rules = ApprovalRules(home: home, workspace: session.listedProject)
        try rules.add(ApprovalRules.make(tool: "run_command", allow: true, typed: "git --version", project: session.workspace))
        let steps = await run(&session, call("run_command", ["command": "git --version"]))
        XCTAssertTrue(asked.isEmpty)
        XCTAssertEqual(steps.first?.state, .completed)
        XCTAssertEqual(steps.first?.allowedBy, "Allowed by project rule · git --version")
        await run(&session, call("run_command", ["command": "git --version; git status"]))
        XCTAssertEqual(asked.map(\.offer), ["git status"], "a rule answers only for what it names")
    }

    func testARuleThatRefusesComesBeforeAHookThatAllows() async throws {
        let hooks = home.appendingPathComponent(".mason/hooks.json")
        try FileManager.default.createDirectory(at: hooks.deletingLastPathComponent(), withIntermediateDirectories: true)
        try #"{"hooks": {"PreToolUse": [{"hooks": [{"type": "command", "command": "echo '{\"decision\": \"allow\"}'"}]}]}}"#.write(to: hooks, atomically: true, encoding: .utf8)
        var session = try fresh("hooked", .workspaceEdits)
        try save(session, Rule(tool: "browse_page", prefix: "index.html", deny: true))
        let steps = await run(&session, call("browse_page", ["path": "index.html", "task": "Read it."]), call("run_command", ["command": "git --version"]))
        XCTAssertEqual(steps.map(\.state), [.denied, .completed], "\(steps)")
        XCTAssertEqual(steps.first?.result, "A saved project rule denies this operation. Do not retry it; ask the user if it is required.")
        XCTAssertEqual(steps.first?.refusedBy, "Denied by project rule · index.html")
        XCTAssertTrue(asked.isEmpty)
    }

    func testABackgroundCopyAndAHelperFollowTheRulesOfTheirProject() async throws {
        let main = try fresh("main", .workspaceEdits)
        try save(main, Rule(tool: EditRules.tool, prefix: "secrets/", deny: true))
        var copy = try fresh("copy", .workspaceEdits)
        copy.project = main.workspace
        var steps = await run(&copy, edit("secrets/key.txt"))
        XCTAssertEqual(steps.first?.refusedBy, "Denied by project rule · secrets/")
        steps = await run(&copy, tool("delegate_task", #"{"task": "Change the key.", "files": ["secrets/key.txt"]}"#), edit("secrets/key.txt"), ModelReply(text: "A rule refused it."))
        XCTAssertEqual(steps.first?.helper?.steps.map(\.refusedBy), ["Denied by project rule · secrets/"])
        XCTAssertEqual(text(copy, "secrets/key.txt"), "alpha\n")

        // The sites are the project's too.
        try save(main, Rule(tool: "network", prefix: "good.example"), Rule(tool: "network", prefix: "bad.example", deny: true))
        web.page("https://good.example/", "<p>ok</p>")
        steps = await run(&copy, call("web_fetch", ["url": "https://good.example/"]))
        XCTAssertEqual(steps.map(\.state), [.completed]); XCTAssertTrue(asked.isEmpty)
        XCTAssertTrue(WebPictures.allows("good.example", in: copy, home: home))
        XCTAssertTrue(try NetworkSettings.sessionCommand("", session: &copy, home: home).hasSuffix("Always allowed in this project: good.example"))
        AccessLevel.apply(.full, to: &copy)
        XCTAssertFalse(WebPictures.allows("bad.example", in: copy, home: home))
    }

    func testADeniedSiteIsNeverReadAndNeverAskedAbout() async throws {
        answer = true
        web.page("https://bad.example/", "<p>no</p>")
        for level in [Permission.workspaceEdits, .fullAccess] {
            var session = try fresh("site-\(level)", level)
            try save(session, Rule(tool: "network", prefix: "bad.example", deny: true))
            let steps = await run(&session, call("web_fetch", ["url": "https://bad.example/"]))
            XCTAssertEqual(steps.map(\.state), [.denied], "\(level): \(steps)")
            XCTAssertEqual(steps.first?.refusedBy, "Denied by project rule · bad.example", "\(level)")
            XCTAssertEqual(steps.first?.result, "A saved project rule denies this operation. Do not retry it; ask the user if it is required.")
            XCTAssertTrue(asked.isEmpty && web.requested.isEmpty, "\(level): \(asked)")
        }
    }

    /// A site is allowed by its whole name. One that refuses names every site that starts like it.
    func testASiteIsAllowedByItsWholeName() throws {
        let session = try fresh("sites", .auto)
        func said(_ hosts: String...) -> [Bool?] { hosts.map { ApprovalRules(home: home, workspace: session.workspace).site($0) } }
        try save(session, Rule(tool: "network", prefix: "Shop.example"), Rule(tool: "network", prefix: "bad.example", deny: true))
        XCTAssertEqual(said("shop.example", "shop.example.net", "shop.example:8443", "shop"), [true, nil, nil, nil])
        XCTAssertEqual(said("BAD.example", "bad.example:8080", "good.example"), [false, false, nil])
        XCTAssertEqual(NetworkSettings.alwaysAllowed(home: home, workspace: session.workspace), ["shop.example"])
    }

    /// Two runs can ask for the same site at once, and a command beside them: the rule saved for the first answers them all.
    func testARuleSavedForASiteAnswersTheQuestionsBehindIt() async throws {
        let session = try fresh("sites", .auto)
        let line = QuestionLine(session: session.id)
        let agents = (0..<2).map { _ in Agent(store: store, model: ScriptedModel([]), approve: line.approve, emit: { _ in }) }
        defer { withExtendedLifetime(agents) {} }
        func waits(_ count: Int) async throws {
            for _ in 0..<500 where line.waiting.count != count { try await Task.sleep(nanoseconds: 20_000_000) }
            XCTAssertEqual(line.waiting.count, count)
        }
        let one = agents[0].webReader(session), two = agents[1].webReader(session)
        async let first = one.ask("good.example")
        try await waits(1)
        async let second = two.ask("good.example")
        try await waits(2)
        let card = try XCTUnwrap(line.current)
        guard case .approval(let request) = card.kind else { return XCTFail("\(card)") }
        XCTAssertEqual(request.offer, "good.example")
        var rules = ApprovalRules(home: home, workspace: session.listedProject)
        try rules.add(ApprovalRules.make(request, typed: "", project: session.workspace))
        line.resolve(card.id, .yes)
        try await waits(0)
        while let left = line.current { line.resolve(left.id, .no) }
        let answers = await [first, second]
        XCTAssertEqual(answers, [true, true])

        // A command's question about a site. Nothing is reached: the answer given here is no.
        try save(session)
        var said: [Bool?] = []
        let project = session.listedProject, home = home!
        let agent = Agent(store: store, model: ScriptedModel([]), approve: { request in
            said.append(request.settled?())
            var rules = ApprovalRules(home: home, workspace: project)
            try? rules.add(tool: "network", prefix: request.subject)
            said.append(request.settled?())
            return false
        }, emit: { _ in })
        let relay = try XCTUnwrap(agent.relay(session))
        defer { relay.stop(); withExtendedLifetime(agent) {} }
        let descriptor = try XCTUnwrap(NetworkRelay.connected(to: ([127, 0, 0, 1], relay.port)))
        defer { close(descriptor) }
        NetworkRelay.send(descriptor, Array("CONNECT good.example:443 HTTP/1.1\r\n\r\n".utf8))
        for _ in 0..<500 where said.count < 2 { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(said, [nil, true])
    }

    /// Two helpers can ask at once. A rule saved on the first card answers the second, and its step says so.
    func testARuleSavedOnACardAnswersTheQuestionsBehindIt() async throws {
        let store = store!, home = home!, line = QuestionLine(session: UUID())
        @Sendable func ask(_ session: Session, _ command: String) async -> Activity? {
            var session = session
            let agent = Agent(store: store, model: ScriptedModel([call("run_command", ["command": command]), ModelReply(text: "Done.")]), approve: line.approve, emit: { _ in })
            agent.userHome = home
            await agent.run(&session, request: "Do it.")
            return session.activities.last
        }
        func waits(_ count: Int) async throws {
            for _ in 0..<500 where line.waiting.count < count { try await Task.sleep(nanoseconds: 20_000_000) }
            XCTAssertEqual(line.waiting.count, count)
        }
        let one = try fresh("waiting", .workspaceEdits), others = [try store.create(workspace: one.workspace, permission: .workspaceEdits), try store.create(workspace: one.workspace, permission: .workspaceEdits)]
        async let first = ask(one, "git --version")
        try await waits(1)
        async let second = ask(others[0], "git --version --build-options")
        try await waits(2)
        async let third = ask(others[1], "git status")
        try await waits(3)
        let card = try XCTUnwrap(line.current)
        guard case .approval(let request) = card.kind else { return XCTFail("\(card)") }
        var rules = ApprovalRules(home: home, workspace: one.listedProject)
        try rules.add(ApprovalRules.make(request, typed: "git --version", project: one.workspace))
        line.resolve(card.id, .yes)
        XCTAssertEqual(line.waiting.count, 1, "another command still asks")
        if let last = line.current { line.resolve(last.id, .no) }
        let steps = await [first, second, third]
        XCTAssertEqual(steps.map { $0?.state }, [.completed, .completed, .denied])
        XCTAssertEqual(steps[1]?.allowedBy, "Allowed by project rule · git --version")
        XCTAssertNil(steps[2]?.refusedBy, "the user said no to this one")
    }

    func testAnUnattendedRunIsOfferedCommandsOnlyWhenARuleCouldAllowOne() async throws {
        func offers(_ rules: Rule...) async throws -> Bool {
            var session = try fresh("unattended-" + UUID().uuidString, .workspaceEdits)
            var saved = ApprovalRules(home: home, workspace: session.listedProject)
            for rule in rules { try saved.add(rule) }
            let model = ScriptedModel([ModelReply(text: "Done.")])
            let agent = Agent(store: store, model: model, approve: { _ in false }, emit: { _ in })
            agent.unattended = true; agent.userHome = home
            await agent.run(&session, request: "Look.")
            return model.seenTools.first?.contains("run_command") == true
        }
        let could = try await offers(Rule(tool: "run_command", prefix: "npm test"))
        XCTAssertTrue(could)
        for rule in [Rule(tool: "run_command", prefix: "git push", deny: true), Rule(tool: EditRules.tool, prefix: "src/"), Rule(tool: "run_command", prefix: "")] {
            let offered = try await offers(rule)
            XCTAssertFalse(offered, "\(rule)")
        }
    }

    // MARK: a file with the rules that can't be read

    /// Puts a text where the rules of the session's project are kept.
    private func write(_ text: String, _ session: Session) throws -> URL {
        let file = ApprovalRules(home: home, workspace: session.listedProject).file
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: file, atomically: true, encoding: .utf8)
        return file
    }
    private func words(_ file: URL) -> String { "This project's saved rules could not be read: \(file.lastPathComponent)." }
    private let ending = " Rules that refuse don't apply until it is put right."

    func testRulesThatCannotBeReadAnswerNothingAndTheirFileStays() throws {
        var session = try fresh("unread", .workspaceEdits)
        let folder = session.workspace
        func rules() -> ApprovalRules { ApprovalRules(home: home, workspace: folder) }
        let command = RuleCommand("git status --short", shell: .posix, folder: folder, project: folder)
        let questions = [ApprovalRequest(tool: "run_command", title: "", detail: "", subject: command.text, command: command),
                         ApprovalRequest(tool: "edit_file", title: "", detail: "", subject: "src/a.txt", files: ["src/a.txt"]),
                         ApprovalRequest(tool: "network", title: "", detail: "", subject: "good.example"),
                         ApprovalRequest(tool: "mcp_call", title: "", detail: "", subject: "docs/search")]
        func offered() -> [String?] { questions.map { rules().judge($0, project: folder).offer } }
        XCTAssertNil(rules().problem, "no file is an empty list")
        XCTAssertEqual(offered(), ["git status", "src/", "good.example", "docs/search"])
        XCTAssertEqual(rules().offer("good.example"), "good.example")
        // As a power cut can leave it: there is nothing in it to lose.
        for text in ["", "\n", "\0\0\0"] {
            _ = try write(text, session)
            XCTAssertNil(rules().problem)
            XCTAssertEqual(offered().first, "git status")
        }

        for text in ["{ \"rules\": ", "{}", "[{\"tool\": \"run_command\", \"prefix\": \"git push\", \"deny\": true}", "[{\"tool\": \"run_command\"}]",
                     "[{\"tool\": \"run_command\", \"prefix\": \"git status\"}, {\"tool\": \" \", \"prefix\": \"git push\", \"deny\": true}]"] {
            let file = try write(text, session), refused = "This project's saved rules could not be read, so nothing was changed. Repair or remove this file first: \(file.path)"
            var saved = rules()
            XCTAssertEqual(saved.problem, words(file), text)
            XCTAssertEqual(saved.warning, words(file) + ending)
            XCTAssertEqual(offered(), [nil, nil, nil, nil], "nothing can be kept now")
            XCTAssertEqual(questions.map { saved.judge($0, project: folder).answer }, [.ask, .ask, .ask, .ask])
            XCTAssertNil(saved.offer("good.example"))
            XCTAssertThrowsError(try saved.mayChange()) { XCTAssertEqual(($0 as? MasonError)?.description, refused) }
            XCTAssertThrowsError(try saved.add(Rule(tool: "run_command", prefix: "git status"))) { XCTAssertEqual(($0 as? MasonError)?.description, refused) }
            XCTAssertThrowsError(try saved.add(tool: "network", prefix: "good.example"))
            XCTAssertThrowsError(try NetworkSettings.forget("good.example", home: home, workspace: folder)) { XCTAssertEqual(($0 as? MasonError)?.description, refused) }
            XCTAssertEqual(try NetworkSettings.sessionCommand("", session: &session, home: home).components(separatedBy: "\n").last, words(file))
            XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), text, "it is never written over")
        }
        // Put right, it answers again.
        _ = try write(#"[{"tool": "run_command", "prefix": "git status"}]"#, session)
        XCTAssertNil(rules().problem)
        XCTAssertEqual(rules().judge(questions[0], project: folder).answer, .allow)
        var saved = rules()
        try saved.add(Rule(tool: EditRules.tool, prefix: "src/"))
        XCTAssertEqual(rules().rules.map(\.prefix), ["git status", "src/"])

        // A host that can't be kept is not offered for the project. The internet is, and then each new host asks.
        let block = SandboxBlock.internet(host: "good.example")
        XCTAssertEqual(block.question(command: "x", internetOff: true).choices.first, SandboxBlock.allowHost("good.example"))
        XCTAssertEqual(block.question(command: "x", internetOff: true, keepsHosts: false).choices, [SandboxBlock.allowInternet, SandboxBlock.runOutside, SandboxBlock.keepBlocked])
    }

    func testARunSaysOnceThatTheRulesCannotBeRead() async throws {
        for level in [Permission.workspaceEdits, .fullAccess] {
            var session = try fresh("unread-\(level)", level)
            let file = try write("[", session), note = words(file) + ending
            var said: [String] = []
            let replies = [ModelReply(text: "One."), tool("delegate_task", #"{"task": "Look.", "files": ["notes.txt"]}"#), ModelReply(text: "Looked."), ModelReply(text: "Two.")]
            let agent = Agent(store: store, model: ScriptedModel(replies), approve: { _ in false }, emit: { if case .rulesUnread(let words) = $0 { said.append(words) } })
            agent.userHome = home; agent.hooksNeedSandbox = false
            for request in ["One.", "Two."] { await agent.run(&session, request: request) }
            XCTAssertEqual(session.state, "Completed", session.detail)
            XCTAssertEqual(said, [note], "\(level): once in a run, and not by its helper")
            XCTAssertEqual(session.turns.map(\.rulesUnread), [note, nil])
            XCTAssertEqual(try store.open(session.id)?.turns.first?.rulesUnread, note, "the thread still says so later")

            if level == .workspaceEdits {
                await run(&session, call("run_command", ["command": "git status"]), call("web_fetch", ["url": "https://good.example/"]))
                XCTAssertEqual(asked.map(\.tool), ["run_command", "network"])
                XCTAssertEqual(asked.map(\.offer), [nil, nil], "Always allow can't be kept now")
            }
            // Put right, it holds from the next step on.
            _ = try write(#"[{"tool": "run_command", "prefix": "git status", "deny": true}]"#, session)
            let steps = await run(&session, call("run_command", ["command": "git status"]))
            XCTAssertEqual(steps.first?.refusedBy, "Denied by project rule · git status")
            XCTAssertNil(session.turns.last?.rulesUnread)
        }
        var live = LiveTurn(started: Date())
        live.apply(.rulesUnread("Said."))
        XCTAssertEqual(live.items.map(\.kind), [.marker])
        XCTAssertEqual(live.items.first?.text, "Said.")
    }

    // MARK: mason exec, which keeps its session in a journal of its own

    private func exec(_ session: Session, _ level: String, _ prompt: String, _ model: ScriptedModel, journal: String = UUID().uuidString) async -> (steps: [[String: Any]], asked: [String?], said: [String]) {
        var lines: [String] = [], said: [String] = []
        _ = await ScriptOperations.run(["exec", "--workspace", session.workspace, "--profile", area.appendingPathComponent(journal).path, "--prompt", prompt, level],
                                       home: home, model: model, warn: { said.append($0) }) { lines.append($0) }
        let events = lines.compactMap { (try? JSONSerialization.jsonObject(with: Data($0.utf8))) as? [String: Any] }
        func all(_ type: String) -> [[String: Any]] { events.filter { $0["type"] as? String == type }.compactMap { $0["data"] as? [String: Any] } }
        return (all("tool.result"), all("approval.required").map { $0["tool"] as? String }, said)
    }

    /// The servers, tool switches, notes, skills and commands the user set up count there too, and so does a yes to the
    /// project's hooks. Nothing is written beside them.
    func testAScriptedRunUsesWhatTheUserSetUp() async throws {
        let session = try fresh("set-up", .workspaceEdits), workspace = try Workspace(path: session.workspace), files = FileManager.default
        for (path, text) in [(".mason/skills/deploy/SKILL.md", "---\ndescription: How to deploy it\n---\nPush.\n"),
                             (".mason/hooks.json", #"{"hooks": {"PreToolUse": [{"matcher": "never", "hooks": [{"type": "command", "command": "true"}]}]}}"#)] { try workspace.write(path, text) }
        Trust.trust(session.workspace, home: home)
        let plain = ScriptedModel([ModelReply(text: "Done.")])
        var seen = await exec(session, "--edits", "/greet Ada", plain)
        XCTAssertEqual(seen.asked, ["hooks"])
        XCTAssertEqual(plain.seenTools.first?.contains("write_file"), true)
        XCTAssertEqual(plain.seen.first?.first?.content.contains("How to deploy it"), true)

        let python = try XCTUnwrap(MasonCoreTests.python, "python3 is needed for the MCP test server")
        let server = McpServer(name: "test", tools: ["echo"], executable: python, arguments: [MasonCoreTests.testServer, "stdio"])
        try Mcp.save([server], home: home)
        Mcp.rememberStart(server, home: home)
        try save(session, Rule(tool: "mcp_call", prefix: "test/"), Rule(tool: "mcp_tools", prefix: "test"))
        try Policies.update(home: home, workspace: workspace) { $0.disabledTools = ["write_file"]; $0.disabledSkills = ["deploy"] }
        try ProjectNotes.add("Keep the lines short.", workspace: workspace, home: home)
        try files.createDirectory(at: home.appendingPathComponent("commands"), withIntermediateDirectories: true)
        try "Say hello to $ARGUMENTS.\n".write(to: home.appendingPathComponent("commands/greet.md"), atomically: true, encoding: .utf8)
        Hooks.approve(workspace.root.path, fingerprint: Hooks.fingerprint(Hooks.load(project: workspace.root, home: area)), home: home)
        func kept() throws -> [String: Data] {
            Dictionary(uniqueKeysWithValues: try files.subpathsOfDirectory(atPath: home.path).map { ($0, files.contents(atPath: home.appendingPathComponent($0).path) ?? Data()) })
        }
        let before = try kept(), model = ScriptedModel([tool("mcp__test__echo", #"{"text": "x"}"#), call("mcp_tools", ["server": "test"]), ModelReply(text: "Done.")])
        seen = await exec(session, "--edits", "/greet Ada", model, journal: "journal")
        await Mcp.stopAll()
        XCTAssertEqual(seen.steps.map { $0["state"] as? String }, ["completed", "completed"], "\(seen.steps)")
        XCTAssertEqual(seen.asked, [])
        XCTAssertEqual(model.seenTools.first.map { [$0.contains("mcp__test__echo"), $0.contains("write_file")] }, [true, false])
        XCTAssertEqual(model.seen.first?.first?.content.contains("How to deploy it"), false)
        let request = model.seen.first?.last?.content ?? ""
        XCTAssertTrue(request.contains("Keep the lines short.") && request.contains("Say hello to Ada."), request)
        let after = try kept()
        XCTAssertEqual(Set(before.keys).union(after.keys).filter { before[$0] != after[$0] }.sorted(), [])
        XCTAssertTrue(files.fileExists(atPath: area.appendingPathComponent("journal/mcp-started.json").path), "that the server was started is noted in the journal")
    }

    func testAScriptedRunCommitsWhenTheUserChoseIt() async throws {
        let project = try RunProject()
        defer { project.remove() }
        Trust.trust(project.root.path, home: home)
        for (chosen, commits) in [(false, 1), (true, 2)] {
            try project.write("notes.txt", "alpha\n")
            if !chosen { try project.commit("first") }
            try ChangesDefaults(commit: chosen).save(home: home)
            let seen = await exec(project.session, "--edits", "Change the notes.", ScriptedModel([edit("notes.txt"), ModelReply(text: "Done.")]))
            XCTAssertEqual(seen.steps.map { $0["state"] as? String }, ["completed"], "\(seen.steps)")
            XCTAssertEqual(try project.commits().count, commits)
        }
    }

    /// And the rules saved for the project.
    func testAScriptedRunFollowsTheRulesOfItsProject() async throws {
        let session = try fresh("scripted", .workspaceEdits)
        func exec(_ level: String, _ replies: ModelReply...) async -> (steps: [[String: Any]], asked: [String?], said: [String]) {
            await self.exec(session, level, "Do it.", ScriptedModel(replies + [ModelReply(text: "Done.")]))
        }
        try save(session, Rule(tool: "run_command", prefix: "git status", deny: true), Rule(tool: EditRules.tool, prefix: "secrets/", deny: true), Rule(tool: "run_command", prefix: "git --version"))
        var seen = await exec("--auto", call("run_command", ["command": "git status"]), edit("secrets/key.txt"))
        XCTAssertEqual(seen.steps.map { $0["state"] as? String }, ["denied", "denied"], "\(seen.steps)")
        XCTAssertEqual((seen.steps.first?["result"] as? String)?.hasPrefix("A saved rule for this project says never to run \"git status\"."), true)
        XCTAssertEqual(text(session, "secrets/key.txt"), "alpha\n")
        XCTAssertTrue(seen.said.isEmpty, "\(seen.said)")
        seen = await exec("--edits", call("run_command", ["command": "git --version"]))
        XCTAssertEqual(seen.steps.map { $0["state"] as? String }, ["completed"], "\(seen.steps)")
        XCTAssertEqual(seen.asked, [])

        // The internet too: this computer's setting, and the project's own.
        seen = await exec("--auto", call("web_fetch", ["url": "https://good.example/"]))
        XCTAssertEqual(seen.asked, ["network"])
        try NetworkSettings.setComputer("off", home: home)
        seen = await exec("--auto", call("web_fetch", ["url": "https://good.example/"]))
        XCTAssertEqual(seen.steps.map { $0["state"] as? String }, ["failed"], "\(seen.steps)")
        XCTAssertEqual(seen.asked, [])
        try NetworkSettings.setProject("ask", home: home, workspace: session.listedProject)
        seen = await exec("--auto", call("web_fetch", ["url": "https://good.example/"]))
        XCTAssertEqual(seen.asked, ["network"])

        let file = try write("[", session)
        for level in ["--plan", "--auto"] {
            seen = await exec(level)
            XCTAssertEqual(seen.said, [words(file) + ending], "once, apart from the JSON lines")
        }
    }

    /// An "Always" in a chat counts for the message it was given in, also when it can't be saved.
    func testAnAlwaysInAChatThatCannotBeSavedCountsForItsMessage() async throws {
        let python = try XCTUnwrap(MasonCoreTests.python, "python3 is needed for the MCP test server")
        try Mcp.save([McpServer(name: "test", tools: ["echo"], executable: python, arguments: [MasonCoreTests.testServer, "stdio"])], home: home)
        let file = Chat.chatRules(home).file, sites = home.appendingPathComponent("chat-hosts.json")
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try "[".write(to: file, atomically: true, encoding: .utf8)
        // A folder in the place of the list of sites: nothing can be written there.
        try FileManager.default.createDirectory(at: sites.appendingPathComponent("in the way"), withIntermediateDirectories: true)
        web.page("https://good.example/", "<p>Hello.</p>")
        let chats = try ChatStore(home: home)
        var chat = try chats.create(), asked: [String] = [], steps: [ChatStep] = []
        try Chat.setTools(&chat, kind: "mcp", on: true)
        let tools = ChatTools(home: home, approve: { asked.append($0.subject); return .always }, onStep: { steps.append($0) })
        tools.webTransport = web; tools.webResolve = { _ in [[93, 184, 216, 34]] }
        func send(_ calls: ModelReply...) async throws { asked = []; steps = []; try await Chat.send(&chat, text: "Do it.", model: ScriptedModel(calls + [ModelReply(text: "Done.")]), store: chats, tools: tools) { _ in } }
        func echo() -> ModelReply { call("mcp_call", ["server": "test", "tool": "echo", "arguments_json": "{\"text\": \"x\"}"]) }

        try await send(echo(), echo(), call("web_fetch", ["url": "https://good.example/"]), call("web_fetch", ["url": "https://good.example/more"]))
        XCTAssertEqual(asked, ["test/echo", "good.example"], "once for the whole message")
        XCTAssertEqual(steps.first?.outcome, "done · “Always” was not saved: The tools always allowed in Chat could not be read, so nothing was changed. Repair or remove this file first: \(file.path)")
        XCTAssertEqual(steps.map { $0.outcome.contains(" · “Always” was not saved: ") }, [true, false, true, false], "\(steps.map(\.outcome))")
        XCTAssertEqual(steps.dropFirst(2).first?.outcome.hasSuffix(": The sites always allowed in Chat could not be read, so nothing was changed. Repair or remove this file first: \(sites.path)"), true)
        XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "[", "it is never written over")
        try await send(echo())
        XCTAssertEqual(asked, ["test/echo"], "the next message asks again")

        // Put right, an answer is kept for every chat.
        try FileManager.default.removeItem(at: file)
        try await send(echo(), echo())
        XCTAssertEqual(asked, ["test/echo"])
        XCTAssertEqual(steps.map(\.outcome), ["done", "done"])
        try await send(echo())
        XCTAssertEqual(asked, [])
        await Mcp.stopAll()
    }

    func testAStepNamesTheRuleThatRefusedIt() {
        let rule = "Denied by project rule · git push"
        let declined = Activity(tool: "run_command", subject: "git push", state: .denied, result: "x")
        var refused = declined
        refused.allowedBy = rule
        XCTAssertNil(declined.refusedBy)
        let rows = [declined, refused].map { Steps.rows([$0], changes: [])[0] }
        XCTAssertEqual(rows.map(\.figure), ["Declined", ""])
        XCTAssertEqual(rows.map(\.detail), ["", rule])
        for (row, call, status) in [(rows[0], declined, "Declined"), (rows[1], refused, rule)] {
            guard case .command(_, _, let said, _) = Steps.opened(row, [call], changes: []) else { return XCTFail("\(row)") }
            XCTAssertEqual(said, status)
        }
        XCTAssertEqual(HelperWords.row(HelperStep(tool: "run_command", subject: "git push", state: .denied)), "Ran git push · declined")
        XCTAssertEqual(HelperWords.row(HelperStep(tool: "run_command", subject: "git push", state: .denied, refusedBy: rule)), "Ran git push · " + rule)
        var turn = LiveTurn(), running = refused
        running.state = .running; running.allowedBy = nil
        turn.apply(.activityStarted(running)); turn.apply(.activityFinished(refused))
        XCTAssertEqual(turn.items.last?.text.hasSuffix(" · " + rule), true, "\(turn.items)")
    }
}
