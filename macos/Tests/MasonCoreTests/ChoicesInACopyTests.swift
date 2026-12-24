import XCTest
@testable import MasonCore

/// A background run works in a copy of the project. What the user switched off or wrote down for the project holds there
/// too, and an experiment begins with it.
final class ChoicesInACopyTests: XCTestCase {
    /// A project with a tool, a skill and a workflow that are off, and two notes, one about a file.
    private func project() throws -> (RunProject, Workspace) {
        let desk = try RunProject()
        try desk.write("a.txt", "one\n")
        try desk.write(".mason/skills/release/SKILL.md", "---\nname: release\ndescription: Makes a release.\n---\nTag it.\n")
        try desk.commit("start")
        let workspace = try Workspace(path: desk.root.path)
        try Policies.update(home: desk.home, workspace: workspace) {
            $0.disabledTools = ["run_command", "web_fetch"]; $0.disabledSkills = ["release"]; $0.workflows = ["check"]
        }
        try ProjectNotes.add("We use pnpm, not npm.", workspace: workspace, home: desk.home)
        try ProjectNotes.add("The site starts here.", about: "a.txt", workspace: workspace, home: desk.home)
        return (desk, workspace)
    }
    /// A session in a copy, as a background run has it.
    private func copy(of desk: RunProject) async throws -> Session {
        let place = desk.home.appendingPathComponent("worktrees")
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        let path = try await Experiments.createWorktree(Workspace(path: desk.root.path), destination: place.appendingPathComponent("copy").path, branch: "mason/copy")
        var session = try desk.store.create(workspace: path, permission: .workspaceEdits)
        session.project = desk.root.path
        return session
    }
    private func policies(_ desk: RunProject) -> Int { ((try? FileManager.default.contentsOfDirectory(atPath: desk.home.appendingPathComponent("project-policies").path)) ?? []).count }

