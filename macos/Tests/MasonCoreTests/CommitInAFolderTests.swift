import XCTest
@testable import MasonCore

/// "Also commit after each run" in a project that is a folder inside a repository (docs/design/review-fixes.md §3): the commit
/// holds only files of the project, and Mason names them from the project's folder.
final class CommitInAFolderTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private let ready = "The files are ready now"

    /// The project "apps/web shop" of the repository "site", which has files beside it too.
    private func project(_ named: String = "apps/web shop") throws -> RunProject {
        let project = try RunProject(git: false, named: "site/" + named); made.append(project)
        try project.git("init", "-q", "-b", "main", in: top(project))
        for (key, value) in [("user.name", "Check"), ("user.email", "check@localhost"), ("commit.gpgsign", "false")] { try project.git("config", key, value, in: top(project)) }
        for name in ["a.txt", "b.txt", "gone.txt", "sub/ü \"x\".txt"] { try project.write(name, name + "\n") }
        try outside(project, "top.txt", "top\n"); try outside(project, ".gitignore", "out/\n")
        try project.git("add", "-A", in: top(project)); try project.git("commit", "-q", "-m", "start", in: top(project))
        project.session.commitAfterRun = true
        return project
    }
    private func top(_ project: RunProject) -> URL { project.base.appendingPathComponent("site") }
    private func outside(_ project: RunProject, _ name: String, _ text: String) throws { try text.write(to: top(project).appendingPathComponent(name), atomically: true, encoding: .utf8) }
    private func inHead(_ project: RunProject) throws -> [String] { try project.git("show", "--name-only", "--no-renames", "-z", "--format=", "HEAD").split(separator: "\0").map(String.init).sorted() }
    private func open(_ project: RunProject) throws -> [String] { try project.git("status", "--porcelain", "-uall", in: top(project)).components(separatedBy: "\n").filter { !$0.isEmpty }.map { $0.trimmingCharacters(in: .whitespaces) } }

    func testItHoldsTheProjectsFiles() async throws {
        let project = try project()
        // Beside the project you have work of your own, staged and not.
        try outside(project, "top.txt", "mine\n"); try outside(project, "staged.txt", "mine\n"); try project.git("add", "staged.txt", in: top(project))
        await project.go("Change them", [shell("echo two > a.txt; rm gone.txt; echo more >> 'sub/ü \"x\".txt'; echo made > 'new one.txt'; echo by a command > ../../top2.txt")])
        XCTAssertEqual(project.session.detail, "Committed 4 files.")
        XCTAssertEqual(try project.commits(), [ready, "start"])
        XCTAssertEqual(try project.git("log", "-1", "--format=%b"), "- a.txt\n- gone.txt\n- new one.txt\n- sub/ü \"x\".txt")
        XCTAssertEqual(try inHead(project), ["a.txt", "gone.txt", "new one.txt", "sub/ü \"x\".txt"].map { "apps/web shop/" + $0 })
        XCTAssertEqual(try open(project), ["A  staged.txt", "M top.txt", "?? top2.txt"], "what is beside the project stays as it was")
        // The next one follows on it.
        await project.go("Again", [shell("echo three > a.txt")])
        XCTAssertEqual(project.session.detail, "Committed 1 file."); XCTAssertEqual(try inHead(project), ["apps/web shop/a.txt"])
        XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store)?.restored, ["a.txt"]); XCTAssertEqual(project.read("a.txt"), "two\n")
    }

    func testYourOwnChangesStayOut() async throws {
        let project = try project()
        try project.write("b.txt", "b\nmine\n"); try project.write("mine.txt", "mine\n")
        await project.go("Change them", [shell("for each in a b mine; do echo more >> $each.txt; done")])
        XCTAssertEqual(project.session.detail, "Committed 1 file. b.txt and mine.txt stay out: they had other uncommitted changes.")
        XCTAssertEqual(try inHead(project), ["apps/web shop/a.txt"]); XCTAssertEqual(try open(project), ["M \"apps/web shop/b.txt\"", "?? \"apps/web shop/mine.txt\""])
        // Saved after Mason's last step: Mason's version is committed and yours stays open.
        let later = try self.project()
        await later.go("Change them", [shell("echo more >> a.txt; echo more >> b.txt")], last: { try? later.write("a.txt", "mine\n") })
        XCTAssertEqual(later.session.detail, "Committed 2 files."); XCTAssertEqual(try later.git("show", "HEAD:./a.txt"), "a.txt\nmore")
        XCTAssertEqual(later.read("a.txt"), "mine\n"); XCTAssertEqual(try open(later), ["M \"apps/web shop/a.txt\""])
    }

    /// Git holds only a pointer to the picture, and the folder has the picture itself: nobody has changed it.
    func testAPictureOfGitLfs() async throws {
        let project = try project(), picture = String(repeating: "one picture ", count: 200), hash = sha256Hex(Data(picture.utf8))
        try outside(project, ".gitattributes", "*.png filter=lfs diff=lfs merge=lfs -text\n")
        try project.write("a b.png", "version https://git-lfs.github.com/spec/v1\noid sha256:\(hash)\nsize \(picture.utf8.count)\n")
        try project.git("add", "-A", in: top(project)); try project.git("commit", "-q", "-m", "picture", in: top(project))
        for kind in ["clean", "smudge"] { try project.git("config", "filter.lfs." + kind, "cat") }
        try project.write("a b.png", picture)
        await project.go("Draw it again", [call("write_file", ["path": "a.txt", "content": "two\n"]), shell("echo drawn > 'a b.png'")])
        XCTAssertEqual(project.session.detail, "Committed 2 files."); XCTAssertEqual(try inHead(project), ["apps/web shop/a b.png", "apps/web shop/a.txt"])
    }

    func testWhatTheModelCommittedIsNotCommittedAgain() async throws {
        let project = try project()
        await project.go("Change a and commit it", [shell("echo two > a.txt; git commit -q -m 'by the model' -- a.txt"), shell("echo two > b.txt")])
        XCTAssertEqual(try project.commits(), [ready, "by the model", "start"]); XCTAssertEqual(try inHead(project), ["apps/web shop/b.txt"])
        XCTAssertEqual(project.session.detail, "Committed 1 file.")
    }

    func testAMergeInTheRepositoryIsNotConcluded() async throws {
        let project = try project()
        try project.git("switch", "-q", "-c", "other"); try outside(project, "other.txt", "other\n"); try project.git("add", "-A", in: top(project)); try project.git("commit", "-q", "-m", "other")
        try project.git("switch", "-q", "main"); try outside(project, "main.txt", "main\n"); try project.git("add", "-A", in: top(project)); try project.git("commit", "-q", "-m", "main")
        await project.go("Start a merge", [shell("git merge -q --no-commit other; echo made > made.txt")])
        XCTAssertEqual(project.session.detail, "Not committed: a merge or rebase is not finished yet."); XCTAssertEqual(try project.commits(), ["main", "start"])
    }

    /// The top is a worktree or a submodule: its .git is a file.
    func testInALinkedWorktree() async throws {
        let project = try project(), copy = project.base.appendingPathComponent("copy")
        try project.git("worktree", "add", "-q", "-b", "copy", copy.path)
        project.session = try project.store.create(workspace: copy.appendingPathComponent("apps/web shop").path, permission: .workspaceEdits); project.session.commitAfterRun = true
        await project.go("Change it", [shell("echo two > a.txt")])
        XCTAssertEqual(project.session.detail, "Committed 1 file.")
        XCTAssertEqual(try project.git("log", "--format=%s", "copy").components(separatedBy: "\n"), [ready, "start"]); XCTAssertEqual(try project.commits(), ["start"])
    }

    func testAFolderThatGitIgnoresIsNoRepository() async throws {
        let project = try project("out/web")
        await project.go("Change it", [shell("echo two > a.txt")])
        XCTAssertEqual(project.session.detail, "Not committed: this project isn't a Git repository."); XCTAssertEqual(try project.commits(), ["start"])
        // Until you add one of its files all the same.
        try project.git("add", "-f", "b.txt"); try project.git("commit", "-q", "-m", "all the same")
        await project.go("Change it", [shell("echo two > b.txt")])
        XCTAssertEqual(project.session.detail, "Committed 1 file."); XCTAssertEqual(try inHead(project), ["out/web/b.txt"])
    }

    /// The run makes the folder a repository of its own: that one begins with nothing of anybody's.
    func testARepositoryTheRunMakesThere() async throws {
        let project = try project()
        try project.write("b.txt", "mine\n")
        let begin = "git init -q -b main; git config user.name Check; git config user.email check@localhost; git config commit.gpgsign false"
        await project.go("Make it a repository", [shell(begin), shell("echo two > a.txt; echo made > made.txt; echo more >> b.txt")])
        XCTAssertEqual(project.session.detail, "Committed 2 files. b.txt stays out: it had other uncommitted changes.")
        XCTAssertEqual(try project.commits(), [ready]); XCTAssertEqual(try inHead(project), ["a.txt", "made.txt"])
        XCTAssertEqual(try project.git("log", "--format=%s", in: top(project)), "start")
    }

    /// The commit you make for a pull request: Git and GitHub name its files from the repository's top.
    func testAPullRequestHoldsTheProjectsFiles() async throws {
        let project = try project(), workspace = try Workspace(path: project.root.path)
        try project.git("switch", "-q", "-c", "work"); try project.write("b.txt", "b.txt\ncommitted\n"); try outside(project, "top.txt", "top\nmore\n"); try project.git("commit", "-q", "-a", "-m", "work", in: top(project))
        try project.write("a.txt", "a.txt\nopen\n"); try project.write("new.txt", "new\n"); try FileManager.default.removeItem(at: project.at("gone.txt")); try outside(project, "beside.txt", "beside\n")
        let review = try await Delivery.review(workspace, base: "main"), names = ["a.txt", "b.txt", "gone.txt", "new.txt"].map { "apps/web shop/" + $0 }
        XCTAssertEqual(review.patches.map(\.path), names)
        let draft = try await Delivery.draft(workspace, base: "main", pinned: review.revision, title: "The shop", selected: Set(review.patches.map(\.hunk.id)), home: project.home)
        XCTAssertEqual(draft.paths, names); XCTAssertTrue(draft.body.hasSuffix("This is a selection of the checkout's changes."), draft.body)
        XCTAssertEqual(try project.git("diff-tree", "-r", "--name-status", "--no-renames", "main", draft.commit).components(separatedBy: "\n"), zip(["M", "M", "D", "A"], names).map { $0 + "\t" + $1 })
        XCTAssertEqual(try project.git("show", draft.commit + ":./b.txt"), "b.txt\ncommitted"); XCTAssertEqual(Delivery.current(workspace, home: project.home)?.id, draft.id)
    }

    /// One of your own for every repository runs, unless it lies in this one.
    func testAHooksFolderInTheRepository() async throws {
        for (folder, runs) in [("site/hooks", false), ("hooks", true)] {
            let project = try project(), hooks = project.base.appendingPathComponent(folder), config = project.base.appendingPathComponent("gitconfig")
            try FileManager.default.createDirectory(at: hooks, withIntermediateDirectories: true)
            try "#!/bin/sh\necho ran > '\(project.base.path)/ran'\n".write(to: hooks.appendingPathComponent("pre-commit"), atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: hooks.path + "/pre-commit")
            try "[core]\n\thooksPath = \(hooks.path)\n".write(to: config, atomically: true, encoding: .utf8)
            setenv("GIT_CONFIG_GLOBAL", config.path, 1); defer { unsetenv("GIT_CONFIG_GLOBAL") }
            await project.go("Change it", [shell("echo two > a.txt")])
            XCTAssertEqual(project.session.detail, "Committed 1 file.", folder)
            XCTAssertEqual(FileManager.default.fileExists(atPath: project.base.path + "/ran"), runs, folder)
        }
    }
}
