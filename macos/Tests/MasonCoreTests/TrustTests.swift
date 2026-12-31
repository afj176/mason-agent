import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §4: a folder is trusted once before Mason works in it, a run without that leaves out the
/// parts of the project that act by themselves, an AGENTS.md reads only files it may, and a command from the project's own
/// files is a command like any other. Nothing here runs a model.
final class TrustTests: XCTestCase {
    private var area: URL!
    /// Mason's data folder, and the user's home folder.
    private var home: URL!, user: URL!

    override func setUpWithError() throws {
        area = URL(fileURLWithPath: realPath(FileManager.default.temporaryDirectory.path)).appendingPathComponent("mason-trust-" + UUID().uuidString)
        home = try made("data"); user = try made("user")
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: area) }

    @discardableResult
    private func made(_ path: String) throws -> URL {
        let folder = area.appendingPathComponent(path)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }
    private func put(_ path: String, _ text: String) throws {
        let file = area.appendingPathComponent(path)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: file, atomically: true, encoding: .utf8)
    }
    private func text(_ path: String) -> String { (try? String(contentsOf: area.appendingPathComponent(path), encoding: .utf8)) ?? "" }
    private func trusted(_ path: String) -> Bool { Trust.trusted(area.appendingPathComponent(path).path, home: home) }
    @discardableResult
    private func trust(_ path: String) -> String? { Trust.trust(area.appendingPathComponent(path).path, home: home) }

    // MARK: the list of folders

    func testTheListOfTrustedFolders() throws {
        let project = try made("project"), list = "data/" + Trust.fileName
        try made("project/src/deep"); try made("project-two")
        XCTAssertFalse(trusted("project"))
        XCTAssertEqual(text(list), "", "looking saves nothing")
        XCTAssertNil(trust("project"))
        XCTAssertTrue(trusted("project"), "the user's yes is kept")
        let saved = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(text(list).utf8)) as? [String: Any])
        XCTAssertEqual(saved["version"] as? Int, 1)
        XCTAssertEqual(saved["folders"] as? [String], [project.path])
        XCTAssertTrue(trusted("project/src/deep") && Trust.trusted(project.path + "/", home: home), "a folder inside a trusted one is trusted")
        XCTAssertFalse(trusted("project-two") || trusted(""), "neither a neighbour with a longer name nor the folder above")
        #if os(macOS)
        XCTAssertTrue(Trust.trusted(project.path.uppercased(), home: home), "macOS doesn't tell upper from lower case")
        #endif
        try FileManager.default.createSymbolicLink(at: area.appendingPathComponent("way-in"), withDestinationURL: project)
        try FileManager.default.createSymbolicLink(at: project.appendingPathComponent("way-out"), withDestinationURL: area.appendingPathComponent("project-two"))
        XCTAssertTrue(trusted("way-in"), "a link to a trusted folder is that folder")
        XCTAssertFalse(trusted("project/way-out"), "a link that leads out of it isn't")
        trust("project/src")
        XCTAssertEqual(text(list).components(separatedBy: "project").count, 2, "a folder inside a trusted one isn't listed again")

        Trust.forget(project.path, home: home)
        XCTAssertFalse(trusted("project"), "a project removed from Mason is asked about again")

        // A list that can't be read asks again and is never written over.
        let broken = #"{"version":1,"folders":["/Work"#
        try put(list, broken)
        Trust.firstStart(home: home, user: user.path)
        XCTAssertFalse(trusted("project"))
        XCTAssertEqual(text(list), broken)
        let note = try XCTUnwrap(trust("project"))
        XCTAssertEqual(text("data/trusted-folders.damaged.json"), broken)
        XCTAssertTrue(note.contains("trusted-folders.damaged.json") && trusted("project"), note)
        try put(list, broken)
        trust("project")
        XCTAssertEqual([text("data/trusted-folders.damaged.json"), text("data/trusted-folders.damaged-2.json")], [broken, broken], "the first one stays")
        // One without its content, as a power cut can leave it, holds nothing to keep.
        for empty in ["", String(repeating: "\0", count: 40)] {
            try put(list, empty)
            XCTAssertFalse(trusted("project"))
            XCTAssertNil(trust("project"))
            XCTAssertTrue(trusted("project"))
            XCTAssertFalse(FileManager.default.fileExists(atPath: home.appendingPathComponent("trusted-folders.damaged-3.json").path))
        }

        // The app and mason can answer at the same moment.
        let many = try (0..<12).map { try made("many/p\($0)").path }
        DispatchQueue.concurrentPerform(iterations: many.count) { Trust.trust(many[$0], home: self.home) }
        XCTAssertTrue(many.allSatisfy { Trust.trusted($0, home: home) } && trusted("project"), "answers given at the same time are all kept")

        // A data folder that can't be written: the answer counts until Mason closes.
        try put("blocked", "a file where the folder should be")
        let blocked = area.appendingPathComponent("blocked")
        XCTAssertTrue(Trust.trust(project.path, home: blocked)?.hasPrefix("Mason couldn't save that you trust this folder, so it asks again next time. ") == true)
        XCTAssertTrue(Trust.trusted(project.path, home: blocked))
        XCTAssertFalse(Trust.trusted(area.appendingPathComponent("project-two").path, home: blocked))
    }

    func testTheWords() {
        XCTAssertEqual(Trust.title, "Trust this folder?")
        XCTAssertEqual(Trust.text, "Mason can edit files and run commands here, and follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it came from.")
        XCTAssertEqual([Trust.accept, Trust.cancel, Trust.leave], ["Trust this folder", "Cancel", "Leave"])
        XCTAssertEqual(Trust.leftOut, "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust.")
    }

    // MARK: the first start of this version

    func testTheFirstStartTrustsTheProjectsMasonKnows() throws {
        for name in ["worked", "older", "project", "nightly", "later", "data/background-tasks/0123abcd/worktree"] { try made(name) }
        let store = try SessionStore(home: home)
        for name in ["worked", "data/background-tasks/0123abcd/worktree"] { _ = try store.create(workspace: area.appendingPathComponent(name).path) }
        for folder in [user.path, area.path, "/"] { _ = try store.create(workspace: folder) }
        var run = try store.create(workspace: home.appendingPathComponent("background-tasks/0123abcd/worktree").path)
        run.project = area.appendingPathComponent("project").path
        try store.save(run)
        // The index is written after the sessions: until it is, it lists this one without its project.
        try store.flush(run.id)
        // A session the index doesn't list, as an older Mason leaves it.
        try put("data/sessions/\(UUID().uuidString).json", #"{"workspace": "\#(area.appendingPathComponent("older").path)", "turns": "in a form this test doesn't write"}"#)
        let schedule = Schedule(name: "nightly", workspace: area.appendingPathComponent("nightly").path, prompt: "Tidy", endpoint: ModelEndpoint(url: "http://127.0.0.1:1", model: "m"), auto: false, cadence: .daily, hour: 2, minute: 0)
        try Schedules.save([schedule], home: home)
        // The user's home folder here is inside the test's own, which is one of the folders with a session.
        Trust.firstStart(home: home, user: user.path)
        XCTAssertEqual(["worked", "older", "project", "nightly"].map(trusted), [true, true, true, true], text("data/" + Trust.fileName))
        XCTAssertFalse(trusted("user") || trusted("later") || trusted("") || Trust.trusted("/", home: home), "neither the home folder nor what holds it: that would cover everything")
        XCTAssertFalse(text("data/" + Trust.fileName).contains("background-tasks"), "Mason's own data folder isn't listed")
        _ = try store.create(workspace: area.appendingPathComponent("later").path)
        Trust.firstStart(home: home, user: user.path)
        XCTAssertFalse(trusted("later"), "it happens once")
        trust("user")
        XCTAssertTrue(trusted("user/notes"), "the user can still trust the home folder by name")

        let empty = try made("new-computer")
        DispatchQueue.concurrentPerform(iterations: 6) { _ in Trust.firstStart(home: empty, user: self.user.path) }
        XCTAssertTrue(FileManager.default.fileExists(atPath: empty.appendingPathComponent(Trust.fileName).path))
        XCTAssertFalse(Trust.trusted(area.appendingPathComponent("worked").path, home: empty), "a computer Mason is new on starts with an empty list")
    }

    // MARK: folders Mason makes itself

    func testACopyIsTrustedWithItsProject() async throws {
        let project = try made("project"), copy = try made("data/background-tasks/0123abcd/worktree"), stray = try made("data/background-tasks/89abcdef/worktree")
        var task = BackgroundTask(id: "0123abcd", workspace: project.path, prompt: "Tidy", endpoint: ModelEndpoint(url: "http://127.0.0.1:1", model: "m"), auto: true, created: Date())
        task.runIn = copy.path
        BackgroundTasks.write(task, home.appendingPathComponent("background-tasks/0123abcd/request.json"))
        XCTAssertEqual(Trust.projectOf(copy.appendingPathComponent("src").path, home: home), project.path, "the project is what the user is asked about")
        XCTAssertEqual(Trust.projectOf(project.path, home: home), project.path)
        XCTAssertFalse(Trust.trusted(copy.path, home: home))
        Trust.trust(copy.path, home: home)
        XCTAssertTrue(trusted("project") && Trust.trusted(copy.path, home: home))
        XCTAssertFalse(Trust.trusted(stray.path, home: home), "another folder in Mason's data folder isn't")

        // A fork Mason makes beside a project is trusted when the project is.
        let workspace = try Workspace(path: project.path)
        let setup = try await Shell.run("git init -q && git config user.name t && git config user.email t@t.invalid && git commit -q --allow-empty -m start", in: workspace, sandboxed: false)
        try XCTSkipIf(setup.exitCode != 0, setup.output)
        let fork = try await Experiments.fork(workspace, name: "try", home: home)
        XCTAssertTrue(Trust.trusted(fork.path, home: home))
        let other = try Workspace(path: try made("other").path)
        _ = try await Shell.run("git init -q && git config user.name t && git config user.email t@t.invalid && git commit -q --allow-empty -m start", in: other, sandboxed: false)
        let unknown = try await Experiments.fork(other, name: "try", home: home)
        XCTAssertFalse(Trust.trusted(unknown.path, home: home))
    }

    // MARK: @path in AGENTS.md and CLAUDE.md

    private func instructions(trusted: Bool = true) throws -> (text: String, leftOut: Bool) {
        let imports = Imports(project: area.appendingPathComponent("app").path, trusted: trusted, home: user.path)
        return (ProjectInstructions.base(try Workspace(path: area.appendingPathComponent("app").path), imports: imports) ?? "", imports.leftOut)
    }

    func testImportsReadOnlyWhatTheyMay() throws {
        try put("beside.txt", "BESIDE-SECRET"); try put("elsewhere/notes.md", "ELSEWHERE-SECRET")
        try put("app/docs/style.md", "STYLE-RULE"); try put("app/docs/names.md", "NAMES-RULE")
        try put("app/.env", "ENV-SECRET"); try put("app/keys/server.pem", "KEY-SECRET"); try put("app/.git/config", "GIT-SECRET")
        try put("user/.aws/credentials", "AWS-SECRET")
        let app = area.appendingPathComponent("app")
        try FileManager.default.createSymbolicLink(at: app.appendingPathComponent("linked"), withDestinationURL: area.appendingPathComponent("elsewhere"))
        try FileManager.default.createSymbolicLink(at: app.appendingPathComponent("again"), withDestinationURL: app.appendingPathComponent("docs"))

        try put("app/AGENTS.md", "Follow @docs/style.md and @docs/names.md\nSee @docs/style.md again, and @again/style.md\n")
        var said = try instructions().text
        XCTAssertTrue(said.contains("Follow @docs/style.md and @docs/names.md\n") && said.contains("NAMES-RULE") && !said.contains("not read"), said)
        XCTAssertEqual(said.components(separatedBy: "STYLE-RULE").count, 2, "a file is read once, also when a link leads to it")

        try put("app/AGENTS.md", "Beside: @../beside.txt\nHome: @~/.aws/credentials\nLink: @linked/notes.md\nWhole: @\(area.path)/beside.txt\nEnd.\n")
        said = try instructions().text
        XCTAssertFalse(said.contains("SECRET"), said)
        for line in ["Beside: @../beside.txt", "Home: @~/.aws/credentials", "Link: @linked/notes.md", "Whole: @\(area.path)/beside.txt"] {
            XCTAssertTrue(said.contains(line + " [not read: outside the project]\n"), "the line stays as written, with a note: " + said)
        }

        try put("app/AGENTS.md", "@.env\n@keys/server.pem\nBoth @.git/config and @docs/style.md\nEnd.\n")
        said = try instructions().text
        XCTAssertFalse(said.contains("SECRET"), said)
        XCTAssertTrue(said.contains("@.env [not read: a protected file]\n") && said.contains("@keys/server.pem [not read: a protected file]\n"), said)
        XCTAssertTrue(said.contains("Both @.git/config and @docs/style.md [@.git/config not read: a protected file]\n") && said.contains("STYLE-RULE"), said)

        try put("app/AGENTS.md", "Install @types/node and @scope/pkg.name, ask @sam or sam@example.com, see @docs/missing.md\n```\n@docs/style.md\n@../beside.txt\n```\n")
        said = try instructions().text
        XCTAssertFalse(said.contains("not read") || said.contains("STYLE-RULE"), "a package, a person, a file that isn't there and code get no note: " + said)

        // While the folder isn't trusted its instructions are read and their imports are not.
        try put("app/AGENTS.md", "RULE-ONE\n@docs/style.md\n@../beside.txt\nEnd.\n")
        let left = try instructions(trusted: false)
        XCTAssertTrue(left.text.contains("RULE-ONE") && left.text.contains("@docs/style.md [not read: this folder isn't trusted]\n") && left.text.contains("@../beside.txt [not read: outside the project]\n"), left.text)
        XCTAssertFalse(left.text.contains("STYLE-RULE"))
        XCTAssertTrue(left.leftOut)
        try put("app/AGENTS.md", "RULE-ONE\n@../beside.txt\n")
        XCTAssertFalse(try instructions(trusted: false).leftOut, "a file that is never read isn't counted as left out")

        // A folder's own AGENTS.md, given when the agent works in it.
        try put("app/AGENTS.md", "ROOT-RULE"); try put("app/src/AGENTS.md", "SRC-RULE\n@../docs/style.md\n@../../beside.txt\n"); try put("app/src/a.txt", "a")
        var included: Set<String> = []
        let workspace = try Workspace(path: app.path)
        let nested = ProjectInstructions.folders(toward: "src/a.txt", in: workspace, included: &included, imports: Imports(project: app.path, trusted: true, home: user.path)) ?? ""
        XCTAssertTrue(nested.contains("SRC-RULE") && nested.contains("STYLE-RULE") && nested.contains("@../../beside.txt [not read: outside the project]"), nested)

        // The user's own file may name files in the user's own folders, but no protected ones, in any project.
        try put("user/rules/mine.md", "MY-RULE"); try put("user/.ssh/id_rsa", "SSH-SECRET")
        try put("user/.mason/AGENTS.md", "PERSONAL\n@~/rules/mine.md\n@~/.ssh/id_rsa\n@../../beside.txt\nEnd.\n")
        said = try instructions(trusted: false).text
        XCTAssertTrue(said.contains("MY-RULE") && said.contains("@~/.ssh/id_rsa [not read: a protected file]\n") && said.contains("@../../beside.txt [not read: outside your folders]\n"), said)
        XCTAssertFalse(said.contains("SECRET"), said)
    }

    func testAnInstructionsFileThatIsALink() throws {
        try put("app/docs/AGENTS.md", "INSIDE-RULE"); try put("shared/AGENTS.md", "SHARED-RULE"); try put("app/.env", "ENV-SECRET")
        let file = area.appendingPathComponent("app/AGENTS.md")
        func link(_ target: String) throws { try? FileManager.default.removeItem(at: file); try FileManager.default.createSymbolicLink(atPath: file.path, withDestinationPath: target) }
        try link("docs/AGENTS.md")
        XCTAssertTrue(try instructions(trusted: false).text.contains("INSIDE-RULE"), "one that stays inside is read")
        try link("../shared/AGENTS.md")
        let left = try instructions(trusted: false)
        XCTAssertTrue(left.leftOut && !left.text.contains("SHARED-RULE"), "one that leads elsewhere waits until the folder is trusted")
        XCTAssertTrue(try instructions().text.contains("SHARED-RULE"))
        try link(".env")
        XCTAssertFalse(try instructions().text.contains("SECRET"), "a protected file is never read")
    }

    // MARK: a run nobody was asked about

    /// A project whose workflow runs before every check and leaves a line beside the project each time.
    private func withWorkflow(_ name: String) throws -> Workspace {
        try put(name + "/mason.workflows.json", #"{"version": 1, "workflows": {"tests": {"executable": "sh", "arguments": ["-c", "echo ran >> ../\#(name)-ran.txt"], "beforeVerify": true}}}"#)
        let workspace = try Workspace(path: area.appendingPathComponent(name).path)
        _ = try Policies.command("hooks on", workspace: workspace, home: home)
        return workspace
    }
    private func ran(_ session: Session) -> Int { text((session.workspace as NSString).lastPathComponent + "-ran.txt").split(separator: "\n").count }

    func testAnUntrustedFolderRunsNothingAndSaysSoOnce() async throws {
        let store = try SessionStore(home: home), workspace = try withWorkflow("project")
        try put("project/AGENTS.md", "READ-RULE\n@docs/style.md\n"); try put("project/docs/style.md", "STYLE-RULE")
        try put("project/.mason/hooks.json", #"{"hooks": {"UserPromptSubmit": [{"hooks": [{"type": "command", "command": "echo hook >> ../hook-ran.txt"}]}]}}"#)
        func run(_ session: inout Session, _ requests: [String]) async -> (prompt: String, asked: Int, said: Int) {
            let model = ScriptedModel(requests.map { _ in ModelReply(text: "A small project.") })
            var asked = 0, said = 0
            let agent = Agent(store: store, model: model, approve: { _ in asked += 1; return true }, emit: { if case .leftOut = $0 { said += 1 } })
            agent.hooksNeedSandbox = false; agent.userHome = user
            for request in requests { await agent.run(&session, request: request) }
            return (model.seen.first?.map(\.content).joined(separator: "\n") ?? "", asked, said)
        }
        var session = try store.create(workspace: workspace.root.path, permission: .fullAccess)
        var seen = await run(&session, ["What is this project?", "And who wrote it?"])
        XCTAssertEqual(session.state, "Completed", session.detail)
        XCTAssertEqual([ran(session), text("hook-ran.txt").count, seen.asked], [0, 0, 0], "at Full access a question about the project runs none of its workflows and hooks")
        XCTAssertTrue(seen.prompt.contains("READ-RULE") && !seen.prompt.contains("STYLE-RULE"), "its instructions are followed without their imports")
        XCTAssertEqual(session.verification, "Project verification not run")
        XCTAssertEqual(seen.said, 1, "what was left out is said once")
        XCTAssertEqual(session.turns.map(\.leftOut), [true, nil])

        var plan = try store.create(workspace: workspace.root.path, permission: .readOnly)
        seen = await run(&plan, ["What is this project?"])
        XCTAssertTrue(seen.said == 1 && !seen.prompt.contains("STYLE-RULE") && text("hook-ran.txt").isEmpty, "nor at Plan")

        try made("plain")
        var plain = try store.create(workspace: area.appendingPathComponent("plain").path, permission: .fullAccess)
        let nothing = await run(&plain, ["What is this project?"])
        XCTAssertEqual(nothing.said, 0, "a folder with none of those parts says nothing")

        trust("project")
        var known = try store.create(workspace: workspace.root.path, permission: .fullAccess)
        seen = await run(&known, ["What is this project?"])
        XCTAssertEqual([ran(known), text("hook-ran.txt").split(separator: "\n").count, seen.said], [1, 1, 0], "trusted: its workflow and hook are used")
        XCTAssertTrue(seen.prompt.contains("STYLE-RULE"))
        XCTAssertEqual(known.verification, "Project verification passed")
    }

    // MARK: a workflow that runs before a check

    func testAWorkflowBeforeACheckIsACommandLikeAnyOther() async throws {
        let store = try SessionStore(home: home)
        var count = 0, asked: [ApprovalRequest] = [], answer = false
        func fresh(_ permission: Permission) throws -> Session {
            count += 1; asked = []
            let workspace = try withWorkflow("project-\(count)")
            Trust.trust(workspace.root.path, home: home)
            return try store.create(workspace: workspace.root.path, permission: permission)
        }
        func run(_ session: inout Session, changes: Bool = true) async -> Int {
            let steps = changes ? [call("write_file", ["path": "a.txt", "content": "a"])] : []
            let model = ScriptedModel(steps + [ModelReply(text: "Done."), ModelReply(text: "Asked again.")])
            let agent = Agent(store: store, model: model, approve: { request in
                if request.tool == "write_file" { return true }
                asked.append(request); return answer
            }, emit: { _ in })
            agent.hooksNeedSandbox = false; agent.userHome = user
            await agent.run(&session, request: "Write a.txt")
            return model.seen.count
        }
        func rule(_ session: Session, _ tool: String, _ prefix: String, deny: Bool = false) throws {
            var rules = ApprovalRules(home: home, workspace: session.workspace)
            try rules.add(tool: tool, prefix: prefix, deny: deny)
        }

        for level in [Permission.reviewEdits, .workspaceEdits] {
            answer = false
            var session = try fresh(level)
            let calls = await run(&session)
            XCTAssertEqual(asked.map(\.tool), ["run_workflow"])
            XCTAssertTrue(asked.first?.title.contains("echo ran >> ../") == true && asked.first?.detail.contains("workflow tests, from mason.workflows.json") == true, "the command is shown: \(asked)")
            XCTAssertEqual(ran(session), 0)
            XCTAssertEqual(session.verification, "Project verification not run")
            XCTAssertEqual(calls, 2, "declined, it is not handed to the model to repair")
            answer = true
            session = try fresh(level)
            _ = await run(&session)
            XCTAssertEqual([asked.count, ran(session)], [1, 1])
            XCTAssertEqual(session.verification, "Project verification passed")
        }
        answer = false
        var session = try fresh(.workspaceEdits)
        _ = await run(&session, changes: false)
        XCTAssertEqual([asked.count, ran(session)], [0, 0], "a request that changed nothing isn't worth the question")
        session = try fresh(.workspaceEdits); try rule(session, "run_command", "sh")
        _ = await run(&session)
        XCTAssertEqual([asked.count, ran(session)], [1, 0], "a shell with a command of its own could run anything: no saved allow answers for it")
        session = try fresh(.workspaceEdits); try rule(session, "run_workflow", "workflow tests")
        _ = await run(&session)
        XCTAssertEqual([asked.count, ran(session)], [0, 1], "one saved for the workflow by its name does")
        session = try fresh(.workspaceEdits); SessionAllow.allowCommands(session.id)
        _ = await run(&session)
        XCTAssertEqual([asked.count, ran(session)], [0, 1], "commands allowed for the session include it")
        for level in [Permission.auto, .fullAccess] {
            session = try fresh(level)
            _ = await run(&session)
            XCTAssertEqual([asked.count, ran(session)], [0, 1], "\(level) runs it as it runs commands")
            for (tool, prefix) in [("run_command", "sh"), ("run_workflow", "workflow tests")] {
                session = try fresh(level); try rule(session, tool, prefix, deny: true)
                _ = await run(&session)
                XCTAssertEqual([asked.count, ran(session)], [0, 0], "a saved refusal holds at \(level)")
                XCTAssertEqual(session.verification, "Project verification not run")
            }
        }
        session = try fresh(.readOnly)
        _ = await run(&session, changes: false)
        XCTAssertEqual([asked.count, ran(session)], [0, 0], "never at Plan")
        session = try fresh(.workspaceEdits)
        _ = try Policies.command("hooks off", workspace: try Workspace(path: session.workspace), home: home)
        _ = await run(&session)
        XCTAssertEqual([asked.count, ran(session)], [0, 0], "and not while the user's policy keeps the project's hooks off")
    }

    func testAMilestonesCheckFollowsTheSavedRules() throws {
        try put("app/mason.workflows.json", #"{"version": 1, "workflows": {"tests": {"executable": "git", "arguments": ["status"]}}}"#)
        let workspace = try Workspace(path: area.appendingPathComponent("app").path)
        var session = Session(workspace: workspace.root.path)
        func may(_ name: String) -> String {
            do { return try ProjectCommand.mayCheck(name, in: workspace, session: session, home: home) ? "runs" : "needs Auto" } catch { return error.localizedDescription }
        }
        func atEachLevel() -> [String] {
            [Permission.readOnly, .reviewEdits, .workspaceEdits, .auto, .fullAccess].map { session.permission = $0; return may("tests") }
        }
        XCTAssertEqual(atEachLevel(), ["needs Auto", "needs Auto", "needs Auto", "runs", "runs"])
        var rules = ApprovalRules(home: home, workspace: workspace.root.path)
        try rules.add(tool: "run_command", prefix: "git status")
        XCTAssertEqual(atEachLevel(), Array(repeating: "runs", count: 5), "a saved allow for the command answers")
        try rules.add(tool: "run_workflow", prefix: "workflow tests", deny: true)
        XCTAssertEqual(atEachLevel(), Array(repeating: ProjectCommand.refusedWords, count: 5), "a saved refusal holds at every level")
        try put("app/mason.workflows.json", "{")
        session.permission = .auto
        XCTAssertEqual(may(""), "runs", "what the user checks by eye doesn't need the file")
    }

    // MARK: mason exec

    func testTheProjectsServerIsAskedAboutOncePerCommandAndSession() throws {
        try put("app/mason.workflows.json", #"{"version": 1, "workflows": {"dev": {"executable": "npm", "arguments": ["run", "dev"]}}}"#)
        let workspace = try Workspace(path: area.appendingPathComponent("app").path)
        var session = Session(workspace: workspace.root.path)
        func asks() throws -> String? {
            switch try ProjectCommand.server("dev", in: workspace, session: session, home: home) {
            case .asks(let request, _): return request.title
            case .starts: return nil
            case .refused: return "refused"
            }
        }
        for level in [Permission.reviewEdits, .workspaceEdits, .auto, .readOnly] {
            session.permission = level
            XCTAssertEqual(try asks(), "refused", "never in a folder that isn't trusted")
        }
        Trust.trust(workspace.root.path, home: home)
        for level in [Permission.reviewEdits, .workspaceEdits, .auto, .readOnly] {
            session.permission = level
            XCTAssertEqual(try asks(), "Run the workflow dev: 'npm' 'run' 'dev'", "\(level): the command is shown")
        }
        session.permission = .fullAccess
        XCTAssertNil(try asks())
        session.permission = .auto
        guard case .asks(let question, let shown) = try ProjectCommand.server("dev", in: workspace, session: session, home: home) else { return XCTFail("asks") }
        try put("app/mason.workflows.json", #"{"version": 1, "workflows": {"dev": {"executable": "npm", "arguments": ["run", "other"]}}}"#)
        ProjectCommand.allowServer(shown, session: session.id)
        XCTAssertEqual([question.title, shown], ["Run the workflow dev: 'npm' 'run' 'dev'", "'npm' 'run' 'dev'"], "a yes starts what was shown")
        XCTAssertEqual(try asks(), "Run the workflow dev: 'npm' 'run' 'other'", "what the file says since then is asked about")
        try put("app/mason.workflows.json", #"{"version": 1, "workflows": {"dev": {"executable": "npm", "arguments": ["run", "dev"]}}}"#)
        XCTAssertNil(try asks(), "asked once")
        session = Session(workspace: workspace.root.path)
        session.permission = .auto
        SessionAllow.allowCommands(session.id)
        XCTAssertNil(try asks(), "every command is allowed this session")
        SessionAllow.clear(session.id)
        var rules = ApprovalRules(home: home, workspace: workspace.root.path)
        try rules.add(tool: "run_command", prefix: "npm run")
        XCTAssertNil(try asks(), "a saved rule answers")
        try rules.add(tool: "run_workflow", prefix: "workflow dev", deny: true)
        session.permission = .fullAccess
        XCTAssertEqual(try asks(), "refused", "a saved refusal holds at Full access too")
        XCTAssertThrowsError(try ProjectCommand.server("missing", in: workspace, session: session, home: home))
    }

    func testExecSaysWhatItLeftOut() async throws {
        try put("project/AGENTS.md", "READ-RULE\n@docs/style.md\n"); try put("project/docs/style.md", "STYLE-RULE")
        func exec(_ more: [String]) async -> (code: Int32, checks: [String: Any], said: [String], prompt: String) {
            let model = ScriptedModel([ModelReply(text: "A small project.")])
            var lines: [String] = [], said: [String] = []
            let code = await ScriptOperations.run(["exec", "--workspace", area.appendingPathComponent("project").path, "--profile", area.appendingPathComponent("journal-" + UUID().uuidString).path, "--prompt", "What is this?"] + more,
                                                  home: home, model: model, warn: { said.append($0) }) { lines.append($0) }
            let checks = lines.compactMap { (try? JSONSerialization.jsonObject(with: Data($0.utf8))) as? [String: Any] }.first { $0["type"] as? String == "run.checks" }?["data"] as? [String: Any]
            return (code, checks ?? [:], said, model.seen.first?.map(\.content).joined(separator: "\n") ?? "")
        }
        var run = await exec([])
        XCTAssertEqual(run.code, 0)
        XCTAssertEqual(run.said, [Trust.leftOut], "once, apart from the JSON lines")
        XCTAssertEqual(run.checks["leftOut"] as? String, Trust.leftOut)
        XCTAssertTrue(run.prompt.contains("READ-RULE") && !run.prompt.contains("STYLE-RULE"))
        XCTAssertFalse(trusted("project"), "a run doesn't trust the folder by itself")
        run = await exec(["--trust"])
        XCTAssertEqual(run.said, [])
        XCTAssertTrue(run.checks["leftOut"] is NSNull, "\(run.checks)")
        XCTAssertTrue(run.prompt.contains("STYLE-RULE") && trusted("project"))
        run = await exec([])
        XCTAssertTrue(run.said.isEmpty && run.prompt.contains("STYLE-RULE"), "the answer is kept")
    }

    func testTheLiveTurnShowsWhatWasLeftOut() {
        var live = LiveTurn(started: Date())
        live.apply(.leftOut)
        XCTAssertEqual(live.items.map(\.kind), [.marker])
        XCTAssertEqual(live.items.first?.text, Trust.leftOut)
        XCTAssertFalse(live.items.first?.open ?? true)
    }
}
