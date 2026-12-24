import XCTest
@testable import MasonCore

/// docs/design/harness-like-codex-claude.md §6: no step limit by default, general rules plus built-in skills, one tool
/// per job, the fallback protocol v2, and repeat loops that warn, then ask, and stop only when nobody watches.
final class HarnessLikeCodexClaudeTests: XCTestCase {
    var folder: URL!
    var home: URL!
    var dataHome: URL!
    var savedDataHome: String?

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-codex-claude-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home"); dataHome = base.appendingPathComponent("data")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: dataHome, withIntermediateDirectories: true)
        // Preferences (the step limit) are read from MASON_DATA_HOME: a fresh one for each test.
        savedDataHome = ProcessInfo.processInfo.environment["MASON_DATA_HOME"]
        setenv("MASON_DATA_HOME", dataHome.path, 1)
        try "def add(a, b):\n    return a + b\n\n\ndef test_add():\n    assert add(1, 2) == 3\n".write(to: folder.appendingPathComponent("calc.py"), atomically: true, encoding: .utf8)
        try "from calc import add\n\nprint(add(2, 3))\n".write(to: folder.appendingPathComponent("main.py"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws {
        if let savedDataHome { setenv("MASON_DATA_HOME", savedDataHome, 1) } else { unsetenv("MASON_DATA_HOME") }
        Agent.overwriteNeedsSeen = false
        try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
    }

    func write(_ name: String, _ text: String) throws {
        let url = folder.appendingPathComponent(name)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: url, atomically: true, encoding: .utf8)
    }
    func read(_ name: String) -> String? { try? String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8) }
    func session(_ permission: Permission = .workspaceEdits) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }
    func tc(_ name: String, _ arguments: [String: Any], id: String = UUID().uuidString) -> ToolCall {
        ToolCall(id: id, name: name, arguments: String(decoding: try! JSONSerialization.data(withJSONObject: arguments, options: [.sortedKeys]), as: UTF8.self))
    }
    func step(_ calls: ToolCall...) -> ModelReply { ModelReply(toolCalls: calls) }

    @discardableResult
    func run(_ replies: [ModelReply], permission: Permission = .workspaceEdits, request: String = "Do it.",
             configure: ((Agent) -> Void)? = nil) async throws -> (session: Session, model: ScriptedModel, store: SessionStore) {
        var (store, session) = try self.session(permission)
        let model = ScriptedModel(replies)
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        configure?(agent)
        await agent.run(&session, request: request)
        return (session, model, store)
    }
    func results(_ session: Session) -> [String] { session.messages.filter { $0.role == "tool" }.map(\.content) }

    // MARK: §1 the step limit

    func testThereIsNoStepLimitByDefaultAttendedOrNot() async throws {
        let store = try SessionStore(home: home)
        let agent = Agent(store: store, model: ScriptedModel([]), approve: { _ in true }, emit: { _ in })
        XCTAssertNil(agent.stepLimit, "nothing saved: no limit")
        XCTAssertNil(agent.effectiveStepLimit)
        agent.unattended = true
        XCTAssertNil(agent.effectiveStepLimit, "mason exec, background and scheduled runs have none either")
        agent.unattended = false; agent.helperScope = ["calc.py"]
        XCTAssertNil(agent.effectiveStepLimit, "nor do helpers")
        XCTAssertNil(HelperWords.stepLimit)
        agent.stepLimit = 30
        XCTAssertEqual(agent.effectiveStepLimit, 30, "a limit the user sets applies")
        try Agent.saveStepLimit(40)
        XCTAssertEqual(HelperWords.stepLimit, 40, "a helper works to the user's limit")
        try Agent.saveStepLimit(nil)
        XCTAssertFalse(Agent.stepLimitNote.contains("200"))
        XCTAssertTrue(Agent.stepLimitNote.hasPrefix("No limit by default"))

        // 220 steps run without pausing when nobody set a limit, attended or not.
        let replies = (0..<220).map { index in step(tc("search_files", ["pattern": "q\(index)"])) } + [ModelReply(text: "Searched a lot.")]
        let (session, model, _) = try await run(replies)
        XCTAssertEqual(session.ending?.code, "done")
        XCTAssertEqual(model.seen.count, 221)
        XCTAssertFalse(model.seen.contains { $0.contains { $0.content.contains("Limits: ") } }, "no limits line without a limit")
        let (unattended, _, _) = try await run(replies) { $0.unattended = true }
        XCTAssertEqual(unattended.ending?.code, "done")
        // With a limit, an unattended run pauses at it.
        let (stopped, _, _) = try await run(replies) { $0.unattended = true; $0.stepLimit = 50 }
        XCTAssertEqual(stopped.ending?.code, "step_limit")
        XCTAssertEqual(stopped.detail, "Paused after 50 steps. Continue goes on with a fresh step budget.")
    }

    func testAnOldSaved200ReadsAsNoLimitAndStepsOffClearsIt() throws {
        try #"{"stepLimit":200}"#.write(to: dataHome.appendingPathComponent("preferences.json"), atomically: true, encoding: .utf8)
        XCTAssertNil(Agent.savedStepLimit(), "200 was the old default, not the user's choice")
        try #"{"stepLimit":120}"#.write(to: dataHome.appendingPathComponent("preferences.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(Agent.savedStepLimit(), 120)
        try Agent.saveStepLimit(200)
        XCTAssertEqual(Agent.savedStepLimit(), 200, "a 200 chosen now is kept")
        try Agent.saveStepLimit(nil)
        XCTAssertNil(Agent.savedStepLimit(), "/steps off and Settings › No limit")
        XCTAssertEqual(Agent.stepLimitWords(nil), "Step limit: none")
        XCTAssertEqual(Agent.stepLimitWords(120), "Step limit: 120")
        XCTAssertEqual(try Agent.maxSteps("50"), 50)
        XCTAssertThrowsError(try Agent.maxSteps("0"))
        XCTAssertThrowsError(try Agent.maxSteps("many"))
    }

    func testTheLimitsLineShowsOnlyWithALimitAndSaysWhenItIsClose() async throws {
        XCTAssertEqual(Agent.limitsLine(step: 37, of: 200, worked: 4 * 60 + 10, of: 600), "Limits: step 37 of 200 · 4 of 10 minutes.")
        XCTAssertEqual(Agent.limitsLine(step: 37, of: 200, worked: 0, of: nil), "Limits: step 37 of 200.")
        XCTAssertEqual(Agent.limitsLine(step: 3, of: nil, worked: 60, of: 600), "Limits: 1 of 10 minutes.")
        XCTAssertNil(Agent.limitsLine(step: 37, of: nil, worked: 4000, of: nil))
        XCTAssertEqual(Agent.limitsLine(step: 180, of: 200, worked: 0, of: nil), "Limits: step 180 of 200. Close to the limit: finish the current part and summarise what is left.")
        XCTAssertEqual(Agent.limitsLine(step: 2, of: 200, worked: 9 * 60, of: 600), "Limits: step 2 of 200 · 9 of 10 minutes. Close to the limit: finish the current part and summarise what is left.")

        // In a run, the line ends each step's context and is never saved.
        let (session, model, _) = try await run([step(tc("read_file", ["path": "calc.py"])), step(tc("list_files", [:])), ModelReply(text: "Not reached.")]) { $0.stepLimit = 2 }
        XCTAssertEqual(session.ending?.code, "step_limit")
        XCTAssertTrue(model.seen[0].last?.content.hasSuffix("\n\nLimits: step 1 of 2.") == true, model.seen[0].last?.content ?? "")
        XCTAssertEqual(model.seen[1].last?.role, "user")
        XCTAssertEqual(model.seen[1].last?.content, "Limits: step 2 of 2. Close to the limit: finish the current part and summarise what is left.")
        XCTAssertFalse(session.messages.contains { $0.content.contains("Limits: ") }, "the line is sent, not kept")
    }

    // MARK: §2 the built-in prompt and built-in skills

    func testTheBuiltInPromptHasGeneralRulesOnlyAndNoBoosterWords() throws {
        var session = Session(workspace: folder.path)
        session.permission = .auto
        let prompt = Agent.systemPrompt(session) + "\n" + Agent.levelContext(session)
        for stackSpecific in ["WinUI", "csproj", "WindowsAppSDK", "SwiftUI", "Node --check", "NODE_OPTIONS", "/Users", "/home"] {
            XCTAssertFalse(prompt.contains(stackSpecific), stackSpecific)
        }
        for rule in Agent.generalRules { XCTAssertTrue(prompt.contains(rule), rule) }
        XCTAssertTrue(prompt.contains("Runtime availability is not a language preference"))
        XCTAssertTrue(prompt.contains("what failed and what is left"))
        for booster in ["IMPORTANT", "MUST", "NEVER", "ALWAYS"] { XCTAssertFalse(prompt.contains(booster), booster) }
        // The moved text is kept, word for word, in the built-in skills.
        XCTAssertTrue(BuiltinSkills.all.contains { $0.text.contains("a WinUI 3 app is a hand-written csproj that references the Microsoft.WindowsAppSDK NuGet package") })
        XCTAssertEqual(BuiltinSkills.all.map(\.name), ["winui-project", "browser-javascript", "node-loader", "design", "design-system"])
    }

    func testEachBuiltInSkillIsAddedWhenItsTestMatchesAndNotOtherwise() {
        func matching(_ files: [String: String], request: String = "Fix it", node: Bool = false) -> [String] {
            BuiltinSkills.matching(BuiltinSkills.Facts(files: Array(files.keys).sorted(), read: { files[$0] }, request: request, nodeOptionsByAuto: node))
        }
        XCTAssertEqual(matching(["App/App.csproj": #"<PackageReference Include="Microsoft.WindowsAppSDK" />"#]), ["winui-project"])
        XCTAssertEqual(matching(["Tool/Tool.csproj": "<Project />"]), [])
        XCTAssertEqual(matching([:], request: "Make me a WinUI app"), ["winui-project"])
        XCTAssertEqual(matching(["index.html": "", "app.js": ""]), ["browser-javascript"])
        XCTAssertEqual(matching(["index.html": "", "app.js": "", "package.json": "{}"]), [], "a build tool is set up")
        XCTAssertEqual(matching(["index.html": "", "app.js": "", "vite.config.ts": ""]), [])
        XCTAssertEqual(matching(["index.html": ""]), [], "no script")
        XCTAssertEqual(matching([:], node: true), ["node-loader"])
        XCTAssertEqual(matching(["calc.py": ""]), [])
        XCTAssertEqual(BuiltinSkills.context(["node-loader"]), "Built-in skill node-loader (added because NODE_OPTIONS is set by Mason's Auto runtime):\nPreserve Auto's NODE_OPTIONS loader settings.\n")
        XCTAssertEqual(BuiltinSkills.context([]), "")
    }

    func testTheRunRecordsTheSkillsItAdded() async throws {
        // A plain Python project: no skill, and nothing about one in the request.
        let (plain, plainModel, _) = try await run([ModelReply(text: "Nothing to add.")])
        XCTAssertNil(plain.turns.last?.skills)
        XCTAssertFalse(plainModel.seen[0].contains { $0.content.contains("Built-in skill") })

        try write("index.html", "<script src=\"app.js\"></script>")
        try write("app.js", "console.log(1)\n")
        let (session, model, _) = try await run([ModelReply(text: "Looked.")], request: "Fix the page")
        XCTAssertEqual(session.turns.last?.skills, ["browser-javascript"])
        let user = try XCTUnwrap(model.seen[0].first { $0.role == "user" }?.content)
        XCTAssertTrue(user.contains("Built-in skill browser-javascript (added because the project has .html with .js, and no build tool config):\nFor a browser HTML/CSS/JavaScript task, Node --check"), user)
        let record = try XCTUnwrap(ModelRecords.record("scripted", home: home))
        XCTAssertEqual(record.skills["browser-javascript"]?.runs, 1)
        XCTAssertEqual(record.skills["browser-javascript"]?.completed, 1)
    }

    func testListingAndSearchingRefusePathsOutsideTheProject() async throws {
        let (session, _, _) = try await run([step(tc("list_files", ["path": "/Users"]), tc("search_files", ["pattern": "add", "path": "/home"]),
                                                  tc("list_files", ["path": "../elsewhere"]), tc("search_files", ["pattern": "add", "path": "~"]),
                                                  tc("search_files", ["pattern": "def add", "path": "."])),
                                             ModelReply(text: "Searched.")], permission: .reviewEdits)
        let said = results(session)
        XCTAssertEqual(said[0], "Error: /Users is outside the project. Listing and searching look only inside the project folder: use a path relative to it, or . for the whole project.")
        XCTAssertTrue(said[1].hasPrefix("Error: /home is outside the project."))
        XCTAssertTrue(said[2].hasPrefix("Error: ../elsewhere is outside the project."))
        XCTAssertTrue(said[3].hasPrefix("Error: ~ is outside the project."))
        XCTAssertTrue(said[4].contains("calc.py"), "inside the project it searches")
        XCTAssertEqual(session.ending?.code, "done", "a refusal is not a stuck model")
    }

    // MARK: §3 one tool per job

    func testTheOfferedToolsAreOnePerJob() async throws {
        let (_, model, _) = try await run([ModelReply(text: "Hi.")])
        let offered = Set(model.seenTools[0])
        for name in ["read_file", "edit_file", "write_file", "run_command", "list_files", "search_files", "search_next", "find_symbol", "update_plan", "ask_user", "suggest_note"] {
            XCTAssertTrue(offered.contains(name), name)
        }
        for old in ["read_lines", "apply_edits", "apply_patch", "create_file", "replace_file", "create_directory", "run_shell", "search_text",
                    "navigate_code", "repository_map", "inspect_symbol", "check_page"] {
            XCTAssertFalse(offered.contains(old), old)
            XCTAssertNotNil(Agent.acceptedNames[old], old)
        }
        // browse_page replaces check_page where a browser is found and the request is about a page.
        try write("index.html", "<h1>Hi</h1>")
        let (_, pageModel, _) = try await run([ModelReply(text: "Hi.")], request: "Check the page")
        XCTAssertFalse(pageModel.seenTools[0].contains("check_page"))
        XCTAssertEqual(pageModel.seenTools[0].contains("browse_page"), BrowserCheck.findBrowser() != nil)
        // The settings list the offered tools; an old name finds its tool there.
        XCTAssertNil(ToolCatalogue.entries.first { Agent.acceptedNames[$0.name] != nil })
        XCTAssertEqual(ToolCatalogue.entry("run_shell")?.name, "run_command")
        XCTAssertEqual(ToolCatalogue.entry("check_page")?.name, "browse_page")
    }

    func testEveryOldNameRunsAsItsOfferedToolAndShowsTheOfferedName() async throws {
        try write("notes.txt", "one\ntwo\n")
        let patch = "*** Begin Patch\n*** Update File: notes.txt\n@@\n-two\n+TWO\n*** End Patch"
        let (session, _, _) = try await run([
            step(tc("read_lines", ["path": "notes.txt", "start": 1, "count": 2])),
            step(tc("apply_edits", ["path": "notes.txt", "edits": [["old_text": "one", "new_text": "ONE"]]])),
            step(tc("apply_patch", ["input": patch])),
            step(tc("create_file", ["path": "new.txt", "content": "new\n"])),
            step(tc("replace_file", ["path": "new.txt", "content": "newer\n"])),
            step(tc("create_directory", ["path": "made/here"])),
            step(tc("run_shell", ["command": "echo shell"])),
            step(tc("search_text", ["pattern": "newer"])),
            step(tc("navigate_code", ["path": ".", "symbol": "add", "mode": "definitions"])),
            step(tc("repository_map", ["path": ".", "query": ""])),
            ModelReply(text: "Done."),
        ])
        XCTAssertEqual(session.activities.map(\.tool), ["read_file", "edit_file", "edit_file", "write_file", "write_file", "write_file", "run_command", "search_files", "find_symbol", "find_symbol"])
        XCTAssertEqual(session.activities.map(\.state), Array(repeating: .completed, count: 10), session.activities.map(\.result).joined(separator: "\n---\n"))
        XCTAssertEqual(read("notes.txt"), "ONE\nTWO\n")
        XCTAssertEqual(read("new.txt"), "newer\n")
        var folderFlag: ObjCBool = false
        XCTAssertTrue(FileManager.default.fileExists(atPath: folder.appendingPathComponent("made/here").path, isDirectory: &folderFlag) && folderFlag.boolValue)
        XCTAssertTrue(results(session)[6].hasPrefix("exit 0\nshell"))
        XCTAssertTrue(results(session)[7].contains("new.txt"))
    }

    func testEditFileWithEditsIsAllOrNothing() async throws {
        try write("app.js", "let a = 1;\nlet b = 2;\n")
        let (session, _, _) = try await run([
            step(tc("edit_file", ["path": "app.js", "edits": [["old_text": "let a = 1;", "new_text": "let a = 10;"], ["old_text": "let c = 3;", "new_text": "let c = 30;"]]])),
            step(tc("edit_file", ["path": "app.js", "edits": [["old_text": "let a = 1;", "new_text": "let a = 10;"], ["old_text": "let b = 2;", "new_text": "let b = 20;"]]])),
            ModelReply(text: "Edited."),
        ])
        let said = results(session)
        XCTAssertTrue(said[0].hasPrefix("Error: Edit 2:"), said[0])
        XCTAssertTrue(said[0].contains("Nothing was changed."))
        XCTAssertEqual(session.activities.map(\.tool), ["edit_file", "edit_file"])
        XCTAssertEqual(read("app.js"), "let a = 10;\nlet b = 20;\n", "the second call applies both, the first neither")
        XCTAssertEqual(session.turns.last?.changes.count, 1)
    }

    func testRunCommandRunsACommandLineInTheShellAndTheOldProgramFormStillWorks() async throws {
        let (session, _, _) = try await run([
            step(tc("run_command", ["command": "echo $((1 + 2)) && echo two | tr a-z A-Z", "timeout": 30])),
            step(tc("run_command", ["program": "echo", "arguments": ["$HOME", "a b"], "directory": "."])),
            ModelReply(text: "Ran."),
        ])
        let said = results(session)
        XCTAssertEqual(said[0], "exit 0\n3\nTWO\n", "the user's shell expands and pipes")
        XCTAssertEqual(said[1], "exit 0\n$HOME a b\n", "the old form runs one program with exact arguments")
        XCTAssertEqual(session.activities.map(\.tool), ["run_command", "run_command"])
    }

    func testFindSymbolReturnsWhatTheThreeOldToolsReturned() async throws {
        let (session, _, _) = try await run([
            step(tc("find_symbol", ["name": "add"])), step(tc("navigate_code", ["path": ".", "symbol": "add", "mode": "definitions"])),
            step(tc("find_symbol", ["name": "add", "kind": "references"])), step(tc("navigate_code", ["path": ".", "symbol": "add", "mode": "references"])),
            step(tc("find_symbol", ["name": "add", "kind": "tests"])), step(tc("navigate_code", ["path": ".", "symbol": "add", "mode": "tests"])),
            step(tc("find_symbol", [:])), step(tc("repository_map", ["path": ".", "query": ""])),
            ModelReply(text: "Found."),
        ], permission: .reviewEdits)
        let said = results(session)
        XCTAssertEqual(said.count, 8)
        for pair in stride(from: 0, to: 8, by: 2) { XCTAssertEqual(said[pair], said[pair + 1], "pair \(pair / 2)") }
        XCTAssertTrue(said[0].contains("calc.py"))
        XCTAssertTrue(said[6].contains("calc.py") && said[6].contains("add"), "the outline")
        XCTAssertEqual(Agent.offeredName("inspect_symbol"), "find_symbol")
        // With path and line it asks the language service, as inspect_symbol did; without one for the file it says so.
        if !(SymbolService.available || LanguageServers.available) {
            let (lined, _, _) = try await run([step(tc("find_symbol", ["path": "calc.py", "line": 1, "name": "add"])), ModelReply(text: "Found.")], permission: .reviewEdits)
            XCTAssertEqual(lined.activities.first?.tool, "find_symbol")
        }
    }

    func testBrowsePageCoversEveryCheckPageStep() {
        let checkPage: [[String: Any]] = [
            ["action": "click", "text": "Add"], ["action": "fill", "selector": "#name", "value": "Ada"], ["action": "expect_text", "text": "Saved"],
            ["action": "expect_no_text", "text": "Error"], ["action": "expect_heading", "text": "Orders"], ["action": "expect_canvas"],
            ["action": "wait", "ms": 500], ["action": "scroll", "y": 600], ["action": "press", "key": "Enter"], ["action": "hover", "text": "Menu"],
            ["action": "screenshot"],
        ]
        let kept = Agent.browseSteps(checkPage)
        XCTAssertEqual(kept.map { $0["action"] as? String }, checkPage.map { $0["action"] as? String }, "every check_page step is taken as it is")
        // browse_page's own words.
        let own = Agent.browseSteps([["action": "load"], ["action": "look"], ["action": "look", "text": "Hi"], ["action": "type", "selector": "#q", "value": "x"],
                                     ["action": "type", "selector": "#r", "text": "y"], ["action": "console"]])
        XCTAssertEqual(own.map { $0["action"] as? String }, ["expect_text", "fill", "fill"])
        XCTAssertEqual(own[2]["value"] as? String, "y")
        XCTAssertNil(own[2]["text"])
        // The call runs as the browser check, on the page url names.
        var arguments: [String: Any] = ["url": "./index.html", "steps": [["action": "click", "text": "Go"]]]
        XCTAssertEqual(Agent.route("browse_page", &arguments), "check_page")
        XCTAssertEqual(arguments["path"] as? String, "index.html")
        XCTAssertEqual(arguments["steps_json"] as? String, #"[{"action":"click","text":"Go"}]"#)
        var old: [String: Any] = ["path": "index.html", "steps_json": "[]"]
        XCTAssertEqual(Agent.route("check_page", &old), "check_page")
        var task: [String: Any] = ["path": "index.html", "task": "Add an item"]
        XCTAssertEqual(Agent.route("browse_page", &task), "browse_page", "the older task form still works")
        XCTAssertEqual(Agent.offeredName("check_page"), "browse_page")
    }

    func testApprovalRulesSavedUnderOldNamesKeepWorking() {
        typealias Rule = ApprovalRules.Rule
        func said(_ rule: Rule, _ tool: String, _ subject: String) throws -> RuleAnswer {
            // As a version that knew the tool by that name kept it.
            let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-old-names-" + UUID().uuidString), file = ApprovalRules(home: home, workspace: "/project").file
            defer { try? FileManager.default.removeItem(at: home) }
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONEncoder().encode([rule]).write(to: file)
            let command = tool == "run_command" ? RuleCommand(subject, shell: .posix, folder: "/project", project: "/project") : nil
            return ApprovalRules(home: home, workspace: "/project").judge(ApprovalRequest(tool: tool, title: "", detail: "", subject: subject, command: command, files: tool == "edit_file" ? [subject] : nil), project: "/project").answer
        }
        XCTAssertEqual(try said(Rule(tool: "run_shell", prefix: "npm test"), "run_command", "npm test -- --watch"), .allow)
        XCTAssertEqual(try said(Rule(tool: "apply_edits", prefix: "src/"), "edit_file", "src/a.js"), .allow)
        XCTAssertEqual(try said(Rule(tool: "apply_patch", prefix: "src/", deny: true), "edit_file", "src/a.js"), .deny)
        XCTAssertEqual(try said(Rule(tool: "check_page", prefix: "index.html"), "browse_page", "index.html"), .allow)
        XCTAssertEqual(try said(Rule(tool: "write_file", prefix: "src/"), "edit_file", "src/a.js"), .ask, "another job's rule does not answer")
    }

    func testAToolSwitchedOffUnderAnOldNameStaysOff() throws {
        let policy = ProjectPolicy(name: "old", workspace: folder.path, disabledTools: ["run_shell"], workflows: nil, expires: nil, hooks: false)
        XCTAssertThrowsError(try policy.check("run_command"))
        XCTAssertThrowsError(try policy.check("run_shell"))
        XCTAssertNoThrow(try policy.check("read_file"))
    }

    // MARK: §4 the fallback protocol

    func testFallbackProtocolV2RunsSeveralCallsInOrderAndV1StillParses() async throws {
        let tools = [ToolSpec(name: "read_file", description: "", parameters: [:]), ToolSpec(name: "write_file", description: "", parameters: [:])]
        let two = #"{"version":2,"message":"Writing, then reading.","tools":[{"name":"write_file","arguments":{"path":"a.txt","content":"A"}},{"name":"read_file","arguments":{"path":"a.txt"}}]}"#
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: two, tools: tools).calls.map(\.name), ["write_file", "read_file"])
        XCTAssertEqual(ToolCallRecovery.protocolReply(two)?.message, "Writing, then reading.")
        let one = #"{"version":1,"message":"Reading.","tool":{"name":"read_file","arguments":{"path":"a.txt"}}}"#
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: one, tools: tools).calls.map(\.name), ["read_file"])
        XCTAssertEqual(ToolCallRecovery.protocolReply(#"{"version":1,"message":"All done.","tool":null}"#)?.message, "All done.")
        XCTAssertEqual(ToolCallRecovery.protocolReply(#"{"version":1,"message":"All done.","tool":null}"#)?.calls.count, 0)
        let nine = #"{"version":2,"message":"","tools":["# + Array(repeating: #"{"name":"read_file","arguments":{"path":"a.txt"}}"#, count: 9).joined(separator: ",") + "]}"
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: nine, tools: tools).problem, "Your reply put 9 calls in tools. Put 1 to 8 calls in one reply; they run in order.")
        XCTAssertNil(ToolCallRecovery.protocolReply("Just an answer."))

        // The instruction line, and history written back as version 2.
        let converted = OpenAIClient.jsonToolMessages([ChatMessage(role: "system", content: "Rules."), ChatMessage(role: "user", content: "Go"),
                                                       ChatMessage(role: "assistant", content: "Reading.", toolCalls: [ToolCall(id: "1", name: "read_file", arguments: #"{"path":"a.txt"}"#)]),
                                                       ChatMessage(role: "tool", content: "1\tA", toolCallId: "1")], tools: tools)
        XCTAssertTrue(converted[0].content.contains("Put every tool call this step needs in tools"))
        XCTAssertTrue(converted[0].content.contains(#"{"version":2,"message":"#))
        XCTAssertEqual(converted[2].content, #"{"message":"Reading.","tools":[{"arguments":{"path":"a.txt"},"name":"read_file"}],"version":2}"#)

        // A run: the calls go in order, and the final message is the answer.
        let (session, _, _) = try await run([ModelReply(text: two), ModelReply(text: #"{"version":2,"message":"Wrote and read a.txt.","tools":[]}"#)])
        XCTAssertEqual(session.activities.map(\.tool), ["write_file", "read_file"])
        XCTAssertEqual(session.activities.map(\.state), [.completed, .completed])
        XCTAssertEqual(session.turns.last?.answer, "Wrote and read a.txt.")
        XCTAssertEqual(session.turns.last?.notes?.first?.text, "Writing, then reading.")
        XCTAssertFalse((session.caught ?? []).contains { $0.kind == "recovered_call" }, "the protocol is how this model calls tools, not a catch")
    }

    func testAFailureDoesNotStopTheOthersUnlessALaterCallNeedsItsFile() async throws {
        try write("a.txt", "a\n"); try write("b.txt", "b\n")
        let (session, _, _) = try await run([
            step(tc("edit_file", ["path": "a.txt", "old_text": "missing", "new_text": "x"], id: "e1"), tc("edit_file", ["path": "a.txt", "old_text": "a", "new_text": "A"], id: "e2"),
                 tc("read_file", ["path": "b.txt"], id: "r1")),
            ModelReply(text: "Done."),
        ])
        let tools = session.messages.filter { $0.role == "tool" }
        XCTAssertEqual(tools.map(\.toolCallId), ["e1", "e2", "r1"])
        XCTAssertTrue(tools[0].content.hasPrefix("Error:"))
        XCTAssertEqual(tools[1].content, Agent.notRunAfterFailure)
        XCTAssertTrue(tools[2].content.contains("b"), "another file's call still runs")
        XCTAssertEqual(read("a.txt"), "a\n")
    }

    // MARK: §5 repeat loops

    func testTheThirdIdenticalCallRunsAndHearsSoTheFifthAsksAndKeepGoingResets() async throws {
        let read = { self.step(self.tc("read_file", ["path": "calc.py"])) }
        var asked: [ApprovalRequest] = []
        let replies = (0..<9).map { _ in read() } + [ModelReply(text: "Not reached.")]
        let (session, model, _) = try await run(replies) { agent in
            agent.choose = { request in asked.append(request); return asked.count == 1 ? 0 : 1 }
        }
        XCTAssertEqual(asked.count, 2, "asked before the 5th, and again before the 5th after Keep going")
        XCTAssertEqual(asked.first?.title, "The model keeps repeating read file calc.py.")
        XCTAssertEqual(asked.first?.choices, ["Keep going", "Stop"])
        XCTAssertEqual(asked.first?.tool, "repeat")
        XCTAssertEqual(session.activities.map(\.state), Array(repeating: .completed, count: 8) + [.skipped])
        let tools = results(session)
        XCTAssertEqual(tools.enumerated().filter { $0.element.hasSuffix("\n\n" + RepeatStop.note) }.map(\.offset), [2, 6], "the 3rd, and the 3rd again after the reset")
        XCTAssertEqual(tools.enumerated().filter { $0.element.hasSuffix("\n\n" + RepeatStop.repeatNote(4)) }.map(\.offset), [3, 7], "the 4th hears it too, until the ask")
        XCTAssertEqual(session.ending?.code, "model_loop", "Stop ends it as a loop")
        XCTAssertEqual(model.seen.count, 9)
        // The ledger: warnings (3rd, 4th, Keep going) are not stops; only Stop on the second ask is.
        let ledger = (session.caught ?? []).map(\.kind)
        XCTAssertEqual(ledger.filter { $0 == "loop_warned" }.count, 5)
        XCTAssertEqual(ledger.filter { $0 == "loop" }.count, 1)
        XCTAssertEqual(CaughtKinds.label("loop_warned"), "Warned about a loop")
        XCTAssertEqual(CaughtKinds.label("loop"), "Stopped a loop")
        XCTAssertEqual(CaughtKinds.summary(session.caught ?? []), "Mason caught 6: 1 loop stopped, 5 loops warned")
    }

    func testFullAccessDoesNotAnswerTheRepeatQuestion() async throws {
        var asked = 0
        let (session, _, _) = try await run((0..<5).map { _ in step(tc("list_files", [:])) } + [ModelReply(text: "Listed.")], permission: .fullAccess) { agent in
            agent.choose = { _ in asked += 1; return 0 }
        }
        _ = session
        XCTAssertEqual(asked, 1)
    }

    func testTheFifthIdenticalCallEndsAnUnattendedRun() async throws {
        var asked = 0
        let (session, _, _) = try await run((0..<6).map { _ in step(tc("list_files", [:])) } + [ModelReply(text: "Not reached.")]) { agent in
            agent.unattended = true
            agent.choose = { _ in asked += 1; return 0 }
        }
        XCTAssertEqual(asked, 0, "nobody to ask")
        XCTAssertEqual(session.activities.map(\.state), [.completed, .completed, .completed, .completed, .skipped])
        XCTAssertEqual(session.ending?.code, "model_loop")
        XCTAssertEqual(session.repeatStop?.times, 5)
        XCTAssertEqual(results(session)[3], results(session)[2].replacingOccurrences(of: RepeatStop.note, with: RepeatStop.repeatNote(4)))
    }

    func testAWarnedRunThatFinishesSaysWarnedNotStopped() async throws {
        let (session, _, _) = try await run((0..<3).map { _ in step(tc("list_files", [:])) } + [ModelReply(text: "Listed.")])
        XCTAssertEqual(session.ending?.code, "done")
        XCTAssertEqual((session.caught ?? []).map(\.kind), ["loop_warned"])
        XCTAssertEqual(CaughtKinds.summary(session.caught ?? []), "Mason caught 1: 1 loop warned")
        XCTAssertFalse((CaughtKinds.summary(session.caught ?? []) ?? "").contains("stopped"))
    }

    func testAChangedResultOrAWaitingPollStartsTheCountAgain() {
        typealias Attempt = Agent.Attempt
        func a(_ result: String, waited: Bool = false) -> Attempt { Attempt(result: result, waited: waited) }
        XCTAssertEqual(Agent.sameInARow([]), 0)
        XCTAssertEqual(Agent.sameInARow([a("x"), a("x"), a("x")]), 3)
        XCTAssertEqual(Agent.sameInARow([a("x"), a("x"), a("y")]), 1, "a changed result")
        XCTAssertEqual(Agent.sameInARow([a("x"), a("x", waited: true), a("x"), a("x")]), 2, "a poll that waited")
        XCTAssertEqual(Agent.sameInARow([a("x"), a("x", waited: true)]), 0)
        XCTAssertEqual(Agent.repeatNoteAt, 3)
        XCTAssertEqual(Agent.repeatAskAt, 5)
        XCTAssertEqual(RepeatStop.note, "You have made this exact call 3 times with the same result. Try a different approach, or ask the user.")
    }

    func testIdenticalReadsWhoseFileChangesNeverAsk() async throws {
        var asked = 0
        let replies = (0..<6).map { _ in step(tc("read_file", ["path": "calc.py"])) } + [ModelReply(text: "Watched.")]
        let file = folder.appendingPathComponent("calc.py")
        var (store, session) = try self.session()
        let model = ScriptedModel(replies)
        model.onRequest = { try? "x = \($0)\n".write(to: file, atomically: true, encoding: .utf8) }
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.choose = { _ in asked += 1; return 1 }
        await agent.run(&session, request: "Watch calc")
        XCTAssertEqual(asked, 0)
        XCTAssertEqual(session.ending?.code, "done")
        XCTAssertFalse(session.messages.contains { $0.content.contains(RepeatStop.note) })
    }
}
