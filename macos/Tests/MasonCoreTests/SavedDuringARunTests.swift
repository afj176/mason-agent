import XCTest
@testable import MasonCore

/// A file you save while a run works: the request's change of it begins at your version, so no Undo goes past it
/// (docs/design/review-fixes.md §2).
final class SavedDuringARunTests: XCTestCase {
    private typealias Saves = [Int: (RunProject) throws -> Void]
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private let read = call("read_file", ["path": "a.txt"]), mine = "ONE\ntwo\nmine\n"
    private let said = "Put back 1 file. a.txt went back to the version you saved during the run."
    private func edit(_ path: String, _ old: String, _ new: String) -> ModelReply { call("edit_file", ["path": path, "old_text": old, "new_text": new]) }
    private func patch(_ body: String) -> ModelReply { call("apply_patch", ["input": "*** Begin Patch\n" + body + "\n*** End Patch"]) }
    private let helper = tool("delegate_task", #"{"task":"Change it.","files":["a.txt"]}"#), done = ModelReply(text: "Done.")

    /// A project with "one, two" in a.txt after a run of these steps. You do `saves[4]` while the model thinks about its
    /// fourth reply.
    private func project(_ steps: [ModelReply], saves: Saves = [:], first: (RunProject) throws -> Void = { _ in }) async throws -> RunProject {
        let project = try RunProject(git: false); made.append(project)
        try project.write("a.txt", "one\ntwo\n"); try first(project)
        await run(steps, in: project, saves: saves)
        return project
    }
    private func run(_ steps: [ModelReply], in project: RunProject, saves: Saves = [:]) async {
        let first = project.session.activities.count, model = ScriptedModel(steps + [ModelReply(text: "The files are ready now.")])
        model.onRequest = { number in
            guard let save = saves[number] else { return }
            do { try save(project) } catch { XCTFail("\(error)") }
        }
        await Agent(store: project.store, model: model, approve: { _ in true }, emit: { _ in }).run(&project.session, request: "Change it")
        let failed = project.session.activities.dropFirst(first).filter { $0.state != .completed }.map { "\($0.tool): \($0.result)" }
        XCTAssertEqual(project.session.state, "Completed", project.session.detail); XCTAssertEqual(failed, [], "the script went as written")
    }

    func testNoUndoGoesPastYourVersion() async throws {
        let ways: [(name: String, step: ModelReply)] = [
            ("edit_file", edit("a.txt", "two", "TWO")), ("write_file", call("write_file", ["path": "a.txt", "content": "ONE\nTWO\nmine\n"])),
            ("a command", shell("echo more >> a.txt")), ("apply_patch", patch("*** Update File: a.txt\n-two\n+TWO"))]
        for (way, step) in ways {
            for undo in ["Undo run", "Undo file", "Undo all", "Rewind"] {
                let name = undo + " after " + way
                let project = try await project([read, edit("a.txt", "one", "ONE"), call("list_files", ["path": "."]), read, step], saves: [4: { try $0.write("a.txt", self.mine) }])
                let left = try XCTUnwrap(project.read("a.txt")), files = Keeping.files(project.session, workspace: try Workspace(path: project.root.path))
                assertSame(files.first?.before, mine, name + ": the change begins at your version")
                switch undo {
                case "Undo run":
                    let undone = try Agent.undoLatest(&project.session, store: project.store)
                    XCTAssertEqual(undone?.restored, ["a.txt"], name); XCTAssertEqual(undone?.saved, ["a.txt"], name); XCTAssertEqual(undone?.skipped, [], name)
                    assertSame(project.read("a.txt"), mine, name)
                    XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store, redo: true)?.saved, [], name)
                    assertSame(project.read("a.txt"), left, name + ": Redo brings back what the run left")
                    _ = try Agent.undoLatest(&project.session, store: project.store)
                case "Undo file": XCTAssertEqual(try Keeping.undo(&project.session, path: "a.txt", store: project.store).conflicts, [], name)
                case "Undo all": XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, said, name)
                default: XCTAssertEqual(Rewind.summary(try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store), choice: .files), said, name)
                }
                assertSame(project.read("a.txt"), mine, name)
            }
        }
    }

    func testSeveralFilesAreNamedTogether() async throws {
        let project = try await project([shell("echo 1 >> a.txt; echo 1 > b.txt; echo 1 >> c.txt"), shell("echo 2 >> a.txt; echo 2 >> b.txt; echo 2 >> c.txt; echo 2 >> d.txt")],
                                        saves: [2: { try $0.write("a.txt", self.mine); try $0.write("b.txt", "1\nmine\n") }], first: { try $0.write("c.txt", "sea\n"); try $0.write("d.txt", "dee\n") })
        try project.write("d.txt", "dee mine\n")
        let said = try Keeping.undoAll(&project.session, store: project.store).message
        XCTAssertEqual(said, "Put back 3 files. a.txt and b.txt went back to the versions you saved during the run. " + Keeping.conflictWords(["d.txt"]))
        assertSame(project.read("a.txt"), mine, "your version"); assertSame(project.read("b.txt"), "1\nmine\n", "a file the run made, with your line in it, is not deleted")
        assertSame(project.read("c.txt"), "sea\n", "a file only the run changed goes all the way back"); assertSame(project.read("d.txt"), "dee mine\n", "what you change after the run stays, as before")
        XCTAssertEqual(Keeping.savedWords(["a", "b", "c"]), "a, b and c went back to the versions you saved during the run.")
        XCTAssertEqual(Keeping.savedWords(["a", "b", "c", "d", "e"]), "a, b, c and 2 more went back to the versions you saved during the run."); XCTAssertEqual(Keeping.savedWords([]), "")
    }

    func testYourLastVersionCounts() async throws {
        let project = try await project([shell("echo 1 >> a.txt"), shell("echo 2 >> a.txt"), shell("echo 3 >> a.txt")],
                                        saves: [2: { try $0.write("a.txt", "first\n") }, 3: { try $0.write("a.txt", "second\n") }])
        assertSame(project.read("a.txt"), "second\n3\n", "after the run")
        _ = try Agent.undoLatest(&project.session, store: project.store)
        assertSame(project.read("a.txt"), "second\n", "Undo run")
    }

    /// The run takes the file away before or after your save, or it is no text.
    func testFilesThatComeAndGo() async throws {
        let ways: [(name: String, delete: ModelReply)] = [("rm", shell("rm a.txt")), ("a patch", patch("*** Delete File: a.txt"))]
        for (name, delete) in ways {
            let deleted = try await project([read, edit("a.txt", "one", "ONE"), read, delete], saves: [3: { try $0.write("a.txt", self.mine) }])
            XCTAssertNil(deleted.read("a.txt"), name)
            XCTAssertEqual(try Keeping.undoAll(&deleted.session, store: deleted.store).message, said, name)
            assertSame(deleted.read("a.txt"), mine, "your version comes back after " + name)
            let again = try await project([delete, shell("echo more >> a.txt")], saves: [2: { try $0.write("a.txt", self.mine) }])
            XCTAssertEqual(try Keeping.undoAll(&again.session, store: again.store).message, said, name)
            assertSame(again.read("a.txt"), mine, "you had made it again after " + name)
        }
        let binary = try await project([shell("printf '\\377\\001' > a.bin"), shell("printf '\\377\\002' > a.bin")], saves: [2: { try $0.write("a.bin", Data([0xff, 3])) }])
        _ = try Agent.undoLatest(&binary.session, store: binary.store)
        XCTAssertEqual(try? Data(contentsOf: binary.at("a.bin")), Data([0xff, 3]), "a file that is no text")
    }

    /// You delete the file and the run makes it again: Undo takes that away, and there is no version of yours to name.
    func testAFileYouDeletedMeanwhile() async throws {
        let project = try await project([read, edit("a.txt", "one", "ONE"), call("write_file", ["path": "a.txt", "content": "new\n"])], saves: [3: { try FileManager.default.removeItem(at: $0.at("a.txt")) }])
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 1 file."); XCTAssertNil(project.read("a.txt"))
    }

    func testAHelperGoesOnFromYourVersion() async throws {
        let ways: [(name: String, steps: [ModelReply])] = [
            ("saved before its first step", [read, edit("a.txt", "one", "ONE"), helper, edit("a.txt", "mine", "mine too"), done]),
            ("saved between two of its steps", [helper, edit("a.txt", "one", "ONE"), read, edit("a.txt", "mine", "mine too"), done])]
        for (name, steps) in ways {
            let project = try await project(steps, saves: [3: { try $0.write("a.txt", self.mine) }])
            assertSame(project.read("a.txt"), "ONE\ntwo\nmine too\n", name)
            XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, said, name)
            assertSame(project.read("a.txt"), mine, name)
        }
    }

    /// The request before it finds your version, so it leaves the file and names it, as for what you change between two.
    func testGoingBackSeveralRequests() async throws {
        for way in ["Rewind", "a fork"] {
            let project = try await project([read, edit("a.txt", "one", "ONE"), shell("echo 1 >> b.txt")], first: { try $0.write("b.txt", "bee\n") }), yours = "ONE\nTWO\nmine\n"
            await run([read, edit("a.txt", "two", "TWO"), read, edit("a.txt", "mine", "mine too"), shell("echo 2 >> b.txt")], in: project, saves: [3: { try $0.write("a.txt", yours) }])
            XCTAssertEqual(Rewind.plan(project.session, turn: 0)?.files, [RewindPlan.File(path: "a.txt", added: 1, removed: 1), RewindPlan.File(path: "b.txt", added: 0, removed: 2)], "the window counts the lines that go back")
            if way == "Rewind" {
                let result = try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store)
                XCTAssertEqual(result.skipped, ["a.txt"])
                XCTAssertEqual(Rewind.summary(result, choice: .files), "Put back 2 files. a.txt went back to the version you saved during the run. " + Keeping.conflictWords(["a.txt"]))
            } else {
                let fork = try SessionTransfer.fork(&project.session, store: project.store, turn: 0, restoreFiles: true)
                XCTAssertEqual(fork.skipped, ["a.txt"])
                XCTAssertTrue(fork.session.detail.hasSuffix(" Files put back: 2; changed since and left alone: a.txt. a.txt went back to the version you saved during the run."), fork.session.detail)
            }
            assertSame(project.read("a.txt"), yours, way); assertSame(project.read("b.txt"), "bee\n", way)
            for _ in 1...2 { _ = try Agent.undoLatest(&project.session, store: project.store, redo: true) }
            assertSame(project.read("a.txt"), "ONE\nTWO\nmine too\n", way + ", and Redo ends where the second request did"); assertSame(project.read("b.txt"), "bee\n1\n2\n", way)
        }
    }

    /// You bring back what the request before had left: that request can go back too then, and no version of yours is left.
    func testYourVersionIsWhatTheRequestBeforeLeft() async throws {
        let project = try await project([read, edit("a.txt", "one", "ONE")])
        await run([read, edit("a.txt", "two", "TWO"), read, edit("a.txt", "two", "2")], in: project, saves: [3: { try $0.write("a.txt", "ONE\ntwo\n") }])
        XCTAssertEqual(Rewind.plan(project.session, turn: 0)?.files, [RewindPlan.File(path: "a.txt", added: 2, removed: 2)])
        let result = try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store)
        XCTAssertEqual(Rewind.summary(result, choice: .files), "Put back 1 file."); assertSame(project.read("a.txt"), "one\ntwo\n", "all the way back")
    }

    /// The conversation goes back to before the request, so the model is told that the file does not.
    func testTheModelIsToldAfterARewind() async throws {
        let project = try await project([shell("echo 1 >> a.txt"), shell("echo 2 >> a.txt")], saves: [2: { try $0.write("a.txt", self.mine) }])
        let result = try Rewind.apply(&project.session, turn: 0, choice: .both, store: project.store)
        XCTAssertEqual(Rewind.summary(result, choice: .both), "Put back 1 file and removed 1 reply. a.txt went back to the version you saved during the run.")
        XCTAssertEqual(project.session.pendingNote, "The user rewound to before an earlier request. These files were changed outside Mason and left as they are: a.txt.")
    }

    /// Mason's own steps are never taken for a save of yours, whichever way they change the file.
    func testWhatTheRunDoesItselfIsNotYours() async throws {
        let long = String(repeating: "a long line of text\n", count: 120_000)
        XCTAssertGreaterThan(long.utf8.count, Workspace.maxFileBytes)
        let text = [read, edit("a.txt", "one", "ONE"), shell("echo three >> a.txt; printf '\\r\\n' >> a.txt"), edit("a.txt", "two", "TWO"), patch("*** Update File: a.txt\n-three\n+THREE"),
                    helper, edit("a.txt", "THREE", "3"), done, shell("echo four >> a.txt"), shell("rm a.txt"), call("write_file", ["path": "a.txt", "content": "again\n"]), shell("echo more >> a.txt")]
        let twice = shell("printf '\\377\\001' >> a.bin; echo more >> long.txt; echo more >> new.txt")
        let others = [twice, twice, shell("rm new.txt; echo new > new.txt"), shell("mv new.txt moved.txt"), shell("echo more >> moved.txt")]
        let project = try await project(text + others, first: { try $0.write("long.txt", long); try $0.write("a.bin", Data([0xff, 0])) })
        XCTAssertEqual(project.listed, ["a.bin", "a.txt", "long.txt", "moved.txt", "new.txt"])
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 5 files.")
        assertSame(project.read("a.txt"), "one\ntwo\n", "all the way back"); XCTAssertEqual(try? Data(contentsOf: project.at("a.bin")), Data([0xff, 0]))
        XCTAssertTrue(project.read("long.txt") == long); XCTAssertNil(project.read("new.txt")); XCTAssertNil(project.read("moved.txt"))
    }
}
