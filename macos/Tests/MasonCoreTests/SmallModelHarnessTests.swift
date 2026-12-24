import XCTest
@testable import MasonCore

/// docs/design/small-model-harness.md §2–§6: tool results sized to the window, command rules that understand chained
/// commands, the ask, DuckDuckGo's refusal and compaction as a thread line.
final class SmallModelHarnessTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-small-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission = .workspaceEdits) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }
    func call(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments, options: [.sortedKeys]), as: UTF8.self)
        return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
    }

    // MARK: §2 tool results sized to the window

    func testTheBudgetIsATenthOfTheWindowWithinItsLimits() {
        XCTAssertEqual(ResultBudget.characters(window: nil), 13_107, "no declared window: 32K")
        XCTAssertEqual(ResultBudget.characters(window: 32_768), 13_107)
        XCTAssertEqual(ResultBudget.characters(window: 4_096), 4_000, "never under 4,000")
        XCTAssertEqual(ResultBudget.characters(window: 262_144), 30_000, "never over 30,000")
        XCTAssertEqual(ResultBudget.characters(window: 0), 13_107)
    }

    func testALongResultKeepsItsStartAndEndAndSaysHowToGetMore() {
        let lines = (1...3000).map { "line \($0) of the output" }
        let text = lines.joined(separator: "\n")
        XCTAssertEqual(ResultBudget.forModel("short", tool: "run_shell", window: nil), "short")
        let fitted = ResultBudget.forModel(text, tool: "run_shell", window: 32_768)
        XCTAssertLessThan(fitted.count, 13_107 + 300)
        XCTAssertTrue(fitted.hasPrefix("line 1 of the output\n"))
        XCTAssertTrue(fitted.hasSuffix("line 3000 of the output"))
        XCTAssertTrue(fitted.contains(" characters left out of the middle to fit the model's context. Run a narrower command (filter the output, or write it to a file and read part of it) to see more.]"), fitted)
        XCTAssertFalse(fitted.contains("line 1500 of the output"))
        // Lines are not cut in half.
        let around = fitted.components(separatedBy: "\n\n[")[0].components(separatedBy: "\n").last ?? ""
        XCTAssertTrue(around.hasSuffix("of the output"), around)
        XCTAssertTrue(ResultBudget.forModel(text, tool: "read_file", window: nil).contains("Read a smaller range with offset and limit to see the rest.]"))
        XCTAssertTrue(ResultBudget.forModel(text, tool: "web_fetch", window: nil).contains("Call web_fetch again with an offset to read further.]"))
        XCTAssertTrue(ResultBudget.forModel(text, tool: "search_files", window: nil).contains("Narrow the search or the folder to see the rest.]"))
        XCTAssertTrue(ResultBudget.forModel(text, tool: "mcp_call", window: nil).contains("Ask for a smaller part to see the rest.]"))
        XCTAssertEqual(WebReader.pageCharacters(window: 32_768), 12_607)
        XCTAssertEqual(WebReader.pageCharacters(window: 1_000_000), 20_000)
    }

    func testTheModelGetsACappedReadAndOneLineWritesWhileTheActivityKeepsMore() async throws {
        let big = (1...4000).map { "let value\($0) = \($0)" }.joined(separator: "\n") + "\n"
        try big.write(to: folder.appendingPathComponent("big.swift"), atomically: true, encoding: .utf8)
        try "a\nb\nc\nd\ne\nf\ng\nh\n".write(to: folder.appendingPathComponent("edit.txt"), atomically: true, encoding: .utf8)
        var (store, session) = try session()
        let model = ScriptedModel([call("read_file", ["path": "big.swift"]),
                                   call("write_file", ["path": "new.txt", "content": "one\ntwo\nthree\n"]),
                                   call("edit_file", ["path": "edit.txt", "old_text": "e\n", "new_text": "E\n"]),
                                   ModelReply(text: "Done.")])
        model.window = 32_768
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Work")
        let results = session.messages.filter { $0.role == "tool" }.map(\.content)
        XCTAssertEqual(results.count, 3)
        XCTAssertLessThan(results[0].count, 13_500)
        XCTAssertTrue(results[0].hasPrefix("1\tlet value1 = 1\n"))
        XCTAssertTrue(results[0].contains("characters left out of the middle"))
        XCTAssertEqual(results[1], "Created new.txt (+3 −0).", "a write is one line: the model wrote every line of it")
        XCTAssertTrue(results[2].hasPrefix("Edited edit.txt (+1 −1).\n"), results[2])
        XCTAssertTrue(results[2].contains("2\tb") && results[2].contains("5\tE") && results[2].contains("8\th"), "the change with three lines around it")
        XCTAssertFalse(results[2].contains("1\ta"))
        XCTAssertEqual(session.activities[0].result.count, 8000, "the activity keeps more than the model reads")
    }

    // MARK: §3 command rules

    func rules(_ saved: [(String, String, Bool)]) throws -> ApprovalRules {
        var rules = ApprovalRules(home: home, workspace: folder.path)
        for (tool, prefix, deny) in saved { try rules.add(tool: tool, prefix: prefix, deny: deny) }
        return rules
    }

    /// What the rules say about a command typed in the project.
    func said(_ rules: ApprovalRules, _ command: String, program: [String]? = nil) -> RuleVerdict {
        let read = program.map { RuleCommand.program($0, folder: folder.path, project: folder.path) } ?? RuleCommand(command, shell: .posix, folder: folder.path, project: folder.path)
        return rules.judge(ApprovalRequest(tool: "run_command", title: "", detail: "", subject: command, command: read), project: folder.path)
    }

    func testAChainedCommandRunsOnlyWhenEveryPartIsAllowed() throws {
        try FileManager.default.createDirectory(at: folder.appendingPathComponent("PerfMonitor"), withIntermediateDirectories: true)
        let rules = try self.rules([("run_shell", "dotnet build", false), ("run_shell", "git status", false)])
        for allowed in ["dotnet build -c Release", "cd PerfMonitor && dotnet build", "dotnet build && git status", "dotnet build\ngit status", "dotnet build 2>&1", "dotnet build \"a && b\""] {
            XCTAssertEqual(said(rules, allowed).answer, .allow, allowed)
        }
        for asks in ["dotnet build && rm -rf bin", "dotnet build; curl example.com", "dotnet build | sh", "dotnet build || make", "dotnet buildx", "dotnet", "cd PerfMonitor"] {
            XCTAssertEqual(said(rules, asks).answer, .ask, asks)
        }
        XCTAssertEqual(said(rules, "", program: ["dotnet", "build", "-c", "Release"]).answer, .allow, "a program with its own arguments, under a rule saved for a command line")
    }

    func testSubstitutionAlwaysAsksAndADeniedPartDenies() throws {
        let rules = try self.rules([("run_shell", "echo", false), ("run_shell", "git push", true)])
        for allowed in ["echo hi", "echo '$(not run)'"] { XCTAssertEqual(said(rules, allowed).answer, .allow, allowed) }
        for asks in ["echo $(rm -rf .)", "echo `whoami`", "git pushx"] { XCTAssertEqual(said(rules, asks).answer, .ask, asks) }
        XCTAssertEqual(said(rules, "echo done && git push origin main").answer, .deny, "any denied part denies")
    }

    func testAlwaysAllowOffersTheProgramAndItsFirstArgumentNeverACd() throws {
        try FileManager.default.createDirectory(at: folder.appendingPathComponent("PerfMonitor"), withIntermediateDirectories: true)
        let none = try self.rules([])
        for (command, offer) in [("cd PerfMonitor && dotnet build", "dotnet build"), ("git status --short", "git status"), ("npm test", "npm test"), ("ls -la src", "ls")] {
            XCTAssertEqual(said(none, command).offer, offer, command)
        }
        XCTAssertEqual(none.judge(ApprovalRequest(tool: "edit_file", title: "", detail: "", subject: "src/app.swift", files: ["src/app.swift"]), project: folder.path).offer, "src/")
    }

    func testADeniedCommandIsDeclinedWithoutAsking() async throws {
        var (store, session) = try session()
        var saved = ApprovalRules(home: home, workspace: session.workspace)
        try saved.add(tool: "run_shell", prefix: "echo", deny: true)
        var asked = 0
        let model = ScriptedModel([call("run_shell", ["command": "true && echo hi"]), ModelReply(text: "Done.")])
        await Agent(store: store, model: model, approve: { _ in asked += 1; return true }, emit: { _ in }).run(&session, request: "Run it")
        XCTAssertEqual(asked, 0)
        XCTAssertEqual(session.activities.first?.state, .denied)
    }

    // MARK: §4 the ask

    func testTheAskShowsTheCommandAsWrittenAndWhereItRuns() async throws {
        try FileManager.default.createDirectory(at: folder.appendingPathComponent("PerfMonitor"), withIntermediateDirectories: true)
        var (store, session) = try session()
        var asked: [ApprovalRequest] = []
        let model = ScriptedModel([call("run_shell", ["command": "echo hi", "directory": "PerfMonitor"]),
                                   call("run_command", ["program": "echo", "arguments": ["a b"]]),
                                   ModelReply(text: "Done.")])
        await Agent(store: store, model: model, approve: { asked.append($0); return true }, emit: { _ in }).run(&session, request: "Run it")
        XCTAssertEqual(asked.count, 2)
        XCTAssertEqual(asked[0].title, "echo hi")
        XCTAssertEqual(asked[0].place, ApprovalRequest.shellName + " · in PerfMonitor")
        XCTAssertFalse(asked[0].detail.contains(folder.path), "the folder is on the place line")
        XCTAssertEqual(asked[1].title, "'echo' 'a b'")
        XCTAssertEqual(asked[1].place, "in the project")
    }

    // MARK: §5 DuckDuckGo's refusal

    func testDuckDuckGosBotCheckIsARefusalNotAnEmptySearch() {
        let refusal = "DuckDuckGo refused this automated search. Choose another search provider in Settings › Web search. Meanwhile, fetch a documentation address you know with web_fetch."
        XCTAssertEqual(WebSearch.refusal, refusal)
        XCTAssertEqual(WebSearch.answer(status: 202, html: "<html><body></body></html>", query: "swift"), refusal, "HTTP 202 is the check")
        let challenge = """
            <html><head><script src="/dist/anomaly.js"></script></head>
            <body><form id="challenge-form" action="//duckduckgo.com/anomaly.js?sv=html"><p>Unfortunately, bots use DuckDuckGo too.</p></form></body></html>
            """
        XCTAssertEqual(WebSearch.answer(status: 200, html: challenge, query: "swift"), refusal, "the anomaly script on a page without results")
        XCTAssertEqual(WebSearch.answer(status: 200, html: "<html><body><div class=\"no-results\">No results.</div></body></html>", query: "swift"),
                       WebSearch.noResults, "a page that really has no results")
        let results = """
            <a rel="nofollow" class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fwww.swift.org%2F">Swift</a>
            <a class="result__snippet">The anomaly of the week.</a>
            """
        XCTAssertTrue(WebSearch.answer(status: 200, html: results, query: "swift").hasPrefix("Results for \"swift\""), "results win over the word")
    }

    // MARK: §6 compaction

    func testCompactionIsAThreadLineAndTheReadingStaysInsideTheWindow() async throws {
        try "<h1>Hello</h1>\n".write(to: folder.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        var (store, session) = try session()
        let model = ScriptedModel([
            ModelReply(toolCalls: [ToolCall(id: "a", name: "read_file", arguments: #"{"path":"index.html"}"#)]),
            ModelReply(toolCalls: [ToolCall(id: "b", name: "list_files", arguments: #"{"path":"."}"#)]),
            ModelReply(toolCalls: [ToolCall(id: "c", name: "read_lines", arguments: #"{"path":"index.html","start":1,"count":1}"#)]),
            ModelReply(toolCalls: [ToolCall(id: "d", name: "search_files", arguments: #"{"query":"Hello"}"#)], promptTokens: 950),
            ModelReply(text: "Summary of the work so far."),
            ModelReply(text: "Done.", promptTokens: 300),
        ])
        model.window = 1000
        var marks: [Compacted] = []
        await Agent(store: store, model: model, approve: { _ in true }, emit: { if case .compacted(let mark) = $0 { marks.append(mark) } }).run(&session, request: "Look")
        XCTAssertTrue((session.caught ?? []).isEmpty, "a compaction is not a Mason caught entry")
        let mark = try XCTUnwrap(session.turns.last?.compacted?.first)
        XCTAssertEqual(mark.before, 950)
        XCTAssertEqual(mark.after, 300, "the model's own count of the next prompt")
        XCTAssertEqual(mark.line, "Context compacted · 950 → 300")
        XCTAssertEqual(mark.at, 4, "after the four calls")
        XCTAssertEqual(marks.count, 2, "an estimate at once, then the model's count")
        XCTAssertEqual(marks.last, mark)
        XCTAssertEqual(ModelRecords.record("scripted", home: home)?.contexts["1000"]?.compactions, 1)

        XCTAssertEqual(Compacted(at: 0, before: 26_000, after: 14_000).line, "Context compacted · 26k → 14k")
        XCTAssertEqual(Compacted(at: 0, before: nil, after: nil).line, "Context compacted")
        // The thread shows the line where it happened: in the steps and in the live turn.
        XCTAssertTrue(Steps.entries(session.turns[0], activities: Array(session.activities)).contains(.marker("Context compacted · 950 → 300")))
        var live = LiveTurn()
        live.apply(.compacted(Compacted(at: 0, before: 26_000, after: 13_000)))
        var counted = Compacted(at: 0, before: 26_000, after: 13_000); counted.id = live.items[0].activity!; counted.after = 14_000
        live.apply(.compacted(counted))
        XCTAssertEqual(live.items.map(\.text), ["Context compacted · 26k → 14k"], "the count changes the line in place")
        XCTAssertEqual(live.items.first?.kind, .marker)

        // The reading never shows more than the window.
        var over = Session(workspace: "/tmp")
        over.promptTokens = 37_000; over.contextWindow = 32_768
        XCTAssertEqual(LiveStrip.contextCount(over), "32k / 32k")
        XCTAssertEqual(LiveStrip.shownTokens(over), 32_768)
    }
}
