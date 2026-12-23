import XCTest
@testable import MasonCore

/// Redo brings back the request that was undone last, so going back and forward again ends where it began
/// (docs/design/review-fixes.md §2).
final class RedoOrderTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    /// Three requests that change one file, with one between them that changes nothing.
    private func project() async throws -> RunProject {
        let project = try RunProject(git: false); made.append(project)
        try project.write("a.txt", "zero\n")
        await project.run("One", [shell("echo one > a.txt")])
        await project.run("Two", [shell("echo two > a.txt")])
        await project.run("Only look", [shell("cat a.txt")])
        await project.run("Three", [shell("echo three > a.txt")])
        return project
    }
    private func undo(_ project: RunProject) throws { _ = try Agent.undoLatest(&project.session, store: project.store) }
    /// What is in the file after each Redo, until there is nothing left to redo.
    private func redoAll(_ project: RunProject) throws -> [String] {
        var texts: [String] = []
        while texts.count < 9, let result = try Agent.undoLatest(&project.session, store: project.store, redo: true) {
            texts.append((project.read("a.txt") ?? "no file") + (result.skipped + result.left.map(\.path)).joined())
        }
        return texts
    }
    private let forward = ["one\n", "two\n", "three\n"]

    func testBackAndForwardAgain() async throws {
        let project = try await project()
        for text in ["two\n", "one\n", "zero\n"] { try undo(project); XCTAssertEqual(project.read("a.txt"), text) }
        XCTAssertNil(try Agent.undoLatest(&project.session, store: project.store))
        project.session = try XCTUnwrap(project.store.reload(project.session.id))
        XCTAssertEqual(try redoAll(project), forward)
        // Part of the way, and once more.
        try undo(project); try undo(project)
        _ = try Agent.undoLatest(&project.session, store: project.store, redo: true)
        XCTAssertEqual(project.read("a.txt"), "two\n")
        try undo(project); try undo(project)
        XCTAssertEqual(project.read("a.txt"), "zero\n"); XCTAssertEqual(try redoAll(project), forward)
        XCTAssertEqual(project.session.turns.compactMap(\.undoNumber), [])
    }

    func testAfterARewindOfTheFiles() async throws {
        let project = try await project()
        try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store)
        XCTAssertEqual(project.read("a.txt"), "zero\n"); XCTAssertEqual(try redoAll(project), forward)
    }

    func testASessionThatAnEarlierVersionUndid() async throws {
        let project = try await project()
        for _ in 0..<3 { try undo(project) }
        for index in project.session.turns.indices { project.session.turns[index].undoNumber = nil }
        XCTAssertEqual(try redoAll(project), forward)
        // The first request was not undone this time.
        try undo(project); try undo(project)
        for index in project.session.turns.indices { project.session.turns[index].undoNumber = nil }
        XCTAssertEqual(try redoAll(project), ["two\n", "three\n"])
    }

    func testANewRequestAfterAnUndo() async throws {
        let project = try await project()
        try undo(project)
        await project.run("Four", [shell("echo four > a.txt")])
        try undo(project)
        XCTAssertEqual(project.read("a.txt"), "two\n")
        _ = try Agent.undoLatest(&project.session, store: project.store, redo: true)
        XCTAssertEqual(project.read("a.txt"), "four\n")
    }

    /// "Undo run" on a card takes one request out of the middle.
    func testOneUndoneByItselfComesBackInItsTurn() async throws {
        let project = try RunProject(git: false); made.append(project)
        for name in ["a", "b", "c"] { await project.run(name, [shell("echo \(name) > \(name).txt")]) }
        for index in [1, 2, 0] { _ = try Agent.undoRun(&project.session, turn: project.session.turns[index].id, store: project.store) }
        var back: [String] = []
        while let result = try Agent.undoLatest(&project.session, store: project.store, redo: true) { back += result.restored }
        XCTAssertEqual(back, ["a.txt", "c.txt", "b.txt"])
    }

    func testCopiesOfASession() async throws {
        let project = try await project()
        try undo(project); try undo(project)
        XCTAssertEqual(SanitizedCopy.of(project.session).turns.map(\.undoNumber), [nil, 2, nil, 1])
        let imported = try SessionTransfer.importSession(SessionTransfer.export(project.session, sanitize: false), store: project.store, workspace: project.root.path)
        XCTAssertEqual(imported.turns.map(\.undoNumber), [nil, nil, nil, nil]); XCTAssertFalse(imported.turns.contains { $0.undone })
    }
}
