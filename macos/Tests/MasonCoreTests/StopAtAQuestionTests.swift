import XCTest
@testable import MasonCore

/// Stop takes back the question that is open (docs/design/review-fixes.md §16). Nobody said no, so the model doesn't read one
/// when the request goes on.
final class StopAtAQuestionTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { for project in made { project.remove() }; made = [] }

    private typealias Prepare = (RunProject, Agent) throws -> Void
    private struct Kind { var name: String, asks: String, steps: [ModelReply], permission: Permission = .workspaceEdits, prepare: Prepare = { _, _ in } }

    /// One request, stopped at its first question the way the window and `mason` stop it.
    private func stopped(_ kind: Kind) async throws -> Session {
        let project = try RunProject(git: false, permission: kind.permission)
        made.append(project)
        try project.write("a.txt", "one\n")
        let line = QuestionLine(session: project.session.id)
        let agent = Agent(store: project.store, model: ScriptedModel(kind.steps + [ModelReply(text: "Done.")]), approve: line.approve, emit: { _ in })
        agent.choose = line.choose
        agent.userHome = project.home; agent.hooksNeedSandbox = false
        try kind.prepare(project, agent)
        let session = project.session
        let run = Task { () -> Session in var working = session; await agent.run(&working, request: "Do it."); return working }
        for _ in 0..<1000 where line.current == nil { try await Task.sleep(nanoseconds: 10_000_000) }
        switch line.current?.kind {
        case .approval(let request), .choice(let request): XCTAssertEqual(request.tool, kind.asks, kind.name)
        default: XCTFail(kind.name + ": nothing was asked")
        }
        run.cancel(); line.close()
        return await run.value
    }

    func testTheModelDoesNotReadItAsANo() async throws {
        let site: Prepare = { _, agent in agent.webTransport = FakeWeb(); agent.webResolve = { _ in [[93, 184, 216, 34]] } }
        let near: Prepare = { project, _ in try Mcp.save([McpServer(name: "notes", endpoint: "http://127.0.0.1:9/mcp", tools: ["find"])], home: project.home) }
        let far: Prepare = { project, _ in try Mcp.save([McpServer(name: "notes", endpoint: "https://mcp.example.invalid/mcp", tools: ["find"])], home: project.home) }
        let apps: Prepare = { project, agent in try ComputerUseSettings.update(home: project.home) { $0.enabled = true }; agent.computer = FakeComputer() }
        let find = call("mcp_call", ["server": "notes", "tool": "find", "arguments_json": "{}"])
        let patch = "*** Begin Patch\n*** Update File: a.txt\n@@\n-one\n+two\n*** End Patch"
        let helper = tool("delegate_task", #"{"task":"Make a file.","files":["b.txt"]}"#)
        let kinds = [
            Kind(name: "a command", asks: "run_command", steps: [shell("echo x > made.txt")]),
            Kind(name: "an edit", asks: "edit_file", steps: [call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "two"])], permission: .reviewEdits),
            Kind(name: "a new file", asks: "write_file", steps: [call("write_file", ["path": "made.txt", "content": "x\n"])], permission: .reviewEdits),
            Kind(name: "a patch", asks: "edit_file", steps: [call("apply_patch", ["input": patch])], permission: .reviewEdits),
            Kind(name: "a site", asks: "network", steps: [call("web_fetch", ["url": "https://docs.example.org/a"])], prepare: site),
            Kind(name: "a tool of an MCP server", asks: "mcp_call", steps: [find], prepare: near),
            Kind(name: "an MCP server on another computer", asks: "mcp_host", steps: [find], prepare: far),
            Kind(name: "a helper's command", asks: "run_command", steps: [helper, shell("echo x > made.txt")]),
            Kind(name: "an app", asks: "request_app_access", steps: [call("request_app_access", ["app": "Paint", "reason": "To draw."])], prepare: apps),
            Kind(name: "the clipboard", asks: "read_clipboard", steps: [actions([["action": "read_clipboard"]])], prepare: apps),
        ]
        for kind in kinds {
            let session = try await stopped(kind)
            XCTAssertEqual(session.state, "Stopped", kind.name); XCTAssertEqual(session.ending?.code, "stopped", kind.name)
            let step = try XCTUnwrap(session.activities.last, kind.name)
            XCTAssertEqual(step.state, .failed, kind.name)
            let inner = step.helper?.steps.map(\.state) ?? [.failed]
            XCTAssertEqual(inner, [.failed], kind.name)
            let read = session.messages.filter { $0.role == "tool" }.map(\.content).joined(separator: "\n")
            XCTAssertTrue(read.contains("Stopped"), kind.name + ": " + read)
            if kind.asks != "read_clipboard" { XCTAssertEqual(step.result, "Stopped by the user.", kind.name) }
            for no in ["declined", "did not allow", "said no"] { XCTAssertFalse((read + step.result).contains(no), kind.name + ": " + read) }
            XCTAssertNil(made.last?.read("made.txt"), kind.name); XCTAssertEqual(made.last?.read("a.txt"), "one\n", kind.name)
        }
    }

    /// Mason asks before it runs the project's own check below Auto. Stop there ends the request, not only the question.
    func testAtTheQuestionAboutTheProjectsCheck() async throws {
        let write = call("write_file", ["path": "b.txt", "content": "bee\n"])
        let session = try await stopped(Kind(name: "the project's check", asks: "run_workflow", steps: [write], prepare: { project, _ in
            try project.write("mason.workflows.json", #"{"version":1,"workflows":{"gate":{"executable":"sh","arguments":["-c","true"],"beforeVerify":true}}}"#)
            _ = try Policies.command("hooks on", workspace: Workspace(path: project.root.path), home: project.home)
            Trust.trust(project.root.path, home: project.home)
        }))
        XCTAssertEqual(session.state, "Stopped"); XCTAssertEqual(session.ending?.code, "stopped")
        XCTAssertEqual(session.turns[0].answer, "Done."); XCTAssertEqual(session.verification, "Project verification not run")
    }

    /// A workflow the project runs after an edit, ended by Stop: it isn't one that could not run.
    func testWhileAWorkflowOfTheProjectIsAtWork() async throws {
        let project = try RunProject(git: false, permission: .auto)
        made.append(project)
        try project.write("mason.workflows.json", #"{"version":1,"workflows":{"slow":{"executable":"sh","arguments":["-c","touch begun; sleep 30"],"events":["afterEdit"]}}}"#)
        _ = try Policies.command("hooks on", workspace: Workspace(path: project.root.path), home: project.home)
        Trust.trust(project.root.path, home: project.home)
        let steps = [call("write_file", ["path": "b.txt", "content": "bee\n"]), ModelReply(text: "Done.")]
        let agent = Agent(store: project.store, model: ScriptedModel(steps), approve: { _ in true }, emit: { _ in })
        agent.userHome = project.home; agent.hooksNeedSandbox = false
        let session = project.session
        let run = Task { () -> Session in var working = session; await agent.run(&working, request: "Do it."); return working }
        for _ in 0..<1000 where project.read("begun") == nil { try await Task.sleep(nanoseconds: 10_000_000) }
        run.cancel()
        let ended = await run.value
        XCTAssertEqual(ended.state, "Stopped"); XCTAssertEqual(project.read("b.txt"), "bee\n")
        let read = ended.messages.map(\.content).joined(separator: "\n")
        XCTAssertFalse(read.contains("could not run"), read)
    }

    func testInAChat() async throws {
        let project = try RunProject(git: false)
        made.append(project)
        let chats = try ChatStore(home: project.home), chat = try chats.create(), asked = Box2(false), web = FakeWeb()
        let running = Box2<Task<Void, Error>?>(nil)
        let tools = ChatTools(home: project.home, approve: { _ in
            asked.value = true
            while running.value == nil { await Task.yield() }
            running.value?.cancel()
            return .no
        })
        tools.webTransport = web; tools.webResolve = { _ in [[93, 184, 216, 34]] }
        let model = ScriptedModel([call("web_fetch", ["url": "https://docs.example.org/a"]), ModelReply(text: "Done.")])
        running.value = Task { var working = chat; try await Chat.send(&working, text: "What does it say?", model: model, store: chats, tools: tools) { _ in } }
        _ = await running.value?.result
        XCTAssertTrue(asked.value)
        let kept = try XCTUnwrap(chats.conversations.first)
        XCTAssertEqual(kept.messages.last?.role, "tool"); XCTAssertEqual(kept.messages.last?.content, "Error: Stopped by the user.")
        XCTAssertEqual(kept.steps?.map(\.state), [.failed])
    }
}
