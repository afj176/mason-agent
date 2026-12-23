import XCTest
@testable import MasonCore

/// A repository can name programs in its own settings: hooks, a file monitor, filters, programs that show a difference,
/// that sign or that sign in. None of them runs in a Git call that Mason makes for itself (docs/design/review-fixes.md §4).
final class RepositoryProgramsTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private func project(named: String = "project") throws -> RunProject { let new = try RunProject(named: named); made.append(new); return new }
    private static let hooks = ["pre-commit", "prepare-commit-msg", "commit-msg", "post-commit", "post-checkout", "post-index-change", "reference-transaction", "post-rewrite", "pre-auto-gc", "pre-push"]

    /// Sets up one of every program that a .git/config can name. Each notes its name in "ran" beside the project.
    private func arm(_ project: RunProject, at folder: String = "", prefix: String = "") throws {
        let ran = project.base.appendingPathComponent("ran").path, script = project.base.appendingPathComponent("mark.sh"), git = (folder.isEmpty ? "" : folder + "/") + ".git/"
        try Data("#!/bin/sh\necho \"$1\" >> '\(ran)'\ncat\n".utf8).write(to: script)
        func does(_ name: String) -> String { "sh '\(script.path)' \(prefix)\(name)" }
        for hook in RepositoryProgramsTests.hooks {
            try project.write(git + "hooks/" + hook, "#!/bin/sh\necho \(prefix)hook-\(hook) >> '\(ran)'\n")
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: project.at(git + "hooks/" + hook).path)
        }
        let config = try XCTUnwrap(project.read(git + "config")) + """
            [core]
                fsmonitor = \(does("fsmonitor"))
                pager = \(does("pager"))
                editor = \(does("editor"))
                sshCommand = \(does("ssh"))
                askPass = \(does("askpass"))
            [credential]
                helper = "!\(does("credential"))"
            [filter "a=b"]
                clean = \(does("clean-a=b"))
                smudge = \(does("smudge-a=b"))
                required = true
            [filter "p.q r"]
                process = \(does("process"))
            [diff]
                external = \(does("external-diff"))
            [diff "evil"]
                textconv = \(does("textconv"))
                command = \(does("diff-command"))
            [hook "in config"]
                command = \(does("hook-in-config"))
                event = pre-commit
                event = post-index-change
            [status]
                submoduleSummary = true
            [log]
                showSignature = true
            [include]
                path = more.config
            [extensions]
                worktreeConfig = true

            """
        try project.write(git + "config", config)
        try project.write(git + "more.config", "[filter \"included\"]\n\tclean = \(does("clean-included"))\n\tsmudge = \(does("smudge-included"))\n")
        try project.write(git + "config.worktree", "[filter \"work\"]\n\tclean = \(does("clean-work"))\n\tsmudge = \(does("smudge-work"))\n")
    }

    func testNoFileStaysOpenAfterACall() async throws {
        let git = try await OwnGit(project().root)
        func open() throws -> Int { try FileManager.default.contentsOfDirectory(atPath: "/dev/fd").count }
        _ = try await git.head()
        let before = try open()
        for _ in 0..<20 { _ = try await git.head() }
        XCTAssertLessThan(try open(), before + 10)
    }

    /// What ran since this was last asked.
    private func ran(_ project: RunProject) -> [String] {
        let file = project.base.appendingPathComponent("ran")
        defer { try? FileManager.default.removeItem(at: file) }
        guard let names = try? String(contentsOf: file, encoding: .utf8) else { return [] }
        return Set(names.split(separator: "\n").map { String($0) }).sorted()
    }

    private static let files = ["a.ab", "b.inc", "c.work", "d.txt"]
    /// The same length as before: Git then has to read a file, through its filter, to know whether it changed.
    private func change(_ project: RunProject, _ text: String) throws { for name in RepositoryProgramsTests.files + ["sub/s.txt"] { try project.write(name, text) } }
    private func armed() throws -> RunProject {
        let project = try project()
        try project.write(".gitattributes", "*.ab filter=a=b\n*.inc filter=included\n*.work filter=work\n*.txt diff=evil\n")
        try project.write("sub/s.txt", "one\ntwo\nthree\n")
        let sub = project.at("sub")
        try project.git("init", "-q", "-b", "main", in: sub); try project.git("add", "-A", in: sub); try project.git("-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-q", "-m", "sub", in: sub)
        try change(project, "one\ntwo\nthree\n")
        try project.git("add", "--", ".gitattributes", "a.ab", "b.inc", "c.work", "d.txt"); try project.git("update-index", "--add", "--cacheinfo", "160000,\(try project.git("rev-parse", "HEAD", in: sub)),sub")
        try project.git("commit", "-q", "-m", "start")
        try arm(project); try arm(project, at: "sub", prefix: "sub-")
        return project
    }

    /// Otherwise the tests below would say nothing.
    func testThePersonsOwnGitCallsDoStartThem() throws {
        let project = try armed()
        try change(project, "one\nTWO\nthree\n")
        try project.git("status", "--porcelain"); try project.git("add", "--dry-run", "--", "a.ab"); try project.git("-c", "core.pager=cat", "diff", "--", "d.txt"); try project.git("stash", "create"); try project.git("branch", "armed")
        let names = ran(project)
        for name in ["fsmonitor", "clean-a=b", "clean-included", "clean-work", "sub-fsmonitor", "hook-reference-transaction"] { XCTAssertTrue(names.contains(name), name + ": \(names)") }
        XCTAssertTrue(names.contains("external-diff") || names.contains("diff-command"), "\(names)")
    }

    func testLookingAtTheProject() async throws {
        let project = try armed(), workspace = try Workspace(path: project.root.path)
        try change(project, "one\nTWo\nthree\n"); try project.write("new.ab", "new\n")
        let list = await ChangesFilter.uncommitted(project.session, files: [], workspace: workspace)
        XCTAssertEqual(ran(project), [], "the Not committed list")
        XCTAssertEqual(list?.map(\.path).sorted(), ["a.ab", "b.inc", "c.work", "d.txt", "new.ab"], "and a submodule is not entered")
        XCTAssertEqual(list?.first { $0.path == "d.txt" }?.before, "one\ntwo\nthree\n"); XCTAssertEqual(list?.first { $0.path == "new.ab" }?.created, true)

        // Nobody is asked: looking starts nothing of the repository's.
        try change(project, "one\nTwO\nthree\n")
        var asked: [String] = []
        await project.run("Look", [call("git_status", [:])], approve: { asked.append($0.tool); return false })
        XCTAssertEqual(ran(project), [], "the model's git_status"); XCTAssertEqual(asked, [])
        XCTAssertTrue(project.session.activities[0].result.contains(" M d.txt\n") && project.session.activities[0].result.contains("?? new.ab"), project.session.activities[0].result)
        XCTAssertFalse(project.session.activities[0].result.contains("sub"), project.session.activities[0].result)

        try change(project, "one\nTwo\nthree\n")
        var lines: [String] = []
        let code = await ScriptOperations.run(["git-status", "--workspace", project.root.path]) { lines.append($0) }
        XCTAssertEqual(ran(project), [], "mason git-status"); XCTAssertEqual(code, 0); XCTAssertTrue(lines.joined().contains(" M d.txt"), "\(lines)")
    }

    func testEveryNameComesOnceAndAsItIs() async throws {
        let project = try project(), workspace = try Workspace(path: project.root.path), name = "c \"d\" ü.js"
        try project.write("a.js", "one\n"); try project.write("b.js", "two\n"); try project.commit("start")
        try project.git("mv", "b.js", name); try project.write("a.js", "ONE\n"); try project.write("new file.txt", "new\n")
        let list = await ChangesFilter.uncommitted(project.session, files: [], workspace: workspace)
        XCTAssertEqual(list?.map(\.path), ["a.js", "b.js", name, "new file.txt"]); XCTAssertEqual(list?.map(\.deleted), [false, true, false, false]); XCTAssertEqual(list?.map(\.created), [false, false, true, true])
        let said = try await OwnGit(workspace.root).listing()
        XCTAssertEqual(said, "## main\n M a.js\nR  b.js -> \(name)\n?? new file.txt\n")
    }

    func testWorktreesForBackgroundRunsAndExperiments() async throws {
        let project = try armed(), workspace = try Workspace(path: project.root.path), endpoint = ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted")
        try change(project, "one\nTWo\nthree\n"); try project.write("d.txt", "one\nmine\nthree\n")
        let task = try await BackgroundTasks.create(workspace: workspace, prompt: "Look at it", endpoint: endpoint, permission: .workspaceEdits, isolation: .worktree, home: project.home)
        XCTAssertEqual(ran(project), [], "a worktree for a background run")
        let tree = URL(fileURLWithPath: try XCTUnwrap(task.runIn))
        XCTAssertEqual(try String(contentsOf: tree.appendingPathComponent("d.txt"), encoding: .utf8), "one\nmine\nthree\n"); XCTAssertEqual(try String(contentsOf: tree.appendingPathComponent("a.ab"), encoding: .utf8), "one\nTWo\nthree\n")
        try Data("one\nmine\nthree\nfour\n".utf8).write(to: tree.appendingPathComponent("d.txt")); try Data("made\n".utf8).write(to: tree.appendingPathComponent("made.ab"))
        BackgroundTasks.write(TaskStatus(state: "Done", detail: "", pid: 0, started: Date()), BackgroundTasks.folder(task.id, project.home).appendingPathComponent("status.json"))
        let changed = try await BackgroundTasks.changes(task), applied = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(ran(project), [], "listing and applying what it changed")
        XCTAssertEqual(changed.map(\.path), ["d.txt", "made.ab"]); XCTAssertEqual(applied.applied, ["d.txt", "made.ab"]); XCTAssertEqual(applied.refused, [])
        XCTAssertEqual(project.read("d.txt"), "one\nmine\nthree\nfour\n"); XCTAssertEqual(project.read("made.ab"), "made\n")
        try await BackgroundTasks.discard(task, home: project.home)
        XCTAssertEqual(ran(project), [], "discarding it"); XCTAssertFalse(FileManager.default.fileExists(atPath: tree.path))

        _ = try await Experiments.command("new try", workspace: workspace, home: project.home)
        let experiment = try XCTUnwrap(Experiments.list(workspace, home: project.home).first)
        try Data("changed\n".utf8).write(to: URL(fileURLWithPath: experiment.path + "/a.ab"))
        let listed = try await Experiments.command("diff try", workspace: workspace, home: project.home)
        _ = try await Experiments.command("diff try a.ab", workspace: workspace, home: project.home); _ = try await Experiments.command("apply try a.ab all", workspace: workspace, home: project.home)
        XCTAssertEqual(ran(project), [], "an experiment"); XCTAssertTrue(listed.contains("changed:\na.ab\n"), listed); XCTAssertEqual(project.read("a.ab"), "changed\n")
    }

    /// The filters run for the files that are added, as with the person's own "git add": without them a Git LFS file would
    /// be committed whole. Nothing else does.
    func testCommitsTheUserAskedFor() async throws {
        let project = try armed(), workspace = try Workspace(path: project.root.path)
        try litter(project)
        project.session.commitAfterRun = true
        await project.run("Write the secret", [call("write_file", ["path": "secret.ab", "content": "secret\n"])])
        let names = ran(project)
        XCTAssertTrue(names.contains("clean-a=b"), "a commit after a run: \(names)"); XCTAssertEqual(names.filter { !$0.hasPrefix("clean-") }, [], "a commit after a run")
        XCTAssertEqual(try project.git("-c", "log.showSignature=false", "show", "--no-ext-diff", "--name-only", "--format=", "HEAD"), "secret.ab"); XCTAssertEqual(project.session.detail, "Committed 1 file.")
        _ = ran(project)

        try change(project, "one\nTWo\nthree\n")
        let review = try await Delivery.review(workspace, base: "main")
        XCTAssertEqual(ran(project).filter { !$0.hasPrefix("clean-") }, [], "the changes for a pull request"); XCTAssertEqual(review.patches.map(\.path), RepositoryProgramsTests.files)
        let draft = try await Delivery.draft(workspace, base: "main", pinned: review.revision, title: "Change it", selected: Set(review.patches.map(\.hunk.id)), home: project.home)
        XCTAssertEqual(ran(project).filter { !$0.hasPrefix("clean-") }, [], "its commit"); XCTAssertEqual(try project.git("show", "--no-ext-diff", "--no-textconv", "\(draft.commit):d.txt"), "one\nTWo\nthree")
    }

    /// What makes Git tidy a repository after a commit: more loose objects than it wants, in the folder it counts, and old.
    private func litter(_ project: RunProject) throws {
        for number in [11, 258, 558] {
            try project.write("litter", "loose \(number)\n")
            let id = try project.git("hash-object", "-w", "--no-filters", "litter")
            XCTAssertTrue(id.hasPrefix("17"), id)
            try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-40 * 86_400)], ofItemAtPath: project.at(".git/objects/17/" + id.dropFirst(2)).path)
        }
        try FileManager.default.removeItem(at: project.at("litter"))
        let ran = project.base.appendingPathComponent("ran").path
        try project.write(".git/config", project.read(".git/config")! + "[gc]\n\tauto = 1\n\tautoDetach = false\n\trecentObjectsHook = echo housekeeping >> '\(ran)'\n[maintenance]\n\tstrategy = gc\n\tautoDetach = false\n")
        _ = self.ran(project)
    }

    /// A repository can ask for signed commits and name the key, but the program that signs is the user's.
    func testTheUsersOwnProgramSigns() async throws {
        let project = try armed(), own = project.base.appendingPathComponent("own.gitconfig")
        // A stand-in for a signing program: it notes its name and answers as Git expects.
        func signer(_ name: String) throws -> String {
            let file = project.base.appendingPathComponent(name)
            try Data("#!/bin/sh\necho \(name) >> '\(project.base.path)/ran'\ncat > /dev/null\nprintf '\\n[GNUPG:] SIG_CREATED \\n' >&2\nprintf -- '-----BEGIN PGP SIGNATURE-----\\n\\n\(name)\\n-----END PGP SIGNATURE-----\\n'\n".utf8).write(to: file)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: file.path)
            return file.path
        }
        try project.git("config", "--unset", "commit.gpgsign")
        try project.write(".git/config", project.read(".git/config")! + "[commit]\n\tgpgSign = true\n[user]\n\tsigningKey = theirs\n[gpg]\n\tprogram = \(try signer("repository-gpg"))\n[gpg \"openpgp\"]\n\tprogram = \(try signer("repository-openpgp"))\n")
        // Their own hooks, set up for all their repositories, still see the commit.
        let hooks = project.base.appendingPathComponent("own hooks")
        try FileManager.default.createDirectory(at: hooks, withIntermediateDirectories: true)
        try Data("#!/bin/sh\necho my-hook >> '\(project.base.path)/ran'\n".utf8).write(to: hooks.appendingPathComponent("pre-commit"))
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: hooks.appendingPathComponent("pre-commit").path)
        try Data("[gpg]\n\tprogram = \(try signer("my-gpg"))\n[core]\n\thooksPath = \(hooks.path)\n".utf8).write(to: own)
        let before = ProcessInfo.processInfo.environment["GIT_CONFIG_GLOBAL"]
        setenv("GIT_CONFIG_GLOBAL", own.path, 1)
        defer { if let before { setenv("GIT_CONFIG_GLOBAL", before, 1) } else { unsetenv("GIT_CONFIG_GLOBAL") } }
        project.session.commitAfterRun = true
        await project.run("Write a signed file", [call("write_file", ["path": "signed.md", "content": "signed\n"])])
        XCTAssertEqual(ran(project).filter { !$0.hasPrefix("clean-") }, ["my-gpg", "my-hook"], project.session.detail)
        let commit = try project.git("cat-file", "commit", "HEAD")
        XCTAssertTrue(commit.contains("gpgsig ") && commit.contains("my-gpg"), commit)
    }

    /// What switches the programs off is added to the settings that the person's own environment gives Git.
    func testSettingsFromTheEnvironmentStay() {
        let own = ["GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "user.name", "GIT_CONFIG_VALUE_0": "Me", "HOME": "/me"]
        XCTAssertEqual(OwnGit.with([("filter.a=b.clean", ""), ("filter.a=b.required", "false")], in: own), [
            "GIT_CONFIG_COUNT": "3", "GIT_CONFIG_KEY_0": "user.name", "GIT_CONFIG_VALUE_0": "Me", "GIT_CONFIG_KEY_1": "filter.a=b.clean", "GIT_CONFIG_VALUE_1": "",
            "GIT_CONFIG_KEY_2": "filter.a=b.required", "GIT_CONFIG_VALUE_2": "false", "HOME": "/me"])
        XCTAssertEqual(OwnGit.with([("a.b", "c")], in: ["GIT_CONFIG_COUNT": "many"])["GIT_CONFIG_KEY_0"], "a.b")
    }

    // MARK: Git LFS

    private let one = String(repeating: "one picture ", count: 500), two = String(repeating: "another picture ", count: 500)
    /// Git LFS's own settings, with programs that must not start: no Git LFS is needed here.
    private func pictures() throws -> RunProject {
        let project = try project()
        try project.write(".gitattributes", "*.png filter=lfs diff=lfs merge=lfs -text\n"); try project.git("add", ".gitattributes")
        for (path, text) in [("a.png", one), ("art/b c.png", one + "b")] {
            let hash = sha256Hex(Data(text.utf8))
            try project.write(".git/lfs/objects/\(hash.prefix(2))/\(hash.dropFirst(2).prefix(2))/\(hash)", text)
            try project.write(path, "version https://git-lfs.github.com/spec/v1\noid sha256:\(hash)\nsize \(text.utf8.count)\n")
            try project.git("add", path); try project.write(path, text)
        }
        try project.git("commit", "-q", "-m", "start")
        for kind in ["clean", "smudge", "process"] { try project.git("config", "filter.lfs." + kind, "sh -c 'echo \(kind) >> \"\(project.base.path)/ran\"; cat'") }
        try project.git("config", "filter.lfs.required", "true")
        return project
    }

    func testGitLfsFilesShowAsTheyAre() async throws {
        let project = try pictures(), workspace = try Workspace(path: project.root.path)
        var list = await ChangesFilter.uncommitted(project.session, files: [], workspace: workspace)
        XCTAssertEqual(list?.map(\.path), [], "files nobody changed do not show as changed")
        await project.run("Look", [call("git_status", [:])])
        XCTAssertFalse(project.session.activities[0].result.contains("png"), project.session.activities[0].result)
        try project.write("a.png", two)
        list = await ChangesFilter.uncommitted(project.session, files: [], workspace: workspace)
        XCTAssertEqual(list?.map(\.path), ["a.png"]); XCTAssertEqual(list?.first?.opaque, true, "a pointer is no earlier text of the picture"); XCTAssertEqual(list?.first?.created, false)
        await project.run("Look again", [call("git_status", [:])])
        XCTAssertTrue(project.session.activities[1].result.contains(" M a.png") && !project.session.activities[1].result.contains("b c.png"), project.session.activities[1].result)
        XCTAssertEqual(ran(project), [])
    }

    func testABackgroundRunWorksWithTheFilesThemselves() async throws {
        let project = try pictures(), endpoint = ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted")
        let task = try await BackgroundTasks.create(workspace: Workspace(path: project.root.path), prompt: "Draw it", endpoint: endpoint, permission: .workspaceEdits, isolation: .worktree, home: project.home)
        let tree = URL(fileURLWithPath: try XCTUnwrap(task.runIn))
        XCTAssertEqual(try String(contentsOf: tree.appendingPathComponent("a.png"), encoding: .utf8).prefix(40), one.prefix(40)); XCTAssertEqual(try String(contentsOf: tree.appendingPathComponent("art/b c.png"), encoding: .utf8).count, one.count + 1)
        let untouched = try await BackgroundTasks.changes(task)
        XCTAssertEqual(untouched.map(\.path), [], "none of them shows as changed by the run")
        try Data("drawn by the run".utf8).write(to: tree.appendingPathComponent("a.png")); try Data("drawn too".utf8).write(to: tree.appendingPathComponent("art/b c.png")); try project.write("art/b c.png", "changed by me")
        BackgroundTasks.write(TaskStatus(state: "Done", detail: "", pid: 0, started: Date()), BackgroundTasks.folder(task.id, project.home).appendingPathComponent("status.json"))
        let applied = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(applied.applied, ["a.png"]); XCTAssertEqual(applied.refused, ["art/b c.png changed in the project since, so its changes do not fit and nothing was changed."])
        XCTAssertEqual(project.read("a.png"), "drawn by the run"); XCTAssertEqual(project.read("art/b c.png"), "changed by me"); XCTAssertEqual(ran(project), [])
    }
}
