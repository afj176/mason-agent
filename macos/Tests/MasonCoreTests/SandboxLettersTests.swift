import XCTest
@testable import MasonCore

/// Most Mac disks take capitals for small letters, so a protected name that isn't there can't be made in other capitals
/// either (docs/design/sandbox.md §3). That holds in every project, whatever letters its folder is written with.
final class SandboxLettersTests: XCTestCase {
    private var area: URL!

    override func setUpWithError() throws {
        area = FileManager.default.temporaryDirectory.appendingPathComponent("mason-letters-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: area, withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: area) }

    private func project(_ name: String) throws -> String {
        let folder = area.appendingPathComponent(name)
        try FileManager.default.createDirectory(at: folder.appendingPathComponent(".git/objects"), withIntermediateDirectories: true)
        try "ref: refs/heads/main\n".write(to: folder.appendingPathComponent(".git/HEAD"), atomically: true, encoding: .utf8)
        return realPath(folder.path)
    }

    func testProtectedNamesInAnyProject() throws {
        for name in ["site", "Zoë's café", "e\u{301}te\u{301}", "サイト", "a \"quoted\" ~ one", "\u{301}mark", "new\nline", "🐻"] {
            let place = try project(name)
            let rules = SandboxProfile.profile(workspace: place, scratch: "/private/tmp/run")
            let expressions = rules.components(separatedBy: "(regex #\"").dropFirst().compactMap { $0.components(separatedBy: "\")").first }
            func covers(_ path: String) throws -> Bool {
                try expressions.contains { try NSRegularExpression(pattern: $0).firstMatch(in: path, range: NSRange(path.startIndex..., in: path)) != nil }
            }
            for made in ["/.git/CommonDir", "/.git/commondir", "/.git/HOOKS/pre-commit", "/.Mason/hooks.json", "/.VSCode"] { XCTAssertTrue(try covers(place + made), name + made) }
            for made in ["/a.txt", "/.gitignore", "/.git/index", "/masonry", "/src/.mason2"] { XCTAssertFalse(try covers(place + made), name + made) }
            XCTAssertTrue(expressions.allSatisfy { $0.utf8.allSatisfy { $0 >= 32 && $0 <= 125 } }, "the sandbox knows every letter of them")
        }
    }

    /// The same with macOS's own sandbox.
    func testACommandCannotMakeThemInOtherCapitals() async throws {
        try XCTSkipUnless(Shell.sandboxAvailable, "needs the macOS sandbox")
        let place = try project("Zoë's café")
        let command = "echo x > .git/CommonDir; mkdir .Mason; echo fine > made.txt; true"
        let result = try await Shell.run(command, in: Workspace(path: place), sandboxed: true, timeout: 60, home: area.appendingPathComponent("home"))
        XCTAssertEqual(result.exitCode, 0, result.output)
        XCTAssertTrue(FileManager.default.fileExists(atPath: place + "/made.txt"), result.output)
        for made in ["/.git/commondir", "/.git/CommonDir", "/.mason", "/.Mason"] { XCTAssertFalse(FileManager.default.fileExists(atPath: place + made), made) }
    }
}
