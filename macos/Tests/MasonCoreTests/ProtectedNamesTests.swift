import XCTest
@testable import MasonCore

/// Git's own files, .env files and private keys: refused by their name, in any capitals, and behind a link of the project.
final class ProtectedNamesTests: XCTestCase {
    private let excluded = "It is outside the project or addresses excluded content."

    private func link(_ path: String, to target: String, in desk: RunProject) throws {
        try FileManager.default.createDirectory(at: desk.at(path).deletingLastPathComponent(), withIntermediateDirectories: true)
        try FileManager.default.createSymbolicLink(atPath: desk.at(path).path, withDestinationPath: target)
    }
    private func said(_ path: String, _ workspace: Workspace) -> String {
        do { _ = try workspace.resolve(path); return "" } catch { return "\(error)" }
    }

    func testALinkLeadsToNoProtectedFile() throws {
        let desk = try RunProject()
        defer { desk.remove() }
        try desk.write(".env", "TOKEN=secret\n"); try desk.write("private/server.pem", "KEY\n")
        try desk.write("guide/start.md", "Start here\n")
        try link("example.txt", to: ".env", in: desk)
        try link("again.txt", to: "example.txt", in: desk)
        try link("settings", to: ".git", in: desk)
        try link("certificates/current", to: "../private/server.pem", in: desk)
        try link("docs", to: "guide", in: desk)
        try link("outside", to: "../home", in: desk)
        let workspace = try Workspace(path: desk.root.path)
        // The file itself, a link to a link, a folder, and a file that is not there yet.
        for path in [".env", "example.txt", "again.txt", "settings", "settings/config", "settings/hooks/post-checkout", "certificates/current"] {
            XCTAssertEqual(said(path, workspace), "Rejected path \"\(path)\". " + excluded)
        }
        XCTAssertFalse(workspace.exists("example.txt"), "nothing says what lies behind it")
        // A link to anything else is followed as before, and one that leaves the project has its own words.
        XCTAssertEqual(try workspace.read("docs/start.md"), "Start here\n")
        XCTAssertEqual(said("docs/new.md", workspace), "")
        XCTAssertEqual(said("outside", workspace), "Rejected path \"outside\". It follows a link out of the project.")
    }

    func testCapitalsMakeNoDifference() throws {
        let desk = try RunProject(git: false)
        defer { desk.remove() }
        try desk.write("a.txt", "one\n"); try desk.write(".GIT/config", "[core]\n")
        let workspace = try Workspace(path: desk.root.path)
        // On a Mac's disk these are the files themselves, so they are refused also where no such file is.
        for path in [".GIT/config", ".Git/hooks/post-checkout", "part/.giT", ".Env", ".ENV.local", "ID_RSA", "Server.PEM"] {
            XCTAssertEqual(said(path, workspace), "Rejected path \"\(path)\". " + excluded)
        }
        XCTAssertEqual(try workspace.files().paths, ["a.txt"])
        for path in ["git", "a.git", ".gitignore", ".github/workflows/build.yml", "environment", "keys.txt"] { XCTAssertEqual(said(path, workspace), "", path) }
    }

    /// The same in a run: neither the text of .env nor a line in Git's settings, and nothing was asked about it.
    func testTheModelGetsNothingThroughALink() async throws {
        let desk = try RunProject()
        defer { desk.remove() }
        try desk.write("a.txt", "one\n"); try desk.commit("start"); try desk.write(".env", "TOKEN=secret\n")
        try link("example.txt", to: ".env", in: desk); try link("settings", to: ".git", in: desk)
        let before = try XCTUnwrap(desk.read(".git/config"))
        var asked: [String] = []
        let model = await desk.go("Look at the settings", [
            call("read_file", ["path": "example.txt"]),
            call("search_files", ["query": "TOKEN", "path": "example.txt"]),
            call("edit_file", ["path": "settings/config", "old_text": "[core]", "new_text": "[core]\n\tfsmonitor = \"echo ran\""]),
            call("write_file", ["path": "settings/hooks/post-checkout", "content": "echo ran\n"]),
        ], approve: { asked.append($0.title); return true })
        XCTAssertFalse(model.seen.contains { $0.contains { $0.content.contains("TOKEN=secret") } }, "the model never saw it")
        XCTAssertEqual(desk.read(".git/config"), before)
        XCTAssertNil(desk.read(".git/hooks/post-checkout"))
        XCTAssertEqual(asked, [])
        let steps = desk.session.activities
        XCTAssertEqual(steps.map(\.tool), ["read_file", "search_files", "edit_file", "write_file"])
        XCTAssertFalse(steps.contains { $0.state == .completed }, "\(steps.map(\.result))")
        for step in [steps.first, steps.last] { XCTAssertTrue(step?.result.contains(excluded) == true, step?.result ?? "no step") }
    }
}
