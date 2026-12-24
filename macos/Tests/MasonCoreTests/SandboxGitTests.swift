import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §4: a command in the sandbox can't write the files that tell Git where to look or what to
/// run. The sandbox itself exists only on a Mac; what it is told is checked here, with real repositories.
final class SandboxGitTests: XCTestCase {
    private var area = ""

    override func setUpWithError() throws {
        area = realPath(FileManager.default.temporaryDirectory.path) + "/mason-git-" + UUID().uuidString
        try FileManager.default.createDirectory(atPath: area, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(atPath: area) }

    private func put(_ path: String, _ text: String) throws {
        let file = URL(fileURLWithPath: area + "/" + path)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: file, atomically: true, encoding: .utf8)
    }
    private func git(_ folder: String, _ arguments: String...) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/env")
        process.arguments = ["git", "-C", area + "/" + folder, "-c", "user.name=t", "-c", "user.email=t@t", "-c", "protocol.file.allow=always"] + arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        process.waitUntilExit()
        XCTAssertEqual(process.terminationStatus, 0, "git " + arguments.joined(separator: " "))
    }
    /// A repository with one commit.
    private func repository(_ path: String) throws {
        try put(path + "/a.txt", "a\n")
        try git(path, "init", "-q")
        try git(path, "add", "-A")
        try git(path, "commit", "-q", "-m", "first")
    }
    /// What is protected, inside the test's folder.
    private func files(_ project: String) -> Set<String> {
        Set(SandboxGit(project: area + "/" + project).files.map { $0.hasPrefix(area + "/") ? String($0.dropFirst(area.count + 1)) : $0 })
    }
    private func folders(_ project: String) -> Set<String> { Set(SandboxGit(project: area + "/" + project).folders.map { String($0.dropFirst(area.count + 1)) }) }
    private func four(_ folder: String) -> [String] { SandboxGit.names.map { folder + "/" + $0 } }

    func testTheProjectsOwnRepository() throws {
        try repository("app")
        XCTAssertEqual(files("app"), Set(four("app/.git")), "a missing one too, so it can't be made")
        XCTAssertEqual(SandboxGit(project: area + "/app").folders, [area + "/app/.git"])
        try put("plain/a.txt", "a")
        XCTAssertEqual(files("plain"), ["plain/.git"], "without a repository none can be started")
    }

    func testAWorktreeAndItsMainRepository() throws {
        try repository("app")
        try git("app", "worktree", "add", "-q", area + "/copy")
        try git("app", "worktree", "add", "-q", area + "/other")
        let expected = Set(["copy/.git"] + four("app/.git/worktrees/copy") + four("app/.git") + ["commondir", "config.worktree"].map { "app/.git/worktrees/other/" + $0 })
        XCTAssertEqual(files("copy"), expected, ".git is a file here, and the rest is in the main repository")
        XCTAssertEqual(files("app"), expected.subtracting(["copy/.git", "app/.git/worktrees/copy/config", "app/.git/worktrees/copy/hooks"]), "and from the main repository's side")
        XCTAssertEqual(folders("app"), ["app/.git", "app/.git/worktrees", "app/.git/worktrees/copy", "app/.git/worktrees/other"], "none of them can be moved away, changed and put back")
    }

    func testRepositoriesInsideTheProject() throws {
        try repository("library")
        try repository("app")
        try git("app", "submodule", "--quiet", "add", area + "/library", "libs/library")
        try repository("app/tools/own")
        try repository("app/build/download")
        try put("app/.gitignore", "build/\n")
        XCTAssertEqual(files("app"), Set(four("app/.git") + ["app/libs/library/.git"] + four("app/.git/modules/libs/library") + four("app/tools/own/.git")),
                       "a submodule and another repository; what the project ignores comes and goes")
        XCTAssertEqual(folders("app"), ["app/.git", "app/.git/modules", "app/.git/modules/libs", "app/.git/modules/libs/library", "app/tools/own/.git"])
    }

    func testAGitFolderThatIsALinkOrNonsense() throws {
        try repository("real")
        try put("linked/a.txt", "a")
        try FileManager.default.createSymbolicLink(atPath: area + "/linked/.git", withDestinationPath: area + "/real/.git")
        XCTAssertEqual(files("linked"), Set(four("linked/.git") + four("real/.git")))
        try put("odd/.git", "not what Git writes")
        XCTAssertEqual(files("odd"), ["odd/.git"])
        // A pipe would be waited for: it is left alone.
        XCTAssertEqual(mkfifo(area + "/waits", 0o600), 0)
        try put("piped/.git", "gitdir: " + area + "/piped/data\n")
        try FileManager.default.createDirectory(atPath: area + "/piped/data", withIntermediateDirectories: true)
        try FileManager.default.createSymbolicLink(atPath: area + "/piped/data/commondir", withDestinationPath: area + "/waits")
        XCTAssertEqual(files("piped"), Set(["piped/.git"] + four("piped/data")))
        XCTAssertEqual(folders("piped"), ["piped/data"], "Git data under another name is one folder")
    }

    func testManyRepositoriesInsideTheProject() throws {
        for index in 1...130 { try put("many/a\(String(format: "%03d", index))/.git/HEAD", "ref: refs/heads/main\n") }
        let found = SandboxGit(project: area + "/many")
        XCTAssertEqual(found.folders.count, SandboxGit.mostRepositories, "the nearest ones: every command waits for this list")
        XCTAssertEqual(found.files.count, 1 + SandboxGit.mostRepositories * SandboxGit.names.count)
    }

    func testTheSandboxIsTold() throws {
        try repository("My (first) app")
        try repository("My (first) app/inner")
        let place = area + "/My (first) app"
        let rules = SandboxProfile.profile(workspace: place, scratch: "/private/tmp/run").components(separatedBy: "\n")
        let written = try XCTUnwrap(rules.first { $0.hasPrefix("(deny file-write* ") && $0.contains(".git/hooks") })
        for name in SandboxGit.names { XCTAssertTrue(written.contains("(subpath \"\(place)/.git/\(name)\")") && written.contains("(subpath \"\(place)/inner/.git/\(name)\")"), name) }
        XCTAssertGreaterThan(rules.firstIndex(of: written) ?? -1, rules.firstIndex { $0.hasPrefix("(allow file-write* (subpath \"\(place)\")") } ?? Int.max, "after the project is allowed")
        // Most Mac disks take capitals for small letters: one that isn't there can't be made as .git/CommonDir.
        let plain = place.replacingOccurrences(of: "(", with: "\\(").replacingOccurrences(of: ")", with: "\\)")
        XCTAssertTrue(written.contains("(regex #\"^\(plain)/\\.git/[cC][oO][mM][mM][oO][nN][dD][iI][rR](/|$)\")"), written)
        XCTAssertFalse(written.contains("/\\.git/[cC][oO][nN][fF][iI][gG](/|$)"), "the one that is there keeps its name")
        XCTAssertTrue(rules.contains { $0.hasPrefix("(deny file-write-unlink (literal \"\(place)/.git\") (literal \"\(place)/inner/.git\")") })
        let links = try XCTUnwrap(rules.first { $0.hasPrefix("(deny file-link (subpath") })
        XCTAssertTrue(links.contains("(subpath \"\(place)/.git/commondir\")"), "nor through a hard link")
        XCTAssertEqual(SandboxProfile.inAnyCase("/Users/zoë/app/.git"), "^/Users/zo[^/]+/app/\\.[gG][iI][tT](/|$)", "an expression can't spell the ë")
    }

    func testARefusedGitFileIsSaidAsThat() {
        func says(_ path: String) -> SandboxBlock? {
            SandboxBlock.from([SandboxDenial(process: "git", operation: "file-write-create", target: path)], workspace: "/Users/me/copy", data: "/Users/me/data", output: "Operation not permitted")
        }
        XCTAssertEqual(says("/Users/me/app/.git/config"), .sandbox(line: "git may not change /Users/me/app/.git/config: commands may not change this part of the project"),
                       "a folder to allow would not help")
        for path in ["/w/.git", "/w/.git/hooks/pre-commit", "/w/.git/worktrees/a/commondir", "/w/.git/modules/x/config.worktree"] { XCTAssertTrue(SandboxGit.covers(path), path) }
        for path in ["/w/.git/index.lock", "/w/.git/refs/heads/main", "/w/config", "/w/hooks/a", "/w/.gitignore"] { XCTAssertFalse(SandboxGit.covers(path), path) }
    }
}
