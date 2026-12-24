import XCTest
@testable import MasonCore

/// "Also commit after each run" holds every file of the request, except the ones with uncommitted changes that are not
/// Mason's: from before the request, or from you while it worked (docs/design/review-fixes.md §3). The engine, the shell and
/// Git are the real ones.
final class WhatStaysOutOfTheCommitTests: XCTestCase {
    private typealias Acts = [Int: (RunProject) throws -> Void]
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    /// A project with five committed files, a.txt to e.txt.
    private func project() throws -> RunProject {
        let new = try RunProject(); made.append(new)
        for name in ["a", "b", "c", "d", "e"] { try new.write(name + ".txt", name + "\n") }
        try new.commit("start")
        new.session.commitAfterRun = true
        return new
    }
    private func add(_ line: String, _ names: String...) -> ModelReply { shell(names.map { "echo \(line) >> \($0).txt" }.joined(separator: "; ")) }

    /// One request, in a Mason that was closed since the last one: it only knows what was saved. You do `acts[2]` while the
    /// model thinks about its second reply, and press Stop while it thinks about reply number `stop`.
    private func ask(_ project: RunProject, _ steps: [ModelReply], acts: Acts = [:], limit: Int? = nil, stop: Int? = nil, request: String = "Change them", line: UInt = #line) async throws {
        try project.store.save(project.session); try project.store.flush(project.session.id)
        let store = try SessionStore(home: project.home)
        project.session = try XCTUnwrap(store.open(project.session.id), line: line)
        let first = project.session.activities.count, model = ScriptedModel(steps + [ModelReply(text: "The files are ready now.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.stepLimit = limit
        model.onRequest = { [unowned agent] number in
            do { try acts[number]?(project) } catch { XCTFail("\(error)", line: line) }
            if number == stop { agent.stopTurn() }
        }
        await agent.run(&project.session, request: request)
        let wrong = project.session.activities.dropFirst(first).filter { $0.state == .failed || ($0.result.hasPrefix("exit ") && !$0.result.hasPrefix("exit 0\n")) }
        XCTAssertEqual(wrong.map { "\($0.subject): \($0.result)" }, [], "the script went as written", line: line)
        XCTAssertEqual(project.session.ending?.code, stop != nil ? "stopped" : limit != nil ? "step_limit" : steps.contains { $0.toolCalls.first?.name == "ask_user" } ? "question" : "done", project.session.detail, line: line)
    }
    private func inHead(_ project: RunProject) throws -> [String] { try project.git("show", "--name-only", "-z", "--format=", "HEAD").split(separator: "\0").map(String.init).sorted() }
    /// What Git still lists as changed.
    private func open(_ project: RunProject) throws -> [String] { try project.git("status", "--porcelain", "-uall").components(separatedBy: "\n").filter { !$0.isEmpty }.map { $0.trimmingCharacters(in: .whitespaces) } }
    /// The saved session as it is in its file.
    private func saved(_ project: RunProject) throws -> URL {
        try project.store.save(project.session); try project.store.flush(project.session.id)
        return project.home.appendingPathComponent("sessions/\(project.session.id.uuidString).json")
    }

    func testFilesThatWereOpenBefore() async throws {
        let project = try project()
        try project.write("a.txt", "a\nmine\n"); try project.write("c.txt", "c\nmine\n"); try project.git("add", "c.txt"); try project.write("mine.txt", "mine\n")
        try await ask(project, [add("more", "a", "b", "c", "mine"), shell("echo made > made.txt")])
        XCTAssertEqual(try inHead(project), ["b.txt", "made.txt"]); XCTAssertEqual(try open(project), ["M a.txt", "MM c.txt", "?? mine.txt"])
        XCTAssertEqual(project.session.detail, "Committed 2 files. a.txt, c.txt and mine.txt stay out: they had other uncommitted changes.")
        XCTAssertEqual(try project.git("show", ":c.txt"), "c\nmine", "what you staged is still staged as it was")
        assertSame(project.read("a.txt"), "a\nmine\nmore\n", "in the folder everything is there")
    }

    /// You save b.txt while the request is busy with another file, and only then Mason changes it: for the first time, or again.
    func testAFileYouSaveBeforeMasonChangesIt() async throws {
        let ways: [(name: String, step: ModelReply)] = [
            ("edit_file", call("edit_file", ["path": "b.txt", "old_text": "mine", "new_text": "mine, more"])), ("write_file", call("write_file", ["path": "b.txt", "content": "b\nmine, more\n"])),
            ("apply_patch", call("apply_patch", ["input": "*** Begin Patch\n*** Update File: b.txt\n-mine\n+mine, more\n*** End Patch"])), ("a command", shell("printf 'b\\nmine, more\\n' > b.txt"))]
        for (way, step) in ways {
            for (when, first) in [("for the first time", add("more", "a")), ("again", add("more", "a", "b"))] {
                let project = try project(), name = way + ", " + when
                try await ask(project, [first, step], acts: [2: { try $0.write("b.txt", "b\nmine\n") }])
                assertSame(project.read("b.txt"), "b\nmine, more\n", name)
                XCTAssertEqual(try inHead(project), ["a.txt"], name); XCTAssertEqual(try open(project), ["M b.txt"], name)
                XCTAssertEqual(project.session.detail, "Committed 1 file. b.txt stays out: it had other uncommitted changes.", name)
                // Your lines are still in it, so the next request keeps it out as well.
                try await ask(project, [add("again", "a", "b")])
                XCTAssertEqual(project.session.detail, "Committed 1 file. b.txt stays out: it had other uncommitted changes.", name + ", the next request")
                XCTAssertEqual(try open(project), ["M b.txt"], name)
            }
        }
        // The same for a file that you make meanwhile.
        let project = try project()
        try await ask(project, [add("more", "a"), add("more", "notes")], acts: [2: { try $0.write("notes.txt", "mine\n") }])
        XCTAssertEqual(try inHead(project), ["a.txt"]); XCTAssertEqual(project.session.detail, "Committed 1 file. notes.txt stays out: it had other uncommitted changes.")
    }

    /// Mason's version is committed, and yours stays open in the folder.
    func testAFileYouSaveAfterMasonsLastStep() async throws {
        let project = try project()
        try project.write("run.sh", "one\n"); try project.write("picture", Data([0xff, 1])); try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: project.at("run.sh").path); try project.commit("more")
        let steps = [add("more", "a", "e", "made", "short"), shell("echo two > run.sh; printf '\\377\\002' > picture; rm c.txt d.txt")]
        try await ask(project, steps, acts: [3: {
            try $0.write("a.txt", "mine\n"); try $0.write("run.sh", "mine\n"); try $0.write("picture", Data([0xff, 3])); try $0.write("c.txt", "mine\n"); try $0.write("made.txt", "mine\n")
            for gone in ["e.txt", "short.txt"] { try FileManager.default.removeItem(at: $0.at(gone)) }
        }])
        XCTAssertEqual(project.session.detail, "Committed 7 files.")
        XCTAssertEqual(try inHead(project), ["a.txt", "c.txt", "d.txt", "e.txt", "made.txt", "picture", "run.sh"], "a new file that you deleted again is no file of Git's")
        XCTAssertEqual(try ["a.txt", "e.txt", "made.txt", "run.sh"].map { try project.git("show", "HEAD:" + $0) }, ["a\nmore", "e\nmore", "more", "two"], "Mason's versions")
        XCTAssertEqual(try project.git("cat-file", "-s", "HEAD:picture"), "2"); XCTAssertEqual(try project.git("ls-tree", "-r", "--name-only", "HEAD"), "a.txt\nb.txt\ne.txt\nmade.txt\npicture\nrun.sh")
        XCTAssertTrue(try project.git("ls-tree", "HEAD", "run.sh").hasPrefix("100755"), "it can still be run")
        for name in ["a.txt", "c.txt", "made.txt", "run.sh"] { assertSame(project.read(name), "mine\n", name + " is as you saved it") }
        XCTAssertEqual(try open(project), ["M a.txt", "D e.txt", "M made.txt", "M picture", "M run.sh", "?? c.txt"], "your changes are open")
        // They are yours, so the next request keeps them out.
        try await ask(project, [add("again", "a", "b")])
        XCTAssertEqual(project.session.detail, "Committed 1 file. a.txt stays out: it had other uncommitted changes.")

        // Mason's version is not there any more.
        let lost = try self.project()
        try await ask(lost, [add("more", "a"), shell("printf '\\377\\002' > picture")], acts: [3: { try $0.write("picture", Data([0xff, 3])); try FileManager.default.removeItem(at: $0.home.appendingPathComponent("blobs")) }])
        XCTAssertEqual(lost.session.detail, "Committed 1 file. picture stays out: it had other uncommitted changes."); XCTAssertEqual(try inHead(lost), ["a.txt"])
        // What you have staged of it would go with Mason's version.
        let staged = try self.project()
        try await ask(staged, [add("more", "a", "b")], acts: [2: { try $0.write("a.txt", "staged\n"); try $0.git("add", "a.txt"); try $0.write("a.txt", "and more\n") }])
        XCTAssertEqual(staged.session.detail, "Committed 1 file. a.txt stays out: it had other uncommitted changes."); XCTAssertEqual(try staged.git("show", ":a.txt"), "staged")
        // You put it back as the commit has it: there is nothing to say about it.
        let back = try self.project()
        try await ask(back, [add("more", "a", "b")], acts: [2: { try $0.write("b.txt", "b\n") }])
        XCTAssertEqual(back.session.detail, "Committed 1 file."); XCTAssertEqual(try open(back), [])
    }

    /// Continue goes on with the same request: what it changed before the pause is its own, and what it found stays out.
    func testAPauseAndContinue() async throws {
        for known in [true, false] {
            let project = try project()
            try project.write("c.txt", "c\nmine\n")
            try await ask(project, [add("more", "a", "b", "e"), add("made", "made"), add("never", "a")], limit: 2)
            XCTAssertEqual(try project.commits(), ["start"]); XCTAssertEqual(project.session.state, "Stopped")
            // Meanwhile you save a file it has not changed yet, and one that it has.
            try project.write("d.txt", "d\nmine\n"); try project.write("e.txt", "e\nmine\n")
            if !known {
                // A session of an earlier version does not say what the request found.
                let file = try saved(project), text = try String(contentsOf: file, encoding: .utf8)
                var session = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any]), turns = try XCTUnwrap(session["turns"] as? [[String: Any]])
                turns[0]["commitStart"] = nil; session["turns"] = turns
                try JSONSerialization.data(withJSONObject: session).write(to: file)
                project.session = try XCTUnwrap(try SessionStore(home: project.home).open(project.session.id))
            }
            try await ask(project, [add("again", "b", "c", "d", "e")], request: "/continue")
            XCTAssertEqual(project.session.turns.count, 1, "it is one request")
            if known {
                XCTAssertEqual(project.session.detail, "Committed 3 files. c.txt, d.txt and e.txt stay out: they had other uncommitted changes.")
                XCTAssertEqual(try inHead(project), ["a.txt", "b.txt", "made.txt"]); XCTAssertEqual(try project.git("show", "HEAD:b.txt"), "b\nmore\nagain")
            } else {
                XCTAssertEqual(project.session.detail, "Not committed: a.txt, b.txt and 4 more had other uncommitted changes."); XCTAssertEqual(try project.commits(), ["start"])
            }
        }
    }

