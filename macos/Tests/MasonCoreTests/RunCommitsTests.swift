import XCTest
@testable import MasonCore

/// Undo, Redo and Rewind across the commits a run makes itself, and "Also commit after each run" on top of them
/// (docs/design/review-fixes.md §3). The engine, the shell and Git are the real ones.
final class RunCommitsTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private func project(git: Bool = true) throws -> RunProject { let new = try RunProject(git: git); made.append(new); return new }
    private func tracked() throws -> RunProject {
        let project = try project()
        try project.write("a.txt", "one\n"); try project.write("b.txt", "bee\n"); try project.write("gone.txt", "to delete\n"); try project.commit("start")
        return project
    }

    // MARK: Undo, Redo and Rewind

    func testACommit() async throws {
        try await tracked().round("a commit", changes: ["a.txt", "gone.txt", "new/n.txt"], [
            call("read_file", ["path": "a.txt"]), call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "two"]), call("write_file", ["path": "new/n.txt", "content": "new\n"]),
            shell("rm gone.txt; git add -A; git commit -q -m 'by the model'")])
    }

    func testACommitThatTakesTheUsersOpenEditsAlong() async throws {
        let project = try tracked()
        try project.write("b.txt", "my own edit\n"); try project.write("mine.txt", "not added yet\n")
        try await project.round("everything is committed", changes: ["a.txt"], [shell("echo two > a.txt; git add -A; git commit -q -m everything")])
    }

    func testTwoCommitsAndAnAmendedOne() async throws {
        try await tracked().round("two commits", changes: ["a.txt", "b.txt"], [shell("echo two > a.txt; git commit -q -a -m a"), shell("echo boo > b.txt; git commit -q -a -m b")])
        try await tracked().round("git commit --amend", changes: ["a.txt"], [shell("echo two > a.txt; git commit -q -a --amend -m 'start again'")])
    }

    func testAResetAStashAndAnotherBranch() async throws {
        let reset = try tracked()
        try reset.write("a.txt", "two\n"); try reset.write("more.txt", "more\n"); try reset.commit("second"); try reset.write("b.txt", "an open edit\n")
        try await reset.round("git reset --hard", changes: ["a.txt", "b.txt", "more.txt"], [shell("git reset -q --hard HEAD~1")])
        let stash = try tracked()
        try stash.write("a.txt", "an open edit\n"); try stash.write("untracked.txt", "new\n")
        try await stash.round("git stash", changes: ["a.txt", "untracked.txt"], [shell("git stash -q -u")])
        let branch = try tracked()
        try branch.git("switch", "-q", "-c", "other"); try branch.write("a.txt", "other\n"); try branch.write("only/there.txt", "there\n"); try FileManager.default.removeItem(at: branch.at("gone.txt"))
        try branch.commit("other"); try branch.git("switch", "-q", "main")
        try await branch.round("another branch", changes: ["a.txt", "gone.txt", "only/there.txt"], [shell("git switch -q other")])
        XCTAssertEqual(try branch.git("branch", "--show-current"), "other", "Undo does not switch back")
    }

    func testARenameAFirstCommitAndARepositoryTheRunMakes() async throws {
        try await tracked().round("a rename", changes: ["a.txt", "moved/a.txt"], [shell("mkdir moved; git mv a.txt moved/a.txt; git commit -q -m moved")])
        let first = try project()
        try first.write("a.txt", "one\n")
        try await first.round("a first commit", changes: ["b.txt"], [call("write_file", ["path": "b.txt", "content": "bee\n"]), shell("git add -A; git commit -q -m first")])
        let made = try project(git: false)
        try made.write("a.txt", "one\n"); try made.write("sub/b.txt", "bee\n")
        try await made.round("a repository the run makes", changes: ["a.txt"], [shell("echo two > a.txt; git init -q; git add -A; git -c user.name=Check -c user.email=check@localhost -c commit.gpgsign=false commit -q -m first")])
    }

    func testNamesWithSpacesQuotesAndOtherAlphabets() async throws {
        let project = try project(), names = ["with space.txt", "it's 'quoted'.txt", "say \"hi\".txt", "ünïcødé ✓.txt", "名前/ファイル.txt", "a,b;c=d.txt", "[x]{y}$z%.txt", "-dash.txt"]
        for name in names { try project.write(name, "one\n") }
        try project.commit("names")
        try await project.round("names", changes: names, names.flatMap { [call("read_file", ["path": $0]), call("write_file", ["path": $0, "content": "two\n"])] } + [shell("git add -A; git commit -q -m 'names again'")])
    }

    func testLineEndingsThatGitConverts() async throws {
        let project = try project()
        try project.git("config", "core.autocrlf", "true"); try project.write("a.txt", "one\r\ntwo\r\n"); try project.write("lf.txt", "one\ntwo\n"); try project.commit("start")
        try await project.round("line endings", changes: ["a.txt", "lf.txt"], [shell("printf 'three\\r\\n' > a.txt; echo three > lf.txt; git commit -q -a -m changed")])
    }

    func testAFileChangedSinceStaysAcrossTheRunsCommit() async throws {
        let project = try tracked()
        await project.run("Change and commit", [shell("echo two > a.txt; echo boo > b.txt; git commit -q -a -m 'by the model'")])
        try project.write("a.txt", "my later edit\n")
        XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store)?.skipped, ["a.txt"])
        XCTAssertEqual(project.read("a.txt"), "my later edit\n"); XCTAssertEqual(project.read("b.txt"), "bee\n")
        try project.write("b.txt", "mine now\n")
        XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store, redo: true)?.skipped.sorted(), ["a.txt", "b.txt"])
        XCTAssertEqual(project.read("a.txt"), "my later edit\n"); XCTAssertEqual(project.read("b.txt"), "mine now\n")
    }

    // MARK: also commit after each run

    private func committing(_ project: RunProject) -> RunProject { project.session.commitAfterRun = true; return project }
    private let ready = "The files are ready now"
    private func inHead(_ project: RunProject) throws -> [String] { try project.git("show", "--name-only", "-z", "--format=", "HEAD").split(separator: "\0").map(String.init) }

    func testWhatTheModelCommittedIsNotCommittedAgain() async throws {
        let shelled = try committing(tracked())
        await shelled.run("Change a and commit it", [shell("echo two > a.txt; rm gone.txt; git commit -q -a -m 'by the model'")])
        XCTAssertEqual(try shelled.commits(), ["by the model", "start"]); XCTAssertEqual(try shelled.git("status", "--porcelain"), "")
        XCTAssertEqual(shelled.session.detail, "", "when nothing is left, nothing is said")
        let edited = try committing(tracked())
        await edited.run("Edit a and commit it", [call("read_file", ["path": "a.txt"]), call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "two"]), shell("git commit -q -a -m 'by the model'")])
        XCTAssertEqual(try edited.commits(), ["by the model", "start"]); XCTAssertEqual(edited.session.detail, "")
    }

    func testTheRestIsCommittedOnTop() async throws {
        let project = try committing(tracked())
        await project.run("Change both, commit one", [shell("echo two > a.txt; git commit -q -a -m 'by the model'"), call("read_file", ["path": "b.txt"]),
                                                      call("edit_file", ["path": "b.txt", "old_text": "bee", "new_text": "boo"]), shell("echo made > made.txt; rm gone.txt")], last: { try? project.write("mine.txt", "mine\n") })
        XCTAssertEqual(try project.commits(), [ready, "by the model", "start"])
        XCTAssertEqual(try inHead(project), ["b.txt", "gone.txt", "made.txt"]); XCTAssertEqual(try project.git("status", "--porcelain"), "?? mine.txt")
        XCTAssertEqual(try project.git("log", "-1", "--format=%b"), "- b.txt\n- gone.txt\n- made.txt", "the message names the files that are in the commit")
        XCTAssertEqual(project.session.detail, "Committed 3 files.")
        // And it all goes back, past both commits.
        XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store)?.restored.count, 4)
        XCTAssertEqual(project.read("a.txt"), "one\n"); XCTAssertEqual(project.read("b.txt"), "bee\n"); XCTAssertEqual(project.read("gone.txt"), "to delete\n"); XCTAssertNil(project.read("made.txt"))
    }

    func testTheUsersEditsStayOut() async throws {
        // Made meanwhile, to a file the model committed.
        let meanwhile = try committing(tracked())
        await meanwhile.run("Change a and commit it", [shell("echo two > a.txt; git commit -q -a -m 'by the model'")], last: { try? meanwhile.write("a.txt", "my own edit\n") })
        XCTAssertEqual(try meanwhile.commits(), ["by the model", "start"]); XCTAssertEqual(meanwhile.read("a.txt"), "my own edit\n")
        // Open before the run: one stays out, one the run committed itself is no longer the user's open edit.
        let open = try committing(tracked())
        try open.write("a.txt", "one\nmine\n"); try open.write("b.txt", "bee\nmine\n"); try open.git("add", "b.txt")
        await open.run("Change them", [shell("echo more >> a.txt; echo more >> b.txt; git commit -q -m 'by the model' -- a.txt; echo again >> a.txt")])
        XCTAssertEqual(try open.commits(), [ready, "by the model", "start"]); XCTAssertEqual(try inHead(open), ["a.txt"])
        XCTAssertEqual(try open.git("show", "HEAD:a.txt"), "one\nmine\nmore\nagain"); XCTAssertEqual(try open.git("status", "--porcelain"), "MM b.txt")
        XCTAssertEqual(open.session.detail, "Committed 1 file. b.txt stays out: it had other uncommitted changes.")
    }

    func testWhatElseIsStagedStaysStaged() async throws {
        let project = try committing(tracked())
        try project.write("b.txt", "staged\n"); try project.write("fresh.txt", "staged too\n"); try project.git("add", "b.txt", "fresh.txt")
        await project.run("Make a file", [shell("echo made > made.txt; echo two > a.txt")])
        XCTAssertEqual(try inHead(project), ["a.txt", "made.txt"]); XCTAssertEqual(try project.git("status", "--porcelain"), "M  b.txt\nA  fresh.txt")
    }

    /// Git tells whole seconds apart: a file of the same size, changed in the second it was staged and committed in the next.
    func testAFileChangedInTheSecondItWasStagedIsCommitted() async throws {
        let project = try committing(project())
        func wait(past second: Double) { while Date().timeIntervalSince1970 < second { usleep(5_000) } }
        wait(past: Date().timeIntervalSince1970.rounded(.up))
        try project.write("a.txt", "one\n"); try project.commit("start")
        await project.run("Change it", [shell("echo two > a.txt")], last: { wait(past: Date().timeIntervalSince1970.rounded(.up) + 0.05) })
        XCTAssertEqual(try project.commits(), [ready, "start"]); XCTAssertEqual(try project.git("status", "--porcelain"), "")
        XCTAssertEqual(try project.git("show", "HEAD:a.txt"), "two")
    }

    func testTheCommitGoesToTheCurrentBranchAndIntoANewRepository() async throws {
        let branch = try committing(tracked())
        try branch.git("branch", "other")
        await branch.run("Make a file on the other branch", [shell("echo made > made.txt; git switch -q other")])
        XCTAssertEqual(try branch.git("branch", "--show-current"), "other"); XCTAssertEqual(try branch.commits(), [ready, "start"]); XCTAssertEqual(try branch.git("log", "--format=%s", "main"), "start")
        let first = try committing(project())
        try first.write("mine.txt", "mine\n")
        await first.run("Make a file", [call("write_file", ["path": "a b ü.txt", "content": "one\n"])])
        XCTAssertEqual(try first.commits(), [ready]); XCTAssertEqual(try first.git("ls-tree", "-r", "-z", "--name-only", "HEAD"), "a b ü.txt\0")
        let made = try committing(project(git: false))
        try made.write("mine.txt", "mine\n")
        await made.run("Make a repository", [shell("git init -q -b main; git config user.name Check; git config user.email check@localhost; git config commit.gpgsign false; echo one > a.txt")])
        XCTAssertEqual(try made.commits(), [ready]); XCTAssertEqual(try inHead(made), ["a.txt"])
    }

    func testAnIgnoredFileNeedsNoCommit() async throws {
        let project = try committing(tracked())
        try project.write(".gitignore", "secret.txt\n"); try project.commit("ignore")
        await project.run("Write an ignored file", [call("write_file", ["path": "secret.txt", "content": "one\n"])])
        XCTAssertEqual(try project.commits(), ["ignore", "start"]); XCTAssertEqual(project.session.detail, "")
    }

    func testAnUnfinishedMergeIsNotConcluded() async throws {
        let project = try committing(tracked())
        try project.git("switch", "-q", "-c", "other"); try project.write("other.txt", "other\n"); try project.commit("other"); try project.git("switch", "-q", "main"); try project.write("c.txt", "sea\n"); try project.commit("main")
        await project.run("Start a merge", [shell("git merge -q --no-commit other; echo made > made.txt")])
        XCTAssertEqual(try project.commits(), ["main", "start"]); XCTAssertEqual(project.session.detail, "Not committed: a merge or rebase is not finished yet.")
        XCTAssertTrue(FileManager.default.fileExists(atPath: project.at(".git/MERGE_HEAD").path))
    }

    func testManyFilesWithLongNames() async throws {
        let project = try committing(tracked()), long = String(repeating: "long-name-", count: 14)
        await project.run("Make them", [shell("mkdir \(long); for n in $(seq 1 120); do echo $n > \(long)/$n.txt; done")])
        XCTAssertEqual(project.session.detail, "Committed 120 files."); XCTAssertEqual(try project.git("status", "--porcelain"), "")
    }

    /// Whichever tool changed them, also the ones that a patch deleted or moved.
    func testEveryFileOfTheRunIsInTheCommit() async throws {
        let project = try committing(tracked())
        try project.write("old/move.txt", "moved\n"); try project.write("old/drop.txt", "drop\n"); try project.write("shell.txt", "sh\n"); try project.commit("more")
        let patch = "*** Begin Patch\n*** Update File: a.txt\n-one\n+two\n*** Delete File: gone.txt\n*** Update File: old/move.txt\n*** Move to: new/moved.txt\n-moved\n+MOVED\n*** Add File: added.txt\n+made\n*** End Patch"
        await project.run("Change everything", [call("apply_patch", ["input": patch]), shell("git mv shell.txt renamed.txt; rm old/drop.txt")])
        let all = ["a.txt", "added.txt", "gone.txt", "new/moved.txt", "old/drop.txt", "old/move.txt", "renamed.txt", "shell.txt"]
        XCTAssertEqual(project.listed, all); XCTAssertEqual(try project.git("show", "--no-renames", "--name-only", "--format=", "HEAD").components(separatedBy: "\n"), all)
        XCTAssertEqual(project.session.detail, "Committed 8 files."); XCTAssertEqual(try project.git("status", "--porcelain"), "")
    }

    func testAFileThatBecomesAFolderAndAFolderThatBecomesAFile() async throws {
        let project = try committing(tracked())
        try project.write("folder/in it.txt", "in\n"); try project.commit("more")
        await project.run("Trade them", [shell("rm a.txt; mkdir a.txt; echo one > 'a.txt/in it.txt'; rm -r folder; echo file > folder")])
        XCTAssertEqual(project.session.detail, "Committed 4 files."); XCTAssertEqual(try project.git("status", "--porcelain"), "")
        XCTAssertEqual(try project.git("ls-tree", "-r", "--name-only", "HEAD").components(separatedBy: "\n"), ["a.txt/in it.txt", "b.txt", "folder", "gone.txt"])
    }

    /// Only one program at a time can change what is staged. Mason waits a moment for another one, and what you save meanwhile
    /// stays yours.
    func testAnotherGitProgramThatHoldsTheIndex() async throws {
        for goesAway in [true, false] {
            let project = try committing(tracked()), lock = project.at(".git/index.lock")
            await project.run("Change a", [shell("echo two > a.txt; echo made > made.txt")], last: {
                try? project.write(".git/index.lock", "")
                if goesAway { DispatchQueue.global().asyncAfter(deadline: .now() + 0.8) { try? project.write("a.txt", "mine\n"); try? FileManager.default.removeItem(at: lock) } }
            })
            XCTAssertEqual(try project.commits(), goesAway ? [ready, "start"] : ["start"]); XCTAssertEqual(FileManager.default.fileExists(atPath: lock.path), !goesAway)
            if goesAway {
                XCTAssertEqual(project.session.detail, "Committed 2 files."); XCTAssertEqual(try inHead(project), ["a.txt", "made.txt"])
                XCTAssertEqual(try project.git("show", "HEAD:a.txt"), "two", "as the run left it"); XCTAssertEqual(try project.git("status", "--porcelain"), " M a.txt"); assertSame(project.read("a.txt"), "mine\n", "your version")
            } else { XCTAssertEqual(project.session.detail, working) }
        }
    }
    private let working = "Not committed: another Git program is working in this repository."

    /// What is staged in a linked worktree is in a folder of its own, with a lock of its own.
    func testAnotherGitProgramInALinkedWorktree() async throws {
        for (folder, said) in [("main/.git", "Committed 1 file."), ("main/.git/worktrees/project", working)] {
            let project = try committing(project(git: false)), main = project.base.appendingPathComponent("main")
            try project.git("init", "-q", "-b", "main", main.path)
            for (key, value) in [("user.name", "Check"), ("user.email", "check@localhost"), ("commit.gpgsign", "false")] { try project.git("config", key, value, in: main) }
            try Data("one\n".utf8).write(to: main.appendingPathComponent("a.txt")); try project.git("add", "-A", in: main); try project.git("commit", "-q", "-m", "start", in: main)
            try project.git("worktree", "add", "-q", "-b", "side", project.root.path, in: main)
            await project.run("Change a", [shell("echo two > a.txt")], last: { try? Data().write(to: project.base.appendingPathComponent(folder + "/index.lock")) })
            XCTAssertEqual(project.session.detail, said, folder); XCTAssertEqual(try project.commits(), said == working ? ["start"] : [ready, "start"], folder)
        }
    }

    /// The commit is made by the time the user's index follows it, so another program in the way is no reason to say it wasn't.
    func testAnotherGitProgramRightAfterTheCommit() async throws {
        let project = try committing(tracked()), hooks = project.base.appendingPathComponent("hooks"), own = project.base.appendingPathComponent("own.gitconfig"), hook = hooks.appendingPathComponent("post-commit")
        try FileManager.default.createDirectory(at: hooks, withIntermediateDirectories: true)
        try Data("#!/bin/sh\n: > '\(project.at(".git/index.lock").path)'\n".utf8).write(to: hook); try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: hook.path)
        try Data("[core]\n\thooksPath = \(hooks.path)\n".utf8).write(to: own)
        let before = ProcessInfo.processInfo.environment["GIT_CONFIG_GLOBAL"]
        setenv("GIT_CONFIG_GLOBAL", own.path, 1); defer { if let before { setenv("GIT_CONFIG_GLOBAL", before, 1) } else { unsetenv("GIT_CONFIG_GLOBAL") } }
        await project.run("Change a", [shell("echo two > a.txt; echo made > made.txt")])
        XCTAssertEqual(project.session.detail, "Committed 2 files. Another Git program was busy, so Git lists them as changed until you run git reset.")
        XCTAssertEqual(try project.commits(), [ready, "start"]); XCTAssertEqual(try inHead(project), ["a.txt", "made.txt"])
    }

    func testAScriptStaysExecutable() async throws {
        let project = try committing(tracked())
        func set(_ mode: Int, _ path: String) throws { try FileManager.default.setAttributes([.posixPermissions: mode], ofItemAtPath: project.at(path).path) }
        func mode(_ path: String) -> Int { ((try? FileManager.default.attributesOfItem(atPath: project.at(path).path))?[.posixPermissions] as? NSNumber)?.intValue ?? 0 }
        for name in ["edit.sh", "patch.sh", "echo.sh"] { try project.write(name, "one\n"); try set(0o755, name) }
        try project.commit("scripts")
        await project.run("Change the scripts", [call("read_file", ["path": "edit.sh"]), call("edit_file", ["path": "edit.sh", "old_text": "one", "new_text": "two"]),
                                                 call("apply_patch", ["input": "*** Begin Patch\n*** Update File: patch.sh\n-one\n+two\n*** End Patch"]), shell("echo two > echo.sh; echo new > new.sh; chmod 755 new.sh")])
        let modes = try project.git("ls-tree", "-r", "--format=%(objectmode) %(path)", "HEAD").components(separatedBy: "\n").filter { $0.hasSuffix(".sh") }
        XCTAssertEqual(modes, ["100755 echo.sh", "100755 edit.sh", "100755 new.sh", "100755 patch.sh"], "in the commit")
        XCTAssertEqual(["echo.sh", "edit.sh", "new.sh", "patch.sh"].map(mode), [0o755, 0o755, 0o755, 0o755], "and in the folder")
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(["echo.sh", "edit.sh", "patch.sh"].map(mode), [0o755, 0o755, 0o755], "also after Undo"); assertSame(project.read("edit.sh"), "one\n", "which put the text back")
    }
}
