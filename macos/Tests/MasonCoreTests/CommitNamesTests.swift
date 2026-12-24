import XCTest
@testable import MasonCore

/// Most Mac disks open a file under any mix of capitals, and a model may write a name in others than the file has. The commit
/// after a run has the file under Git's own name (docs/design/review-fixes.md §3).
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
}
