import XCTest
@testable import MasonCore

/// Steps in the thread (docs/design/steps-and-rewind.md §2): one row per step under the "Worked …" line, opened in place.
final class StepsTests: XCTestCase {
    func call(_ tool: String, _ subject: String, _ result: String = "", _ state: Activity.State = .completed) -> Activity {
        Activity(tool: tool, subject: subject, state: state, result: result)
    }

    func testEachSceneIsOneRowWithAGlyphLabelAndDetail() {
        var page = call("check_page", "index.html")
        page.clicked = ["Next", "Reset", "Play"]
        let calls = [call("read_file", "index.html"), call("read_file", "README.md"), call("read_file", "package.json"),
                     call("write_file", "style.css"),
                     call("write_file", "index.html"), call("write_file", "atmosphere.html"),
                     call("run_shell", "npx html-validate *.html", "exit 0\nindex.html ✓\n5 files, 0 errors\n"),
                     page]
        let changes = [FileChange(path: "style.css", before: nil, after: (1...19).map { "line \($0)" }.joined(separator: "\n") + "\n"),
                       FileChange(path: "index.html", before: nil, after: "<p>home</p>\n"), FileChange(path: "atmosphere.html", before: nil, after: "<p>air</p>\n<p>sky</p>\n")]
        let rows = Steps.rows(calls, changes: changes)
        XCTAssertEqual(rows.map(\.label), ["Read 3 files", "Created 3 files", "Ran npx html-validate *.html", "Checked in a browser"])
        XCTAssertEqual(rows[0].glyph, "◔")
        XCTAssertEqual(rows[0].detail, "index.html, README.md, package.json")
        XCTAssertEqual(rows[1].figure, "+22")
        XCTAssertTrue(rows[1].figureIsAdded)
        XCTAssertEqual(rows[2].figure, "Finished")
        XCTAssertEqual(rows[3].figure, "1 page · 3 clicks tried · no errors")

        // Pages alone read as pages, without their extension.
        let pages = Steps.rows([call("write_file", "index.html"), call("write_file", "atmosphere.html")], changes: changes)
        XCTAssertEqual(pages[0].label, "Created 2 pages")
        XCTAssertEqual(pages[0].detail, "index, atmosphere")
        let one = Steps.rows([call("write_file", "style.css")], changes: changes)
        XCTAssertEqual(one[0].label, "Created style.css")
        XCTAssertEqual(Steps.rows([call("edit_file", "style.css")], changes: [FileChange(path: "style.css", before: "a\n", after: "b\n")])[0].label, "Edited style.css")
    }

    func testAnEditOpensOnItsFirstLinesThenSaysHowManyMore() {
        let after = (1...19).map { "line \($0)" }.joined(separator: "\n") + "\n"
        let changes = [FileChange(path: "style.css", before: nil, after: after)]
        let calls = [call("write_file", "style.css")]
        let row = Steps.rows(calls, changes: changes)[0]
        guard case let .diff(path, lines, more) = Steps.opened(row, calls, changes: changes) else { return XCTFail("an edit opens on its diff") }
        XCTAssertEqual(path, "style.css")
        XCTAssertEqual(lines.count, Steps.diffLines)
        XCTAssertEqual(lines.first?.text, "line 1")
        XCTAssertEqual(more, 19 - Steps.diffLines)
        guard case let .diff(_, all, none) = Steps.opened(row, calls, changes: changes, full: true) else { return XCTFail() }
        XCTAssertEqual(all.count, 19, "full step details shows every line")
        XCTAssertEqual(none, 0)
    }

    func testACommandOpensOnItsLineLastOutputAndStatus() {
        let output = "exit 2\n" + (1...30).map { "out \($0)" }.joined(separator: "\n") + "\n"
        let calls = [call("run_shell", "/usr/bin/npm test", output)]
        let row = Steps.rows(calls, changes: [])[0]
        XCTAssertEqual(row.figure, "Exit 2")
        XCTAssertTrue(row.failed)
        guard case let .command(line, shown, status, failed) = Steps.opened(row, calls, changes: []) else { return XCTFail() }
        XCTAssertEqual(line, "$ npm test")
        XCTAssertEqual(shown.count, Steps.outputLines)
        XCTAssertEqual(shown.last, "out 30")
        XCTAssertEqual(status, "Exit 2")
        XCTAssertTrue(failed)
        XCTAssertEqual(Steps.rows([call("run_shell", "npm test", "exit 0\nTests: 4 passed\n")], changes: [])[0].figure, "4 passed")
    }

