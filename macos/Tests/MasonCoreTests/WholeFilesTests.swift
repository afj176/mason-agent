import XCTest
@testable import MasonCore

/// The files of a background run or an experiment, brought into the project they came from: a file is written when every
/// change in it fits, or not at all (docs/design/review-fixes.md §24).
final class WholeFilesTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    private func project() throws -> RunProject { let new = try RunProject(); made.append(new); return new }

    private func lines(_ changed: [Int: String] = [:]) -> String { (1...60).map { (changed[$0] ?? "line \($0)") + "\n" }.joined() }

    func testABackgroundRunsFileIsAppliedWholeOrNotAtAll() async throws {
        let project = try project(), repeated = String(repeating: "x {\n  y\n}\n", count: 20)
        for (name, text) in ["a.txt": lines(), "b.txt": lines(), "c.txt": lines(), "same.txt": repeated, "gone.txt": "gone\n", "latin.txt": ""] { try project.write(name, text) }
        try project.write("latin.txt", Data([0x63, 0x61, 0x66, 0xE9, 0x0A]))
        try project.commit("start")
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted"), workspace = try Workspace(path: project.root.path)
        let task = try await BackgroundTasks.create(workspace: workspace, prompt: "Change two places", endpoint: endpoint, permission: .workspaceEdits, isolation: .worktree, home: project.home)
        let tree = URL(fileURLWithPath: try XCTUnwrap(task.runIn))
        func there(_ name: String, _ text: String) throws { try Data(text.utf8).write(to: tree.appendingPathComponent(name)) }
        for name in ["a.txt", "b.txt", "c.txt"] { try there(name, lines([5: "five by the run", 50: "fifty by the run"])) }
        let twice = (0..<20).map { (index: Int) -> String in index == 4 || index == 15 ? "x {\n  z\n}\n" : "x {\n  y\n}\n" }.joined()
        try there("same.txt", twice); try there("ünï \"new\".txt", "new\n"); try FileManager.default.removeItem(at: tree.appendingPathComponent("gone.txt"))
        try Data([0x63, 0x61, 0x66, 0xE9, 0x0A, 0xFC, 0x0A]).write(to: tree.appendingPathComponent("latin.txt"))
        // The user goes on working in the project: the second change to a.txt no longer fits, and c.txt has the run's place twice.
        try project.write("a.txt", lines([50: "fifty by me"])); try project.write("b.txt", "a line of mine\r\n" + lines())
        let double = "mine\n" + lines() + "mine\n" + lines()
        try project.write("c.txt", double)
        BackgroundTasks.write(TaskStatus(state: "Done", detail: "", pid: 0, started: Date()), BackgroundTasks.folder(task.id, project.home).appendingPathComponent("status.json"))
        let changed = try await BackgroundTasks.changes(task), said = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(changed.map(\.path), ["a.txt", "b.txt", "c.txt", "gone.txt", "latin.txt", "same.txt", "ünï \"new\".txt"], "every name comes as it is")
        assertSame(project.read("a.txt"), lines([50: "fifty by me"]), "a file with one change that does not fit stays exactly as it was")
        assertSame(project.read("c.txt"), double, "and so does one where a change fits in two places")
        XCTAssertEqual(said.refused, ["a.txt", "c.txt"].map { $0 + " changed in the project since, so its changes do not fit and nothing was changed." })
        XCTAssertEqual(said.applied, ["b.txt", "gone.txt", "latin.txt", "same.txt", "ünï \"new\".txt"])
        assertSame(project.read("b.txt"), "a line of mine\r\n" + lines([5: "five by the run", 50: "fifty by the run"]), "the others are applied whole, also where lines moved")
        assertSame(project.read("same.txt"), twice, "changes among repeated lines go where the run made them")
        XCTAssertNil(project.read("gone.txt")); XCTAssertEqual(project.read("ünï \"new\".txt"), "new\n")
        XCTAssertEqual(FileManager.default.contents(atPath: project.at("latin.txt").path), Data([0x63, 0x61, 0x66, 0xE9, 0x0A, 0xFC, 0x0A]), "a file in another encoding too")
    }

    func testEveryHunkOfAnExperimentsFileOrNone() async throws {
        let project = try project(), workspace = try Workspace(path: project.root.path)
        try project.write("a.txt", lines()); try project.write("b c.txt", lines()); try project.commit("start")
        _ = try await Experiments.command("new try", workspace: workspace, home: project.home)
        let experiment = try XCTUnwrap(Experiments.list(workspace, home: project.home).first)
        for name in ["a.txt", "b c.txt"] { try Data(lines([5: "five", 50: "fifty"]).utf8).write(to: URL(fileURLWithPath: experiment.path + "/" + name)) }
        try project.write("a.txt", lines([50: "fifty by me"]))
        do { _ = try await Experiments.command("apply try a.txt all", workspace: workspace, home: project.home); XCTFail("one of its changes does not fit") }
        catch { XCTAssertEqual("\(error)", "a.txt changed in the project since, so its changes do not fit and nothing was changed.") }
        assertSame(project.read("a.txt"), lines([50: "fifty by me"]), "the file stays as it was")
        let said = try await Experiments.command("apply try b c.txt all", workspace: workspace, home: project.home)
        XCTAssertEqual(said, "Applied 2 hunks of b c.txt from try to this project."); assertSame(project.read("b c.txt"), lines([5: "five", 50: "fifty"]), "a file that fits")
    }

    func testWhereAChangeMayGo() {
        func fits(_ hunks: String, _ text: String) -> Bool { PatchPlaces.fits(Data(("diff --git a/f b/f\n--- a/f\n+++ b/f\n" + hunks).utf8)) { Data(text.utf8) } }
        let change = "@@ -2,3 +2,3 @@\n a\n-b\n+B\n c\n"
        XCTAssertTrue(fits(change, "x\na\nb\nc\na\nb\nc\n"), "where the run made it, although the lines are there twice")
        XCTAssertTrue(fits(change, "new\nx\na\nb\nc\n"), "elsewhere, when it is the only place"); XCTAssertTrue(fits(change, "x\r\na\r\nb\r\nc\r\n"), "with other line endings")
        XCTAssertFalse(fits(change, "new\nx\na\nb\nc\na\nb\nc\n"), "not when there are two"); XCTAssertFalse(fits(change, "x\na\nc\n"), "nor when a line is gone")
        let two = "@@ -1 +1 @@\n-one\n+ONE\n@@ -9 +9 @@\n-nine\n+NINE\n"
        XCTAssertTrue(fits(two, "zero\none\nnine\n")); XCTAssertFalse(fits(two, "nine\none\n"), "two changes that traded places"); XCTAssertFalse(fits(two, "one\n"), "one of two")
        XCTAssertTrue(fits("@@ -0,0 +1 @@\n+first\n", ""), "an empty file"); XCTAssertFalse(fits("@@ -0,0 +1 @@\n+first\n", "mine\n"), "that is not empty any more")
        XCTAssertFalse(PatchPlaces.fits(Data(("--- a/f\n+++ b/f\n" + change).utf8)) { nil }, "a file that is gone")
    }
}