    func testWhatIsOffForTheProjectIsOffInItsBackgroundRuns() async throws {
        let (desk, _) = try project()
        defer { desk.remove() }
        desk.session = try await copy(of: desk)
        let model = await desk.go("Try it", [
            call("run_command", ["command": "echo hello"]),
            call("read_skill", ["name": "release"]),
            tool("delegate_task", #"{"task":"Look at a.txt","files":["a.txt"]}"#),
            ModelReply(text: "The helper looked."),
        ])
        let steps = desk.session.activities
        XCTAssertEqual(steps.map(\.tool).prefix(3), ["run_command", "read_skill", "delegate_task"])
        XCTAssertTrue(steps[0].state != .completed && steps[0].result.contains("does not allow run_command"), steps[0].result)
        XCTAssertTrue(steps[1].state != .completed && steps[1].result.contains("The skill release is switched off for this project."), steps[1].result)
        XCTAssertGreaterThanOrEqual(model.seenTools.count, 5)
        for (index, offered) in model.seenTools.enumerated() {
            XCTAssertFalse(offered.contains("run_command") || offered.contains("web_fetch"), "request \(index), the helper's too: \(offered)")
        }
        XCTAssertTrue(model.seen[0].contains { $0.content.contains("We use pnpm, not npm.") && $0.content.contains("The site starts here.") }, "the notes go along")
    }

    /// A choice made while such a run's session is open is the project's own.
    func testAChoiceMadeInTheCopyIsTheProjects() async throws {
        let (desk, workspace) = try project()
        defer { desk.remove() }
        let session = try await copy(of: desk), here = try Workspace(session)
        XCTAssertEqual(here.project, workspace.root.path); XCTAssertEqual(here.root.path, session.workspace)
        XCTAssertEqual(ToolCatalogue.disabled(here, home: desk.home), ["run_command", "web_fetch"])
        XCTAssertEqual(Skills.all(here, home: desk.home).map(\.enabled), [false])
        _ = try ToolCatalogue.set("run_command", on: true, workspace: here, home: desk.home)
        _ = try Skills.set("release", on: true, workspace: here, home: desk.home)
        _ = try Policies.command("hooks on", workspace: here, home: desk.home)
        try ProjectNotes.add("Answer briefly.", workspace: here, home: desk.home)
        let saved = try XCTUnwrap(Policies.load(home: desk.home, workspace: workspace.root.path))
        XCTAssertEqual(saved.disabledTools, ["web_fetch"]); XCTAssertNil(saved.disabledSkills); XCTAssertTrue(saved.hooks)
        XCTAssertEqual(policies(desk), 1, "the copy has none of its own")
        XCTAssertEqual(ProjectNotes.load(home: desk.home, workspace: workspace.root.path).count, 3)
        // Whether a note about a file still holds is decided by the file of the copy.
        try "two\n".write(toFile: session.workspace + "/a.txt", atomically: true, encoding: .utf8)
        XCTAssertFalse(ProjectNotes.context(home: desk.home, workspace: here)?.contains("The site starts here.") ?? true)
        XCTAssertTrue(ProjectNotes.context(home: desk.home, workspace: workspace)?.contains("The site starts here.") ?? false)
    }

    func testABackgroundRunDoesNotBeginWhileThePolicyCannotBeRead() async throws {
        let (desk, workspace) = try project()
        defer { desk.remove() }
        desk.session = try await copy(of: desk)
        try "{\"name\":\"for pro".write(to: Policies.file(desk.home, workspace.root.path), atomically: true, encoding: .utf8)
        let model = await desk.go("Try it", [])
        XCTAssertEqual(model.seen.count, 0)
        XCTAssertEqual(desk.session.state, "Failed")
        XCTAssertTrue(desk.session.detail.hasPrefix("This project's policy could not be read."), desk.session.detail)
    }

    func testAnExperimentBeginsWithTheProjectsChoices() async throws {
        let (desk, workspace) = try project()
        defer { desk.remove() }
        let project = workspace.root.path
        var rules = ApprovalRules(home: desk.home, workspace: project)
        try rules.add(tool: "run_command", prefix: "git push", deny: true)
        try rules.add(tool: "edits", prefix: "secrets/", deny: true)
        var sandbox = ProjectSandbox()
        sandbox.unreadable = [project + "/private", "/opt/keys"]; sandbox.writable = ["/opt/shared", project + "/out"]; sandbox.environment = ["DEPLOY_TOKEN"]; sandbox.localServers = true
        try SandboxSettings.save(sandbox, home: desk.home, workspace: project)
        try NetworkSettings.setProject("off", home: desk.home, workspace: project)

        let made = try await Experiments.fork(workspace, name: "try", home: desk.home), copy = try Workspace(path: made.path)
        let saved = try XCTUnwrap(Policies.load(home: desk.home, workspace: made.path))
        XCTAssertEqual(saved.disabledTools, ["run_command", "web_fetch"]); XCTAssertEqual(saved.disabledSkills, ["release"]); XCTAssertEqual(saved.workflows, ["check"])
        XCTAssertEqual(ProjectNotes.sentNotes(home: desk.home, workspace: copy).map(\.text).sorted(), ["The site starts here.", "We use pnpm, not npm."])
        XCTAssertEqual(ApprovalRules(home: desk.home, workspace: made.path).rules, rules.rules)
        XCTAssertEqual(NetworkSettings.project(home: desk.home, workspace: made.path), "off")
        // What is hidden in the project is hidden at both places, and the project's own folder is not one the copy may write.
        sandbox.unreadable.append(made.path + "/private"); sandbox.writable[1] = made.path + "/out"
        XCTAssertEqual(SandboxSettings.project(home: desk.home, workspace: made.path), sandbox)
        // From here on each has its own.
        _ = try ToolCatalogue.set("run_command", on: true, workspace: copy, home: desk.home)
        _ = try ToolCatalogue.set("web_search", on: false, workspace: workspace, home: desk.home)
        XCTAssertEqual(ToolCatalogue.disabled(copy, home: desk.home), ["web_fetch"])
        XCTAssertEqual(ToolCatalogue.disabled(workspace, home: desk.home), ["run_command", "web_fetch", "web_search"])
        var own = ApprovalRules(home: desk.home, workspace: made.path)
        try own.remove(at: 0)
        XCTAssertEqual(ApprovalRules(home: desk.home, workspace: project).rules.count, 2)
        try NetworkSettings.setProject(nil, home: desk.home, workspace: made.path)
        XCTAssertEqual(NetworkSettings.project(home: desk.home, workspace: project), "off")
    }

    /// In one made while something can't be read, everything would be on and allowed. So none is made, and the file is named.
    func testNoExperimentIsMadeWhileAFileCannotBeRead() async throws {
        let (desk, workspace) = try project()
        defer { desk.remove() }
        let project = workspace.root.path
        let files: [(String, URL)] = [
            ("This project's policy", Policies.file(desk.home, project)), ("The saved notes", ProjectNotes.file(home: desk.home, workspace: project)),
            ("This project's saved rules", ApprovalRules(home: desk.home, workspace: project).file), ("The sandbox settings", SandboxSettings.file(desk.home)),
            ("The internet settings of your projects", NetworkSettings.projectFile(desk.home)),
            // What an earlier experiment of this name left behind.
            ("This project's saved rules", ApprovalRules(home: desk.home, workspace: project + "-try").file),
        ]
        for (what, file) in files {
            let whole = try? Data(contentsOf: file)
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try "{\"name\":\"for pro".write(to: file, atomically: true, encoding: .utf8)
            do { _ = try await Experiments.fork(workspace, name: "try", home: desk.home); XCTFail("it was made: " + what) }
            catch { XCTAssertEqual("\(error)", what + " could not be read, so nothing was changed. Repair or remove this file first: " + file.path) }
            XCTAssertFalse(FileManager.default.fileExists(atPath: project + "-try"), what)
            XCTAssertEqual(try desk.git("branch", "--list", "mason/*"), "", what)
            XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "{\"name\":\"for pro", what)
            if let whole { try whole.write(to: file) } else { try FileManager.default.removeItem(at: file) }
        }
        XCTAssertTrue(Experiments.load(home: desk.home).isEmpty)
        let made = try await Experiments.fork(workspace, name: "try", home: desk.home)
        XCTAssertEqual(made.path, project + "-try")
        // Nothing is written for what was never chosen.
        XCTAssertFalse(FileManager.default.fileExists(atPath: SandboxSettings.file(desk.home).path) || FileManager.default.fileExists(atPath: NetworkSettings.projectFile(desk.home).path))
    }
}