    func testReadsAndPagesOpenOnWhatTheyLookedAt() {
        let calls = [call("read_file", "a.ts"), call("search_files", "TODO"), call("read_file", "a.ts")]
        XCTAssertEqual(Steps.opened(Steps.rows(calls, changes: [])[0], calls, changes: []), .reads(["a.ts", "Searched “TODO”"]))
        var bad = call("check_page", "about.html", "Script error on line 3", .failed)
        bad.clicked = ["Menu"]
        let pageCalls = [call("check_page", "index.html"), bad]
        let row = Steps.rows(pageCalls, changes: [])[0]
        XCTAssertEqual(row.figure, "2 pages · 1 click tried · 1 error")
        guard case let .page(lines) = Steps.opened(row, pageCalls, changes: []) else { return XCTFail() }
        XCTAssertEqual(lines, ["index.html", "about.html · clicked Menu · Script error on line 3", "2 pages · 1 click tried · 1 error"])
    }

    func testEntriesKeepWhatTheModelSaidBetweenSteps() {
        let calls = [call("read_file", "a"), call("edit_file", "a")]
        var turn = Turn(request: "Fix", firstActivity: 10)
        turn.thought = 3
        turn.notes = [TurnNote(at: 11, text: "Now the fix."), TurnNote(at: 12, text: "Done.")]
        let entries = Steps.entries(turn, activities: calls)
        XCTAssertEqual(entries.count, 5)
        XCTAssertEqual(entries[0], .thought(3))
        if case .step(let row) = entries[1] { XCTAssertEqual(row.kind, .read) } else { XCTFail() }
        XCTAssertEqual(entries[2], .note("Now the fix."))
        XCTAssertEqual(entries[4], .note("Done."))
    }

    func testWordsSharedWithTheCardAndHelpers() {
        XCTAssertEqual(Steps.sentence("suggest note"), "Suggest note")
        XCTAssertEqual(Steps.sentence(""), "")
        XCTAssertEqual(Steps.lineCount(""), 0)
        XCTAssertEqual(Steps.lineCount("one\ntwo\n"), 2)
        XCTAssertEqual(Steps.lineCount("one\ntwo"), 2)
        XCTAssertFalse(Steps.commandFailed(call("run_shell", "npm test", "exit 0\nTests: 4 passed\n")))
        XCTAssertTrue(Steps.commandFailed(call("run_shell", "npm test", "exit 1\n")))
        XCTAssertTrue(Steps.commandFailed(call("run_shell", "npm test", "exit 0\n2 failed, 3 passed\n")))
        XCTAssertTrue(Steps.commandFailed(call("run_shell", "npm test", "", .denied)))
    }

    func testSessionChipsShowAnOpenPullRequestAndRunningTasks() {
        var draft = DeliveryDraft(id: "1", workspace: "/p", base: "main", baseCommit: "a", commit: "b", title: "t", body: "", repository: "o/n", branch: "x", paths: [], url: nil)
        XCTAssertNil(SessionChips.pullRequest(nil))
        XCTAssertNil(SessionChips.pullRequest(draft), "a draft that was never published has no pull request")
        draft.url = "  "
        XCTAssertNil(SessionChips.pullRequest(draft))
        draft.url = "https://github.com/o/n/pull/7"
        XCTAssertEqual(SessionChips.pullRequest(draft), "https://github.com/o/n/pull/7")
        func status(_ state: String) -> TaskStatus { TaskStatus(state: state, detail: "", pid: 0, started: Date(), session: nil, approval: nil) }
        let active = SessionChips.activeTasks([status("Running"), status("Completed"), status("Waiting for approval"), status("Failed"), status("Starting")])
        XCTAssertEqual(active, 3)
        XCTAssertEqual(SessionChips.backgroundLabel(active), "3 background")
        XCTAssertNil(SessionChips.backgroundLabel(0))
    }
}

/// Changes: This run · Whole session · Not committed, and a session saved with the Moments panel.
final class ChangesFilterTests: XCTestCase {
    func file(_ path: String, _ turn: UUID, _ state: Keeping.State = .open) -> Keeping.File {
        Keeping.File(path: path, turn: turn, state: state, created: false, deleted: false, opaque: false, before: "a", current: "b", added: 1, removed: 1)
    }