    /// What you commit during the pause is no open change of yours any more.
    func testYouCommitDuringAPause() async throws {
        let project = try project()
        try project.write("c.txt", "c\nmine\n")
        try await ask(project, [add("more", "a", "c", "d"), add("more", "b"), add("never", "a")], limit: 2)
        try project.git("commit", "-q", "-m", "mine", "--", "a.txt", "c.txt", "d.txt"); try project.write("d.txt", "d\nmore\nmine\n")
        try await ask(project, [add("again", "a", "b", "c", "d", "e")], request: "/continue")
        XCTAssertEqual(project.session.detail, "Committed 4 files. d.txt stays out: it had other uncommitted changes."); XCTAssertEqual(try open(project), ["M d.txt"])
        XCTAssertEqual(try project.git("show", "HEAD:c.txt"), "c\nmine\nmore\nagain")
    }

    /// What an earlier request of the session left uncommitted is Mason's, unless you changed the file too.
    func testARequestAfterOneThatWasNotCommitted() async throws {
        let question = call("ask_user", ["question": "Shall I go on?"])
        for (name, first, stop) in [("stopped", [add("one", "a", "b", "c", "d"), add("one", "made"), add("never", "a")], 3), ("a question", [add("one", "a", "b", "c", "d"), add("one", "made"), question], nil)] as [(String, [ModelReply], Int?)] {
            let project = try project()
            try project.write("c.txt", "c\nmine\n")
            try await ask(project, first, stop: stop)
            XCTAssertEqual(try project.commits(), ["start"], name)
            // You change one of its files.
            try project.write("d.txt", "d\none\nmine\n")
            try await ask(project, [add("two", "a", "c", "d", "made")])
            XCTAssertEqual(project.session.detail, "Committed 2 files. c.txt and d.txt stay out: they had other uncommitted changes.", name)
            XCTAssertEqual(try inHead(project), ["a.txt", "made.txt"], name); XCTAssertEqual(try project.git("show", "HEAD:a.txt"), "a\none\ntwo", name)
            XCTAssertEqual(try open(project), ["M b.txt", "M c.txt", "M d.txt"], name + ": what only the first request changed stays as it is")
            // Your changes are still in these two, whoever changed them last.
            try await ask(project, [add("three", "a", "b", "c", "d")])
            XCTAssertEqual(project.session.detail, "Committed 2 files. c.txt and d.txt stay out: they had other uncommitted changes.", name)
            XCTAssertEqual(try inHead(project), ["a.txt", "b.txt"], name)
            // Once you have committed them, they are like any other file.
            try project.git("commit", "-q", "-a", "-m", "mine"); try await ask(project, [add("four", "c", "d")])
            XCTAssertEqual(project.session.detail, "Committed 2 files.", name); XCTAssertEqual(try open(project), [], name)
        }
    }

