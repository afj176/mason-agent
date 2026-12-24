import XCTest
@testable import MasonCore

/// A picture added to a design as a reference never takes the place of one that is there (docs/design/design-live.md §6).
final class DesignReferenceTests: XCTestCase {
    private var project: RunProject!
    override func setUpWithError() throws { project = try RunProject(git: false) }
    override func tearDown() { project.remove() }

    /// A picture somewhere else on the computer.
    private func outside(_ folder: String, _ name: String, _ bytes: String) throws -> URL {
        let folder = project.base.appendingPathComponent(folder)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try Data(bytes.utf8).write(to: folder.appendingPathComponent(name))
        return folder.appendingPathComponent(name)
    }

    func testOneFromOutsideTakesAFreeName() throws {
        try project.write("design/assets/logo.png", "the project's own")
        let workspace = try Workspace(path: project.root.path)
        let first = try DesignStart.reference(outside("Downloads", "logo.png", "the old brand"), in: workspace)
        let second = try DesignStart.reference(outside("Desktop", "logo.png", "the new brand"), in: workspace)
        XCTAssertEqual([first, second], ["design/assets/logo-2.png", "design/assets/logo-3.png"])
        XCTAssertEqual(project.read("design/assets/logo.png"), "the project's own")
        XCTAssertEqual(project.read(first), "the old brand"); XCTAssertEqual(project.read(second), "the new brand")
        XCTAssertEqual(try DesignStart.reference(outside("Desktop", "a page", "no ending"), in: workspace), "design/assets/a page")
    }

    func testOneInTheProjectIsUsedWhereItIs() throws {
        for path in ["web/pictures/hero.png", "design/assets/hero.png", "hero.png"] {
            try project.write(path, path)
            // As the file dialog names it, which on a Mac can be without /private.
            let picked = project.base.appendingPathComponent("project/" + path)
            XCTAssertEqual(try DesignStart.reference(picked, in: Workspace(path: project.root.path)), path)
        }
        XCTAssertEqual(try project.files().keys.sorted(), ["design/assets/hero.png", "hero.png", "web/pictures/hero.png"], "nothing is copied")
    }

    /// The model can't read through a link that leaves the project, nor in .git, so those are copied like any other.
    func testOneTheModelCannotReadThereIsCopied() throws {
        let brand = try outside("Pictures", "brand.png", "the brand")
        try FileManager.default.createSymbolicLink(at: project.at("link.png"), withDestinationURL: brand)
        try project.write(".git/kept.png", "kept")
        let workspace = try Workspace(path: project.root.path)
        XCTAssertEqual(try DesignStart.reference(project.at("link.png"), in: workspace), "design/assets/link.png")
        XCTAssertEqual(project.read("design/assets/link.png"), "the brand")
        XCTAssertEqual(try DesignStart.reference(project.at(".git/kept.png"), in: workspace), "design/assets/kept.png")
        XCTAssertThrowsError(try DesignStart.reference(project.base.appendingPathComponent("gone.png"), in: workspace), "and one that is gone is said")
    }
}