    func testTheFiltersPickTheLatestRunOrEverything() {
        var session = Session(workspace: "/tmp/p")
        var first = Turn(request: "Lets build a 5 page website")
        first.changes = ["index.html", "a.html", "b.html", "c.html", "d.html", "style.css"].map { FileChange(path: $0, before: nil, after: "x\n") }
        var second = Turn(request: "Make the atmosphere slider bigger and add a reset button on biosphere")
        second.changes = [FileChange(path: "atmosphere.html", before: "a\n", after: "b\n"), FileChange(path: "biosphere.html", before: "a\n", after: "b\n")]
        session.turns = [first, second]
        let all = first.changes.map { file($0.path, first.id, .kept) } + second.changes.map { file($0.path, second.id) }
        XCTAssertEqual(ChangesFilter.preferred(session), .thisRun)
        let shown = ChangesFilter.files(all, filter: .thisRun, session: session)
        XCTAssertEqual(shown.map(\.path), ["atmosphere.html", "biosphere.html"])
        XCTAssertEqual(ChangesFilter.files(all, filter: .wholeSession, session: session).count, 8)
        XCTAssertEqual(ChangesFilter.files(all, filter: .notCommitted, session: session, uncommitted: ["style.css"]).map(\.path), ["style.css"])
        XCTAssertEqual(ChangesFilter.caption(session, filter: .thisRun, count: 2), "From “Make the atmosphere slider bigger and ad…” · 2 files")
        XCTAssertEqual(ChangesFilter.footer(session, filter: .thisRun, all: all, shown: shown),
                       "2 to go. The 6 files from the first run were kept earlier — see them under Whole session.")
        XCTAssertEqual(ChangesFilter.thisRun.undoTitle, "Undo these")
        XCTAssertEqual(ChangesFilter.wholeSession.keepTitle, "Keep all")
        XCTAssertEqual(ChangesFilter.offered(git: false), [.thisRun, .wholeSession])
        XCTAssertEqual(ChangesFilter.offered(git: true).map(\.title), ["This run", "Whole session", "Not committed"])

        session.turns.append(Turn(request: "Why?"))
        XCTAssertEqual(ChangesFilter.preferred(session), .wholeSession, "a request that changed nothing opens on the whole session")
    }

    func testASessionSavedWithTheMomentsPanelOpensOnChanges() {
        XCTAssertEqual(SidePanelChoice.migrate("moments"), "changes")
        XCTAssertEqual(SidePanelChoice.migrate("moment"), "changes")
        XCTAssertEqual(SidePanelChoice.migrate("activity"), "changes")
        XCTAssertEqual(SidePanelChoice.migrate(nil), "changes")
        XCTAssertEqual(SidePanelChoice.migrate("files"), "files")
        XCTAssertEqual(SidePanelChoice.migrate("website"), "website")
    }
}

