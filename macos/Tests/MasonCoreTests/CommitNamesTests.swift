import XCTest
@testable import MasonCore

/// Most Mac disks open a file under any mix of capitals and with an accent written either way, and a model may write a name
/// in another way than the file has it. The commit after a run has the file under Git's own name (docs/design/review-fixes.md §3).
final class CommitNamesTests: XCTestCase {
    func testAFileNamedInOtherCapitals() async throws {
        // The project is the repository, or a folder in it.
        for folder in ["", "apps/web/"] {
            let project = try RunProject(git: false, named: "site/" + folder), top = project.base.appendingPathComponent("site")
            defer { project.remove() }
            try project.write("Notes.md", "one\n"); try project.write("Open.md", "one\n")
            try XCTSkipUnless(FileManager.default.fileExists(atPath: project.at("NOTES.MD").path), "This disk tells capitals apart.")
            try project.git("init", "-q", "-b", "main", in: top)
            for (key, value) in [("user.name", "Check"), ("user.email", "check@localhost"), ("commit.gpgsign", "false")] { try project.git("config", key, value, in: top) }
            try project.git("add", "-A", in: top); try project.git("commit", "-q", "-m", "start", in: top)
            project.session.commitAfterRun = true
            await project.go("Change it", [call("read_file", ["path": "notes.md"]), call("edit_file", ["path": "notes.md", "old_text": "one", "new_text": "two"])])
            XCTAssertEqual(project.session.detail, "Committed 1 file."); XCTAssertEqual(try project.git("show", "--name-only", "--format=", "HEAD"), folder + "Notes.md")
            // Your own changes are still found.
            try project.write("Open.md", "mine\n")
            await project.go("Change both", [shell("echo more >> notes.md"), call("read_file", ["path": "open.md"]), call("edit_file", ["path": "open.md", "old_text": "mine", "new_text": "mine, more"])])
            XCTAssertEqual(project.session.detail, "Committed 1 file. Open.md stays out: it had other uncommitted changes.")
        }
    }

    /// "ü" is one letter, or a "u" with its dots after it. A Mac may give a name the second way that Git keeps the first way,
    /// and to Swift both are the same text.
    func testAnAccentWrittenEitherWay() async throws {
        let ways = ["gr\u{fc}n.txt", "gru\u{308}n.txt"]
        for name in ways {
            let project = try RunProject()
            defer { project.remove() }
            try project.write(name, "one\n"); try project.commit("start")
            project.session.commitAfterRun = true
            for (request, step) in [("By a command", shell("echo two > \(name)")), ("By an edit", call("edit_file", ["path": name, "old_text": "two", "new_text": "three"]))] {
                await project.go(request, [call("read_file", ["path": name]), step])
                XCTAssertEqual(project.session.detail, "Committed 1 file.", request)
                XCTAssertEqual(try project.git("show", "--name-only", "-z", "--format=", "HEAD"), name + "\0", request); XCTAssertEqual(try project.git("status", "--porcelain"), "", request)
            }
        }
        // The same on a disk that tells the two apart: Git is asked for the file by its own name.
        let project = try RunProject()
        defer { project.remove() }
        try project.write(ways[0], "one\n"); try project.commit("start")
        await project.go("Change it", [shell("echo two > \(ways[0])")])
        project.session.turns[0].changes[0].path = ways[1]
        let git = try await OwnGit(project.root), open = try await git.open().files, commit = RunCommit(try Workspace(path: project.root.path), home: project.home)
        let others = try await commit.others(project.session, 0, git, open: open)
        XCTAssertEqual(open.count, 1); XCTAssertEqual(others, [], "it holds only Mason's change")
    }
}