    func testAVersionThatUndoBringsBackIsMasonsToo() async throws {
        let project = try project()
        for number in ["one", "two"] { try await ask(project, [add(number, "a", "made"), add("never", "b")], stop: 2) }
        _ = try Agent.undoLatest(&project.session, store: project.store)
        assertSame(project.read("a.txt"), "a\none\n", "the second request is undone")
        try await ask(project, [add("three", "a", "made")])
        XCTAssertEqual(project.session.detail, "Committed 2 files."); XCTAssertEqual(try project.git("show", "HEAD:a.txt"), "a\none\nthree")
    }

    /// Nobody wrote down what such a request found.
    func testARequestWhileTheSwitchWasOff() async throws {
        let project = try project()
        project.session.commitAfterRun = nil
        try await ask(project, [add("one", "a", "made")])
        XCTAssertEqual(project.session.detail, "")
        project.session.commitAfterRun = true
        try await ask(project, [add("two", "a", "b", "made")])
        XCTAssertEqual(project.session.detail, "Committed 1 file. a.txt and made.txt stay out: they had other uncommitted changes.")
    }

    /// Once a commit of the run holds your lines, what the run changes after it is only its own.
    func testCommitsTheRunMakesItself() async throws {
        let commit = shell("git commit -q -a -m half")
        /// What the last commit holds and what is said, after these steps.
        func check(_ name: String, _ steps: [ModelReply], acts: Acts = [:], before: (RunProject) throws -> Void = { _ in }, stays: Bool, line: UInt = #line) async throws {
            let project = try project()
            try before(project)
            try await ask(project, steps, acts: acts, line: line)
            XCTAssertEqual(project.session.detail, stays ? "Committed 1 file. a.txt stays out: it had other uncommitted changes." : "Committed 2 files.", name, line: line)
            XCTAssertEqual(try inHead(project), stays ? ["b.txt"] : ["a.txt", "b.txt"], name, line: line)
            XCTAssertEqual(try open(project), stays ? ["M a.txt"] : [], name, line: line)
        }
        let mine: (RunProject) throws -> Void = { try $0.write("a.txt", "a\nmine\n") }, both = add("again", "a", "b")
        try await check("open before", [commit, both], before: mine, stays: false)
        try await check("open before, and changed by the run", [add("more", "a"), commit, both], before: mine, stays: false)
        try await check("all in one command", [shell("git commit -q -a -m half; echo again >> a.txt; echo again >> b.txt")], before: mine, stays: false)
        try await check("into the last commit", [shell("git commit -q -a --amend -m start"), both], before: mine, stays: false)
        try await check("a commit of another file", [shell("echo c >> c.txt; git commit -q -m half c.txt"), both], before: mine, stays: true)
        try await check("staged in part", [shell("git commit -q -m half"), both], before: { try mine($0); try $0.git("add", "a.txt"); try $0.write("a.txt", "a\nmine\nand more\n") }, stays: true)
        try await check("saved while the run works, before its commit", [add("more", "b"), commit, both], acts: [2: mine], stays: false)
        try await check("saved between two changes, before its commit", [add("more", "a"), add("more", "a"), commit, both], acts: [2: mine], stays: false)
        try await check("saved after its commit", [add("more", "a"), commit, both], acts: [3: mine], stays: true)
        try await check("saved after its commit, and changed twice", [add("more", "a"), commit, both, both], acts: [3: mine], stays: true)
        try await check("put aside while it commits something else", [shell("git stash -q"), shell("echo c >> c.txt; git commit -q -a -m half"), shell("git stash pop -q"), both], before: mine, stays: true)
    }

