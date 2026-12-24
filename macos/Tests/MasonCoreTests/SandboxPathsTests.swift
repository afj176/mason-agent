import XCTest
@testable import MasonCore

/// A path typed after /sandbox counts from the project unless it is given in full, wherever Mason was started: the app
/// starts at the top of the disk (docs/design/sandbox.md §4).
final class SandboxPathsTests: XCTestCase {
    func testAPathCountsFromTheProject() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-sandbox-paths-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: base) }
        for folder in ["site/secrets", "settings", "shared"] { try FileManager.default.createDirectory(at: base.appendingPathComponent(folder), withIntermediateDirectories: true) }
        let site = base.path + "/site", home = base.appendingPathComponent("settings"), top = realPath(base.path)
        func kept() -> ProjectSandbox { SandboxSettings.project(home: home, workspace: site) }

        let typed = ["secrets": top + "/site/secrets", "./later/x": top + "/site/later/x", "../shared": top + "/shared", "~/mason-x": realPath(NSHomeDirectory()) + "/mason-x", top + "/shared": top + "/shared"]
        for (path, full) in typed {
            _ = try SandboxSettings.command("hide " + path, workspace: site, home: home)
            XCTAssertEqual(kept().unreadable, [full], path)
            _ = try SandboxSettings.command("remove " + path, workspace: site, home: home)
            XCTAssertEqual(kept().unreadable, [], path)
        }
        _ = try SandboxSettings.command("write ../shared", workspace: site, home: home)
        XCTAssertEqual(kept().writable, [top + "/shared"])
        _ = try SandboxSettings.command("remove ../shared", workspace: site, home: home)
        XCTAssertEqual(kept().writable, [])
    }
}
