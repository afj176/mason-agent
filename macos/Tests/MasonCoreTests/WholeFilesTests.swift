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
        func apply(_ hunks: String, _ text: String, asFound: Bool = false) -> String? {
            PatchPlaces.applied(Data(("diff --git a/f b/f\n--- a/f\n+++ b/f\n" + hunks).utf8), to: Data(text.utf8), asFound: asFound).map { String(decoding: $0, as: UTF8.self) }
        }
        let change = "@@ -2,3 +2,3 @@\n a\n-b\n+B\n c\n"
        assertSame(apply(change, "x\na\nb\nc\na\nb\nc\n", asFound: true), "x\na\nB\nc\na\nb\nc\n", "where the run made it, although the lines are there twice")
        XCTAssertNil(apply(change, "x\na\nb\nc\na\nb\nc\n"), "not in a file that changed since: it could be the other place")
        assertSame(apply(change, "new\nx\na\nb\nc\n"), "new\nx\na\nB\nc\n", "elsewhere, when it is the only place")
        XCTAssertNil(apply(change, "new\nx\na\nb\nc\n", asFound: true)); XCTAssertNil(apply(change, "x\na\nc\n"), "nor when a line is gone")
        let two = "@@ -1 +1 @@\n-one\n+ONE\n@@ -9 +9 @@\n-nine\n+NINE\n"
        assertSame(apply(two, "zero\none\nnine\n"), "zero\nONE\nNINE\n", "two changes"); XCTAssertNil(apply(two, "nine\none\n"), "two changes that traded places"); XCTAssertNil(apply(two, "one\n"), "one of two")
        assertSame(apply("@@ -0,0 +1 @@\n+first\n", "", asFound: true), "first\n", "an empty file"); XCTAssertNil(apply("@@ -0,0 +1 @@\n+first\n", "mine\n"), "that is not empty any more")
        XCTAssertNil(apply("GIT binary patch\n", "x\n"))
    }

    /// The lines around a change stay as they are, and a new one ends as they do.
    func testLineEndingsAroundAChange() {
        func apply(_ rows: String, _ text: String) -> String? { PatchPlaces.applied(Data(("@@ -1,3 +1,3 @@\n" + rows).utf8), to: Data(text.utf8), asFound: false).map { String(decoding: $0, as: UTF8.self) } }
        assertSame(apply(" a\n-b\n+B\n+new\n c\n", "a\r\nb\r\nc\r\nd\r\n"), "a\r\nB\r\nnew\r\nc\r\nd\r\n", "in a file whose endings the repository keeps another way")
        assertSame(apply(" a\r\n-b\n+B\n+new\r\n c\n", "0\na\r\nb\nc\n"), "0\na\r\nB\nnew\r\nc\n", "as the run wrote them, where both are used")
        assertSame(apply(" a\n-b\n\\ No newline at end of file\n+b\n+c\n\\ No newline at end of file\n", "0\na\nb"), "0\na\nb\nc", "a last line without one")
        XCTAssertNil(apply(" a\n-b\n\\ No newline at end of file\n+B\n\\ No newline at end of file\n", "a\nb\nmine\n"), "which is not the last one any more")
        assertSame(apply(" a\n-x\u{0C}y\rz\n+X\n\n", "\u{FEFF}0\na\nx\u{0C}y\rz\n\n"), "\u{FEFF}0\na\nX\n\n", "only a line feed ends a line, and a blank one may come without its space")
    }
}