    /// What you change in the Design tab between two requests is yours, also in a file that Mason changed before.
    func testFilesYouChangedInTheDesignTab() async throws {
        let project = try project(), mine = ["a.txt": "a\nmore\nmine\n", "c.txt": "c\nmine\n", "new.txt": "mine\n"], paths = mine.keys.sorted()
        try await ask(project, [add("more", "a", "b"), add("never", "d")], stop: 2)
        let workspace = try Workspace(path: project.root.path), before = try DesignRecord.read(workspace, paths)
        for (path, text) in mine { try project.write(path, text) }
        XCTAssertEqual(DesignRecord.record(&project.session, workspace: workspace, before: before, paths: paths, note: "Changed text"), paths)
        try await ask(project, [add("again", "a", "b", "c", "d", "new")])
        XCTAssertEqual(project.session.detail, "Committed 2 files. a.txt, c.txt and new.txt stay out: they had other uncommitted changes."); XCTAssertEqual(try inHead(project), ["b.txt", "d.txt"])
    }

    /// A pull brings commits that are older than the request: they took nothing in, and what they changed is nobody's open change.
    func testAPullWhileItWorks() async throws {
        let project = try project()
        for name in ["a", "b"] { try project.write(name + ".txt", "1\n2\n3\n4\n5\n") }
        try project.commit("five lines"); try project.git("switch", "-q", "-c", "theirs")
        for name in ["a", "b"] { try project.write(name + ".txt", "theirs\n2\n3\n4\n5\n") }
        try project.git("-c", "alias.earlier=!GIT_COMMITTER_DATE='2026-01-01T00:00:00Z' git commit -q -a -m theirs", "earlier"); try project.git("switch", "-q", "main")
        try project.write("a.txt", "1\n2\n3\n4\n5\nmine\n")
        try await ask(project, [add("more", "a", "b"), shell("git stash -q; git merge -q theirs; git stash pop -q"), add("again", "a", "b")])
        XCTAssertEqual(project.session.detail, "Committed 1 file. a.txt stays out: it had other uncommitted changes.")
        XCTAssertEqual(try inHead(project), ["b.txt"]); XCTAssertEqual(try project.git("show", "HEAD:b.txt"), "theirs\n2\n3\n4\n5\nmore\nagain")
    }