/// Rewind to here on a three-request session: files back, replies removed, a file changed by hand left alone.
final class RewindTests: XCTestCase {
    func reply(_ name: String, _ arguments: [String: String]) -> ModelReply {
        let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments, options: [.sortedKeys]), as: UTF8.self)
        return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
    }

    func fixture() async throws -> (base: URL, folder: URL, store: SessionStore, session: Session) {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-rewind-" + UUID().uuidString)
        let folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "start\n".write(to: folder.appendingPathComponent("a.txt"), atomically: true, encoding: .utf8)
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        var session = try store.create(workspace: folder.path, permission: .auto)
        let model = ScriptedModel([reply("write_file", ["path": "a.txt", "content": "one\n"]), ModelReply(text: "Changed a."),
                                   reply("write_file", ["path": "b.txt", "content": "two\nlines\n"]), ModelReply(text: "Made b."),
                                   reply("write_file", ["path": "a.txt", "content": "three\n"]), ModelReply(text: "Changed a again.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Change a")
        await agent.run(&session, request: "Make b")
        await agent.run(&session, request: "Change a again")
        XCTAssertEqual(session.turns.count, 3)
        return (base, folder, store, session)
    }

    func read(_ folder: URL, _ name: String) -> String? { try? String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8) }

    func testThePlanCountsFilesAndReplies() async throws {
        let (base, _, _, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        let plan = try XCTUnwrap(Rewind.plan(session, turn: 1))
        XCTAssertEqual(plan.files.map(\.path), ["b.txt", "a.txt"])
        XCTAssertEqual(plan.files[0].removed, 2, "b.txt's two lines go")
        XCTAssertEqual(plan.replies, 2)
        XCTAssertEqual(plan.detail(.both), "Undo 2 files and remove 2 replies")
        XCTAssertEqual(plan.line, "“Make b” and everything after it.")
        XCTAssertNil(Rewind.plan(session, turn: 5))
        XCTAssertEqual(Rewind.list(session).map(\.files), ["1 file", "1 file", "1 file"])
    }

    func testFilesAndConversation() async throws {
        var (base, folder, store, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        let result = try Rewind.apply(&session, turn: 1, choice: .both, store: store)
        XCTAssertEqual(result.request, "Make b")
        XCTAssertEqual(Set(result.restored), ["a.txt", "b.txt"])
        XCTAssertEqual(read(folder, "a.txt"), "one\n", "a.txt is back to how it was before “Make b”")
        XCTAssertNil(read(folder, "b.txt"), "a file the rewound run created is gone")
        XCTAssertEqual(session.turns.map(\.request), ["Change a"])
        XCTAssertEqual(session.messages.filter { $0.role == "user" }.count, 1, "the model's context loses the later requests too")
        XCTAssertEqual(session.activities.count, 1)
        XCTAssertEqual(Rewind.summary(result, choice: .both), "Put back 2 files and removed 2 replies.")
        XCTAssertEqual(store.reload(session.id)?.turns.count, 1, "the rewind is saved")
    }

    func testFilesOnlyKeepsTheConversation() async throws {
        var (base, folder, store, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        session.ask = OpenAsk(question: "Which colour?", options: ["Red", "Blue"])
        let result = try Rewind.apply(&session, turn: 1, choice: .files, store: store)
        XCTAssertNotNil(session.ask, "the conversation stays, and its question with it")
        XCTAssertEqual(read(folder, "a.txt"), "one\n")
        XCTAssertNil(read(folder, "b.txt"))
        XCTAssertEqual(session.turns.count, 3)
        XCTAssertEqual(session.turns.map(\.undone), [false, true, true])
        XCTAssertEqual(result.removedReplies, 0)
    }

    func testConversationOnlyKeepsTheFiles() async throws {
        var (base, folder, store, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        session.ask = OpenAsk(question: "Which colour?", options: ["Red", "Blue"])
        let result = try Rewind.apply(&session, turn: 2, choice: .conversation, store: store)
        XCTAssertNil(session.ask, "the question leaves with the request it was asked in")
        XCTAssertEqual(read(folder, "a.txt"), "three\n")
        XCTAssertEqual(read(folder, "b.txt"), "two\nlines\n")
        XCTAssertEqual(session.turns.map(\.request), ["Change a", "Make b"])
        XCTAssertEqual(result.removedReplies, 1)
        XCTAssertTrue(result.restored.isEmpty)
        XCTAssertNotNil(session.pendingNote, "the model is told the files were kept as they are")
    }

    func testAFileChangedByHandIsLeftAloneAndNamed() async throws {
        var (base, folder, store, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        try "edited by hand\n".write(to: folder.appendingPathComponent("b.txt"), atomically: true, encoding: .utf8)
        let result = try Rewind.apply(&session, turn: 0, choice: .both, store: store)
        XCTAssertEqual(result.skipped, ["b.txt"])
        XCTAssertEqual(read(folder, "b.txt"), "edited by hand\n")
        XCTAssertEqual(read(folder, "a.txt"), "start\n")
        XCTAssertTrue(session.turns.isEmpty)
        XCTAssertTrue(Rewind.summary(result, choice: .both).contains("b.txt changed after Mason edited it"))
    }

    func testKeepTheseAndUndoTheseActOnTheLatestRunsFiles() async throws {
        var (base, folder, store, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        let latest = ChangesFilter.latestPaths(session)
        XCTAssertEqual(latest, ["a.txt"])
        let undone = try Keeping.undo(&session, paths: latest, store: store)
        XCTAssertEqual(undone.done, ["a.txt"])
        XCTAssertEqual(read(folder, "a.txt"), "start\n", "Undo file puts it back as it was before the session")
        XCTAssertEqual(read(folder, "b.txt"), "two\nlines\n", "files outside this run are left alone")
        let kept = try Keeping.keep(&session, paths: ["b.txt"], store: store)
        XCTAssertEqual(kept.done, ["b.txt"])
        let states = Dictionary(uniqueKeysWithValues: Keeping.files(session, workspace: nil).map { ($0.path, $0.state) })
        XCTAssertEqual(states["a.txt"], .undone)
        XCTAssertEqual(states["b.txt"], .kept)
    }

    func testRefusedWhileARunGoes() async throws {
        var (base, _, store, session) = try await fixture()
        defer { try? FileManager.default.removeItem(at: base) }
        session.state = "Running"
        XCTAssertThrowsError(try Rewind.apply(&session, turn: 0, choice: .both, store: store))
        XCTAssertEqual(RewindChoice.parse("f"), .files)
        XCTAssertEqual(RewindChoice.parse("conversation"), .conversation)
        XCTAssertEqual(RewindChoice.parse(""), .both)
        XCTAssertNil(RewindChoice.parse("maybe"))
    }
}
