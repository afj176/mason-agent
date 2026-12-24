import XCTest
@testable import MasonCore

/// A patch that only changes the capitals of a file's name (docs/design/review-fixes.md §24). Most Mac disks open a file under
/// any mix of them, so the new name is there already: it is the file itself.
final class RenameInCapitalsTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    private func project(_ permission: Permission = .workspaceEdits) throws -> RunProject {
        let project = try RunProject(git: false, permission: permission); made.append(project)
        try project.write("docs/Notes.md", "one\nkept\n")
        return project
    }
    private func ignoresCapitals(_ project: RunProject) -> Bool { FileManager.default.fileExists(atPath: project.at("docs/NOTES.MD").path) }
    private func patch(_ sections: String) -> ModelReply { call("apply_patch", ["input": "*** Begin Patch\n" + sections + "\n*** End Patch"]) }
    private let rename = "*** Update File: docs/Notes.md\n*** Move to: docs/notes.md"

    func testTheFileGetsItsNewName() async throws {
        for (what, sections, text) in [("only the name", rename, "one\nkept\n"), ("the name and the text", rename + "\n@@\n-one\n+two", "two\nkept\n"),
                                       ("after another section", "*** Update File: docs/Notes.md\n@@\n-one\n+two\n" + rename, "two\nkept\n")] {
            let project = try project()
            Workspace.setExecutable(project.at("docs/Notes.md"), true)
            try await project.round(what, changes: ["docs/Notes.md", "docs/notes.md"], [patch(sections)])
            await project.run(what, [patch(sections)])
            XCTAssertEqual(try project.files().keys.sorted(), ["docs/notes.md"], what); XCTAssertEqual(project.read("docs/notes.md"), text, what)
            XCTAssertTrue(try Workspace(path: project.root.path).isExecutable("docs/notes.md"), what)
        }
    }

    func testMasonAsksFirst() async throws {
        let project = try project(.reviewEdits)
        await project.run("Rename it", [patch(rename)])
        XCTAssertEqual(try project.files().keys.sorted(), ["docs/notes.md"])
        // What you save while the question is open stays.
        let later = try self.project(.reviewEdits)
        await later.go("Rename it", [patch(rename)], approve: { _ in (try? later.write("docs/Notes.md", "mine\n")) != nil })
        XCTAssertEqual(try later.files(), ["docs/Notes.md": Data("mine\n".utf8)])
        XCTAssertTrue(later.session.activities.last?.result.hasPrefix("docs/Notes.md changed while the edit was waiting for approval") == true, later.session.activities.last?.result ?? "")
    }

    /// The name of another file is still taken, in whatever capitals this disk opens it.
    func testAnotherFileIsNotReplaced() async throws {
        let project = try project(), other = ignoresCapitals(project) ? "docs/NOTES.md" : "docs/Notes.md"
        try project.write("a.txt", "a\n")
        await project.go("Move it there", [patch("*** Update File: a.txt\n*** Move to: " + other)])
        XCTAssertEqual(project.session.activities.last?.result, other + " already exists. Nothing was changed.")
        XCTAssertEqual(try project.files(), ["a.txt": Data("a\n".utf8), "docs/Notes.md": Data("one\nkept\n".utf8)])
    }
}
