import XCTest
@testable import MasonCore

/// What the user chose for a project's commands (docs/design/sandbox.md) holds for everything a background run starts in the
/// sandbox, in its copy of the project. A small script stands in for the sandbox: it notes what each command was given and
/// runs it. The rules themselves are read as the sandbox reads them, the last one that names a path decides.
final class SandboxInACopyTests: XCTestCase {
    private var desk: RunProject!
    private var tool = "", session: Session!

    private var base: URL { desk.root.deletingLastPathComponent() }
    /// Mason's data folder with the user's choices. The session is kept in another one, as `mason exec` does.
    private var settings: URL { base.appendingPathComponent("settings") }
    private var starts: URL { base.appendingPathComponent("starts") }

    override func setUp() async throws {
        desk = try RunProject()
        tool = SandboxProfile.tool
        for folder in [settings, starts, base.appendingPathComponent("shared")] { try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
        _ = try program("sandbox", "printf '%s\\n' \"$2\" > '\(starts.path)/'$$.profile; echo \"${SHOP_TOKEN-none} $8\" > '\(starts.path)/'$$.command\nshift 2; exec \"$@\"")
        // A language server that is there and never answers.
        setenv("MASON_LANGUAGE_SERVERS", #"{"odd": ["\#(try program("odd-server", "exit 0"))"]}"#, 1)
        setenv("SHOP_TOKEN", "passed", 1)

        try desk.write("a.txt", "one\n"); try desk.write("a.odd", "one\n"); try desk.write("secrets/key.txt", "SECRET\n")
        try desk.write("mason.workflows.json", #"{"version": 1, "workflows": {"look": {"executable": "echo", "arguments": ["the", "workflow"], "events": ["afterEdit"]}}}"#)
        try desk.commit("start")
        var choices = ProjectSandbox()
        choices.unreadable = [desk.at("secrets").path]; choices.writable = [base.path + "/shared"]; choices.environment = ["SHOP_TOKEN"]
        try SandboxSettings.save(choices, home: settings, workspace: desk.root.path)
        try Policies.update(home: settings, workspace: Workspace(path: desk.root.path)) { $0.hooks = true; $0.workflows = ["look"] }

        let place = settings.appendingPathComponent("worktrees")
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        let copy = try await Experiments.createWorktree(Workspace(path: desk.root.path), destination: place.appendingPathComponent("copy").path, branch: "mason/copy")
        for folder in [desk.root.path, copy] { XCTAssertNil(Trust.trust(folder, home: settings)) }
        session = try desk.store.create(workspace: copy, permission: .auto)
        session.project = desk.root.path
    }
    override func tearDown() async throws {
        SandboxProfile.tool = tool
        unsetenv("MASON_LANGUAGE_SERVERS"); unsetenv("SHOP_TOKEN")
        await LanguageSessions.stopKept()
        desk.remove()
    }

    private func program(_ name: String, _ lines: String) throws -> String {
        let path = base.path + "/" + name
        try ("#!/bin/sh\n" + lines + "\n").write(toFile: path, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: path)
        return path
    }

    /// Whether these rules let a path be read or written.
    private func allows(_ profile: String, _ operation: String, _ path: String) -> Bool {
        var allowed = false
        for rule in profile.components(separatedBy: "\n") where rule.hasPrefix("(allow \(operation)") || rule.hasPrefix("(deny \(operation)") {
            let named = rule.components(separatedBy: "(subpath \"").dropFirst().map { String($0.prefix { $0 != "\"" }) }
            let everything = rule == "(allow \(operation))"
            if everything || named.contains(where: { SandboxPaths.within(path, $0) }) { allowed = rule.hasPrefix("(allow") }
        }
        return allowed
    }
    /// What the sandbox was given for every command with these words in it.
    private func started(_ words: String) throws -> [(rules: String, token: String)] {
        let names = try FileManager.default.contentsOfDirectory(atPath: starts.path).filter { $0.hasSuffix(".command") }
        var found: [(rules: String, token: String)] = []
        for name in names {
            let said = try String(contentsOf: starts.appendingPathComponent(name), encoding: .utf8)
            guard said.contains(words) else { continue }
            let rules = try String(contentsOf: starts.appendingPathComponent(name.replacingOccurrences(of: ".command", with: ".profile")), encoding: .utf8)
            found.append((rules, String(said.prefix { $0 != " " })))
        }
        return found
    }
    private func profile(_ words: String) throws -> (rules: String, token: String) {
        guard let first = try started(words).first else { throw MasonError("Nothing with \"\(words)\" was started in the sandbox.") }
        return first
    }

    func testEverythingABackgroundRunStartsFollowsTheProjectsChoices() async throws {
        SandboxProfile.tool = base.path + "/sandbox"
        let model = ScriptedModel([
            call("run_shell", ["command": "echo the shell"]), call("run_command", ["command": "echo the command"]),
            call("start_job", ["command": "echo the job"]), call("start_terminal", ["command": "echo the terminal"]),
            call("write_file", ["path": "a.odd", "content": "two\n"]), call("run_shell", ["command": "/bin/sleep 1"]),
            ModelReply(text: "All of it is done."),
        ])
        let agent = Agent(store: desk.store, model: model, approve: { _ in true }, emit: { _ in })
        agent.trustHome = settings
        await agent.run(&session, request: "Start them")
        XCTAssertEqual(session.state, "Completed", session.detail)
        let copy = realPath(session.workspace), workspace = try Workspace(session)
        let look = Milestone(title: "Look", files: ["a.txt"], workflow: "look")
        _ = try await Milestones.check(workspace, item: look, plan: [look], runWorkflow: (true, true), observation: "", home: settings)
        let project = realPath(desk.root.path)
        XCTAssertEqual(try started("workflow").count, 2, "after the edit, and for the milestone")
        for words in ["the shell", "the command", "the job", "the terminal", "workflow", "odd-server"] {
            let all = try started(words)
            XCTAssertFalse(all.isEmpty, "\(words) wasn't started in the sandbox")
            for (rules, token) in all {
                XCTAssertEqual(token, "passed", words)
                for path in [copy + "/secrets", copy + "/secrets/key.txt", project + "/secrets/key.txt", realPath(settings.path) + "/trusted-folders.json"] {
                    XCTAssertFalse(allows(rules, "file-read*", path), "\(words) reads \(path)")
                    XCTAssertFalse(allows(rules, "file-write*", path), "\(words) writes \(path)")
                }
                XCTAssertTrue(allows(rules, "file-read*", copy + "/a.txt") && allows(rules, "file-write*", copy + "/a.txt"), words)
                XCTAssertTrue(allows(rules, "file-write*", realPath(base.path) + "/shared/new.txt"), words)
            }
        }
        // The folder of `mason exec` with its session. The milestone's check belongs to no such run.
        for words in ["the shell", "the job", "the terminal", "odd-server"] {
            XCTAssertFalse(allows(try profile(words).rules, "file-read*", realPath(desk.home.path) + "/sessions/x.json"), words)
        }
    }

    /// A folder can lie in another one several times over; the innermost decides.
    func testTheInnermostFolderDecides() {
        var policy = SandboxPolicy(workspace: "/data/copies/site", scratch: "/tmp/run")
        policy.home = "/Users/me"; policy.data = "/data"
        policy.unreadable = ["/data/copies/site/secrets", "/work", "/work/site/private"]
        policy.writable = ["/data/copies/site/secrets/out", "/work/site"]
        let rules = SandboxProfile.profile(policy)
        for (path, open) in [("/data", false), ("/data/copies/other", false), ("/data/copies/site/a.txt", true), ("/data/copies/site/secrets", false), ("/data/copies/site/secrets/key", false),
                             ("/data/copies/site/secrets/out/log", true), ("/work/other", false), ("/work/site/a.txt", true), ("/work/site/private/key", false), ("/Users/me/.ssh/id", false)] {
            XCTAssertEqual(allows(rules, "file-read*", path), open, "read \(path)")
            XCTAssertEqual(allows(rules, "file-write*", path), open, "write \(path)")
        }
        XCTAssertTrue(allows(rules, "file-read*", "/opt/tools/bin")); XCTAssertFalse(allows(rules, "file-write*", "/opt/tools/bin"))
        // Nothing of this is there for a project without hidden folders of its own.
        policy.unreadable = []; policy.writable = []
        XCTAssertEqual(SandboxProfile.profile(policy).components(separatedBy: "\n").filter { $0.contains("secrets") }, [])
    }

    /// The same with macOS's own sandbox.
    func testACommandInACopyCannotReadWhatIsHiddenInTheProject() async throws {
        try XCTSkipUnless(Shell.sandboxAvailable, "needs the macOS sandbox")
        let command = "cat a.txt; cat secrets/key.txt; cat '\(desk.root.path)/secrets/key.txt'; echo x > secrets/new.txt; echo x > new.txt; true"
        let result = try await Shell.run(command, in: Workspace(session), sandboxed: true, timeout: 60, home: settings)
        XCTAssertTrue(result.output.contains("one"), result.output)
        XCTAssertFalse(result.output.contains("SECRET"), result.output)
        XCTAssertTrue(FileManager.default.fileExists(atPath: session.workspace + "/new.txt"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: session.workspace + "/secrets/new.txt"))
    }
}
