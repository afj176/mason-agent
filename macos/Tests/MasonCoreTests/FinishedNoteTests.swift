import XCTest
@testable import MasonCore

/// What became of "Also commit after each run" can still be read when the run has ended: the terminal says it under "Done",
/// the app after the run's result, and mason exec in its last line (docs/design/review-fixes.md §3).
final class FinishedNoteTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    /// A project with two files, and with "Also commit after each run" on.
    private func project(git: Bool = true) throws -> RunProject {
        let new = try RunProject(git: git); made.append(new)
        new.session.commitAfterRun = true
        try new.write("a.txt", "one\n"); try new.write("b.txt", "bee\n")
        if git { try new.commit("start") }
        return new
    }
    /// It changes one of them and makes a third.
    private let steps = [call("read_file", ["path": "a.txt"]), call("edit_file", ["path": "a.txt", "old_text": "one", "new_text": "two"]), call("write_file", ["path": "made.txt", "content": "made\n"])]

    func testWhatWasCommittedOrWhyNothingWas() async throws {
        /// `words` are what it says; `before` and `meanwhile` are what the user does before the run and just before it ends.
        func check(_ name: String, _ words: String, git: Bool = true, steps: [ModelReply]? = nil, before: (RunProject) throws -> Void = { _ in }, meanwhile: @escaping (RunProject) -> Void = { _ in }, line: UInt = #line) async throws {
            let project = try project(git: git)
            try before(project)
            await project.run("Change them", steps ?? self.steps, last: { meanwhile(project) }, line: line)
            XCTAssertEqual(project.session.detail, words, name, line: line)
            XCTAssertEqual(project.said.last, words, name + ": while it runs too", line: line)
            XCTAssertEqual(project.session.finishedNote, words, name, line: line)
            try project.store.flush(project.session.id)
            XCTAssertEqual(try SessionStore(home: project.home).open(project.session.id)?.finishedNote, words, name + ": it is saved", line: line)
        }
        try await check("both files", "Committed 2 files.")
        try await check("no repository", "Not committed: this project isn't a Git repository.", git: false)
        try await check("a merge that is not finished", "Not committed: a merge or rebase is not finished yet.", before: {
            try $0.git("switch", "-q", "-c", "other"); try $0.write("other.txt", "other\n"); try $0.commit("other"); try $0.git("switch", "-q", "main")
            try $0.write("c.txt", "sea\n"); try $0.commit("main"); try $0.git("merge", "-q", "--no-commit", "other")
        })
        // Git explains this in ten lines. The last one is the reason.
        try await check("Git refuses", "Couldn't commit: fatal: empty ident name (for <check@localhost>) not allowed", before: { try $0.git("config", "user.name", "") })
        try await check("a change of yours from before", "Committed 1 file. a.txt stays out: it had other uncommitted changes.", before: { try $0.write("a.txt", "one\nmine\n") })
        try await check("a change you make after the last step", "Committed 2 files.", meanwhile: { try? $0.write("a.txt", "my own\n") })
        try await check("only such a file", "Not committed: a.txt had other uncommitted changes.", steps: Array(steps.prefix(2)), before: { try $0.write("a.txt", "one\nmine\n") })
    }

    /// The commit waits for the project's own check.
    func testACheckThatDidNotPass() async throws {
        for (trusted, command, check, words) in [(false, "true", "not run", "Not committed: the project's check was not run."), (true, "exit 1", "failed", "Not committed: the project's check did not pass."),
                                                 (true, "echo more >> b.txt", "stale or incomplete", "Not committed: files changed after the project's check."), (true, "true", "passed", "Committed 2 files.")] {
            let project = try project()
            try project.write("mason.workflows.json", #"{"version":1,"workflows":{"gate":{"executable":"sh","arguments":["-c","\#(command)"],"beforeVerify":true}}}"#); try project.commit("the check")
            if trusted { _ = try Policies.command("hooks on", workspace: Workspace(path: project.root.path), home: project.home); Trust.trust(project.root.path, home: project.home) }
            let agent = Agent(store: project.store, model: ScriptedModel(steps + [ModelReply(text: "Done."), ModelReply(text: "It does not pass.")]), approve: { _ in true }, emit: { _ in })
            agent.hooksNeedSandbox = false
            await agent.run(&project.session, request: "Change them")
            XCTAssertEqual(project.session.verification, "Project verification " + check)
            XCTAssertEqual(project.session.detail, "Project verification " + check + " " + words)
            XCTAssertEqual(project.session.finishedNote, words, "the check has its own place")
            XCTAssertEqual(try project.commits().count, check == "passed" ? 3 : 2)
        }
        // A file that stays out needs no check, and when nothing is left to commit there is nothing to say about one.
        for (name, before, steps, words) in [("a.txt had changes of yours", "one\nmine\n", self.steps, "Committed 1 file. a.txt stays out: it had other uncommitted changes."), ("the model committed", "one\n", self.steps + [shell("git add -A; git commit -q -m mine")], "")] {
            let project = try project(), passes = !words.isEmpty
            try project.write("mason.workflows.json", #"{"version":1,"workflows":{"gate":{"executable":"sh","arguments":["-c","\#(passes ? "true" : "exit 1")"],"beforeVerify":true}}}"#); try project.commit("the check"); try project.write("a.txt", before)
            _ = try Policies.command("hooks on", workspace: Workspace(path: project.root.path), home: project.home); Trust.trust(project.root.path, home: project.home)
            let model = ScriptedModel(steps + [ModelReply(text: "Done."), ModelReply(text: "It does not pass.")]), agent = Agent(store: project.store, model: model, approve: { _ in true }, emit: { _ in })
            model.onRequest = { if passes, $0 == steps.count + 1 { try? project.write("a.txt", "saved after the last step\n") } }
            agent.hooksNeedSandbox = false
            await agent.run(&project.session, request: "Change them")
            XCTAssertEqual(project.session.finishedNote, words, name + ": " + project.session.detail)
        }
    }

    func testAJSONFileThatTheRunBroke() async throws {
        let project = try project()
        await project.run("Write it", [call("write_file", ["path": "broken.json", "content": "{"]), ModelReply(text: "Done.")], answer: "It stays broken.")
        XCTAssertEqual(project.session.finishedNote, "Not committed: a JSON file the run changed can't be read."); XCTAssertEqual(try project.commits(), ["start"])
    }

    /// The model's last answer is there, and only the commit was still to be made.
    func testARequestThatEndsWhileItFinishes() async throws {
        for limit in [false, true] {
            let project = try project()
            try project.write("own hooks/pre-commit", "#!/bin/sh\necho $$ > '\(project.base.path)/new'; mv '\(project.base.path)/new' '\(project.base.path)/committing'\nexec sleep 30\n"); try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: project.at("own hooks/pre-commit").path)
            let hooks = project.base.appendingPathComponent("own hooks"), own = project.base.appendingPathComponent("own.gitconfig"), before = ProcessInfo.processInfo.environment["GIT_CONFIG_GLOBAL"]
            try FileManager.default.moveItem(at: project.at("own hooks"), to: hooks); try Data("[core]\n\thooksPath = \(hooks.path)\n".utf8).write(to: own)
            setenv("GIT_CONFIG_GLOBAL", own.path, 1); defer { if let before { setenv("GIT_CONFIG_GLOBAL", before, 1) } else { unsetenv("GIT_CONFIG_GLOBAL") } }
            let agent = Agent(store: project.store, model: ScriptedModel(steps + [ModelReply(text: "Done.")]), approve: { _ in true }, emit: { _ in })
            if limit { agent.timeLimit = 4 }
            let watch = Task { while !FileManager.default.fileExists(atPath: project.base.appendingPathComponent("committing").path) { try await Task.sleep(nanoseconds: 20_000_000) }; if !limit { agent.stopTurn() } }
            defer { watch.cancel() }
            await agent.run(&project.session, request: "Change them")
            XCTAssertEqual(project.session.state, "Completed"); XCTAssertEqual(project.session.finishedNote, limit ? "Couldn't commit: the request reached its time limit." : "Not committed: you stopped the run.")
            XCTAssertEqual(try project.commits(), ["start"])
            let hook = Int32(try String(contentsOf: project.base.appendingPathComponent("committing"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines))
            for _ in 0..<100 where kill(try XCTUnwrap(hook), 0) == 0 { usleep(50_000) }
            XCTAssertNotEqual(kill(try XCTUnwrap(hook), 0), 0, "the user's hook ends with the commit")
        }
    }

    func testOnlyWhatIsNotSaidAnywhereElse() throws {
        var session = try project().session
        session.state = "Completed"; session.ending = RunEnding(code: "done"); session.verification = "Project verification passed"
        for (detail, note) in [("", ""), ("Project verification passed", ""), (Agent.cutShortNote, ""), (Agent.cutShortNote + " Project verification passed", ""),
                               (Agent.cutShortNote + " Project verification passed Committed 1 file.", "Committed 1 file."), ("Couldn't commit: no \u{1B}[2Kname", "Couldn't commit: no ␛[2Kname")] {
            session.detail = detail
            XCTAssertEqual(session.finishedNote, note, detail)
        }
        // One that ended in another way says why in a place of its own.
        for (state, code, detail) in [("Stopped", "stopped", "Stopped. Completed edits are kept."), ("Needs your answer", "question", "Mason asked a question. Reply to continue."), ("Failed", "failed", "No.")] {
            session.state = state; session.ending = RunEnding(code: code); session.detail = detail
            XCTAssertEqual(session.finishedNote, "", state)
        }
    }

    func testExecSaysItInItsLastLine() async throws {
        for (name, words) in [("Check", "Committed 2 files."), ("", "Couldn't commit: fatal: empty ident name (for <check@localhost>) not allowed")] {
            let project = try project()
            try project.git("config", "user.name", name)
            try ChangesDefaults(commit: true).save(home: project.home)
            var lines: [String] = []
            let code = await ScriptOperations.run(["exec", "--workspace", project.root.path, "--edits", "--profile", project.base.appendingPathComponent("runs").path, "--prompt", "Change them"],
                                                  home: project.home, model: ScriptedModel(steps + [ModelReply(text: "Done.")])) { lines.append($0) }
            XCTAssertEqual(code, 0, lines.joined(separator: "\n"))
            let last = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data((lines.last ?? "").utf8)) as? [String: Any]), data = last["data"] as? [String: Any]
            XCTAssertEqual(last["type"] as? String, "run.finished")
            XCTAssertEqual(data?["detail"] as? String, words)
        }
    }
}
