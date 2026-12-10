import XCTest
@testable import MasonCore

/// docs/design/thread-first.md §4–5: the result card for a run that changed files, keeping and undoing a file or a
/// part of one, the mode for changes and the folded "Worked" line. Mirrors the Windows and Linux checks of the same names.
final class ThreadFirstTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-tf-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n".write(to: folder.appendingPathComponent("list.txt"), atomically: true, encoding: .utf8)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission = .workspaceEdits) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: folder.path).root.path, permission: permission))
    }

    func read(_ name: String) -> String? { try? String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8) }

    /// A finished run that changed list.txt and created page.html.
    func ranOnce(_ store: SessionStore, _ session: inout Session) async throws {
        let model = ScriptedModel([
            call("edit_file", ["path": "list.txt", "old_text": "two\n", "new_text": "TWO\n"]),
            call("edit_file", ["path": "list.txt", "old_text": "nine\n", "new_text": "NINE\nnine and a half\n"]),
            call("write_file", ["path": "page.html", "content": "<h1>Hi</h1>\n"]),
            ModelReply(text: "Done."),
        ])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Change the list and add a page")
    }

    // MARK: changed files on the card (rich-replies.md §7)

    func testResultCardListsEachChangedFileWithItsSizeAndHowOpenShowsIt() throws {
        var turn = Turn(request: "Change the list and add a page")
        turn.changes = [
            FileChange(path: "list.txt", before: "one\ntwo\n", after: "one\nTWO\nthree\n"),
            FileChange(path: "site/index.HTML", before: nil, after: "<h1>Hi</h1>\n"),
            FileChange(path: "logo.png", before: nil, after: "", afterBlob: "abc"),
            FileChange(path: "old.txt", before: "gone\n", after: "", afterMissing: true),
        ]
        let card = try XCTUnwrap(RunCard.build(turn: turn, mode: .review))
        XCTAssertEqual(card.changed.map(\.path), ["list.txt", "site/index.HTML", "logo.png", "old.txt"])
        XCTAssertEqual(card.changed[0].added, 2); XCTAssertEqual(card.changed[0].removed, 1)
        XCTAssertFalse(card.changed[0].isPage)
        XCTAssertTrue(card.changed[1].isPage, "a page opens in Preview")
        XCTAssertTrue(card.changed[2].opaque, "no size for a binary file")
        XCTAssertTrue(card.changed[3].deleted, "a deleted file has nothing to open")
        XCTAssertEqual(card.changed.map(\.added).reduce(0, +), card.added)
        XCTAssertEqual(card.changed.map(\.removed).reduce(0, +), card.removed)
        // The first three files, then "1 more file", which opens the Changes panel.
        XCTAssertEqual(RunCard.listedFiles, 3)
        XCTAssertEqual(card.moreText, "1 more file")
        XCTAssertEqual(card.page, "site/index.HTML", "a changed page is the one Open preview shows")

        turn.undone = true
        XCTAssertNil(RunCard.build(turn: turn, mode: .review), "an undone run has no card")
    }

    // MARK: the card says only what changed

    func testTheCardHeadlineOnlyDescribesTheChanges() throws {
        var turn = Turn(request: "Make a page with a button")
        turn.changes = [FileChange(path: "index.html", before: nil, after: "<button>Add</button>\n")]
        let review = try XCTUnwrap(RunCard.build(turn: turn, mode: .review))
        XCTAssertEqual(review.state, .review)
        XCTAssertEqual(review.headline, "Ready to review")
        XCTAssertEqual(review.actions, [.reviewChanges, .keepAll, .undoAll, .commit, .openPreview], "a run that changed a page offers Open preview")
        XCTAssertEqual(review.primary, .reviewChanges)
        XCTAssertEqual(review.filesText, "1 file changed +1 −0")
        XCTAssertEqual(review.page, "index.html")
        XCTAssertEqual(review.pose, .readyToReview)
        XCTAssertEqual(review.text(), "Ready to review  ·  1 file changed +1 −0")
        let kept = try XCTUnwrap(RunCard.build(turn: turn, mode: .keep))
        XCTAssertEqual(kept.state, .kept)
        XCTAssertEqual(kept.headline, "Kept 1 file")
        XCTAssertEqual(kept.actions, [.seeChanges, .undoRun, .openPreview])
        XCTAssertNil(kept.primary)
        XCTAssertEqual(kept.text(), "Kept 1 file  ·  1 file changed +1 −0")

        turn.changes = [FileChange(path: "a.txt", before: nil, after: "a\n"), FileChange(path: "b.txt", before: nil, after: "b\n")]
        XCTAssertEqual(RunCard.build(turn: turn, mode: .review)?.actions, [.reviewChanges, .keepAll, .undoAll, .commit], "no page, so no Open preview")
        XCTAssertEqual(RunCard.build(turn: turn, mode: .keep)?.headline, "Kept 2 files")
        XCTAssertEqual(RunCard.Action.allCases.map(\.title), ["See changes", "Undo run", "Review changes", "Keep all", "Undo all", "Commit…", "Open preview"])
    }

    func testARunThatChangedNothingEndsWithTheReplyAlone() {
        XCTAssertNil(RunCard.build(turn: Turn(request: "What does this do?"), mode: .review), "no files changed: no card")
        // A file written and put back as it was is not a change.
        var back = Turn(request: "Try it")
        back.changes = [FileChange(path: "a.txt", before: "a\n", after: "a\n")]
        XCTAssertNil(RunCard.build(turn: back, mode: .keep))
    }

    // MARK: the folded line

    func testWorkLineSaysWhatTheRunDid() {
        var turn = Turn(request: "x")
        turn.started = Date(timeIntervalSince1970: 0); turn.finished = Date(timeIntervalSince1970: 72)
        turn.changes = (1...6).map { FileChange(path: "p\($0).html", before: nil, after: "x") }
        let activities = [Activity(tool: "run_shell", subject: "ls", state: .completed, result: ""), Activity(tool: "check_page", subject: "p1.html", state: .completed, result: "PASSED")]
        XCTAssertEqual(WorkLine.text(turn: turn, activities: activities), "Worked 1m 12s · created 6 files · ran 1 command · checked in a browser")
        XCTAssertEqual(WorkLine.duration(45), "45s")
        XCTAssertEqual(WorkLine.duration(3780), "1h 3m")
    }

    // MARK: keeping and undoing

    func testKeepAndUndoAFileWithItsChangedSinceSafety() async throws {
        var (store, session) = try session()
        ChangesMode.apply(.review, to: &session)
        try await ranOnce(store, &session)
        XCTAssertEqual(session.turns[0].changes.map(\.path).sorted(), ["list.txt", "page.html"])
        XCTAssertTrue(Keeping.needsReview(session), "review when done leaves files to decide")
        let workspace = try Workspace(path: folder.path)
        var files = Keeping.files(session, workspace: workspace)
        XCTAssertEqual(files.map(\.state), [.open, .open])
        XCTAssertEqual(Keeping.tally(files), "2 to go. Nothing is final until you commit.")

        // Keep: nothing on disk changes.
        let before = read("list.txt")
        _ = try Keeping.keep(&session, path: "list.txt", store: store)
        XCTAssertEqual(read("list.txt"), before)
        // Undo a created file: it is deleted.
        let undone = try Keeping.undo(&session, path: "page.html", store: store)
        XCTAssertEqual(undone.done, ["page.html"])
        XCTAssertNil(read("page.html"))
        files = Keeping.files(session, workspace: workspace)
        XCTAssertEqual(files.map(\.state), [.kept, .undone])
        XCTAssertEqual(Keeping.tally(files), "1 kept · 1 undone. Nothing is final until you commit.")
        XCTAssertFalse(Keeping.needsReview(session))
        // Decisions are saved with the session.
        XCTAssertEqual(try SessionStore(home: home).sessions.first { $0.id == session.id }?.decisions?.count, 2)

        // A file the user changed after Mason is a conflict and is left alone.
        try "mine\n".write(to: folder.appendingPathComponent("list.txt"), atomically: true, encoding: .utf8)
        let conflict = try Keeping.undo(&session, path: "list.txt", store: store)
        XCTAssertEqual(conflict.conflicts, ["list.txt"])
        XCTAssertEqual(conflict.message, "list.txt changed after Mason edited it, so it was left as it is.")
        XCTAssertEqual(read("list.txt"), "mine\n")
    }

    func testUndoOnePartOfAFile() async throws {
        var (store, session) = try session()
        try await ranOnce(store, &session)
        let workspace = try Workspace(path: folder.path)
        let file = try XCTUnwrap(Keeping.files(session, workspace: workspace).first { $0.path == "list.txt" })
        let parts = Keeping.hunks(before: file.before, current: try XCTUnwrap(file.current))
        XCTAssertEqual(parts.count, 2)
        XCTAssertEqual(parts[0].label, "Changed lines · line 2")
        XCTAssertEqual(parts[1].label, "Changed lines · lines 9–10")
        let outcome = try Keeping.undoPart(&session, path: "list.txt", hunk: parts[1], store: store)
        XCTAssertEqual(outcome.done, ["list.txt"])
        XCTAssertEqual(read("list.txt"), "one\nTWO\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n")
        // A part that is no longer there is refused.
        let stale = try Keeping.undoPart(&session, path: "list.txt", hunk: parts[1], store: store)
        XCTAssertEqual(stale.conflicts, ["list.txt"])
        // Undoing the whole run afterwards still matches the file and puts everything back.
        let run = try Agent.undoRun(&session, turn: session.turns[0].id, store: store)
        XCTAssertEqual(Set(run?.restored ?? []), ["list.txt", "page.html"])
        XCTAssertTrue(run?.skipped.isEmpty ?? false)
        XCTAssertEqual(read("list.txt"), "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n")
        XCTAssertNil(read("page.html"))
    }

    /// A part is named for what it is, with the same words as Linux: `<what it is> · lines a–b`.
    func testPartsAreNamedForWhatTheyAre() {
        let before = "def add(a, b):\n    return a+b\n\n\n\n\n\ndef greet():\n    return 'hello'\n"
        let after = "def add(a, b):\n    return a + b\n\n\n\n\n\ndef greet():\n    return 'hi'\n"
        XCTAssertEqual(Keeping.hunks(before: before, current: after).map(\.label), ["Function add · line 2", "Function greet · line 9"])
        XCTAssertEqual(Keeping.whatPart(added: ["<h2 class=\"t\">Water cycle</h2>"], removed: [], above: []), "Heading “Water cycle”")
        XCTAssertEqual(Keeping.whatPart(added: ["  <canvas width=\"400\"></canvas>"], removed: [], above: []), "The <canvas> element")
        XCTAssertEqual(Keeping.whatPart(added: [".nav a {"], removed: [], above: []), "Style .nav a")
        XCTAssertEqual(Keeping.whatPart(added: [], removed: ["plain words"], above: []), "Removed lines")
        XCTAssertEqual(Keeping.whatPart(added: ["x"], removed: ["y"], above: ["top level"]), "Changed lines")
    }

    func testUndoAllAndKeepAllAndARevertKeepsLineEndings() async throws {
        var (store, session) = try session()
        try await ranOnce(store, &session)
        let kept = try Keeping.keepAll(&session, store: store)
        XCTAssertEqual(kept.message, "Kept 2 files. Nothing is final until you commit.")
        let all = try Keeping.undoAll(&session, store: store)
        XCTAssertEqual(all.message, "Put back 2 files.")
        XCTAssertNil(read("page.html"))
        // An undone file that the whole-run undo meets again is counted as put back, not as a conflict.
        let run = try Agent.undoRun(&session, turn: session.turns[0].id, store: store)
        XCTAssertTrue(run?.skipped.isEmpty ?? false)

        XCTAssertEqual(Keeping.revert(before: "a\r\nb\r\n", current: "a\r\nB\r\nc\r\n", hunk: 0), "a\r\nb\r\n")
        XCTAssertEqual(Keeping.revert(before: "a\nb\n", current: "x\na\nb\ny\n", hunk: 1), "x\na\nb\n")
    }

    // MARK: when Mason changes files

    func testReviewSwitchLeavesTheAccessLevelAlone() throws {
        var (_, session) = try session(.reviewEdits)
        XCTAssertEqual(session.changes, .keep, "a session that never chose keeps automatically while it asks before each edit, as before")
        XCTAssertTrue(session.reviewsWhenDone(ChangesDefaults()), "the switch of a session that never chose is the Settings default, whatever the level")
        XCTAssertFalse(session.reviewsWhenDone(ChangesDefaults(mode: .keep)))
        ChangesMode.apply(.review, to: &session)
        XCTAssertEqual(session.permission, .reviewEdits, "the switch leaves Ask before changes as it is")
        XCTAssertEqual(session.changes, .review)
        XCTAssertTrue(session.reviewsWhenDone(ChangesDefaults(mode: .keep)), "the session's own choice wins over Settings")
        ChangesMode.apply(.keep, to: &session)
        XCTAssertEqual(session.permission, .reviewEdits)
        XCTAssertEqual(session.changes, .keep)
        XCTAssertFalse(session.reviewsWhenDone(ChangesDefaults()))
        session.permission = .auto
        ChangesMode.apply(.review, to: &session)
        XCTAssertEqual(session.permission, .auto, "review and keep leave the access level as it is")
        XCTAssertEqual(AccessLevel.of(session), .auto)
        XCTAssertEqual(session.changes, .review)
        // The old word ask sets the Ask before changes level.
        session.askOnly = true
        ChangesMode.apply(.ask, to: &session)
        XCTAssertEqual(AccessLevel.of(session), .ask)
        XCTAssertEqual(session.changes, .review, "the switch is kept")
        // A session saved by an earlier version with mode ask.
        session.changesMode = .ask
        XCTAssertEqual(session.changes, .keep)
        session.permission = .workspaceEdits
        XCTAssertEqual(session.changes, .review)
        XCTAssertEqual(ChangesMode.switchTitle, "Review changes when done")
        XCTAssertEqual(ChangesMode.commitTitle, "Also commit after each run")

        // New sessions: Ask before changes, with the switches from Settings (review on by default).
        var fresh = Session(workspace: folder.path)
        ChangesDefaults.load(home: home).apply(to: &fresh)
        XCTAssertEqual(AccessLevel.of(fresh), .ask)
        XCTAssertTrue(fresh.reviewsWhenDone(ChangesDefaults()))
        XCTAssertNil(fresh.commitAfterRun)
        try ChangesDefaults(mode: .keep, commit: true).save(home: home)
        fresh = Session(workspace: folder.path)
        ChangesDefaults.load(home: home).apply(to: &fresh)
        XCTAssertEqual(AccessLevel.of(fresh), .ask, "the defaults do not change the level")
        XCTAssertEqual(fresh.changes, .keep)
        XCTAssertEqual(fresh.commitAfterRun, true)
        var defaults = ChangesDefaults(mode: .ask)
        XCTAssertTrue(defaults.reviewsWhenDone, "ask from an earlier version reads as review")
        defaults.reviewsWhenDone = false
        XCTAssertEqual(defaults.mode, .keep)
    }
}