    /// The new name of a file holds what was uncommitted in it.
    func testAFileThatTheRunMoves() async throws {
        let project = try project()
        try project.write("a.txt", "a\nmine\n"); try project.write("notes.txt", "mine\n")
        try await ask(project, [shell("mv a.txt moved.txt; mv notes.txt kept.txt; mv b.txt other.txt"), add("more", "moved", "other", "new")])
        XCTAssertEqual(project.session.detail, "Committed 3 files. a.txt, kept.txt and moved.txt stay out: they had other uncommitted changes.")
        XCTAssertEqual(try inHead(project), ["b.txt", "new.txt", "other.txt"])
    }

    /// Git may keep a file with other line endings, as a pointer, or in a form that only its filter can read.
    func testFilesThatGitKeepsInAnotherForm() async throws {
        let project = try project(), kept = project.base.appendingPathComponent("lfs").path, script = project.base.appendingPathComponent("clean.sh").path
        try "cat > '\(kept)'; hash=$( (sha256sum < '\(kept)' || shasum -a 256 < '\(kept)') 2>/dev/null | cut -c1-64); printf 'version https://git-lfs.github.com/spec/v1\\noid sha256:%s\\nsize %d\\n' $hash $(wc -c < '\(kept)')".write(toFile: script, atomically: true, encoding: .utf8)
        for (key, value) in [("core.autocrlf", "true"), ("filter.lfs.clean", "sh '\(script)'"), ("filter.turned.clean", "tr a-z n-za-m"), ("filter.turned.smudge", "tr a-z n-za-m")] { try project.git("config", key, value) }
        try project.write(".gitattributes", "*.png filter=lfs -text\n*.rot filter=turned\n")
        let names = ["1.png", "2.png", "1.rot", "2.rot", "1.md", "2.md"]
        for name in names { try project.write(name, "text\r\n"); try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -60)], ofItemAtPath: project.at(name).path) }
        try project.commit("more")
        XCTAssertTrue(try project.git("show", "HEAD:1.png").hasPrefix("version https://git-lfs")); XCTAssertEqual(try project.git("show", "HEAD:1.rot"), "grkg"); XCTAssertEqual(try project.git("cat-file", "-s", "HEAD:1.md"), "5")
        // You save the second one of each before Mason changes it, which only shows for a filter of its own when Mason had changed the file before.
        try await ask(project, [shell("echo more >> 2.rot"), shell("for f in *.png *.rot *.md; do printf 'more\\r\\n' >> $f; done")], acts: [2: { for name in ["2.png", "2.rot", "2.md"] { try $0.write(name, "text\r\nmine\r\n") } }])
        XCTAssertEqual(project.session.detail, "Committed 3 files. 2.md, 2.png and 2.rot stay out: they had other uncommitted changes."); XCTAssertEqual(try inHead(project), ["1.md", "1.png", "1.rot"])
        XCTAssertEqual(try project.git("show", "HEAD:1.rot"), "grkg\nzber"); XCTAssertTrue(try project.git("show", "HEAD:1.png").contains("oid sha256:" + sha256Hex(Data("text\r\nmore\r\n".utf8))))
    }

    func testTheFirstCommitOfARepository() async throws {
        func empty(git: Bool) throws -> RunProject {
            let new = try RunProject(git: git); made.append(new)
            try new.write("a.txt", "mine\n"); try new.write("b.txt", "mine\n"); new.session.commitAfterRun = true
            return new
        }
        let yours = try empty(git: true)
        try await ask(yours, [add("more", "a"), add("made", "made")])
        XCTAssertEqual(yours.session.detail, "Committed 1 file. a.txt stays out: it had other uncommitted changes."); XCTAssertEqual(try inHead(yours), ["made.txt"])
        XCTAssertEqual(try open(yours), ["?? a.txt", "?? b.txt"])
        // The model makes the first commit, of everything.
        let whole = try empty(git: true)
        try await ask(whole, [shell("git add -A; git commit -q -m first"), add("more", "a"), add("made", "made")])
        XCTAssertEqual(whole.session.detail, "Committed 2 files."); XCTAssertEqual(try whole.commits(), ["The files are ready now", "first"])
        // It makes the repository too: before that nothing was uncommitted.
        let new = try empty(git: false)
        try await ask(new, [shell("git init -q -b main; git config user.name Check; git config user.email check@localhost; git config commit.gpgsign false"), add("more", "a"), add("made", "made")])
        XCTAssertEqual(new.session.detail, "Committed 2 files."); XCTAssertEqual(try inHead(new), ["a.txt", "made.txt"]); XCTAssertEqual(try open(new), ["?? b.txt"])
    }

    func testTheFilesAreNamed() async throws {
        for (count, stay, only) in [(1, "f1.txt stays out: it", "f1.txt"), (2, "f1.txt and f2.txt stay out: they", "f1.txt and f2.txt"), (3, "f1.txt, f2.txt and f3.txt stay out: they", "f1.txt, f2.txt and f3.txt"),
                                    (5, "f1.txt, f2.txt and 3 more stay out: they", "f1.txt, f2.txt and 3 more")] {
            for more in [true, false] {
                let project = try project()
                for number in 1...count { try project.write("f\(number).txt", "mine\n") }
                try await ask(project, [shell("for f in f*.txt; do echo more >> $f; done" + (more ? "; echo more >> a.txt" : ""))])
                XCTAssertEqual(project.session.detail, more ? "Committed 1 file. \(stay) had other uncommitted changes." : "Not committed: \(only) had other uncommitted changes.")
                XCTAssertEqual(try project.commits().count, more ? 2 : 1)
            }
        }
        // By its path from the project, with nothing in it that a terminal would obey.
        let odd = try project()
        try odd.write("in/x\u{1B}[2Ky.txt", "mine\n")
        try await ask(odd, [shell("for f in in/*; do echo more >> \"$f\"; done")])
        XCTAssertEqual(odd.session.detail, "Not committed: in/x␛[2Ky.txt had other uncommitted changes.")
    }

    /// Git is asked when the request begins. Without an answer nobody knows whose changes there are.
    func testGitCannotSay() async throws {
        let project = try project(), index = project.at(".git/index")
        let good = try Data(contentsOf: index)
        try project.write(".git/index", "not an index")
        try await ask(project, [call("write_file", ["path": "a.txt", "content": "two\n"])], acts: [2: { _ in try good.write(to: index) }])
        XCTAssertEqual(project.session.detail, "Not committed: Git couldn't say which files had other changes."); XCTAssertEqual(try project.commits(), ["start"])
    }

    /// The names of files a request has nothing to do with do not make a session long, and do not leave this computer in a
    /// copy that is made for others.
    func testWhatASessionKeeps() async throws {
        let project = try project()
        try project.write("plans.txt", "one\n"); try project.commit("plans"); try project.write("plans.txt", "two\n"); try project.fill("pile", 3000)
        try await ask(project, [add("more", "a"), add("never", "a")], stop: 2)
        let file = try saved(project), text = try String(contentsOf: file, encoding: .utf8)
        XCTAssertFalse(text.contains("pile/"), "thousands of new files")
        for sanitize in [true, false] {
            let exported = try SessionTransfer.export(project.session, sanitize: sanitize)
            if sanitize { XCTAssertFalse(String(decoding: exported, as: UTF8.self).contains("plans.txt")) }
            let there = try SessionTransfer.importSession(exported, store: project.store, workspace: project.root.path)
            XCTAssertFalse(String(decoding: try JSONEncoder().encode(there), as: UTF8.self).contains("plans.txt"), "another project has other files")
        }
        try await ask(project, [add("more", "a", "b")])
        XCTAssertEqual(project.session.detail, "Committed 2 files.")
        try await ask(project, [add("more", "a", "b")])
        XCTAssertFalse(try String(contentsOf: saved(project), encoding: .utf8).components(separatedBy: "plans.txt").count > 2, "a request that is over only keeps the names of its own files")
    }
}
