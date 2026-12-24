import XCTest
@testable import MasonCore

/// The session `mason` goes on with after /new, or after the one in use was deleted.
final class NextSessionTests: XCTestCase {
    private var project: RunProject!
    override func setUpWithError() throws { project = try RunProject(git: false) }
    override func tearDown() { project.remove() }

    private func next(_ level: AccessLevel, plan: Bool = false) throws -> Session {
        var before = try project.store.create(workspace: project.root.path)
        AccessLevel.apply(level, to: &before)
        if plan { AccessLevel.apply(.plan, to: &before) }
        let made = try project.store.create(after: before, in: project.root.path)
        XCTAssertNotEqual(made.id, before.id)
        // What another program reads.
        return try XCTUnwrap(SessionStore(home: project.home).open(made.id))
    }

    func testItTakesTheChoicesFromSettings() throws {
        XCTAssertEqual(try next(.ask).changesMode, .review); XCTAssertNil(try next(.ask).commitAfterRun)
        try ChangesDefaults(mode: .keep, commit: true).save(home: project.home)
        let made = try next(.auto)
        XCTAssertEqual(made.changesMode, .keep); XCTAssertEqual(made.commitAfterRun, true)
        XCTAssertEqual(made.workspace, project.root.path)
    }

    /// docs/design/access.md: Full access is given to one session.
    func testTheLevelGoesOnExceptFullAccess() throws {
        for (level, wanted) in [(AccessLevel.plan, AccessLevel.plan), (.ask, .ask), (.edits, .edits), (.auto, .auto), (.full, .ask)] {
            XCTAssertEqual(try AccessLevel.of(next(level)), wanted, level.name)
        }
        var planning = try next(.full, plan: true)
        XCTAssertEqual(AccessLevel.of(planning), .plan)
        planning.askOnly = false
        XCTAssertEqual(AccessLevel.of(planning), .ask, "nor does it come back when Plan ends")
    }
}
