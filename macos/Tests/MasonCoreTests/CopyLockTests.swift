import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §4: the copy of a background run is a worktree of the project in Mason's data folder, which a
/// command in the sandbox can't see. To its Git the copy is gone, so `git worktree prune` would delete what the project's .git
/// holds of it. A locked worktree is left alone.
final class CopyLockTests: XCTestCase {
    private var project: RunProject!, workspace: Workspace!
    private let reason = "In use by a background run of Mason"
    private var worktrees: String { realPath(project.root.path) + "/.git/worktrees" }

    override func setUpWithError() throws {
        project = try RunProject()
        try project.write("a.txt", "a\n"); try project.commit("start")
        workspace = try Workspace(path: project.root.path)
    }
    override func tearDown() { project.remove() }

    private func backgroundRun(_ prompt: String) async throws -> BackgroundTask {
        let task = try await BackgroundTasks.create(workspace: workspace, prompt: prompt, endpoint: ModelEndpoint(url: "http://127.0.0.1:1/", model: "none"), permission: .auto, isolation: .worktree, home: project.home)
        BackgroundTasks.write(TaskStatus(state: "Done", detail: "", pid: 0, started: Date()), BackgroundTasks.folder(task.id, project.home).appendingPathComponent("status.json"))
        return task
    }
    /// Git in the project while Mason's data can't be seen, as in the sandbox.
    private func unseen(_ work: () throws -> Void) throws {
        let away = project.base.appendingPathComponent("away")
        try FileManager.default.moveItem(at: project.home, to: away)
        defer { try? FileManager.default.moveItem(at: away, to: project.home) }
        try work()
    }
    private func locks() throws -> [String] {
        try project.git("worktree", "list", "--porcelain").components(separatedBy: "\n").filter { $0.hasPrefix("locked") }.map { String($0.dropFirst(7)) }
    }
    /// The files a command started in this folder can't write.
    private func refused(in folder: String, data: String? = nil) throws -> String {
        var policy = SandboxPolicy(workspace: realPath(folder), scratch: "/private/tmp/run")
        policy.data = data ?? realPath(project.home.path)
        let rules = SandboxProfile.profile(policy).components(separatedBy: "\n")
        return try XCTUnwrap(rules.last { $0.hasPrefix("(deny file-write* ") && $0.contains("/hooks") })
    }

    func testPruneLeavesACopyAlone() async throws {
        let task = try await backgroundRun("Fix the form"), copy = URL(fileURLWithPath: try XCTUnwrap(task.runIn))
        XCTAssertEqual(try locks(), [reason])
        try unseen {
            try project.git("worktree", "prune"); try project.git("gc", "-q"); try project.git("reflog", "expire", "--all")
            try project.git("branch", "-m", XCTUnwrap(task.branch), "mason/other"); try project.git("branch", "-m", "mason/other", XCTUnwrap(task.branch))
        }
        XCTAssertEqual(try project.git("log", "--format=%s", in: copy).components(separatedBy: "\n").last, "start")
        try await BackgroundTasks.discard(task, home: project.home)
        XCTAssertFalse(FileManager.default.fileExists(atPath: copy.path))
        XCTAssertEqual(try project.git("branch", "--list", "mason/*"), ""); XCTAssertEqual(try locks(), [])
    }

    func testACopySomebodyDeletedCanBeDiscarded() async throws {
        let task = try await backgroundRun("Fix the form")
        try FileManager.default.removeItem(atPath: XCTUnwrap(task.runIn))
        try await BackgroundTasks.discard(task, home: project.home)
        XCTAssertEqual(try project.git("branch", "--list", "mason/*"), ""); XCTAssertEqual(try locks(), [])
    }

    /// One of an earlier version gets its lock when a command starts in the sandbox.
    func testAnOlderCopyIsLockedThen() throws {
        try project.git("worktree", "add", "-q", "-b", "mason/one", project.home.path + "/one")
        try project.git("worktree", "add", "-q", "-b", "mason/gone", project.home.path + "/gone")
        try project.git("worktree", "add", "-q", "-b", "mine", project.base.path + "/mine")
        try project.git("worktree", "add", "-q", "-b", "mason/two", project.home.path + "/two")
        try project.git("worktree", "lock", "--reason", "Mine", project.home.path + "/two")
        try FileManager.default.removeItem(atPath: project.home.path + "/gone")
        _ = try refused(in: project.root.path)
        XCTAssertEqual(try locks().sorted(), [reason, "Mine"], "not your own beside the project, nor one that is gone")
        try unseen { try project.git("worktree", "prune") }
        for name in ["one", "two"] { XCTAssertEqual(try project.git("status", "--short", in: URL(fileURLWithPath: project.home.path + "/" + name)), "") }
    }

    func testACommandCannotUnlockIt() throws {
        for name in ["one", "two"] { try project.git("worktree", "add", "-q", "-b", "mason/" + name, project.home.path + "/" + name) }
        try project.git("worktree", "add", "-q", "-b", "mine", project.base.path + "/mine")
        // On a Mac /var is a link to /private/var, and Git keeps a path as it was given, or as one from its own folder.
        let linked = project.base.path + "/linked"
        try FileManager.default.createSymbolicLink(atPath: linked, withDestinationPath: project.home.path)
        try "\(linked)/one/.git\n".write(toFile: worktrees + "/one/gitdir", atomically: true, encoding: .utf8)
        try "../../../../home/two/.git\n".write(toFile: worktrees + "/two/gitdir", atomically: true, encoding: .utf8)
        for (folder, data) in [(project.root.path, nil), (project.root.path, linked), (project.home.path + "/one", nil)] as [(String, String?)] {
            let said = try refused(in: folder, data: data)
            for name in ["one", "two"] {
                XCTAssertTrue(said.contains("(subpath \"\(worktrees)/\(name)/locked\")"), said)
                XCTAssertFalse(said.contains("(subpath \"\(worktrees)/\(name)\")") || said.contains("/\(name)/HEAD") || said.contains("/\(name)/index"), "a run goes on writing the rest")
            }
            XCTAssertFalse(said.contains("/mine/locked"), said)
        }
    }
}
